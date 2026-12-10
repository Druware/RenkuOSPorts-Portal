# HTTP mirrors of the pkgman repositories

**Status:** Steps 1 and 2 implemented and step 3's operator doc written (2026-12-09); the real-mirror check on a Haiku box is still open.

Let other sites mirror the per-platform pkgman repositories that the RenkuPorts app serves, efficiently and incrementally, where a mirror is nothing more than a plain static web server fed by a shell script from cron: no S3 credentials, no backend, no account with us. The pkgman findings this rests on (retry behaviour, `Range`, 302 versus 308, the `repo`/`repo.sha256` pair, `full-sync` downgrades, name reuse) are in [mirrors-and-pkgman-versioning.md](mirrors-and-pkgman-versioning.md) and are not repeated here; section numbers below refer to it.

This supersedes the Cloudflare R2 bucket of [r2-mirror.md](r2-mirror.md) as the mirror source. The R2 project is shelved. A bucket needs a credentialed S3 client on the master side and a read token per downstream mirror; this design needs one small extra text file on the master and an ordinary HTTP GET on the mirror, and it works unchanged against the app or against another mirror.

What it is:

- Pattern B of the research doc (section 5), made cheap: an independent full mirror that serves its own copy of `repo`, `repo.info`, `repo.sha256` and `packages/`, byte-identical to the master's, so `pkgman add-repo <mirror-url>` works against it.
- A pull protocol driven by one new index file, `manifest`, that lists every package of the published index with its SHA-256, so a mirror downloads only what is new or changed and verifies every byte.

What it is not:

- Not a redirect scheme. The master keeps serving packages itself; nothing sends clients to mirrors (see "Deferred").
- Not a second place to publish. A mirror never writes to the master, and the master does not know its mirrors.

## What the app already serves

Per platform (`x86`, `x86_64`, `arm64`, `riscv64`), anonymously:

- `/repo/<platform>/repo`, `repo.info` and `repo.sha256`: streamed from the `<platform>/index/` blobs with `Cache-Control: no-cache`, the content length set, 404 until the platform's first build (`src/RenkuPorts.Server/Endpoints/PublicEndpoints.cs:37-55`, the route loop at `:37`, the header at `:47`). Their bytes are counted against the monthly egress total but never blocked (`:45`, `enforceCap: false`). `repo.sha256` holds the SHA-256 of `repo` in 64 hex characters followed by a newline (`src/RenkuPorts.Server/Services/RepoIndexer.cs:301,306`).
- `/repo/<platform>/packages/<file>`: streamed through the app, 404 for a name that is not a published row (`PublicEndpoints.cs:57-92`). It honours a single `Range` request with 206 and `Accept-Ranges: bytes` (`:63-69,80-84`, `ByteRange` at `:104`), which is what `curl -C -` and pkgman resume with. When the month's egress cap is reached the answer is 404 (`:75-78`, `Services/Egress.cs`), which is a clean, non-retried failure for pkgman and for the mirror script alike.

Note that the research doc (section 2.5 and risk 5) records the package route as having no range support; that is out of date, the route has it now.

## The manifest

New: `/repo/<platform>/manifest`, plain text, served by the same route loop as the other index files.

```
# repo-sha256 <64 hex> built <ISO-8601 UTC>
<sha256>  <file name>
<sha256>  <file name>
...
```

- The first line carries the SHA-256 of the `repo` this manifest belongs to (the same value `repo.sha256` holds) and the build time, for example `# repo-sha256 3f2a...e9 built 2026-12-09T14:03:11Z`.
- Then one line per package of the published index, sorted by file name with ordinal comparison, as `<sha256>`, two spaces, `<file name>`. That is the `sha256sum -c` format, so `cd packages && sha256sum -c ../manifest` verifies a mirror's whole package directory (the header line is a comment `sha256sum` rejects; `grep -v '^#'` first, or use the script's own check).
- The lines are exactly the packages inside the published `repo`: the indexer's selected set after exclusions, which is `state.json` `Packages` (`RepoIndexer.cs:279`, the `packages` list that is stored as `RepoIndexState.Packages` at `:307`), not the wider `selected` list passed into `BuildLockedAsync`, which still contains packages that then failed `CheckPackageAsync` (`:271-275`). Names the index does not contain (older versions, `_debuginfo`, `_source`, excluded packages) are not listed and are not mirrored.
- No generation counter: `repo.sha256` already identifies the build, and two different builds cannot share it. No size column: `IndexCandidate` carries only file name, sha256 and blob name (`RepoIndexer.cs:18`), and the SHA-256 is what the mirror verifies.

Where it is written: in `RepoIndexer.BuildLockedAsync`, after `repo.info` and `repo` and before `repo.sha256` (`RepoIndexer.cs:305`), using the `sha` already computed at `:301`, the one `builtAt` that `state.json` also stores (`:302`, `:308`) and the `packages` list, formatted by `RepoIndexer.Manifest` (`:319`), as `text/plain; charset=utf-8` through the existing `Upload` helper. When no package qualifies the manifest is deleted with the other index files (`:284`), and the danger-zone reset deletes it too (`Services/Cleanup.cs:244`). This keeps the order of the research doc, "files, then index, then pointer" (section 6.1 item 4): `repo.sha256` stays the last thing written, so a mirror that sees a new `repo.sha256` can rely on `repo` and `manifest` of that build being in place.

Where it is served: add `"manifest"` to the array at `PublicEndpoints.cs:37`. It then gets the same no-cache header, the same counted-but-never-blocked egress and the same 404 before the first build as its siblings. The mirror's no-change poll fetches only `repo.sha256` (65 bytes), so the manifest, which is about 100 bytes per package, is read only when the index changed.

The mirror reads the pair `repo.sha256` then `manifest`, and requires the manifest's header hash to equal the `repo.sha256` it just fetched. A publish between the two requests, or a read that lands between the uploads of `repo` and `repo.sha256` of one build, shows up as a mismatch; the run exits non-zero and the next cron run retries. That is the manifest's only consistency job.

## The mirror script

`scripts/mirror-sync.sh <upstream-base-url> <platform> <dest-dir>`, for example `mirror-sync.sh https://ports.example.org/repo arm64 /srv/mirror/arm64`. POSIX `sh` plus `curl`, `sha256sum` (or `shasum -a 256`, whichever works; `scripts/mirror-sync.sh:40-43`) and `awk`, so it runs on Linux, macOS and Haiku. The upstream is the app or any other mirror, because both serve the same layout; a new mirror can therefore seed from an existing one and save Azure egress. Exit codes: 0 for updated or nothing to do, 1 for a failed run (cron retries next time), 2 for bad usage. Tunables are environment variables, whole numbers: `KEEP_MANIFESTS` (default 3), `KEEP_DAYS` (7) and `LOCK_HOURS` (24). Per run:

1. **Lock.** `mkdir <dest-dir>/.lock` (`:51`); the directory is also the scratch area, and an exit trap removes it (`:57`). A fresh lock means another run is busy, so exit quietly. A lock older than `LOCK_HOURS` was left by a killed run (SIGKILL, reboot) and is broken with a message on stderr (`:52-55`); a live run touches the lock before each download (`:98`). Two runs breaking the same stale lock at once can race, which is a known shortcut in the script (`:50`).
2. **Pointer.** `GET repo.sha256` (`:61`). A 404 means the upstream has no index for the platform: exit 0, delete nothing (`:63`). If the value equals the local `repo.sha256`, exit 0; this is the whole cost of a no-change run (`:67`).
3. **Manifest.** `GET manifest` and validate it with `awk` before using it (`:71-84`): the header must have the `# repo-sha256 <hex> built <time>` shape, and its hash must equal the `repo.sha256` just fetched, else the run fails and is retried next time (a publish landed mid-run). Every line must be 64 lowercase hex characters, two spaces, and a file name of `[A-Za-z0-9._+~-]` ending in `.hpkg`, with no leading dot and no duplicates. This is the trust boundary: a name with `/` or a leading `.` could write outside `packages/` or over a `.tmp-` file, so a malformed manifest is refused whole.
4. **Packages.** Diff the previous local manifest against the new one and take only the lines that are new or changed (`:89`); for those, skip a file that is already present with the right hash (`:93`). Each download goes to `packages/.tmp-<name>` with `curl -C -` so an interrupted pull resumes, its SHA-256 is compared with the manifest line, and only then is it renamed into place (`:94-110`). A complete leftover `.tmp` (a run killed after its download finished) is used without downloading again (`:96`); a partial whose resume fails (a 416, or a server that ignores `Range`) is dropped so the next run starts clean (`:104`); a hash mismatch deletes the file and fails the run (`:107`). A name that exists with other bytes is replaced the same way: the compare is by hash, never by name or size (risk 1). A missing file whose manifest line has not changed is not restored; the mirror trusts its previous run, and `sha256sum -c` over `packages/` is the audit.
5. **Index.** Only after every listed file is verified (`:114-121`): `GET repo` and check its SHA-256 against `repo.sha256`, `GET repo.info`, copy the manifest to the history file `manifests/<full repo-sha256>`, then move `repo.info`, `repo`, `manifest` and `repo.sha256` into place, `repo.sha256` last. This is the order `RepoIndexer` uses (section 2.5, "Index pair skew"). Any failure, including a 404 on a listed file (for example the master's egress cap, `PublicEndpoints.cs:75-78`), stops the run before the index is touched, so the mirror keeps serving its old, self-consistent index with all its files.
6. **Cleanup,** at the end of a successful run only, and so only on runs that changed the index (a no-op exits at step 2). History is pruned to the newest `KEEP_MANIFESTS` manifests, never the one just written (`:126`). A package is deleted only if no remaining manifest lists it and its file is older than `KEEP_DAYS` days (`:127-134`); stale `.tmp-` files older than `KEEP_DAYS` days are removed too (`:135`). A failed run, or one whose manifest did not validate, never deletes. The delay keeps files for clients and downstream mirrors that still hold an older index (section 2.5, "Packages deleted while a cached index still references them").

Every request goes through one function, `get()` (`:32-37`), which requires a 2xx status as well as a zero curl exit, because macOS curl 8.14.1 with `--fail --retry` exits 0 on a 404. On success the run prints one line to stderr (`now at <hash>, N fetched, N deleted`); on error it prints the reason. A run with nothing to do prints nothing.

The script never needs to know the master's database, blobs or egress state; everything it needs is in three files and the packages.

## Mirror operator guidance

The full operator guide is [mirroring.md](../mirroring.md); the points below are its outline.

- **Cadence.** Run the script from cron. Hourly is cheap, because a run with nothing new is one 65-byte request; daily is fine for a mirror that can be a few hours behind. Mirrors that seed from another mirror should point at it, not at the app. Example crontab line, hourly at minute 17: `17 * * * * /path/mirror-sync.sh https://<host>/repo x86_64 /srv/mirror/x86_64`, one line per platform. The script prints only when the index changed (one line) or something went wrong, so cron mail means a change or an error and silence means nothing to do.
- **Static server.** Any plain web server: it must support `Range` (206) for `packages/`, answer 404 for anything missing, send `Cache-Control: no-cache` for `repo`, `repo.info`, `repo.sha256` and `manifest` (packages may be cached; they are immutable by name on a healthy mirror), and never put rate limiting, a WAF challenge or a bot rule in front that answers 429 or 5xx, because pkgman retries those forever with no back-off (section 2.4). Redirects, if any, must be 302 or 307, never 308 (pkgman does not follow it). Do not set `Content-Encoding` on packages.
- **http as well as https.** Serve plain http in addition to https. RenkuOS builds before Source commit 441b121c25 have no https in pkgman and can only use an http base URL; forcing a redirect to https at the mirror breaks them (section 6.6).
- **Users.** `pkgman add-repo <mirror-url>/<platform>` stores the URL typed as the base URL and takes the repository name and identifier from `repo.info`, which is copied unchanged. A user must therefore not add both the master and a mirror on one box (same name, same identifier, one overwrites the other's config; section 2.2), and must not run `pkgman full-sync` against a mirror that lags the master after having used the master, because that can downgrade packages (section 2.1).
- **Health check.** A mirror is current when `curl <mirror>/<platform>/repo.sha256` equals `curl <master>/repo/<platform>/repo.sha256`. A monitor, or the operator's own cron, compares the two and alerts when they differ for longer than the agreed lag. The `repo.sha256` is the only per-build identifier there is, on the master as well as on a mirror.
- **Egress.** The first pull of a platform transfers every package in its index once. Seed from an existing mirror where possible, and expect the master to answer 404 for packages once its monthly cap is reached; the script treats that as a failed run and tries again next time.

## Deferred

- A mirror registry or list on the website, so users can find mirrors.
- The master redirecting package downloads to mirrors ("pattern A" of the research doc, sections 5 and 6.2). It needs a way to know what each mirror has and a pull-through rule; not needed for independent mirrors.
- The never-reuse-a-file-name guard (research doc section 7, item 1). Mirrors do not need it: they compare SHA-256 on every file and replace on mismatch, so a name that comes back with other bytes after its row was deleted (`Services/Cleanup.cs`, `ResetAsync`) cannot leave a mirror serving stale bytes. The guard still protects clients that fetch from the master directly.

## Steps

1. **Manifest and route. Done.** `RepoIndexer` writes the manifest between `repo` and `repo.sha256`; `PublicEndpoints` serves it; `Cleanup` and the empty-platform path delete it. Checks: unit tests (manifest lines equal the checked set stored in `state.json`, header hash equals `repo.sha256`, written after `repo` and before `repo.sha256`, 200 with `Cache-Control: no-cache` after a build and 404 before one, deleted on reset), plus a real index build run in the Haiku tools container, 15 of 15 passing.
2. **`scripts/mirror-sync.sh`. Done.** Checks: `tests/mirror-sync-test.sh`, cases a to n, against `python3 -m http.server` serving a fixture upstream the test builds itself: first pull, no-op, one new package, a name reused with different bytes, a truncated download, a 404 mid-run leaving the index untouched, bad manifest names, lock handling and the rest. It passes under macOS `sh`, under `dash` with `shasum`, and under Debian `dash` with GNU tools, and `shellcheck` is clean. Not covered: a successful `Range` resume, because `http.server` has no `Range` support; test it against the app or nginx whenever that code changes (shortcut noted at `scripts/mirror-sync.sh:99`).
3. **`docs/mirroring.md`.** Written (2026-12-09): setup, cron, nginx and Caddy examples, user guidance, health check and troubleshooting. Still open: a real mirror on a Haiku box, fed by cron, then `pkgman add-repo` against it, `pkgman refresh`, and an install and an update of a package. A first attempt was skipped because no test VM was reachable with the usual key.

## After deploying

Platforms that were indexed before this change get no manifest until a package changes or a forced reindex runs, because an unchanged platform returns before building (`RepoIndexer.cs:226`). After deploying, request one reindex per platform (`RequestReindex`) so every platform publishes its manifest. Until then a mirror pointed at it gets a 404 on `manifest` and fails the run, which is harmless.

## Open questions

1. **Retention.** Is "absent from the last 3 manifests and older than 7 days" right? A mirror that is polled hourly and a master that rebuilds many times a day would make 3 manifests a short time; the age rule is the real protection. Both are variables.
2. **Egress for mirror pulls.** Should mirror traffic be capped like any other package download (it hits the same cap, `PublicEndpoints.cs:75`), exempted for known mirrors, or accounted separately? A mirror that is refused with 404 simply retries later, but the first full pull of a mirror could use a large share of a month.
3. **Size of a full platform pull.** The total bytes of one platform's index against the monthly cap are unmeasured. `GET /api/platforms` reports `TotalBytes` of all published packages (`PublicEndpoints.cs:20-24`), which overstates it (the index holds the newest version of each name only); a measurement against the real index is needed before inviting mirrors.
