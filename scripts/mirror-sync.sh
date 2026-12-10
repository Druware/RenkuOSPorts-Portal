#!/bin/sh
# Pulls one platform's pkgman repository from an upstream (the RenkuPorts app or another mirror)
# into a directory a static web server serves. See docs/proposals/http-mirrors.md.
#
# Usage: mirror-sync.sh <upstream-base-url> <platform> <dest-dir>
#   e.g. mirror-sync.sh https://ports.example.org/repo arm64 /srv/mirror/arm64
# <upstream-base-url>/<platform>/ holds repo, repo.info, repo.sha256, manifest and packages/;
# <dest-dir> gets the same files plus manifests/ (history, used for deletion).
#
# Exit: 0 updated or nothing to do, 1 failed run (cron retries next time), 2 usage.
# Env: KEEP_MANIFESTS (3) and KEEP_DAYS (7): a package is deleted only when it is absent from the
# newest KEEP_MANIFESTS manifests and its file is older than KEEP_DAYS days. LOCK_HOURS (24): a lock
# left by a killed run is broken after this long.
set -u

KEEP_MANIFESTS=${KEEP_MANIFESTS:-3}
KEEP_DAYS=${KEEP_DAYS:-7}
LOCK_HOURS=${LOCK_HOURS:-24}

usage() { echo "usage: mirror-sync.sh <upstream-base-url> <platform> <dest-dir>  (KEEP_MANIFESTS, KEEP_DAYS, LOCK_HOURS: whole numbers)" >&2; exit 2; }
[ $# -eq 3 ] || usage
case $KEEP_MANIFESTS$KEEP_DAYS$LOCK_HOURS in *[!0-9]*) usage ;; esac
[ "$KEEP_MANIFESTS" -ge 1 ] || usage
up=${1%/}/$2
dest=$3
pkgs=$dest/packages
tmp=$dest/.lock

fail() { echo "mirror-sync: $up: $*" >&2; exit 1; }
# get <path under upstream> <out file> [curl args]: sets code (HTTP status) and returns non-zero unless 2xx.
# The status is checked as well as curl's exit, because macOS curl 8.14 with --fail --retry exits 0 on a 404.
get() {
  _p=$1 _o=$2; shift 2
  code=$(curl -fsS --retry 3 --connect-timeout 20 -w '%{http_code}' "$@" -o "$_o" "$up/$_p")
  _rc=$?
  case $_rc:$code in 0:2??) return 0 ;; 0:*) return 22 ;; *) return $_rc ;; esac
}

# Tried rather than looked up, so a broken or stub sha256sum falls back to shasum.
if sha256sum /dev/null > /dev/null 2>&1; then sha() { sha256sum < "$1" | awk '{ print $1 }'; }
elif shasum -a 256 /dev/null > /dev/null 2>&1; then sha() { shasum -a 256 < "$1" | awk '{ print $1 }'; }
else fail "neither sha256sum nor shasum works"
fi
is_sha() { [ ${#1} -eq 64 ] && case $1 in *[!0-9a-f]*) false ;; esac; }

mkdir -p "$pkgs" "$dest/manifests" || fail "cannot create $dest"
# The lock directory doubles as the scratch area, so the exit trap clears both.
# A fresh lock means another run is busy: exit quietly. A stale one was left by a killed run (SIGKILL,
# reboot) and would otherwise silence the mirror forever; running runs touch it before each download.
# shortcut: two runs breaking the same stale lock at once can race; use flock(1) if mirrors ever overlap runs.
if ! mkdir "$tmp" 2> /dev/null; then
  [ -n "$(find "$tmp" -prune -mmin +"$((LOCK_HOURS * 60))" 2> /dev/null)" ] || exit 0
  echo "mirror-sync: $up: breaking a lock older than $LOCK_HOURS hours: $tmp" >&2
  rm -rf "$tmp"
  mkdir "$tmp" 2> /dev/null || exit 0
fi
trap 'rm -rf "$tmp"' EXIT
trap 'exit 1' HUP INT TERM

# 1. The pointer. 404 means upstream has no index for this platform: do nothing, never delete.
get repo.sha256 "$tmp/repo.sha256" 2> /dev/null
rc=$?
[ "$code" = 404 ] && exit 0
[ $rc -eq 0 ] || fail "repo.sha256: curl exit $rc, HTTP $code"
new=$(tr -d ' \r\n' < "$tmp/repo.sha256")
is_sha "$new" || fail "repo.sha256 is not a SHA-256"
[ "$new" = "$(tr -d ' \r\n' < "$dest/repo.sha256" 2> /dev/null)" ] && exit 0

# 2. The manifest: header must name this repo, and every line is a hash and a plain file name.
# This is a trust boundary: a name with '/' or a leading '.' could write outside packages/ or over a .tmp-.
get manifest "$tmp/manifest" || fail "manifest download failed"
awk -v want="$new" '
  NR == 1 { if (!($1 == "#" && $2 == "repo-sha256" && $4 == "built" && NF == 5)) exit 2
            if ($3 != want) exit 3
            next }
  { h = substr($0, 1, 64); n = substr($0, 67)
    if (length($0) < 67 || h ~ /[^0-9a-f]/ || substr($0, 65, 2) != "  " \
        || n !~ /^[A-Za-z0-9._+~-]+\.hpkg$/ || n ~ /^\./ || seen[n]++) exit 2 }
  END { if (NR == 0) exit 2 }' "$tmp/manifest"
case $? in
  0) ;;
  3) fail "manifest is not for repo $new (published mid-run?); retry next run" ;;
  *) fail "manifest is malformed; refusing it" ;;
esac

# 3. Packages: only lines not in the previous manifest, and of those only files whose bytes differ.
prev=$dest/manifest
[ -f "$prev" ] || prev=/dev/null
awk 'FILENAME == ARGV[1] { if (!/^#/) old[$0] = 1; next }
     !/^#/ && !($0 in old)' "$prev" "$tmp/manifest" > "$tmp/need" || fail "cannot diff manifests"
fetched=0
while read -r h n <&3; do
  [ -f "$pkgs/$n" ] && [ "$(sha "$pkgs/$n")" = "$h" ] && continue
  t=$pkgs/.tmp-$n
  # A run killed after its download finished leaves a complete .tmp; resuming that gets 416 from the app.
  if ! { [ -f "$t" ] && [ "$(sha "$t")" = "$h" ]; }; then
    resumed=; [ -e "$t" ] && resumed=1
    touch "$tmp"
    # shortcut: a successful Range resume is untested because python's http.server has no Range; test against the app or nginx when changing this.
    get "packages/$n" "$t" -C -
    rc=$?
    if [ $rc -ne 0 ]; then
      # A failed resume (416, Range ignored, ...) drops the partial so the next run starts clean instead of failing forever.
      [ -n "$resumed" ] && rm -f "$t"
      fail "packages/$n: curl exit $rc, HTTP $code"
    fi
    if [ "$(sha "$t")" != "$h" ]; then rm -f "$t"; fail "packages/$n: SHA-256 mismatch, discarded"; fi
  fi
  mv -f "$t" "$pkgs/$n" || fail "cannot move $n into place"
  fetched=$((fetched + 1))
done 3< "$tmp/need"

# 4. The index, in RepoIndexer's order: repo.info, repo, manifest, and repo.sha256 last.
get repo "$tmp/repo" || fail "repo download failed"
[ "$(sha "$tmp/repo")" = "$new" ] || fail "repo does not match repo.sha256 (published mid-run?); retry next run"
get repo.info "$tmp/repo.info" || fail "repo.info download failed"
cp "$tmp/manifest" "$dest/manifests/$new" || fail "cannot write manifest history"
if ! { mv -f "$tmp/repo.info" "$dest/repo.info" && mv -f "$tmp/repo" "$dest/repo" \
  && mv -f "$tmp/manifest" "$dest/manifest" && mv -f "$tmp/repo.sha256" "$dest/repo.sha256"; }; then
  fail "cannot move the index into place"
fi

# 5. Cleanup, only after a successful run. Prune history to the newest KEEP_MANIFESTS (never this run's,
# even on an mtime tie), then keep every package any remaining manifest lists. History names are hex, so ls is safe.
# shellcheck disable=SC2010
ls -t "$dest/manifests" | grep -vx "$new" | tail -n +"$KEEP_MANIFESTS" | while read -r m; do rm -f "$dest/manifests/$m"; done
(cd "$dest/manifests" && cat ./*) > "$tmp/keep" || fail "cannot read manifest history"
find "$pkgs" -type f -name '*.hpkg' ! -name '.tmp-*' -mtime +"$KEEP_DAYS" > "$tmp/old"
awk 'FILENAME == ARGV[1] { if (!/^#/) k[substr($0, 67)] = 1; next }
     { n = $0; sub(/.*\//, "", n); if (!(n in k)) print }' "$tmp/keep" "$tmp/old" > "$tmp/drop"
deleted=0
while read -r f <&3; do
  rm -f "$f" && deleted=$((deleted + 1))
done 3< "$tmp/drop"
find "$pkgs" -type f -name '.tmp-*' -mtime +"$KEEP_DAYS" -exec rm -f {} +

echo "mirror-sync: $up: now at $new, $fetched fetched, $deleted deleted" >&2
exit 0
