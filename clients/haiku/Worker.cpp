/*
 * The build loop: claim a job, update the ports tree, run HaikuPorter (or the test build command), upload the
 * packages and complete the job, or report the failure with the log. Runs in its own thread; it talks to the
 * window only through messages.
 * MIT License.
 */
#include "Builder.h"

#include <ctype.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <map>
#include <poll.h>
#include <signal.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/utsname.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#include <Directory.h>
#include <File.h>
#include <Json.h>
#include <OS.h>

//! How long a stopped build gets after SIGINT (HaikuPorter cleans up its chroot on it) before SIGKILL.
static const bigtime_t kKillGrace = 60 * 1000000LL;
//! pkgman loops forever printing its prompt when stdin is at EOF: its runs are killed after this time or output.
static const bigtime_t kPkgmanTimeout = 120 * 1000000LL;
static const size_t kPkgmanOutputLimit = 1024 * 1024;
static const char* kSystemPackages = "/boot/system/packages";


/** The multipart/form-data upload body: sha256 and buildDate fields, then the file, streamed from disk. */
class MultipartBody : public BDataIO {
public:
	MultipartBody(const BString& head, const char* path, const BString& tail)
		: fHead(head), fTail(tail), fFile(path, B_READ_ONLY) {}

	status_t InitCheck() const { return fFile.InitCheck(); }

	ssize_t Read(void* buffer, size_t size) override
	{
		if (fPart == 0) {
			ssize_t n = _Copy(fHead, buffer, size);
			if (n > 0)
				return n;
			fPart = 1;
		}
		if (fPart == 1) {
			ssize_t n = fFile.Read(buffer, size);
			if (n != 0)
				return n;	// data or a read error
			fPart = 2;
			fOffset = 0;
		}
		return _Copy(fTail, buffer, size);
	}

	ssize_t Write(const void*, size_t) override { return B_NOT_SUPPORTED; }

private:
	ssize_t _Copy(const BString& s, void* buffer, size_t size)
	{
		size_t n = std::min(size, (size_t)(s.Length() - fOffset));
		memcpy(buffer, s.String() + fOffset, n);
		fOffset += n;
		return n;
	}

	BString fHead, fTail;
	BFile fFile;
	int fPart = 0;
	size_t fOffset = 0;
};


/** Name to modification time of the *.hpkg files in @p dir. */
static std::map<BString, time_t>
list_hpkgs(const BString& dir)
{
	std::map<BString, time_t> files;
	DIR* d = opendir(dir.String());
	if (d == NULL)
		return files;
	while (dirent* e = readdir(d)) {
		BString name(e->d_name);
		struct stat st;
		if (name.EndsWith(".hpkg") && stat((BString(dir) << "/" << name).String(), &st) == 0
			&& S_ISREG(st.st_mode))
			files[name] = st.st_mtime;
	}
	closedir(d);
	return files;
}


void
Worker::Start(const Settings& settings)
{
	fPause = false;
	if (IsRunning())
		return;
	fSettings = settings;
	fStop = false;
	fThread = spawn_thread(_Main, "build worker", B_NORMAL_PRIORITY, this);
	if (fThread >= 0)
		resume_thread(fThread);
}


void
Worker::Pause()
{
	fPause = true;
}


void
Worker::Stop()
{
	fStop = true;
	pid_t child = fChild;
	if (child > 0)
		kill(-child, SIGINT);
	fApi.Cancel();
}


void
Worker::WaitForExit()
{
	if (fThread >= 0) {
		status_t ignored;
		wait_for_thread(fThread, &ignored);
		fThread = -1;
	}
}


int32
Worker::_Main(void* self)
{
	Worker* worker = (Worker*)self;
	worker->_Loop();
	worker->fTarget.SendMessage(MSG_WORKER_EXITED);
	return 0;
}


void
Worker::_Loop()
{
	fApi.Configure(fSettings.server, fSettings.clientId, fSettings.secret);
	_Log("RenkuPorts Builder %s: polling %s every %" B_PRId32 " s%s", APP_VERSION,
		fSettings.server.String(), fSettings.pollSeconds,
		fSettings.buildCommand.IsEmpty() ? "" : " (test build command)");
	while (!_Stopping()) {
		_State("connecting");
		BString summary, error;
		if (fApi.Summary(summary, error) == B_OK) {
			BMessage queue(MSG_QUEUE);
			queue.AddString("text", summary);
			fTarget.SendMessage(&queue, (BHandler*)NULL, 1000000);
		}
		HttpResponse reply;
		if (fApi.Call("POST", "api/client/jobs/next", reply, error) != B_OK) {
			if (fStop)
				break;
			_State("error: %s", error.String());
			_Log("error: %s", error.String());
			_Sleep(fSettings.pollSeconds);
			continue;
		}
		BMessage job;
		if (reply.status == 204) {
			_State("connected, idle (no job queued)");
			_Sleep(fSettings.pollSeconds);
		} else if (BJson::Parse(reply.body, job) != B_OK || !job.HasDouble("jobId")) {
			_State("error: unreadable job");
			_Log("error: unreadable reply to jobs/next: %.300s", reply.body.String());
			_Sleep(fSettings.pollSeconds);
		} else {
			_ProcessJob(job);
			BMessage none(MSG_JOB);
			none.AddString("job", "");
			fTarget.SendMessage(&none, (BHandler*)NULL, 1000000);
		}
	}
	_State(fStop ? "stopped" : "paused");
	_Log(fStop ? "stopped" : "paused");
}


void
Worker::_ProcessJob(const BMessage& job)
{
	int64 id = (int64)job.GetDouble("jobId", 0);
	BString port = job.GetString("portName", ""), version = job.GetString("version", "");
	BString platform = job.GetString("platform", ""), recipe = job.GetString("recipePath", "");
	BString name = BString(port) << "-" << version;

	BMessage started(MSG_JOB);
	started.AddString("job", BString(name) << " (job " << id << ")");
	started.AddInt64("started", real_time_clock());
	fTarget.SendMessage(&started, (BHandler*)NULL, 1000000);
	BMessage clear(MSG_LOG);
	clear.AddBool("clear", true);
	fTarget.SendMessage(&clear, (BHandler*)NULL, 1000000);
	_State("building %s", name.String());

	BString dir = BString(fSettings.workDir) << "/job-" << id;
	BString outDir = BString(dir) << "/out", logPath = BString(dir) << "/build.log";
	_Run({"rm", "-rf", dir}, {}, nullptr, false);
	create_directory(outDir.String(), 0755);
	fLogFd = open(logPath.String(), O_WRONLY | O_CREAT | O_TRUNC | O_APPEND, 0644);
	// "build": the job's build number, from servers that verify each job with two matching builds.
	BString buildNumber;
	if (job.HasDouble("build"))
		buildNumber << ", build " << (int32)job.GetDouble("build", 0);
	_Log("job %" B_PRId64 ": building %s for %s (recipe %s%s)", id, name.String(), platform.String(),
		recipe.String(), buildNumber.String());

	bool fake = !fSettings.buildCommand.IsEmpty();
	BString tree = fSettings.treePath.IsEmpty() ? Settings().treePath : fSettings.treePath;
	BString packages = BString(tree) << "/packages";
	std::vector<BString> env = {BString("RENKUPORTS_PLATFORM=") << platform,
		BString("RENKUPORTS_JOB_ID=") << id, BString("RENKUPORTS_RECIPE_PATH=") << recipe};
	std::vector<BString> argv, clean;	//!< clean: HaikuPorter's -c, which removes the port's work directory
	std::map<BString, time_t> before;
	BString setupError;	//!< fails the job without running the build
	BString baseline;	//!< the lock file of the pinned release, if the ports tree has one for the platform
	BString refused = BString(dir) << "/refused";	//!< what the pkgman guard refused to install, one per line
	bool release = false;	//!< setupError is about this machine, not the job: give the job back instead of failing it
	if (fake) {
		argv = {fSettings.buildCommand, port, version, outDir};
	} else {
		// The ports repository the server scans (portsRepo is null when it reads a local tree).
		BString repoUrl, branch, clientName, error;
		HttpResponse meReply;
		BMessage me, repo;
		if (fApi.Call("GET", "api/client/me", meReply, error) == B_OK && BJson::Parse(meReply.body, me) == B_OK) {
			clientName = me.GetString("name", "");
			if (me.FindMessage("portsRepo", &repo) == B_OK) {
				repoUrl = repo.GetString("url", "");
				branch = repo.GetString("branch", "main");
			}
		} else
			_Log("warning: cannot read api/client/me (%s); building the ports tree as it is",
				error.IsEmpty() ? "unreadable reply" : error.String());

		// The job names no commit, so build the tip of the branch. Never git clean: packages/ holds the built
		// packages (untracked) and must survive. A failed update is logged and the checkout is built as it is.
		bool checkout = access((BString(tree) << "/.git").String(), F_OK) == 0;
		if (!checkout && !repoUrl.IsEmpty()) {
			_Log("cloning %s (branch %s) into %s", repoUrl.String(), branch.String(), tree.String());
			if (_Run({"git", "clone", "--quiet", "--depth", "1", "--branch", branch, "--", repoUrl, tree}, {}) == 0)
				checkout = true;
			else
				setupError.SetToFormat("cannot clone the ports tree %s into %s", repoUrl.String(), tree.String());
		} else if (checkout && !repoUrl.IsEmpty()) {
			// The server's repository and branch, depth 1, reset to its tip (discards local changes to tracked files).
			if (_Run({"git", "-C", tree, "remote", "set-url", "origin", repoUrl}, {}) != 0
				|| _Run({"git", "-C", tree, "fetch", "--quiet", "--depth", "1", "origin", branch}, {}) != 0
				|| _Run({"git", "-C", tree, "reset", "--quiet", "--hard", "FETCH_HEAD"}, {}) != 0)
				_Log("warning: updating the ports tree from %s failed; building it as it is", repoUrl.String());
		} else if (checkout) {
			if (_Run({"git", "-C", tree, "pull", "--ff-only"}, {}) != 0)
				_Log("warning: git pull --ff-only failed; building the ports tree as it is");
		}
		if (checkout) {
			BString head;
			_Run({"git", "-C", tree, "rev-parse", "HEAD"}, {}, &head);
			_Log("ports tree %s at commit %s", tree.String(), head.Trim().String());
			// shortcut: the tree is a depth-1 clone, so this is the tip commit's time, not the recipe's last
			// change; every port rebuilt after an unrelated commit gets a new epoch. Use the recipe's log if that matters.
			BString commitTime;
			if (_Run({"git", "-C", tree, "log", "-1", "--format=%ct"}, {}, &commitTime) == 0
				&& !commitTime.Trim().IsEmpty())
				env.push_back(BString("SOURCE_DATE_EPOCH=") << commitTime);
		} else if (setupError.IsEmpty())
			_Log("ports tree %s is not a git checkout; building it as it is", tree.String());
		if (setupError.IsEmpty() && access((BString(tree) << "/" << recipe).String(), R_OK) != 0)
			_Log("warning: recipe %s not found in the ports tree", recipe.String());

		// A user's existing config is used unchanged; otherwise one is written each job, so TREE_PATH follows the setting.
		BString config = fSettings.haikuporterConfig;
		if (setupError.IsEmpty() && (config.IsEmpty() || access(config.String(), F_OK) != 0)) {
			config = BString(fSettings.workDir) << "/haikuports.conf";
			// HaikuPorter's name for 32-bit x86 as the primary architecture.
			BString arch = platform == "x86" ? BString("x86_gcc2") : platform;
			// The config is read by a shell: keep the client name to characters that need no quoting.
			BString packager("RenkuPorts Builder");
			if (!clientName.IsEmpty())
				packager << " ";
			for (int32 i = 0; i < clientName.Length(); i++) {
				char c = clientName.ByteAt(i);
				packager << (isalnum((unsigned char)c) || c == ' ' || c == '.' || c == '_' || c == '-' ? c : '_');
			}
			FILE* f = fopen(config.String(), "w");
			bool written = f != NULL
				&& fprintf(f, "TREE_PATH=\"%s\"\nTARGET_ARCHITECTURE=\"%s\"\nPACKAGER=\"%s <noreply@renkuos.org>\"\n",
					tree.String(), arch.String(), packager.String()) > 0;
			if (f != NULL && fclose(f) != 0)
				written = false;
			if (written)
				_Log("HaikuPorter config %s written (TREE_PATH %s, TARGET_ARCHITECTURE %s)", config.String(),
					tree.String(), arch.String());
			else
				setupError.SetToFormat("cannot write the HaikuPorter config %s", config.String());
		}
		if (setupError.IsEmpty()) {
			baseline = BString(tree) << "/renkuos/baseline/" << platform << ".sha256";
			if (access(baseline.String(), F_OK) != 0) {
				baseline = "";
				_Log("no baseline is pinned for %s; building against this machine's packages", platform.String());
			} else
				setupError = _CheckBaseline(baseline);
		}
		if (setupError.IsEmpty()) {
			BStringList others;
			bool listed = _UsePackageRepository(platform, others);
			if (!baseline.IsEmpty() && !listed)
				setupError = "pkgman list-repos failed, so other package repositories cannot be ruled out. Fix this, "
					"then press Start";
			else if (!baseline.IsEmpty() && !others.IsEmpty())
				setupError.SetToFormat("other package repositories are configured and could change the pinned system "
					"packages: %s. Remove them with pkgman drop-repo, then press Start", others.Join(", ").String());
		}
		if (setupError.IsEmpty() && !baseline.IsEmpty()) {
			BString bin = BString(fSettings.workDir) << "/bin", guard = BString(bin) << "/pkgman";
			create_directory(bin.String(), 0755);
			FILE* f = fopen(guard.String(), "w");
			bool written = f != NULL && fputs(kPkgmanGuard, f) >= 0;
			if (f != NULL && fclose(f) != 0)
				written = false;
			if (!written || chmod(guard.String(), 0755) != 0)
				setupError.SetToFormat("cannot write %s", guard.String());
			const char* path = getenv("PATH");
			env.push_back(BString("RENKUPORTS_PATH=") << path);
			env.push_back(BString("PATH=") << bin << ":" << path);
			env.push_back(BString("RENKUPORTS_BASELINE=") << baseline);
			env.push_back(BString("RENKUPORTS_REFUSED=") << refused);
		}
		release = !baseline.IsEmpty() && !setupError.IsEmpty();
		before = list_hpkgs(packages);
		// Fixed hash seed so Python builds are reproducible (frozenset order in .pyc files).
		env.push_back("PYTHONHASHSEED=0");
		argv = {fSettings.haikuporter, BString("--config=") << config, "-y",
			"--no-source-packages", "--get-dependencies", BString("-j") << fSettings.jobs, name};
		clean = {fSettings.haikuporter, BString("--config=") << config, "-c", name};
	}
	int exitCode = 1;
	if (setupError.IsEmpty()) {
		BString line("running:");
		for (const BString& a : argv)
			line << " " << a;
		_Log("%s", line.String());
		// HaikuPorter keeps work-<version>/ after a build: clear it before (a clean build) and after (the disk).
		if (!clean.empty() && _Run(clean, env, nullptr, false) != 0)
			_Log("warning: cleaning the work directory of %s failed; building on it", name.String());
		exitCode = _Run(argv, env);
		if (!clean.empty() && _Run(clean, env, nullptr, false) != 0)
			_Log("warning: cleaning the work directory of %s failed after the build", name.String());
	}

	// The packages to upload: the test command's out dir, or what HaikuPorter added to or rewrote in the
	// tree's packages/ (the port's packages and any dependencies built in the same run).
	std::vector<BString> files;
	BString source = fake ? outDir : packages;
	for (const auto& [file, mtime] : list_hpkgs(source)) {
		auto old = before.find(file);
		if (!file.EndsWith("-source.hpkg") && (old == before.end() || old->second != mtime))
			files.push_back(BString(source) << "/" << file);
	}
	BString changed;
	if (!baseline.IsEmpty() && !release)
		changed = _CheckBaselinePackages(baseline);
	if (!changed.IsEmpty()) {
		// Otherwise a later job for this port would find them in packages/ and upload them.
		for (const BString& file : files) {
			_Log("deleting %s, built while the system packages changed", file.String());
			unlink(file.String());
		}
		files.clear();
	}
	if (!fake && files.empty() && exitCode == 0) {
		// HaikuPorter built nothing because the packages exist: take this port version's, as build-stack-arm64.sh does.
		BString main = BString(port) << "-" << version << "-", sub = BString(port) << "_";
		BString subVersion = BString("-") << version << "-";
		for (const auto& [file, mtime] : before)
			if (!file.EndsWith("-source.hpkg")
				&& (file.StartsWith(main) || (file.StartsWith(sub) && file.FindFirst(subVersion) > 0)))
				files.push_back(BString(packages) << "/" << file);
	}

	BString summary;
	if (fStop)
		summary = "client stopped";
	else if (!setupError.IsEmpty())
		summary = setupError;
	else if (!changed.IsEmpty())
		summary = BString("system packages changed during the build: ") << changed;
	else if (exitCode != 0) {
		summary.SetToFormat("build command exited with code %d", exitCode);
		BString refusals = ReadLogTail(refused).Trim();
		if (!refusals.IsEmpty())	// the last one is the likely cause
			summary << "; " << refusals.String() + refusals.FindLast('\n') + 1;
	} else if (files.empty())
		summary = "build produced no .hpkg";
	for (size_t i = 0; summary.IsEmpty() && i < files.size(); i++) {
		const BString& path = files[i];
		BString file = path.String() + path.FindLast('/') + 1, sha, error;
		struct stat st;
		if (_Run({"sha256sum", "--", path}, {}, &sha) != 0 || sha.Length() < 64 || stat(path.String(), &st) != 0) {
			summary.SetToFormat("cannot hash %s", file.String());
			break;
		}
		sha.Truncate(64);
		char date[32];
		struct tm tm;
		strftime(date, sizeof(date), "%Y-%m-%dT%H:%M:%SZ", gmtime_r(&st.st_mtime, &tm));
		BString boundary;
		boundary.SetToFormat("renkuports-%" B_PRIx64, (uint64)system_time());
		// The server reads sha256 and buildDate before the file part, so they come first.
		BString head, tail;
		head << "--" << boundary << "\r\nContent-Disposition: form-data; name=\"sha256\"\r\n\r\n" << sha
			<< "\r\n--" << boundary << "\r\nContent-Disposition: form-data; name=\"buildDate\"\r\n\r\n" << date
			<< "\r\n--" << boundary << "\r\nContent-Disposition: form-data; name=\"file\"; filename=\"" << file
			<< "\"\r\nContent-Type: application/octet-stream\r\n\r\n";
		tail << "\r\n--" << boundary << "--\r\n";
		BString path_(path);
		HttpResponse reply;
		_Log("uploading %s (%" B_PRIdOFF " bytes, sha256 %s)", file.String(), st.st_size, sha.String());
		status_t status = fApi.Call("POST", BString("api/client/jobs/") << id << "/packages", reply, error,
			[&](off_t& size, BString& type) -> BDataIO* {
				MultipartBody* body = new MultipartBody(head, path_, tail);
				if (body->InitCheck() != B_OK) {
					delete body;
					type.SetToFormat("cannot open %s", path_.String());
					return NULL;
				}
				size = head.Length() + st.st_size + tail.Length();
				type = BString("multipart/form-data; boundary=") << boundary;
				return body;
			});
		if (fStop)
			summary = "client stopped";
		else if (status != B_OK)
			summary = BString("upload failed: ") << error;
		else
			_Log("uploaded %s", file.String());
	}

	if (summary.IsEmpty()) {
		BString log = ReadLogTail(logPath), error;
		BString json = BString("{\"log\":") << JsonString(log, log.Length()) << "}";
		HttpResponse reply;
		if (fApi.PostJson(BString("api/client/jobs/") << id << "/complete", json, reply, error) == B_OK) {
			// Succeeded, or Verifying while the server waits for a second matching build.
			BMessage done;
			BString jobStatus = BJson::Parse(reply.body, done) == B_OK ? done.GetString("status", "?") : "?";
			_Log("job %" B_PRId64 ": completed, %zu package(s) uploaded, job is %s", id, files.size(),
				jobStatus.String());
			BMessage result(MSG_RESULT);
			result.AddString("text", BString(name) << " (job " << id << "): completed, " << (int32)files.size()
				<< " package(s), job " << jobStatus);
			fTarget.SendMessage(&result, (BHandler*)NULL, 1000000);
		} else
			summary = BString("upload failed: ") << error;
	}
	if (!summary.IsEmpty()) {
		release = release && !fStop;
		_Report(id, release, summary, logPath);
		BMessage result(MSG_RESULT);
		result.AddString("text", BString(name) << " (job " << id << (release ? "): given back: " : "): failed: ")
			<< summary);
		fTarget.SendMessage(&result, (BHandler*)NULL, 1000000);
	}
	if (release || !changed.IsEmpty()) {
		// The next job would end the same way, and the server fails a job on its third release.
		_Log("pausing: this machine is not the pinned release; press Start once that is fixed");
		fPause = true;
	}
	close(fLogFd);
	fLogFd = -1;
	_Run({"rm", "-rf", outDir}, {}, nullptr, false);	// hpkgs can be large; build.log stays
}


/**
 * Fails the job, or with @p release gives it back to the queue. Runs after Stop too, so a stopped client does not
 * leave its job claimed.
 */
bool
Worker::_Report(int64 jobId, bool release, const BString& summary, const BString& logPath)
{
	_Log("job %" B_PRId64 ": %s: %s", jobId, release ? "giving it back" : "failed", summary.String());
	BString log = ReadLogTail(logPath), error;
	BString json = BString(release ? "{\"reason\":" : "{\"summary\":") << JsonString(summary, summary.Length())
		<< ",\"log\":" << JsonString(log, log.Length()) << "}";
	HttpResponse reply;
	BString path = BString("api/client/jobs/") << jobId << (release ? "/release" : "/fail");
	if (fApi.PostJson(path, json, reply, error) != B_OK) {
		_Log("job %" B_PRId64 ": reporting this failed (%s); the job stays claimed until its lease expires",
			jobId, error.String());
		return false;
	}
	return true;
}


/**
 * Checks that this machine runs the release pinned by @p lockPath: its packages are installed and its kernel is
 * running, so builds see one known set of system libraries and kernel. Returns what differs and how to fix it, or
 * an empty string.
 */
BString
Worker::_CheckBaseline(const BString& lockPath)
{
	BString lock, problem;
	if (_Run({"cat", "--", lockPath}, {}, &lock) != 0)
		return problem.SetToFormat("cannot read the baseline %s", lockPath.String());
	BString release = BaselineField(lock, "release"), kernel = BaselineKernel(lock);
	problem = _CheckBaselinePackages(lockPath);
	if (!problem.IsEmpty())
		return BString("this machine is not the pinned release ") << release << ": " << problem
			<< ". Install that release's packages, reboot, then press Start";

	// An update that is installed but not booted has the right packages and the old kernel.
	struct utsname system;
	BString running(uname(&system) == 0 ? system.version : "");
	if (running.FindFirst(" ") >= 0)
		running.Truncate(running.FindFirst(" "));
	if (kernel.IsEmpty() || running != kernel)
		return problem.SetToFormat("the running kernel is %s, the pinned release %s has %s. Boot that release, then "
			"press Start", running.String(), release.String(), kernel.IsEmpty() ? "none listed" : kernel.String());
	_Log("baseline: release %s, commit %s", release.String(), BaselineField(lock, "commit").String());
	return "";
}


/** Compares the installed system packages with the lock file; returns what differs, or an empty string. */
BString
Worker::_CheckBaselinePackages(const BString& lockPath)
{
	// Not stoppable: a Stop must not look like a difference. It takes a few seconds.
	BString output;
	if (_Run({"sh", "-c", "cd \"$1\" && exec sha256sum -c --quiet --strict -- \"$2\"", "sh", kSystemPackages, lockPath},
			{"LC_ALL=C"}, &output, false) == 0)
		return "";
	BString failed = FailedFiles(output);
	if (failed.IsEmpty())
		return BString("sha256sum failed: ") << output.Trim();
	return BString("missing or different in ") << kSystemPackages << ": " << failed;
}


/**
 * Makes the server's package repository for @p platform a pkgman repository and refreshes it, so
 * --get-dependencies finds the packages published so far. Failures are warnings: the build reports missing deps.
 * @p others gets the names of all other repositories. Returns false if pkgman could not list them.
 */
bool
Worker::_UsePackageRepository(const BString& platform, BStringList& others)
{
	BString url(fSettings.server);
	url.Trim();
	while (url.EndsWith("/"))
		url.Truncate(url.Length() - 1);
	url << "/repo/" << platform;

	BString listing;
	if (_Run({"pkgman", "list-repos"}, {}, &listing, true, kPkgmanTimeout, kPkgmanOutputLimit) != 0) {
		_Log("warning: pkgman list-repos failed; package repository %s not checked", url.String());
		return false;
	}
	BString ourName = FindRepository(listing, url, others);

	if (ourName.IsEmpty()) {
		// add-repo asks to overwrite (and spins on EOF) when a config named like repo.info's name exists.
		BString repoName, error;
		HttpResponse reply;
		if (fApi.Call("GET", BString("repo/") << platform << "/repo.info", reply, error) != B_OK) {
			_Log("warning: cannot read %s/repo.info (%s); package repository not added", url.String(),
				error.String());
			return true;
		}
		BStringList info;
		reply.body.Split("\n", true, info);
		for (int32 i = 0; i < info.CountStrings() && repoName.IsEmpty(); i++) {
			BString line = info.StringAt(i);
			if (line.StartsWith("name "))
				repoName = line.Remove(0, strlen("name ")).Trim();
		}
		if (repoName.IsEmpty()) {
			_Log("warning: %s/repo.info names no repository; package repository not added", url.String());
			return true;
		}
		if (others.HasString(repoName)) {
			_Log("warning: a package repository named %s is configured with another URL; not adding %s",
				repoName.String(), url.String());
			return true;
		}
		if (_Run({"pkgman", "add-repo", url}, {}, nullptr, true, kPkgmanTimeout, kPkgmanOutputLimit) != 0) {
			_Log("warning: pkgman add-repo %s failed", url.String());
			return true;
		}
		_Log("added package repository %s (%s)", repoName.String(), url.String());
	} else {
		_Log("package repository %s already configured (%s)", ourName.String(), url.String());
		// Only ours: a failing refresh of another repository (the gone HaikuPorts arm64 one) would stop pkgman first.
		if (_Run({"pkgman", "refresh", ourName}, {}, nullptr, true, kPkgmanTimeout, kPkgmanOutputLimit) != 0)
			_Log("warning: pkgman refresh %s failed; using its cached index", ourName.String());
	}
	return true;
}


/**
 * Runs @p argv in its own process group with stdin from /dev/null and stdout+stderr into the build log and the
 * window (or, with @p capture, into that string only). Stop sends the group SIGINT, then SIGKILL after the grace
 * period (unless @p stoppable is false, for clean-up commands). A non-zero @p timeout or @p outputLimit kills the
 * group (SIGKILL) once it runs that long or writes that many bytes. Returns the exit code (128 + signal if killed, 127 if it could not be started).
 */
int
Worker::_Run(const std::vector<BString>& argv, const std::vector<BString>& env, BString* capture,
	bool stoppable, bigtime_t timeout, size_t outputLimit)
{
	int fds[2];
	if (pipe(fds) != 0)
		return 127;
	pid_t pid = fork();
	if (pid < 0) {
		close(fds[0]);
		close(fds[1]);
		return 127;
	}
	if (pid == 0) {
		setpgid(0, 0);
		int null = open("/dev/null", O_RDONLY);
		dup2(null, 0);
		dup2(fds[1], 1);
		dup2(fds[1], 2);
		close(fds[0]);
		close(fds[1]);
		for (const BString& e : env)
			putenv(strdup(e.String()));
		std::vector<char*> args;
		for (const BString& a : argv)
			args.push_back((char*)a.String());
		args.push_back(NULL);
		execvp(args[0], args.data());
		fprintf(stderr, "cannot run %s: %s\n", args[0], strerror(errno));
		_exit(127);
	}
	setpgid(pid, pid);	// also here, so a Stop right after fork already reaches the group
	close(fds[1]);
	fChild = pid;
	fcntl(fds[0], F_SETFL, O_NONBLOCK);

	bool reading = true, exited = false;
	bigtime_t interruptedAt = 0, startedAt = system_time();
	size_t output = 0;
	bool killed = false;
	int status = 0;
	char buffer[65536];
	while (!exited) {
		if (reading) {
			pollfd p = {fds[0], POLLIN, 0};
			poll(&p, 1, 500);
			// Drain what is there; EOF only means the output closed (a grandchild may still run, or hold it).
			ssize_t n = 1;	// stays positive when the output limit stops the drain
			while ((outputLimit == 0 || output <= outputLimit) && (n = read(fds[0], buffer, sizeof(buffer))) > 0) {
				output += n;
				if (capture != nullptr)
					capture->Append(buffer, n);
				else {
					if (fLogFd >= 0)
						write(fLogFd, buffer, n);
					fPending.Append(buffer, n);
				}
			}
			if (n == 0 || (n < 0 && errno != EAGAIN && errno != EINTR))
				reading = false;
		} else
			snooze(200000);
		if (capture == nullptr && (fPending.Length() > 32768 || system_time() - fFlushedAt > 300000))
			_Flush();
		if (waitpid(pid, &status, WNOHANG) == pid)
			exited = true;
		else if ((timeout > 0 && system_time() - startedAt > timeout) || (outputLimit > 0 && output > outputLimit)) {
			if (!killed)
				_Log("killing %s: it ran too long or wrote too much", argv[0].String());
			killed = true;
			kill(-pid, SIGKILL);
		} else if (fStop && stoppable) {
			if (interruptedAt == 0) {
				_Log("stopping the build");
				kill(-pid, SIGINT);
				interruptedAt = system_time();
			} else if (system_time() - interruptedAt > kKillGrace)
				kill(-pid, SIGKILL);
		}
	}
	// Whatever the exited process wrote last; a lingering grandchild's output is not waited for.
	ssize_t n;
	while (reading && (n = read(fds[0], buffer, sizeof(buffer))) > 0) {
		if (capture != nullptr)
			capture->Append(buffer, n);
		else {
			if (fLogFd >= 0)
				write(fLogFd, buffer, n);
			fPending.Append(buffer, n);
		}
	}
	close(fds[0]);
	fChild = -1;
	_Flush();
	return WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
}


void
Worker::_Flush()
{
	fFlushedAt = system_time();
	if (fPending.IsEmpty())
		return;
	BMessage message(MSG_LOG);
	message.AddString("text", fPending);
	fTarget.SendMessage(&message, (BHandler*)NULL, 1000000);
	fPending = "";
}


/** A timestamped client message: to stdout, the build log of the current job and the window. */
void
Worker::_Log(const char* format, ...)
{
	char text[2048], line[2100], stamp[32];
	va_list args;
	va_start(args, format);
	vsnprintf(text, sizeof(text), format, args);
	va_end(args);
	time_t now = time(NULL);
	struct tm tm;
	strftime(stamp, sizeof(stamp), "%Y-%m-%d %H:%M:%S", localtime_r(&now, &tm));
	int n = snprintf(line, sizeof(line), "%s %s\n", stamp, text);
	n = std::min(n, (int)sizeof(line) - 1);
	fputs(line, stdout);
	fflush(stdout);
	if (fLogFd >= 0)
		write(fLogFd, line, n);
	fPending.Append(line, n);
	_Flush();
}


void
Worker::_State(const char* format, ...)
{
	char text[1024];
	va_list args;
	va_start(args, format);
	vsnprintf(text, sizeof(text), format, args);
	va_end(args);
	BMessage message(MSG_STATE);
	message.AddString("state", text);
	fTarget.SendMessage(&message, (BHandler*)NULL, 1000000);
}


void
Worker::_Sleep(int32 seconds)
{
	for (int32 i = 0; i < seconds * 4 && !_Stopping(); i++)
		snooze(250000);
}
