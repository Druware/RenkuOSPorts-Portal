#!/usr/bin/env bash
# Tests scripts/snapshot-release.sh with small made-up package files.
# Usage: tests/snapshot-release-test.sh   (FORCE_SHASUM=1 hides sha256sum)
set -uo pipefail
script="$(cd "$(dirname "$0")/.." && pwd)/scripts/snapshot-release.sh"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
if [ "${FORCE_SHASUM:-}" = 1 ]; then
  mkdir "$work/bin"; printf '#!/bin/sh\nexit 1\n' > "$work/bin/sha256sum"; chmod +x "$work/bin/sha256sum"
  PATH=$work/bin:$PATH
fi
if sha256sum /dev/null > /dev/null 2>&1; then sha=(sha256sum); else sha=(shasum -a 256); fi

commit=680483f4f6714497240e7b79d3285cb04ee87267
image=$work/image repo=$work/repo out=$work/out
mkdir "$image" "$repo" "$work/empty"
echo system > "$image/haiku-r1~beta6_hrev60072_4825-1-arm64.hpkg"
echo loader > "$image/haiku_loader-r1~beta6_hrev60072_4825-1-arm64.hpkg"
echo zlib > "$image/zlib-1.3.2-1-arm64.hpkg"
echo devel > "$repo/haiku_devel-r1~beta6_hrev60072_4825-1-arm64.hpkg"
cp "$image"/haiku-*.hpkg "$repo/" # the same package in both, same contents
echo other > "$repo/repo.info"

fail=0 ok=
check() { "$@" || { echo "    not true: $*"; ok=0; }; }
begin() { name=$1; ok=1; }
end() { if [ $ok = 1 ]; then echo "PASS $name"; else echo "FAIL $name"; fail=1; fi; }
snapshot() { "$script" build1 "$commit" arm64 "$out" "$@" > /dev/null 2> "$work/err"; rc=$?; }
refused() { # <exit code> <text in the error>: and nothing is left behind
  check [ $rc = "$1" ]
  check grep -q -- "$2" "$work/err"
  check [ ! -e "$out/packages" ]
  check [ ! -e "$out/arm64.sha256" ]
  rm -rf "$out"
}

begin "a. packages of both directories are copied and listed"
snapshot "$image" "$repo"
check [ $rc = 0 ]
check [ "$(head -3 "$out/arm64.sha256")" = "# release build1
# commit $commit
# platform arm64" ]
check [ "$(tail -n +4 "$out/arm64.sha256" | cut -c 67-)" = "$(cd "$out/packages" && LC_ALL=C ls)" ]
check [ "$(ls "$out/packages" | wc -l)" -eq 4 ]
(cd "$out/packages" && "${sha[@]}" -c "$out/arm64.sha256" > /dev/null 2>&1); check [ $? = 0 ]
check cmp -s "$image/zlib-1.3.2-1-arm64.hpkg" "$out/packages/zlib-1.3.2-1-arm64.hpkg"
end

begin "b. a non-empty outdir is refused and kept"
before=$(cat "$out/arm64.sha256"); snapshot "$image"
check [ $rc = 1 ]
check grep -q "not empty" "$work/err"
check [ "$(cat "$out/arm64.sha256")" = "$before" ]
rm -rf "$out"
end

begin "c. one name with two contents is refused"
echo changed > "$repo/zlib-1.3.2-1-arm64.hpkg"; snapshot "$image" "$repo"
refused 1 "zlib-1.3.2-1-arm64.hpkg differs"
rm "$repo/zlib-1.3.2-1-arm64.hpkg"
end

begin "d. no haiku package, two of them, or no package at all"
mkdir "$work/none" "$work/two"; cp "$image"/zlib* "$image"/haiku_loader* "$work/none/"
snapshot "$work/none"; refused 1 "exactly one haiku"
cp "$image"/haiku-*.hpkg "$work/two/"; echo x > "$work/two/haiku-r1~beta6_hrev60072_1-1-arm64.hpkg"
snapshot "$work/two"; refused 1 "found 2"
snapshot "$work/empty"; refused 1 "no \*.hpkg"
snapshot "$work/missing"; refused 1 "no such directory"
end

begin "e. bad arguments: exit 2"
for args in "" "r $commit arm64 $out" "r 680483f arm64 $out $image" "r $commit ../arm64 $out $image"; do
  # shellcheck disable=SC2086 # args is a word list
  "$script" $args 2> /dev/null; check [ $? = 2 ]
done
check [ ! -e "$out" ]
end
exit $fail
