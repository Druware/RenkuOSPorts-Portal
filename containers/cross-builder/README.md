# RenkuPorts cross builder container

Cross-compiles one port into `.hpkg` files for arm64 or x86_64 RenkuOS, in a Linux container that runs natively on the Mac: no guest, no emulation. It is a second build command for `renkuports-client`, next to the guest-based ones. It runs stock HaikuPorter (pinned, with `haikuporter.patch`) in its cross-build mode on unmodified recipes from the ports tree.

It suits plain C and C++ libraries and tools. A recipe that runs what it has just built can't work here (see "Limits"), so it builds only the ports listed in `ports-arm64.txt` and `ports-x86_64.txt`, and the rest stays with the guest builders.

## Build the images

One Dockerfile, one image per target. Two inputs have to be on the machine already:

- the toolchain images `renkuos-cross-compiler:arm64-clang19` and `renkuos-cross-compiler:x86_64-clang19` (another tag: `--build-arg TOOLCHAIN=<image>`);
- the base snapshot, passed as the build context `base`: a directory per target with `packages/*.hpkg` and `<arch>.sha256`, here `~/Sources/local/RenkuOS/baselines/build00134`.

From the repository root:

    base=~/Sources/local/RenkuOS/baselines/build00134
    for arch in arm64 x86_64; do
      docker build --build-arg ARCH=$arch --build-context base=$base/$arch -t renkuports-cross-builder:$arch containers/cross-builder
    done

The build checks the snapshot against its lock file and stops (`verify-base`, exit 5) if a package is missing, changed or extra. The snapshot is only read, and ends up in the image: don't push the image to a public registry without checking that its packages may be there. Docker warns that `ARCH` has no default (`InvalidDefaultArgInFrom`); that is harmless.

### Swap the base snapshot

Pass another directory with the same layout as `base`, and rebuild both images. The lock is the output of `shasum -a 256` in `packages/`, after the comment lines `# release <name>` and `# platform <arch>`. If the snapshot was built from another commit, also pass it as `--build-arg SOURCE_COMMIT=<commit>`, or change the default in the Dockerfile: the host tools (`package`, `mimeset`, `rc`, ...) are built from that source. A snapshot with another GCC version also needs a toolchain image with that version. Then run the tests, and build the listed ports again.

## Run

As the client's build command, with the list as its `PortsFile`, so that it claims only jobs that can succeed (the server has to know the claim's `ports` field, see the main README):

    "BuildCommand": ".../containers/cross-builder/build-cross.sh",
    "PortsFile": ".../containers/cross-builder/ports-arm64.txt",

By hand:

    RENKUPORTS_PLATFORM=arm64 containers/cross-builder/build-cross.sh libvorbis 1.3.7 /tmp/out

`build-cross.sh <port> <version> <outdir>` runs the image of the platform and copies the packages to `<outdir>`. Nothing is copied unless every package passed the checks below.

| Variable | Meaning |
|---|---|
| `RENKUPORTS_PLATFORM` | `arm64` or `x86_64`; chooses the image |
| `RENKUPORTS_JOB_ID` | for the container name and the log |
| `RENKUPORTS_RECIPE_PATH` | `<category>/<port directory>/<port>-<version>.recipe`; looked up in the ports tree if unset |
| `RENKUPORTS_JOBS` | parallel compile jobs, default 4 |
| `RENKUPORTS_PORTS_URL`, `RENKUPORTS_PORTS_REF` | ports tree, default `https://github.com/RenkuOS/RenkuOSPorts`, `main` |
| `RENKUPORTS_REPO_URL` | where dependencies come from, default `https://ports.renkuos.org/repo/<platform>` |
| `CROSS_BUILDER_IMAGE` | default `renkuports-cross-builder:<platform>` |
| `CROSS_BUILDER_CACHE` | volume for the ports tree, sources and downloaded packages, default `renkuports-cross-cache`; safe to delete between builds |

A dependency comes from the snapshot if a package there satisfies it, else from the repository, checked against the SHA-256 in the repository index. The build happens in the container's own file system, which is case-sensitive, and is gone afterwards.

These are the exit codes of `build-cross.sh`, which are those of `cross-build` in the container except for 2:

| Exit code | Meaning | The client |
|---|---|---|
| 0 | built and checked; the packages are in `<outdir>` | uploads |
| 1 | the recipe failed, the ports tree has no such recipe, no package satisfies a dependency, every server says a source archive is gone (404), or a package was refused | fails the job, which blocks the port |
| 2 | `build-cross.sh` was called with the wrong number of arguments | fails the job, which blocks the port |
| 3 | `RENKUPORTS_PLATFORM` is not set, or `cross-build` exited 2: bad arguments or environment, including another platform than the image's | gives the job back and claims nothing more until it is restarted |
| 3 | Docker, the network, the ports tree, disk space or memory failed, a source could not be downloaded or has another SHA-256 than the recipe says, or the container was killed | gives the job back and claims nothing more until it is restarted |
| 5 | the image has no snapshot, or the repository index or a package from it is not what its SHA-256 says | gives the job back and claims nothing more until it is restarted |
| 75 | stopped by SIGTERM or SIGINT | gives the job back and claims nothing more until it is restarted |

HaikuPorter exits 1 for everything, so `cross-build` looks in its log for trouble that isn't the recipe's (`blame_environment`), and checks after a failure that the repository still answers. `build-cross.sh` takes the exit code from the container's state, not from `docker run`, which also exits 1 when the daemon is down. It turns the container's 2 into 3 because the cause is normally this machine's configuration, and one typo would otherwise block every port the builder claims at the first try. After it has given a job back, the client keeps running but claims nothing more, so a broken machine costs one job one of its give-backs: correct the cause, then restart the client. The server fails a job, whatever the reason, when it is given back for the third time, and each restart without a fix uses up one give-back. This includes a source that cannot be downloaded or has another SHA-256, since that is exit 3 too: one such port stops the client, and if its source really changed or its server is gone for good, take it off the ports list before restarting.

## Checks on the packages

`check-packages` refuses a build (exit 1, with a `refused:` line per problem) if a package

- is for an architecture other than the target or `any`;
- has an ELF file, or a static library member, for another machine, or one made by the container's own compiler;
- names the work directory, `/tools/cross-tools-*`, `/opt/shims` or the cross sysroot in a `.pc`, `.cmake`, `.la` or `*-config` file, or in an RPATH.

It does not look for such paths elsewhere, for example in strings compiled into a program, and it can't tell whether the software works: nothing is ever run.

## Add a port

1. Build it for each platform with `build-cross.sh`.
2. Read the log for `configure` results that were guessed because of cross-compiling (`cross`, `guessing`). If a guess is wrong for Haiku, put the right answer in `config/config.site`; it then applies to every port.
3. If the same version is published, compare: file list, `package list -i`, `readelf -dW` and `readelf --dyn-syms -W` should agree, apart from the differences listed below.
4. Add the name to `ports-<platform>.txt`. Only list what was built.

A listed port is a promise about the version that was tried. A new version can start to run its own programs; its job then fails like any other build.

## Limits

These kinds of recipe fail here:

- The build runs a program it has just built. `bzip2` does (its default make target runs its tests): "Segmentation fault". Programs built with `$CC_FOR_BUILD` or Meson's `native: true` are fine.
- It needs a command that isn't in the image: "the build host has no ...". `brotli` needs `cmd:python3.10`; Qt tools, Rust, Fortran, Doxygen and others are missing as well. If Debian has it, add the package to the Dockerfile and the command to `config/host-provides`.
- Builds for a secondary architecture (`x86_gcc2` and `x86`): not supported.

Known differences from a package built on RenkuOS:

- `PACKAGER` names the cross builder.
- The versions in `requires` are the snapshot's: `haiku >= r1~beta6_hrev60072_4825-1` for build00134. The package installs only on a system at least that new. A native build does the same with the versions of its own machine.
- ELF `.comment` lacks the native compiler's second version string.
- Exported CMake targets files name CMake 3.29 instead of 4.2 as the newest known policy version.

The toolchain images are local and not pinned by digest: an image build on another machine is only as reproducible as they are.

## How it works

HaikuPorter's cross mode expects recipes written for it (`$installDestDir`, no native paths). Ordinary recipes install to `/packages/<port>/.self` and read `/boot/system`, so `cross-build` links these paths into HaikuPorter's sysroot; what the recipe sees is what it would see on Haiku, and no build path gets into the packages.

| File | Does |
|---|---|
| `build-cross.sh` | the build command on the host |
| `entrypoint/cross-build` | one build: arguments, ports tree, repository index, HaikuPorter, checks, copy |
| `entrypoint/check-packages` | the checks above |
| `entrypoint/verify-base`, `entrypoint/prepare-image` | image build: check the snapshot, join it with the cross compiler |
| `shims/` | stand-ins found first in `PATH`: the compiler under its native names, `uname`, `meson` (adds the cross file), `pkgman` (gets a dependency from the repository), `catattr` (which package owns a library), `build-cc` (the container's own compiler) |
| `config/` | answers for autoconf, CMake toolchain file, Meson cross file, GCC specs, and the commands the container provides to recipes |

## Tests

    containers/cross-builder/tests/run.sh [image]

Runs on the host against a built image (default `renkuports-cross-builder:arm64`), in under a minute: argument validation, the exit codes of `cross-build` with a tiny recipe and repository of which one thing is broken, the exit codes of `build-cross.sh` with a fake `docker`, the snapshot lock (extra, changed and missing packages), and the package checks (wrong machine, wrong architecture, host programs and host paths). It builds no real port. One case asks the HaikuPorts source mirror for a file that does not exist, so it needs the network.
