#!/usr/bin/env bash
# Collects a RenkuOS release's system packages and writes the lock file that pins them for the build clients.
# See "Pinned release" in clients/haiku/README.md. Runs on Haiku, macOS and Linux.
#
# Usage: snapshot-release.sh <release> <commit> <platform> <outdir> <packages-dir>...
#   e.g. snapshot-release.sh build00134 680483f4f6714497240e7b79d3285cb04ee87267 arm64 out /image/system/packages extra/
# Every *.hpkg in the given directories is copied to <outdir>/packages and listed in <outdir>/<platform>.sha256, which
# belongs in the ports tree as renkuos/baseline/<platform>.sha256. Builders must have every listed package installed, so
# beyond the image's system packages give only what builds need (such as gcc and haiku_devel). The release's repository
# tar is packed separately from the image: its copies of the image's packages have other checksums and are refused.
#
# Exit: 0 done, 1 bad input (nothing is left in <outdir>), 2 usage.
set -euo pipefail
export LC_ALL=C # sort order

usage() { echo "usage: snapshot-release.sh <release> <commit (40 hex digits)> <platform> <outdir> <packages-dir>..." >&2; exit 2; }
fail() { echo "snapshot-release: $*" >&2; exit 1; }
[ $# -ge 5 ] || usage
release=$1 commit=$2 platform=$3 outdir=$4; shift 4
[[ $release =~ ^[A-Za-z0-9][A-Za-z0-9._+~-]*$ && $commit =~ ^[0-9a-f]{40}$ && $platform =~ ^[a-z0-9_]+$ && -n $outdir ]] || usage

# Tried rather than looked up, so a broken or stub sha256sum falls back to shasum.
if sha256sum /dev/null > /dev/null 2>&1; then sha=(sha256sum); else sha=(shasum -a 256); fi

if [ -e "$outdir" ]; then
  [ -d "$outdir" ] || fail "$outdir is not a directory"
  content=$(ls -A "$outdir")
  [ -z "$content" ] || fail "$outdir is not empty"
fi
for dir; do [ -d "$dir" ] || fail "no such directory: $dir"; done

mkdir -p "$outdir/packages"
lock=$outdir/$platform.sha256
trap 'rm -rf "$outdir/packages" "$lock"' EXIT # until the snapshot is complete
haiku=0 count=0
for dir; do
  for file in "$dir"/*.hpkg; do
    [ -e "$file" ] || continue # no match: the pattern itself
    name=${file##*/}
    if [ -e "$outdir/packages/$name" ]; then
      cmp -s "$file" "$outdir/packages/$name" || fail "$name differs between the given directories (second copy: $file)"
      continue
    fi
    cp "$file" "$outdir/packages/$name"
    count=$((count + 1))
    case $name in haiku-*) haiku=$((haiku + 1)) ;; esac
  done
done
[ $count -gt 0 ] || fail "no *.hpkg in: $*"
[ $haiku = 1 ] || fail "need exactly one haiku-<version>-*.hpkg, found $haiku"

{
  printf '# release %s\n# commit %s\n# platform %s\n' "$release" "$commit" "$platform"
  (cd "$outdir/packages" && "${sha[@]}" -- *.hpkg)
} > "$lock"
trap - EXIT
echo "$lock: $count packages"
