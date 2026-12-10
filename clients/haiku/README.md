# RenkuPorts Builder (native RenkuOS/Haiku build client)

A small native app (C++, Haiku API, signature `application/x-vnd.RenkuOS-PortsBuilder`) that runs inside a RenkuOS or Haiku machine or VM and works as a build client for the RenkuOSPorts coordinator: it claims the next job for its platform, builds the recipe with HaikuPorter in a local ports tree, uploads the packages and completes the job, or reports the failure with the build log. It speaks the same client API as the .NET client in `src/RenkuPorts.Client` (that one cannot run on Haiku). The window is deliberately plain.

## Build

On RenkuOS/Haiku with `haiku_devel`, `makefile_engine`, `gcc` and `make` installed:

    cd clients/haiku
    make                      # binary: objects.<arch>-<cc>-release/RenkuPortsBuilder
    make OBJ_DIR=objects      # or a fixed output directory
    make install              # copies it to ~/config/non-packaged/apps

It links `libbe`, `libbnetapi`, the static `libnetservices.a` (HTTP) and `libshared.a` (JSON), all part of `haiku_devel`. `renkuports_builder-0.1.1.recipe` is the HaikuPorts recipe for this release, built from the `v0.1.1` tag archive; it belongs in the ports tree at `haiku-apps/renkuports_builder/`. Build it there with `haikuporter -y --no-source-packages --get-dependencies renkuports_builder`. For a new release, tag it, rename the recipe to the new version and update `CHECKSUM_SHA256` to the sha256 of the new tag archive.

## Configure

1. In the portal, open Clients and create a build client with a name and the platform of this machine (for example `arm64`). Copy the id and the secret; the secret is shown only once.
2. Optional: the ports tree and the HaikuPorter config. When the portal has a ports repository (`PortsTree:GitUrl`, shown to clients by `/api/client/me` as `portsRepo`), the client clones the whole tree (HaikuPorter needs every recipe to resolve dependencies) into the Ports tree directory on the first job, and writes a HaikuPorter config into the work directory when none is configured. Have your own checkout or config only if you want to use them; an existing config file is used unchanged.
3. Start RenkuPorts Builder. With no settings saved yet it opens on the Settings tab:

| Field | Meaning |
|---|---|
| Server URL | The portal, e.g. `https://ports.example.org/` (http works for a local test server). Redirects are not followed, so give the final URL. |
| Client id, Secret | From step 1. |
| Ports tree | The RenkuOSPorts checkout, `~/RenkuOSPorts` by default (also when empty); cloned there if it is not a git checkout yet. Packages are collected from its `packages/` directory. |
| HaikuPorter command | `haikuporter` or a full path. |
| HaikuPorter config | Empty by default. A file given here is passed as `--config=` unchanged, and its `TREE_PATH` must be the ports tree above. When it is empty or the file does not exist, `<work directory>/haikuports.conf` is written each job with `TREE_PATH` (the ports tree), `TARGET_ARCHITECTURE` (the job's platform; `x86` becomes `x86_gcc2`) and `PACKAGER="RenkuPorts Builder <client name> <noreply@renkuos.org>"`. |
| Jobs (-j) | Passed to HaikuPorter as `-j<n>`. |
| Work directory | Per-job directories `job-<id>/` with `build.log`. |
| Start building when the application starts | Runs Start on launch, e.g. with the app in `~/config/settings/boot/launch`. |

Save writes `~/config/settings/RenkuPortsBuilder` (key=value lines, mode 0600 since it holds the secret). Test connection gets a token and reads `/api/client/me`, and shows the client, its owner, how many jobs are queued for its platform and the job it holds, if any.

## Run

The Status tab shows the state (connecting, idle, building, paused, stopped, or the last error), the current job with its elapsed time, the queue line from the server, the live build output and the recent results (newest first).

- Start: begins polling (every 60 s while idle), or resumes after Pause.
- Pause: lets the current build finish and report, then stops claiming jobs.
- Stop: interrupts the running build (SIGINT to its process group, so HaikuPorter can clean up its chroot; SIGKILL after 60 s), reports the job as failed with "client stopped" so it is not left claimed, and stops. Quitting the application during a build does the same first.

While it runs, the app puts a tray item in the Deskbar: its icon, a construction barricade whose flasher lamp flashes while a job is building, and greyed out otherwise (idle, paused, stopped). Click it to show the window; right-click it for a menu with Show window, Start, Pause, Stop and Quit. The window's close button only hides the window; quit with Quit in the tray menu, Quit in the Deskbar's application menu, or `hey application/x-vnd.RenkuOS-PortsBuilder quit`. The tray item is removed when the app quits.

The buttons can also be pressed from a shell: `hey application/x-vnd.RenkuOS-PortsBuilder 'strt'` (or `'paus'`, `'stop'`, `'tst_'`, and `'show'` to show the window).

## What a job does

1. Claims the job (`POST /api/client/jobs/next`).
2. Updates the ports tree to the tip of the portal's branch (the job names no commit) and logs the commit it builds. With a `portsRepo` from `/api/client/me`: if the tree is not a git checkout it runs `git clone --depth 1 --branch <branch>` (a failed clone fails the job); otherwise `git remote set-url origin <url>`, `git fetch --depth 1 origin <branch>` and `git reset --hard FETCH_HEAD`, which discards local changes to tracked files (a failed update is logged and the tree is built as it is). It never runs `git clean`, so the built packages in `packages/` (untracked) are kept. Without a `portsRepo` it runs `git pull --ff-only` in a checkout, or builds a plain directory as it is. It warns if the job's recipe path is missing from the tree.
3. Makes the server's package repository for the job's platform (`<server>/repo/<platform>`) a pkgman repository with `pkgman add-repo` if no repository has that URL, or runs `pkgman refresh` on it if one does, so dependencies already published are found; it leaves a repository of the same name with another URL alone, and kills a pkgman run after 2 minutes or 1 MB of output (with stdin at EOF its prompts loop forever), and any failure here is only a warning.
4. Writes the HaikuPorter config if needed (see Settings) and runs `haikuporter --config=<config> -y --no-source-packages --get-dependencies -j<n> <port>-<version>` with output to `build.log` and the window. For reproducible builds it sets `PYTHONHASHSEED=0` and, in a git checkout, `SOURCE_DATE_EPOCH` to the tip commit's time (HaikuPorter 1.5.3-2 or later passes both into the recipe's build shell). Before and after the build it runs `haikuporter --config=<config> -c <port>-<version>`, which deletes the port's work directory (downloads are kept), so every build starts from a clean tree and finished builds do not fill the disk; a failed clean is only a warning.
5. Collects the `*.hpkg` files HaikuPorter added to or rewrote in `packages/` during the run (the port's packages and any dependencies built with it; `*-source.hpkg` excluded). If HaikuPorter exited 0 but wrote nothing because the packages already existed, it takes `<port>-<version>-*` and `<port>_*-<version>-*` from `packages/`, as `client/scripts/build-stack-arm64.sh` does.
6. Uploads each one as multipart (`sha256` and `buildDate` fields before the `file` part), streamed from disk with its SHA-256 computed by `sha256sum`.
7. Completes the job with the last 5 MB of the log, or fails it with a summary (non-zero exit, no packages, upload error) and the log.

Tokens are refreshed before their 12 h lifetime ends and on a 401 (the request is retried once), like the .NET client.

## Testing without HaikuPorter

A `build_command=<path>` line in the settings file (there is no field for it in the window) replaces HaikuPorter with `<path> <port> <version> <outdir>`, the .NET client's build command contract: the packages are taken from `<outdir>`, the environment has `RENKUPORTS_PLATFORM`, `RENKUPORTS_JOB_ID` and `RENKUPORTS_RECIPE_PATH`, and the git update is skipped. `client/scripts/mock-build.sh` works as such a command. `poll_seconds=<n>` (at least 5) changes the poll interval.

## Design notes

- HTTP: Haiku's legacy network services kit (`BHttpRequest` from `libnetservices.a`, as HaikuDepot uses). It streams a request body from any `BDataIO` with a caller-set `Content-Type`, which the multipart upload needs, and does HTTPS through `libbnetapi`. The newer netservices2 `BHttpRequest::SetRequestBody` rejects a MIME type with parameters, so it cannot send `multipart/form-data; boundary=...`, and libcurl's headers are not part of a base install. The legacy kit sets no socket timeout: a server that stops answering mid-request blocks the worker until Stop.
- JSON: `BJson::Parse` into a `BMessage` for replies; request bodies are written by hand (the log is escaped, and bytes that are not valid UTF-8 become `?`).
- Icon: a vector icon (HVIF) in `Builder.rdef`, generated by `icon/make_icon.py`, which holds its geometry: edit it there, run `python3 icon/make_icon.py <preview dir>` and replace the icon resources at the end of `Builder.rdef` with its output (it also writes SVG previews decoded from the encoded bytes). The second icon, `BuilderIconDark` (lamp off), is the tray item's other flash frame; the grey idle icon is computed from it.
- Tray item: the Deskbar loads the app binary as an add-on (`instantiate_deskbar_item` in `DeskbarView.cpp`), so the item runs in the Deskbar's team. It asks the app for its state every 2 s (`'qsta'`, answered with `'tsta'`) and flashes the lamp on its own timer only while a job is building.
- Threads: the window only displays; a worker thread runs the poll, build and upload loop and sends it messages. Builds run as child processes in their own process group, read through a non-blocking pipe.
