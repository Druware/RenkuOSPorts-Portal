# Building against a pinned RenkuOS release

**Status:** Design. The snapshot script and the Haiku client's checks are implemented (2026-12-28) but not deployed: no lock file is in the ports tree, and no real build has run with one.

**Decision:** every builder for a platform runs one pinned RenkuOS release (the baseline), and the client refuses to build if the machine is not exactly that. Moving to a newer release is a reviewed commit.

HaikuPorter paths below are from HaikuPorter 1.5.3; "Source" paths are from RenkuOS/Source at commit 680483f4f6.

## Problem

Builds follow a moving target:

- On each job the Haiku client resets the ports tree to the branch tip (`clients/haiku/Worker.cpp:262-266`) and refreshes the portal's package repository (`:523-526`).
- With `--get-dependencies` (`Worker.cpp:319`), HaikuPorter runs `pkgman install -y` on the host for a dependency it cannot satisfy (`HaikuPorter/DependencyResolver.py:236-242`). With a rolling RenkuOS repository configured, that can upgrade system packages.
- The build chroot links packages from the host, including those in `/boot/system/packages` (`HaikuPorter/BuildPlatform.py:135-139`, `HaikuPorter/ShellScriptlets.py:930-936`).

So the same recipe builds against different system libraries on different days and machines, two-client verification compares unlike builds, and a package's `requires: haiku >= X` follows the builder instead of a decision.

## Why the builder runs the release

Haiku syscall numbers are private and positional: `gensyscalls` numbers each call by its index in `headers/private/system/syscalls.h` (`src/tools/gensyscalls/gensyscalls.cpp:329-345`). A newer libroot on an older kernel breaks, because calls are missing. An older libroot on a newer kernel works only as long as every addition is appended and no private kernel structure changes. The two calls added since tag `hrev60072`, `_kern_restrict_syscalls` and `_kern_enter_team_jail`, were deliberately appended at the end (`syscalls.h:658-663`), but that is a convention, not a guarantee: an upstream merge can insert calls in the middle.

Running the pinned release itself is the only combination that is shipped and tested together, configure-time and test-time probes see the release's kernel, and HaikuPorter needs no change.

**Rejected for now: older release packages in the chroot on a newer host.** It relies on the convention above, and HaikuPorter's `--no-system-packages` does not combine with `--get-dependencies`. With it, `/boot/system/packages` is not searched for dependencies (`BuildPlatform.py:135-139`, `HaikuPorter/Main.py:65-68`), and the resolver learns of a fetched package only from the download lines `pkgman` prints (`DependencyResolver.py:240-248`). On a later job the package is already installed, `pkgman` has nothing to download, and HaikuPorter is left without a provider and fails (`:267`).

## Which release

There is no dated RenkuOS release yet: D5 in PlanAndGovernance `DECISIONS.md` (two releases a year, versioned `YY.M`, for example 27.3) is still Proposed. The `nightly` GitHub release is a rolling tag whose assets are deleted and replaced on each publish (Source `.github/workflows/nightly.yml:103-106,202-212`), so it cannot be referred to, only captured.

Proposed first baseline: **build00134**, commit `680483f4f6714497240e7b79d3285cb04ee87267`, haiku `r1~beta6_hrev60072_4825-1`, built 2026-12-28 and captured locally (both ISOs and both system package repository tars). The tars' packages have the same names and versions as the image's but different bytes, because they are packed separately (three arm64 pairs compared had identical contents), so the lock file is made from the image only. Every `haiku` requirement in the published indexes on 2026-12-28 is older than it (highest: arm64 `hrev60072_1826`, x86_64 `hrev60072_3426`), so it does not rule out any existing package. It is a nightly, labelled "Not a release", and has only been boot-checked, so it needs a smoke test before adoption. Replace it with the first dated release when there is one.

## The toolchain is part of the baseline

RenkuOS pins each release's build packages in Source `build/jam/repositories/HaikuPorts/<arch>`, and the baseline includes that toolchain, not only the image's packages. The arm64 image already contains gcc 13.3, cmake, ninja and python3.14. The x86_64 image has `gcc_syslibs` 13.3, while the portal's only gcc is 15.3, which requires `gcc_syslibs == 15.3`; without the pinned gcc 13.3 from the HaikuPorts build-packages repository (`HaikuPorts/x86_64:3,87-89`) nothing could compile there.

## What installs on the baseline

Measured on 2026-12-28 against the published indexes by resolving package requirements in a script, not with `pkgman`: of the packages not in the baseline (toolchain included in the baseline), 1321 of 1495 on arm64 and 3570 of 5837 on x86_64 can be installed without changing a baseline package. The rest need a newer library than the release has, or something the index does not have at all; the two were not separated. For example, x86_64 cmake 4.5.0 needs a newer expat (`lib:libexpat >= 1.13.1`), so cmake must be rebuilt on the baseline before LLVM can build there.

## Contract

**Lock file** in the ports tree (RenkuOS/RenkuOSPorts): `renkuos/baseline/<platform>.sha256`. It has `# release`, `# commit` and `# platform` comment lines, then `sha256sum -c` lines for every system package of the release image, the release's `haiku_devel` and `makefile_engine`, and its pinned toolchain. Release packages come from the image, never from the repository tar; on x86_64 `haiku_devel` and `makefile_engine` are in the ISO's `_packages_` directory and are not installed by default. The lock file lives in the ports tree because every builder already fetches it each job, so changing the baseline is an ordinary pull request.

**Snapshot script:** `scripts/snapshot-release.sh <release> <commit> <platform> <outdir> <packages-dir>...` captures the packages and writes the lock file.

**Client, before a build:**

1. Every listed package is present with the right hash.
2. The running kernel (`uname -v`) matches the lock's haiku version.
3. No `pkgman` repository is configured except the portal's.

Otherwise it releases the job (`POST /api/client/jobs/{id}/release`) with the reason and pauses. A failed repository refresh or add stays a warning; only another configured repository, or being unable to list them, gives the job back.

**Client, during a build:** HaikuPorter's `pkgman install -y` goes through a wrapper that first asks `pkgman` what it would do. If that would change a baseline package, the install is refused and the job fails with the reason; the machine stays clean and keeps working.

**Client, after a build:** as a safety net it checks the packages again, and if they changed it fails the job without uploading.

**No lock file for the platform** means today's behaviour, so rollout is per platform and reversible by deleting the file.

## What is pinned and what is not

System packages and the release's toolchain are pinned. Other ports dependencies from the portal repository are not and still move; pinning them would take a dated repository index or a per-job dependency lock, and is deferred.

## Consequences

- Packages built on the baseline require at least that haiku version, so users on older systems must update.
- Builder machines must be dedicated, not daily desktops with HaikuPorts or RenkuOS repositories configured.
- Security fixes in the base reach builds only when the baseline moves.

## Setting up a builder

1. Install the release image.
2. Install `haiku_devel` and `makefile_engine` from the image's own copies (on x86_64, the ISO's `_packages_` directory), not from the repository tar.
3. Install any pinned toolchain package the image lacks, and `haikuporter`, from downloaded package files.
4. Remove all other `pkgman` repositories. The client adds the portal's itself (`Worker.cpp:517`).
5. Start with an empty ports tree.
6. Check the machine against the lock file: hashes (`sha256sum -c`), `uname -v`, `pkgman list-repos`.

## Moving the baseline

1. Capture the new release with the snapshot script.
2. Smoke test it.
3. Open a pull request to the ports tree with the new lock file.
4. After it merges, update the builders and un-pause them.

Between the merge and their update, builders pause themselves. Each release counts against the job: the third release since it was last queued fails it (`MaxReleases`, `src/RenkuPorts.Server/Endpoints/BuildClientApi.cs:26,269-274`). With three or more builders on a platform, pause them before merging.

## Not covered by this step

- **Storing the captured release.** The local copy is not durable. It must be published somewhere immutable, for example as a versioned release asset. This needs the owner's decision.
- **Container builders.** The guest images are built from a chosen `RENKUOS_REF`, and `containers/builder/entrypoint/images.json` says `hrev60072+1053`. They need rebuilding at the baseline and the same check in `containers/builder/entrypoint/renkuports-build`. The .NET client (`src/RenkuPorts.Client`) runs whatever `BuildCommand` it is given, so for container builders it relies on that script for the check.
- **Server record of the baseline per package.** Deferred; the build log carries it.

## Rollout order

1. Agree the release and where its snapshot is hosted.
2. Ship the client check. It does nothing until a lock file exists.
3. arm64 first, as it is close to usable: snapshot, smoke test, update the builders, merge its lock file.
4. Then x86_64, after a short bootstrap of rebuilds on the baseline: cmake first, then whatever blocks the most ports.

## Open questions

1. Which release: build00134 now, or wait for a dated one?
2. Where is the snapshot hosted?
3. x86_64 needs at least some existing packages rebuilt. Which ones beyond the bootstrap, when, and does arm64 need any?
4. The compiler is pinned with the release, so x86_64 builds with gcc 13.3 although the portal has moved to 15.3. Should the baseline follow the release, or should RenkuOS first move x86_64 to gcc 15 so that release and repository agree? Following the release means packages already built with gcc 15 that need `libstdc++ >= 6.0.34` must be rebuilt (34 fail on this directly in the measurement). Moving to gcc 15 means waiting for a newer RenkuOS build to use as the baseline.
