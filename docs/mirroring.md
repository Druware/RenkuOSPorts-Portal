# Running a mirror of the pkgman repositories

A mirror is a full copy of one or more platforms' pkgman repositories (`x86`, `x86_64`, `arm64`, `riscv64`), pulled incrementally from the master (the RenkuPorts app) or from another mirror by a small shell script run from cron, and served by any plain static web server. Users point `pkgman` at your mirror instead of the master. The files are byte-identical to the master's, every package is verified by SHA-256 before it is used, and nothing is ever written back to the master. The design and the reasoning are in [proposals/http-mirrors.md](proposals/http-mirrors.md); this page is only what an operator needs.

## Requirements

- A POSIX `sh`, `curl`, `awk`, and either `sha256sum` or `shasum` (the script uses whichever works). Linux, macOS and Haiku all qualify.
- A static web server that you can configure (nginx and Caddy examples below) and a cron daemon.
- Disk: about the size of the packages listed in the platform's manifest, plus a few days of old versions (see `KEEP_DAYS` below). The master's `/api/platforms` figure overstates it because it counts every published version, while the mirror only holds the newest version of each port. There is no exact number to give in advance: do the first pull and check with `du -sh /srv/mirror/<platform>`.
- Outbound access to the upstream, and enough bandwidth for the first pull, which transfers every package once.

## Setup

1. Get the script from the repo (`scripts/mirror-sync.sh`), either from the raw URL on `main` or by copying the file, and make it executable:

   ```sh
   curl -fsSL -o /usr/local/bin/mirror-sync.sh <raw-url>
   chmod +x /usr/local/bin/mirror-sync.sh
   ```

2. Pick a directory that your web server will serve, one subdirectory per platform. The script creates the subdirectory itself:

   ```
   /srv/mirror/x86_64/   repo  repo.info  repo.sha256  manifest  packages/
   /srv/mirror/arm64/    (same, plus manifests/ and a temporary .lock/ while running)
   ```

3. Do the first pull by hand so you see the output:

   ```sh
   mirror-sync.sh https://<master-host>/repo x86_64 /srv/mirror/x86_64
   ```

   The arguments are `<upstream-base-url> <platform> <dest-dir>`. The upstream base URL is the master's `https://<master-host>/repo`; the script appends `/<platform>/` itself. When the upstream is another mirror, use that mirror's base URL without any `/repo`, for example `https://mirror.example.org`.

4. Seeding from an existing mirror saves the master's egress: run the first pull with another mirror as the upstream. Afterwards you can keep it as your upstream, or switch to the master; the files are identical either way. If you already have the packages from somewhere else, copy them into `<dest-dir>/packages/` before the first run: the first pull skips any file that is already present with the right SHA-256.

5. The first pull may fail part-way. The master stops serving packages (answers 404) when its monthly egress cap is reached, and any network error ends the run. Nothing is lost: finished packages stay, an interrupted download is resumed, the mirror does not publish its index until every package is in place, and the next cron run continues where this one stopped. You do not need to do anything except wait.

## Cron

One line per platform, hourly, at different minutes so the runs do not overlap:

```
17 * * * * /usr/local/bin/mirror-sync.sh https://<master-host>/repo x86_64 /srv/mirror/x86_64
42 * * * * /usr/local/bin/mirror-sync.sh https://<master-host>/repo arm64 /srv/mirror/arm64
```

A run with nothing new costs one 65-byte request and prints nothing. The script writes to stderr only when the index changed (one line, `mirror-sync: <url>: now at <hash>, N fetched, N deleted`) or something went wrong, and cron mails any output, so mail means a change or an error and silence means nothing to do. A daily run is fine if your mirror may be a few hours behind.

Tunables are environment variables with whole-number values, set on the cron line or in the crontab:

| Variable | Default | Meaning |
|---|---|---|
| `KEEP_MANIFESTS` | `3` | A package is deleted only when it is absent from the newest `KEEP_MANIFESTS` manifests (kept in `manifests/`), at least 1 |
| `KEEP_DAYS` | `7` | ...and its file is older than this many days. This keeps files that clients or downstream mirrors holding an older index still ask for |
| `LOCK_HOURS` | `24` | A `.lock` directory left by a killed run (reboot, SIGKILL) is broken after this long; a fresh lock makes a second run exit quietly |

Exit codes: `0` updated or nothing to do (also when another run holds the lock, or the upstream has no index for the platform yet), `1` failed run (cron simply retries next time; the mirror keeps serving its previous, consistent index), `2` bad usage (wrong number of arguments, a non-numeric tunable, or `KEEP_MANIFESTS=0`).

## Serving

The web server must meet all of these:

- Answer `Range` requests with 206 for `packages/` (pkgman and the script both resume downloads), and answer 404 for anything missing.
- Send `Cache-Control: no-cache` for `repo`, `repo.info`, `repo.sha256` and `manifest`. Packages may be cached: a package name does not change bytes on a healthy mirror.
- No rate limiting, WAF challenge or bot rule that answers 429 or a 5xx. pkgman retries those forever with no back-off, so a throttled mirror hangs clients instead of failing.
- No `Content-Encoding` (gzip and the like) on `.hpkg` files.
- If you redirect anything, use 302 or 307, never 308: pkgman does not follow 308. Caddy's automatic http-to-https redirect is a 308, which is why the Caddy example below declares the http address explicitly.
- Serve plain http as well as https, and do not force a redirect to https. RenkuOS builds before Source commit `441b121c25` have no https support in pkgman and can only use an `http://` base URL.
- Do not serve `.lock/`, `.tmp-*` files and `manifests/`. They are harmless (a manifest lists the same package names and hashes the public `manifest` already does, and `.lock/` holds scratch copies of index files), but they are half-written working files and an old history nobody should fetch, so the examples hide them.

Example nginx server block, adjust paths and names (add your `ssl_certificate` lines for the 443 listener):

```nginx
server {
    listen 80;
    listen 443 ssl;
    server_name mirror.example.org;
    root /srv/mirror;
    autoindex off;
    gzip off;

    # working files and history, not for clients
    location ~ ^/[^/]+/(\.lock|manifests)(/|$) { return 404; }
    location ~ /\.tmp- { return 404; }

    # the index files change in place, so clients and proxies must revalidate
    location ~ ^/[^/]+/(repo|repo\.info|repo\.sha256|manifest)$ {
        add_header Cache-Control no-cache;
    }
}
```

nginx serves `Range` for static files by default, answers 404 for missing files, and does not compress `.hpkg` unless you turned `gzip` on for its type. Do not add `limit_req` or `limit_conn`.

Example Caddyfile, adjust paths and names:

```caddyfile
# Both addresses are written out so Caddy does not add its automatic 308 redirect to https.
http://mirror.example.org, https://mirror.example.org {
    root * /srv/mirror

    # working files and history, not for clients
    @hidden path_regexp hidden (^/[^/]+/(\.lock|manifests)(/|$))|(/\.tmp-)
    respond @hidden 404

    # the index files change in place, so clients and proxies must revalidate
    @index path_regexp index ^/[^/]+/(repo|repo\.info|repo\.sha256|manifest)$
    header @index Cache-Control no-cache

    file_server
}
```

Caddy's `file_server` handles `Range` and 404, and compresses nothing unless you add `encode`. Do not add `encode` or a rate-limit plugin.

## Users

Tell your users to add the mirror with the platform in the URL:

```sh
pkgman add-repo http://mirror.example.org/x86_64
```

Two things to tell them:

- Do not add both the master and a mirror on one machine. They carry the same repository name and identifier (`repo.info` is copied unchanged), so one overwrites the other's configuration.
- Do not run `pkgman full-sync` against a mirror that lags the master after having used the master, because a full sync follows the index it is given and can downgrade packages.

## Health check

A mirror is current when its `repo.sha256` equals the master's, which is the only per-build identifier there is:

```sh
m=$(curl -fsS http://mirror.example.org/x86_64/repo.sha256); u=$(curl -fsS https://<master-host>/repo/x86_64/repo.sha256)
[ "$m" = "$u" ] && echo current || echo "behind: mirror $m, master $u"
```

Run it from your monitoring and alert when it stays behind longer than the lag you promise. To audit the files on disk, `cd /srv/mirror/x86_64/packages && grep -v '^#' ../manifest | sha256sum -c` (use `shasum -a 256 -c` where there is no `sha256sum`) verifies every package against the manifest.

## Troubleshooting

Every message is prefixed with `mirror-sync: <upstream-url>/<platform>:`. Unless the table says otherwise, a message means the run failed with exit status 1.

| Message | Cause | Action |
|---|---|---|
| `usage: mirror-sync.sh <upstream-base-url> <platform> <dest-dir>  (KEEP_MANIFESTS, KEEP_DAYS, LOCK_HOURS: whole numbers)` (exit 2) | Not exactly three arguments, a non-numeric tunable, or `KEEP_MANIFESTS=0` | Fix the cron line |
| `neither sha256sum nor shasum works` | Neither tool is installed | Install coreutils (`sha256sum`) or perl's `shasum` |
| `cannot create <dest>` | Permissions, or the parent directory is missing or read-only | Create it and give the cron user write access |
| `breaking a lock older than N hours: <dest>/.lock` (run continues) | A previous run was killed (reboot, SIGKILL) and left its lock | None, informational; if it repeats, runs are being killed or take longer than `LOCK_HOURS`, so raise it |
| `repo.sha256: curl exit N, HTTP CODE` | Upstream unreachable, TLS or DNS failure, or a non-404 error status | Check the URL (master needs `/repo`, a mirror does not) and your connectivity; transient errors fix themselves |
| `repo.sha256 is not a SHA-256` | The URL answers with something else, such as an HTML error page or a captcha | Check the upstream URL and that nothing in front of it intercepts the request |
| `manifest download failed` | Upstream has an index but no `manifest`, for example a master that has not been reindexed since manifests were added | Wait, or tell the upstream operator; harmless, nothing is changed |
| `manifest is not for repo <hash> (published mid-run?); retry next run` | The upstream published a new build between the two requests | None, the next run fixes it; if it persists the upstream is serving inconsistent files |
| `manifest is malformed; refusing it` | The upstream is a RenkuPorts master older than manifests, which answers `/repo/<platform>/manifest` with its web page; or a manifest line has a bad hash, a bad or unsafe file name (path separator, leading dot, wrong extension), a duplicate, or the header is wrong | For an older master, wait until it is updated and reindexed. Otherwise do not work around it; report it to the upstream operator. Nothing was changed |
| `cannot diff manifests` | Scratch space or permissions problem in `.lock/` | Check free disk space and permissions |
| `packages/<file>: curl exit N, HTTP CODE` | Download failed. HTTP 404 on a listed file usually means the master's monthly egress cap is reached, otherwise network trouble | Nothing to do; the next run resumes. For a first pull, seed from another mirror |
| `packages/<file>: SHA-256 mismatch, discarded` | The downloaded bytes differ from the manifest, from a corrupted transfer, an intercepting proxy or a compressing server upstream | Retry; if it persists check for a proxy or `Content-Encoding` on the upstream path |
| `cannot move <file> into place` | Disk full or permissions in `packages/` | Free space or fix permissions |
| `repo download failed`, `repo.info download failed` | Same causes as other download failures | Retry next run |
| `repo does not match repo.sha256 (published mid-run?); retry next run` | The upstream published between requests | None, the next run fixes it |
| `cannot write manifest history`, `cannot read manifest history`, `cannot move the index into place` | Disk full or permissions in `manifests/` or the destination | Free space or fix permissions; the mirror still serves its previous index |
| `now at <hash>, N fetched, N deleted` (exit 0) | Success: the index changed | Nothing |

If a mirror seems stuck with no output at all, check for a leftover `<dest>/.lock` directory: a fresh lock makes runs exit silently, and a stale one is broken automatically after `LOCK_HOURS`. A run also exits silently with status 0 when the upstream answers 404 for `repo.sha256`, which means it has no index for that platform yet.
