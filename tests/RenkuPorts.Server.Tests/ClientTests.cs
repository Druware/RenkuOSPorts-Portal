using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RenkuPorts.Client;

namespace RenkuPorts.Server.Tests;

/// <summary>The build client (src/RenkuPorts.Client) against a stub coordinator that always has one job, with shell scripts as BuildCommand.</summary>
public sealed class ClientTests : IAsyncLifetime
{
    private readonly WebApplication _server = WebApplication.CreateSlimBuilder().Build();
    private readonly string _dir = Directory.CreateTempSubdirectory("renkuports-client-tests-").FullName;
    /// <summary>The client API calls received, except for tokens: the last path segment and the body.</summary>
    private readonly ConcurrentQueue<(string Call, string Body)> _calls = new();

    public async Task InitializeAsync()
    {
        _server.Urls.Add("http://127.0.0.1:0");
        _server.MapPost("/api/client/token", () => new { AccessToken = "t", ExpiresAt = DateTime.UtcNow.AddHours(1) });
        _server.MapPost("/api/client/jobs/{**call}", async (string call, HttpRequest req) =>
        {
            _calls.Enqueue((call.Split('/')[^1], await new StreamReader(req.Body).ReadToEndAsync()));
            return call == "next" ? Results.Ok(new { JobId = 1, PortName = "zlib", Version = "1", Category = "c", RecipePath = "r", Platform = "arm64" }) : Results.NoContent();
        });
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private string PortsFile => Path.Combine(_dir, "ports.txt");

    /// <summary>A client whose BuildCommand is a shell script, which also appends a line to the file <c>runs</c>.</summary>
    private BuildClient Client(string script, TimeSpan poll, string? portsFile = null)
    {
        var command = Path.Combine(_dir, "build.sh");
        File.WriteAllText(command, $"#!/bin/sh\necho run >> '{_dir}/runs'\n{script}\n");
        File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new(new Uri(_server.Urls.Single()), "id", "secret", command, Path.Combine(_dir, "work"), poll, portsFile);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 600, "timed out");
            await Task.Delay(50);
        }
    }

    [Theory]
    [InlineData(0, "fail")]    // no .hpkg
    [InlineData(1, "fail")]
    [InlineData(2, "fail")]
    [InlineData(3, "release")]
    [InlineData(4, "release", 2)]
    [InlineData(5, "release")]
    [InlineData(75, "release")]
    public async Task Exit_codes_about_the_machine_release_the_job(int code, string outcome, int runs = 1)
    {
        Assert.Equal(0, await Client($"exit {code}", TimeSpan.FromMilliseconds(10)).RunAsync(once: true, default));
        Assert.Equal(["next", outcome], _calls.Select(c => c.Call));
        Assert.Equal(runs, File.ReadAllLines(Path.Combine(_dir, "runs")).Length);
        if (outcome == "release")
            Assert.Equal($"build command exited with code {code}", JsonDocument.Parse(_calls.Last().Body).RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_stopped_client_releases_its_job()
    {
        using var stop = new CancellationTokenSource();
        var run = Client("exec sleep 60", TimeSpan.FromHours(1)).RunAsync(once: false, stop.Token);
        await Until(() => File.Exists(Path.Combine(_dir, "runs")));
        stop.Cancel();
        Assert.Equal(0, await run);
        Assert.Equal(["next", "release"], _calls.Select(c => c.Call));
        Assert.Equal("client stopped", JsonDocument.Parse(_calls.Last().Body).RootElement.GetProperty("reason").GetString());
    }

    /// <summary>Runs the client with a very short poll until it gives its job back, and checks that it then claims nothing more but keeps running. Returns the reason.</summary>
    private async Task<string?> ReleasesAndStopsClaiming(BuildClient client)
    {
        using var stop = new CancellationTokenSource();
        var run = client.RunAsync(once: false, stop.Token);
        await Until(() => _calls.Count >= 2 || run.IsCompleted);
        await Task.Delay(500);
        Assert.Equal(["next", "release"], _calls.Select(c => c.Call));
        Assert.False(run.IsCompleted);
        stop.Cancel();
        Assert.Equal(0, await run);
        return JsonDocument.Parse(_calls.Last().Body).RootElement.GetProperty("reason").GetString();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(75)]
    public async Task Nothing_is_claimed_after_a_problem_with_the_machine(int code) =>
        Assert.Equal($"build command exited with code {code}", await ReleasesAndStopsClaiming(Client($"exit {code}", TimeSpan.FromMilliseconds(10))));

    [Fact]
    public async Task A_build_command_that_cannot_be_started_is_a_problem_with_the_machine()
    {
        var client = Client("exit 0", TimeSpan.FromMilliseconds(10));
        File.Delete(Path.Combine(_dir, "build.sh"));
        Assert.StartsWith("cannot start BuildCommand", await ReleasesAndStopsClaiming(client));
    }

    [Fact]
    public async Task An_unusable_work_directory_is_a_problem_with_the_machine()
    {
        File.WriteAllText(Path.Combine(_dir, "work"), "a file, not a directory");
        Assert.StartsWith("cannot use the work directory", await ReleasesAndStopsClaiming(Client("exit 0", TimeSpan.FromMilliseconds(10))));
        Assert.False(File.Exists(Path.Combine(_dir, "runs")));
    }

    [Fact]
    public async Task Leftovers_that_cannot_be_read_or_deleted_do_not_prevent_the_release()
    {
        var job = Directory.CreateDirectory(Path.Combine(_dir, "work", "job-1")).FullName;
        Directory.CreateDirectory(Path.Combine(job, "out"));
        File.WriteAllText(Path.Combine(job, "build.log"), "old");
        File.SetUnixFileMode(Path.Combine(job, "build.log"), UnixFileMode.None);
        File.SetUnixFileMode(job, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.StartsWith("cannot use the work directory", await ReleasesAndStopsClaiming(Client("exit 0", TimeSpan.FromMilliseconds(10))));
        }
        finally
        {
            File.SetUnixFileMode(job, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n  # zlib\n\n")]
    public async Task Nothing_is_claimed_without_a_usable_ports_file(string? content)
    {
        if (content is not null) File.WriteAllText(PortsFile, content);
        Assert.Equal(1, await Client("exit 1", TimeSpan.FromMilliseconds(10), PortsFile).RunAsync(once: true, default));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task The_ports_file_is_read_before_every_claim()
    {
        using var stop = new CancellationTokenSource();
        var run = Client("exit 1", TimeSpan.FromMilliseconds(10), PortsFile).RunAsync(once: false, stop.Token);
        await Task.Delay(300);
        Assert.Empty(_calls); // no file yet

        void Write(string text)
        {
            File.WriteAllText(PortsFile + ".new", text);
            File.Move(PortsFile + ".new", PortsFile, overwrite: true);
        }
        Write("# ports\nzlib\n\n  foo  # comment\r\n");
        await Until(() => _calls.Contains(("next", """{"ports":["zlib","foo"]}""")));
        Write("bar\n");
        await Until(() => _calls.Contains(("next", """{"ports":["bar"]}""")));
        stop.Cancel();
        Assert.Equal(0, await run);
        Assert.DoesNotContain(("next", ""), _calls);
    }

    [Fact]
    public async Task Without_a_ports_file_the_claim_has_no_body()
    {
        await Client("exit 1", TimeSpan.FromMilliseconds(10)).RunAsync(once: true, default);
        Assert.Contains(("next", ""), _calls);
    }
}
