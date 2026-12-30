using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Configuration;

// renkuports-client: claims build jobs for its platform from the coordinator, runs BuildCommand on each, and
// uploads the resulting hpkgs (or reports the failure with the build log).
// Config: appsettings.json (next to the binary, then the working directory), RENKUPORTS_* env vars, --Key value args.
// `jobs [--mine|--owner] [--status S] [--platform P] [--page N]` and `status` only show the queue (RenkuPorts.Client.InfoCommands).
if (args.Contains("--version")) { Console.WriteLine(RenkuPorts.Client.BuildClient.Version); return 0; }
var command = args.FirstOrDefault() is "jobs" or "status" ? args[0] : null;
string? jobsQuery = null;
var configArgs = args;
if (command is not null && !RenkuPorts.Client.InfoCommands.TryParse(command, args[1..], out jobsQuery, out configArgs))
{
    Console.Error.WriteLine(RenkuPorts.Client.InfoCommands.Usage);
    return 2;
}
var once = args.Contains("--once");
var cfg = new ConfigurationBuilder()
    .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
    .AddJsonFile(Path.Combine(Environment.CurrentDirectory, "appsettings.json"), optional: true)
    .AddEnvironmentVariables("RENKUPORTS_")
    .AddCommandLine(configArgs.Where(a => a != "--once").ToArray())
    .Build();

string Required(string key) => cfg[key] is { Length: > 0 } v ? v : throw new InvalidOperationException($"{key} is not configured (appsettings.json, RENKUPORTS_{key.ToUpperInvariant()} or --{key})");
RenkuPorts.Client.BuildClient worker;
try
{
    worker = new RenkuPorts.Client.BuildClient(new Uri(Required("Server")), Required("ClientId"), Required("Secret"), command is null ? Required("BuildCommand") : cfg["BuildCommand"] ?? "",
        Path.GetFullPath(cfg["WorkDir"] ?? "work"), TimeSpan.FromSeconds(cfg.GetValue("PollSeconds", 60)),
        cfg["PortsFile"] is null ? null : Path.GetFullPath(Required("PortsFile")));
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}

using var cts = new CancellationTokenSource();
if (command is not null) return await RenkuPorts.Client.InfoCommands.RunAsync(worker, command, jobsQuery!, cts.Token);
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });
return await worker.RunAsync(once, cts.Token);

namespace RenkuPorts.Client
{
    public record JobInfo(long JobId, string PortName, string Version, string Category, string RecipePath, string Platform);

    /// <summary>A non-success response from the coordinator.</summary>
    public class ApiException(HttpStatusCode status, string body) : Exception($"{(int)status} {status}: {body}")
    {
        public HttpStatusCode Status { get; } = status;
    }

    /// <summary>The poll / build / report loop.</summary>
    public partial class BuildClient(Uri server, string clientId, string secret, string buildCommand, string workDir, TimeSpan poll, string? portsFile = null)
    {
        private const long MaxLogBytes = 5 << 20;
        /// <summary>AssemblyInformationalVersion, set at build time with <c>-p:Version=$(scripts/version.sh)</c>.</summary>
        public static readonly string Version =
            typeof(BuildClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-dev";
        private readonly HttpClient _http = new() { BaseAddress = server, Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestHeaders = { UserAgent = { new ProductInfoHeaderValue("renkuports-client", Version) } } };
        private string? _token;
        private DateTime _tokenExpires;

        /// <summary>Runs until cancelled (or after one job with <paramref name="once"/>). Returns the process exit code.</summary>
        public async Task<int> RunAsync(bool once, CancellationToken ct)
        {
            Log($"renkuports-client {Version}: polling {server} every {poll.TotalSeconds}s{(once ? " (once)" : "")}");
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var job = await NextAsync(portsFile is null ? null : ReadPorts(portsFile), ct);
                    var released = job is not null && !await ProcessAsync(job, ct);
                    if (once) { if (job is null) Log("no job queued"); return 0; }
                    if (released)
                    {
                        // The next job would end the same way, and the server fails a job on its third release. Exiting
                        // instead could make a supervisor restart the client, straight into the next claim.
                        Log($"job {job!.JobId} was given back because of a problem with this machine (see above); claiming nothing more: fix it and restart the client");
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    if (job is null) await Task.Delay(poll, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e) when (e is HttpRequestException or ApiException or IOException)
                {
                    Log($"error: {e.Message}");
                    if (once) return 1;
                    try { await Task.Delay(poll, ct); } catch (OperationCanceledException) { break; }
                }
            }
            Log("stopped");
            return 0;
        }

        /// <summary>GETs a JSON resource of the client API (path relative to the server, e.g. <c>api/client/me</c>).</summary>
        public async Task<T> GetAsync<T>(string path, CancellationToken ct)
        {
            using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), ct);
            return await resp.Content.ReadFromJsonAsync<T>(ct) ?? throw new ApiException(resp.StatusCode, "empty response");
        }

        /// <summary>
        /// The ports listed in a PortsFile: one per line, blank lines and <c>#</c> comments ignored. Throws <see cref="IOException"/>
        /// if it cannot be read or lists none, so a broken file never becomes a claim for any port.
        /// </summary>
        public static string[] ReadPorts(string path)
        {
            try
            {
                var ports = File.ReadLines(path).Select(l => l.Split('#')[0].Trim()).Where(l => l.Length > 0).ToArray();
                return ports.Length > 0 ? ports : throw new IOException($"PortsFile {path} lists no ports; not claiming");
            }
            catch (UnauthorizedAccessException e)
            {
                throw new IOException(e.Message, e);
            }
        }

        /// <summary>Claims the next job, only of <paramref name="ports"/> unless null.</summary>
        private async Task<JobInfo?> NextAsync(string[]? ports, CancellationToken ct)
        {
            using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, "api/client/jobs/next")
                { Content = ports is null ? null : JsonContent.Create(new { ports }) }, ct);
            if (resp.StatusCode == HttpStatusCode.NoContent) return null;
            return await resp.Content.ReadFromJsonAsync<JobInfo>(ct);
        }

        /// <summary>
        /// BuildCommand exit codes that are about this machine, not the port (docs/linux-mac-build-clients.md, "Exit codes"):
        /// 3 infrastructure failure, 4 cache volume busy, 5 guest image missing or invalid, 75 interrupted.
        /// </summary>
        private static bool IsEnvironmentExit(int code) => code is 3 or 4 or 5 or 75;

        /// <summary>Builds and reports one job. Returns false if it was released because of a problem with this machine.</summary>
        private async Task<bool> ProcessAsync(JobInfo job, CancellationToken ct)
        {
            Log($"job {job.JobId}: building {job.PortName} {job.Version} for {job.Platform}");
            var dir = Path.Combine(workDir, $"job-{job.JobId}");
            var outDir = Path.Combine(dir, "out");
            var logPath = Path.Combine(dir, "build.log");

            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                Directory.CreateDirectory(outDir);
                var exit = await RunBuildAsync(job, outDir, logPath, ct);
                if (exit == 4) // another build holds the cache volume: the spec has clients wait and retry once
                {
                    Log($"job {job.JobId}: cache volume busy (exit 4), retrying in {poll.TotalSeconds}s");
                    await Task.Delay(poll, ct);
                    exit = await RunBuildAsync(job, outDir, logPath, ct);
                }
                if (IsEnvironmentExit(exit))
                {
                    await ReleaseAsync(job, $"build command exited with code {exit}", logPath);
                    return false;
                }
                var hpkgs = Directory.GetFiles(outDir, "*.hpkg");
                if (exit != 0 || hpkgs.Length == 0)
                {
                    await FailAsync(job, exit != 0 ? $"build command exited with code {exit}" : "build produced no .hpkg", logPath);
                    return true;
                }
                try
                {
                    foreach (var hpkg in hpkgs) await UploadAsync(job, hpkg, ct);
                    var log = ReadLogTail(logPath);
                    using var done = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, $"api/client/jobs/{job.JobId}/complete")
                        { Content = JsonContent.Create(new { log }) }, ct);
                    // The server publishes only once another build matches (see the README, "Build verification").
                    Log($"job {job.JobId}: build complete, {hpkgs.Length} package(s) uploaded; the server verifies it before publishing");
                }
                catch (Exception e) when (e is HttpRequestException or ApiException)
                {
                    await FailAsync(job, $"upload failed: {e.Message}", logPath);
                }
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                await ReleaseAsync(job, $"cannot start BuildCommand '{buildCommand}': {e.Message}", logPath);
                return false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) // WorkDir not writable, disk full, ...
            {
                await ReleaseAsync(job, $"cannot use the work directory: {e.Message}", logPath);
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await ReleaseAsync(job, "client stopped", logPath);
                throw;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true); // hpkgs can be large; build.log stays
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) // must not replace the job's outcome
                {
                    Log($"job {job.JobId}: cannot delete {outDir}: {e.Message}");
                }
            }
            return true;
        }

        /// <summary>Runs <c>BuildCommand &lt;port&gt; &lt;version&gt; &lt;outDir&gt;</c>, stdout and stderr to the log file.</summary>
        private async Task<int> RunBuildAsync(JobInfo job, string outDir, string logPath, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(buildCommand) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(job.PortName);
            psi.ArgumentList.Add(job.Version);
            psi.ArgumentList.Add(outDir);
            psi.Environment["RENKUPORTS_PLATFORM"] = job.Platform;
            psi.Environment["RENKUPORTS_JOB_ID"] = job.JobId.ToString();
            psi.Environment["RENKUPORTS_RECIPE_PATH"] = job.RecipePath;

            await using var log = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };
            using var p = new Process { StartInfo = psi };
            IOException? logError = null; // thrown in the handler it would end the process
            DataReceivedEventHandler write = (_, e) =>
            {
                if (e.Data is null) return;
                lock (log)
                {
                    try { log.WriteLine(e.Data); }
                    catch (IOException x) { logError ??= x; }
                }
            };
            p.OutputDataReceived += write;
            p.ErrorDataReceived += write;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            try
            {
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                await StopAsync(p);
                throw;
            }
            p.WaitForExit(); // drains the redirected output
            return logError is null ? p.ExitCode : throw logError;
        }

        /// <summary>Asks the build to stop (SIGTERM, so a script can clean up, e.g. build-stack-arm64.sh pausing the stack), then kills it.</summary>
        private static async Task StopAsync(Process p)
        {
            Log("stopping the build");
            if (!OperatingSystem.IsWindows()) _ = Kill(p.Id, 15);
            // Poll HasExited rather than WaitForExitAsync, which also waits for EOF on stdout/stderr: an orphaned
            // grandchild (e.g. a backgrounded sleep) can hold those open long after the build itself exited.
            for (var waited = TimeSpan.Zero; !p.HasExited && waited < TimeSpan.FromMinutes(2); waited += TimeSpan.FromMilliseconds(500))
                await Task.Delay(500);
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            p.CancelOutputRead(); // the log writer is disposed next
            p.CancelErrorRead();
        }

        [LibraryImport("libc", EntryPoint = "kill")]
        private static partial int Kill(int pid, int signal);

        /// <summary>
        /// Streams one hpkg (StreamContent, never buffered; the HttpClient has no timeout). The server stores it under its
        /// SHA-256 as it arrives, so sha256 and buildDate go first, before the file part.
        /// </summary>
        private async Task UploadAsync(JobInfo job, string path, CancellationToken ct)
        {
            string sha;
            await using (var f = File.OpenRead(path))
                sha = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(f, ct));
            using var resp = await SendAsync(() =>
            {
                var form = new MultipartFormDataContent
                {
                    { new StringContent(sha), "sha256" },
                    { new StringContent(File.GetLastWriteTimeUtc(path).ToString("O")), "buildDate" },
                };
                var file = new StreamContent(File.OpenRead(path), 1 << 20);
                file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(file, "file", Path.GetFileName(path));
                return new HttpRequestMessage(HttpMethod.Post, $"api/client/jobs/{job.JobId}/packages") { Content = form };
            }, ct);
            Log($"job {job.JobId}: uploaded {Path.GetFileName(path)}");
        }

        /// <summary>Reports the failure, which files a build issue and blocks the port.</summary>
        private Task FailAsync(JobInfo job, string summary, string logPath)
        {
            Log($"job {job.JobId}: failed: {summary}");
            return ReportAsync(job, "fail", new { summary, log = ReadLogTail(logPath) });
        }

        /// <summary>Gives the job back to the queue, for a reason that is not the port's (the server fails it on its third release).</summary>
        private Task ReleaseAsync(JobInfo job, string reason, string logPath)
        {
            Log($"job {job.JobId}: giving it back: {reason}");
            return ReportAsync(job, "release", new { reason, log = ReadLogTail(logPath) });
        }

        /// <summary>Posts a job's outcome. Runs even after cancellation, so a stopped client does not leave its job claimed.</summary>
        private async Task ReportAsync(JobInfo job, string outcome, object body)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                using var _ = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, $"api/client/jobs/{job.JobId}/{outcome}")
                    { Content = JsonContent.Create(body) }, timeout.Token);
            }
            catch (Exception e) when (e is HttpRequestException or ApiException or OperationCanceledException)
            {
                Log($"job {job.JobId}: reporting the {outcome} failed ({e.Message}); the job stays claimed until its lease expires");
            }
        }

        /// <summary>Sends with a bearer token (fetched or refreshed as needed); on a 401 gets a new token and retries once.</summary>
        private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, CancellationToken ct)
        {
            for (var attempt = 0; ; attempt++)
            {
                using var req = make();
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
                var resp = await _http.SendAsync(req, ct);
                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    resp.Dispose();
                    _token = null;
                    continue;
                }
                if (resp.IsSuccessStatusCode) return resp;
                var body = await resp.Content.ReadAsStringAsync(ct);
                resp.Dispose();
                throw new ApiException(resp.StatusCode, body.Length > 500 ? body[..500] : body);
            }
        }

        private async Task<string> TokenAsync(CancellationToken ct)
        {
            if (_token is not null && DateTime.UtcNow < _tokenExpires.AddMinutes(-5)) return _token;
            using var resp = await _http.PostAsJsonAsync("api/client/token", new { clientId, secret }, ct);
            if (!resp.IsSuccessStatusCode) throw new ApiException(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
            var t = await resp.Content.ReadFromJsonAsync<TokenResponse>(ct) ?? throw new ApiException(resp.StatusCode, "empty token response");
            (_token, _tokenExpires) = (t.AccessToken, t.ExpiresAt.ToUniversalTime());
            return _token;
        }

        private record TokenResponse(string AccessToken, DateTime ExpiresAt);

        /// <summary>The last 5 MB of the build log (the end is where the error is). Never throws for an unreadable log, so the job is still reported.</summary>
        private static string ReadLogTail(string path)
        {
            if (!File.Exists(path)) return "";
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (f.Length > MaxLogBytes) f.Seek(-MaxLogBytes, SeekOrigin.End);
                return new StreamReader(f, Encoding.UTF8).ReadToEnd();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"cannot read the build log: {e.Message}";
            }
        }

        private static void Log(string msg)
        {
            try { Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}"); }
            catch (IOException) { } // stdout can be a file on the same full disk; the job still has to be released
        }
    }
}
