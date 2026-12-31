#!/bin/bash
# Container tests, run on the host against a built image; no port is built and nothing downloaded.
# Usage: containers/cross-builder/tests/run.sh [image]   (default renkuports-cross-builder:arm64)
set -uo pipefail
IMG=${1:-renkuports-cross-builder:arm64}
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir "$tmp/out"
log=$tmp/log
arch=$(docker image inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$IMG" | sed -n 's/^XB_ARCH=//p')
pass() { echo "ok   $1"; }
fail() { echo "FAIL $1"; echo "$1" >> "$tmp/failed"; sed 's/^/     /' "$log"; }
# expect <exit code> <text in the output> <name> <docker run args...>
expect() {
	local want=$1 text=$2 name=$3; shift 3
	docker run --rm --init -v "$tmp/out:/out" "$@" > "$log" 2>&1
	local got=$?
	[ "$got" = "$want" ] && { [ -z "$text" ] || grep -qF -- "$text" "$log"; } && pass "$name" || fail "$name (exit $got, want $want and '$text')"
}

echo "# argument validation"
expect 2 "usage:" "no arguments" "$IMG"
expect 2 "usage:" "two arguments" "$IMG" foo 1.0
expect 2 "invalid port" "port with a slash" "$IMG" foo/bar 1.0 /out
expect 2 "invalid port" "port like an option" "$IMG" --help 1.0 /out
expect 2 "invalid version" "version with a space" "$IMG" foo "1 0" /out
expect 2 "output directory" "missing output directory" "$IMG" foo 1.0 /nowhere
expect 2 "RENKUPORTS_JOBS" "bad RENKUPORTS_JOBS" -e RENKUPORTS_JOBS=x "$IMG" foo 1.0 /out
expect 2 "RENKUPORTS_PLATFORM" "another platform's job" -e RENKUPORTS_PLATFORM=riscv64 "$IMG" foo 1.0 /out
expect 2 "RENKUPORTS_RECIPE_PATH" "recipe path outside the tree" -e RENKUPORTS_RECIPE_PATH=../../foo-1.0.recipe "$IMG" foo 1.0 /out
expect 2 "RENKUPORTS_RECIPE_PATH" "recipe path of another port" -e RENKUPORTS_RECIPE_PATH=a-b/bar/bar-1.0.recipe "$IMG" foo 1.0 /out
expect 2 "RENKUPORTS_REPO_URL" "repository URL not http(s)" -e RENKUPORTS_REPO_URL=file:///x "$IMG" foo 1.0 /out
expect 3 "cannot fetch" "unreachable ports tree" -e RENKUPORTS_PORTS_URL=/nowhere "$IMG" foo 1.0 /out

echo "# exit codes of a build: a failing recipe is 1, everything else 3 or 5"
# build <exit code> <text> <name> <mode of failing-build.sh>
# Without a network, except that source-404 needs one: HaikuPorter also asks the HaikuPorts mirror, which has to answer 404, too.
build() {
	local net=none; [ "$4" = source-404 ] && net=bridge
	expect "$1" "$2" "$3" --network $net -v "$here/failing-build.sh:/failing-build.sh:ro" --entrypoint bash "$IMG" /failing-build.sh "$4"
}
build 1 "building foo" "recipe fails" recipe
build 1 "ERROR 404" "source archive gone (404)" source-404
# HaikuPorter tries for 20 seconds, so the other tests go on meanwhile.
(log=$tmp/log-source-down; build 3 "cannot download the sources" "source server unreachable" source-down) &
build 3 "wrong SHA-256" "source archive changed" source-changed
build 3 "out of disk space or memory" "compiler killed" killed
build 3 "network failed" "repository gone when the build fails" repo-gone
build 3 "cannot read" "repository unreachable" repo-down
build 3 "cannot read" "repository answers with a web page" repo-html
build 5 "not a package repository file" "index is a web page" index-html
build 5 "SHA-256 mismatch" "index damaged" index-damaged
build 3 "cannot download" "dependency missing on the server" package-404
build 5 "is not a package" "dependency is a web page" package-html
build 5 "SHA-256 mismatch" "dependency damaged" package-damaged

echo "# exit codes of build-cross.sh"
# A docker that exits like the real one ($RUN), reports a container state ($STATE), copies a package or fails to ($CP), and logs its calls.
mkdir "$tmp/bin"
printf '%s\n' '#!/bin/sh' 'echo "$*" >> "$CALLS"' 'case $1 in cp) [ -z "$CP" ] || exit $CP; echo package > "$3/foo.hpkg" ;; run) exit $RUN ;; inspect) [ -n "$STATE" ] && echo "$STATE" ;; esac' > "$tmp/bin/docker"
chmod +x "$tmp/bin/docker"
# wrapper <exit code> <exit code of docker run> <container state>
wrapper() {
	rm -rf "$tmp/wrapped" "$tmp/calls"; mkdir "$tmp/wrapped"
	CALLS=$tmp/calls CP=${CP:-} RUN=$2 STATE=$3 RENKUPORTS_PLATFORM=arm64 PATH=$tmp/bin:$PATH "$here/../build-cross.sh" foo 1.0 "$tmp/wrapped" > "$log" 2>&1
	local got=$?
	[ $got = "$1" ] && pass "docker run $2, container '$3': $1" || fail "docker run $2, container '$3' (exit $got, want $1)"
}
wrapper 0 0 "exited false 0"
[ -f "$tmp/wrapped/foo.hpkg" ] && pass "packages are copied to the output directory" || fail "packages are copied to the output directory"
grep -q '^rm -f -v ' "$tmp/calls" && ! grep -q '^rm -f [^-]' "$tmp/calls" && pass "rm removes the volume, too" || fail "rm removes the volume, too"
CP=1 wrapper 3 0 "exited false 0"
grep -qF "cannot copy the packages" "$log" && pass "a failed copy is reported" || fail "a failed copy is reported"
for code in 1 3 5; do
	wrapper $code $code "exited false $code"
	grep -q '^cp ' "$tmp/calls" && fail "no copy after exit $code" || pass "no copy after exit $code"
done
wrapper 3 2 "exited false 2"
grep -qF "refused its arguments or settings" "$log" && pass "refused settings are reported" || fail "refused settings are reported"
wrapper 3 1 ""
wrapper 3 125 ""
wrapper 3 125 "created false 0"
wrapper 3 1 "running false 0"
for code in 126 127 137 139; do wrapper 3 $code "exited false $code"; done
wrapper 3 1 "exited true 1"
wrapper 75 143 "exited false 143"
wrapper 75 130 "exited false 130"
env -u RENKUPORTS_PLATFORM "$here/../build-cross.sh" foo 1.0 "$tmp/out" > "$log" 2>&1
got=$?
[ $got = 3 ] && grep -qF "RENKUPORTS_PLATFORM is not set" "$log" && pass "no RENKUPORTS_PLATFORM: 3" || fail "no RENKUPORTS_PLATFORM (exit $got, want 3)"

# With the real docker: the container has to start although the client has recreated the job directory, the parent of the output directory. "cannot fetch" comes from inside it.
for i in 1 2; do
	rm -rf "$tmp/job"; mkdir -p "$tmp/job/out"
	RENKUPORTS_PLATFORM=$arch RENKUPORTS_JOB_ID=test-$$ RENKUPORTS_PORTS_URL=/nowhere CROSS_BUILDER_IMAGE=$IMG CROSS_BUILDER_CACHE=$tmp/cache \
		"$here/../build-cross.sh" foo 1.0 "$tmp/job/out" > "$log" 2>&1
	grep -qF "cannot fetch" "$log" && pass "recreated job directory, call $i" || fail "recreated job directory, call $i"
done

echo "# snapshot lock"
base=$tmp/base
mkdir -p "$base/packages"
echo one > "$base/packages/a-1-1-any.hpkg"; echo two > "$base/packages/b-1-1-any.hpkg"
{ echo "# release test"; echo "# platform arm64"; (cd "$base/packages" && shasum -a 256 -- *); } > "$base/arm64.sha256"
cp "$base/arm64.sha256" "$base/x86_64.sha256"
verify=(-v "$base:/b" --entrypoint verify-base "$IMG" /b)
expect 0 "base snapshot verified: test, 2 packages" "intact snapshot" "${verify[@]}" arm64
expect 5 "not for platform" "lock of another platform" "${verify[@]}" x86_64
expect 5 "needs" "no lock" "${verify[@]}" riscv64
echo three > "$base/packages/c-1-1-any.hpkg"
expect 5 "not in" "extra package" "${verify[@]}" arm64
rm "$base/packages/c-1-1-any.hpkg"; echo changed > "$base/packages/b-1-1-any.hpkg"
expect 5 "does not match" "changed package" "${verify[@]}" arm64
rm "$base/packages/b-1-1-any.hpkg"
expect 5 "does not match" "missing package" "${verify[@]}" arm64

echo "# package checks"
docker run --rm -v "$here/make-fixtures.sh:/make-fixtures.sh:ro" -v "$tmp:/t" --entrypoint bash "$IMG" /make-fixtures.sh /t/fixtures > "$log" 2>&1 \
	&& pass "make fixtures" || fail "make fixtures"
# check <exit code> <text in the output, if any> <fixture>
check() { expect "$1" "$2" "$3" -v "$tmp/fixtures:/f:ro" --entrypoint check-packages "$IMG" "$arch" "/f/$3.hpkg"; }
check 0 "" clean
check 1 "lib/libx.so: ELF machine" wrong-machine
check 1 "lib/libx.a: ELF machine" wrong-machine-in-static-library
check 1 "for the build host" host-program
check 1 "for the build host" host-static-library
check 1 "package architecture" wrong-architecture
check 1 "develop/lib/x.pc: build host path /work/" work-path-in-pc
check 1 "develop/lib/x.cmake: build host path /tools/cross-tools" tools-path-in-cmake
check 1 "lib/libx.so: build host path /work/" work-path-in-rpath

wait
echo
[ ! -e "$tmp/failed" ] && echo "all tests passed" || { echo "$(wc -l < "$tmp/failed") test(s) failed"; exit 1; }
