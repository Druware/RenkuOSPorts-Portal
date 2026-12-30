#!/bin/bash
# BuildCommand for renkuports-client on a machine with Docker: cross-compiles one port in the cross-builder image of its platform.
# Usage: build-cross.sh <port> <version> <outdir>
# Env: RENKUPORTS_PLATFORM (required) and the other variables in README.md; CROSS_BUILDER_IMAGE (default
# renkuports-cross-builder:<platform>); CROSS_BUILDER_CACHE, the cache volume (default renkuports-cross-cache).
# Exit codes: README.md. The client blocks the port on 1 and 2 and gives the job back on 3, 5 and 75, so 1 has to mean that the
# container itself said so: docker run also exits 1 when the daemon is down. The container's 2 (it refused its arguments or settings)
# becomes 3, because a typo in this machine's settings would otherwise block every port at the first try; 2 is only a wrong call of this script.
set -uo pipefail
[ $# -eq 3 ] || { echo "usage: $0 <port> <version> <outdir>" >&2; exit 2; }
platform=${RENKUPORTS_PLATFORM:-}
[ -n "$platform" ] || { echo "RENKUPORTS_PLATFORM is not set (arm64 or x86_64)" >&2; exit 3; }
mkdir -p "$3" && out=$(cd "$3" && pwd) || exit 3
name=renkuports-cross-${RENKUPORTS_JOB_ID:-$$}

# kill stops a docker run that has no container yet.
trap 'kill $! 2> /dev/null; docker stop -t 5 "$name" > /dev/null 2>&1; wait; docker rm -f -v "$name" > /dev/null 2>&1; exit 75' INT TERM
docker rm -f -v "$name" > /dev/null 2>&1 # left by a wrapper that was killed
# /out is no bind mount: Docker Desktop on macOS does not find <outdir> again after the client has deleted and recreated its parent.
# In the background so the trap runs at once. The cache is a volume because macOS folders are not case-sensitive.
docker run --init --pull never --name "$name" -v "${CROSS_BUILDER_CACHE:-renkuports-cross-cache}:/cache" -v /out \
	-e RENKUPORTS_PLATFORM -e RENKUPORTS_JOB_ID -e RENKUPORTS_RECIPE_PATH -e RENKUPORTS_JOBS \
	-e RENKUPORTS_PORTS_URL -e RENKUPORTS_PORTS_REF -e RENKUPORTS_REPO_URL \
	"${CROSS_BUILDER_IMAGE:-renkuports-cross-builder:$platform}" "$1" "$2" /out &
wait $!
run=$?
state=$(docker inspect -f '{{.State.Status}} {{.State.OOMKilled}} {{.State.ExitCode}}' "$name" 2> /dev/null)
[ "$state" != "exited false 0" ] || docker cp "$name:/out/." "$out" || state="copy failed"
docker rm -f -v "$name" > /dev/null 2>&1

case $state in
	"copy failed") echo "cannot copy the packages from the build container to $out" >&2; exit 3 ;;
	"exited false "[0135]) exit "${state##* }" ;;
	"exited false 2") echo "the build container refused its arguments or settings, see its message above" >&2; exit 3 ;;
	"exited false "130|"exited false "143) echo "the build container was stopped" >&2; exit 75 ;;
	*) echo "the build container did not finish by itself (docker run exited with $run, container state: ${state:-none})" >&2; exit 3 ;;
esac
