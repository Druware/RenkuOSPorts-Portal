#!/usr/bin/env bash
# Tests scripts/mirror-sync.sh against python3's http.server serving a fixture upstream it builds itself.
# Usage: tests/mirror-sync-test.sh   (MIRROR_SH=dash runs the script under dash; FORCE_SHASUM=1 hides sha256sum)
# Not covered: resuming a partial download with Range (curl -C -), because http.server has no Range support.
set -uo pipefail
export LC_ALL=C # glob order matches the manifest's ordinal sort
script="$(cd "$(dirname "$0")/.." && pwd)/scripts/mirror-sync.sh"
work=$(mktemp -d)
srv=
trap '[ -n "$srv" ] && { kill "$srv"; wait "$srv"; } 2> /dev/null; rm -rf "$work"' EXIT
if [ "${FORCE_SHASUM:-}" = 1 ]; then
  mkdir "$work/bin"; printf '#!/bin/sh\nexit 1\n' > "$work/bin/sha256sum"; chmod +x "$work/bin/sha256sum"
  PATH=$work/bin:$PATH
fi

up=$work/up plat=$work/up/x86_64 dest=$work/mirror aside=$work/aside log=$work/http.log
mkdir -p "$plat/packages" "$aside"
port=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
python3 -u -m http.server --bind 127.0.0.1 "$port" --directory "$up" 2> "$log" > /dev/null &
srv=$!
for _ in $(seq 50); do curl -s -o /dev/null "http://127.0.0.1:$port/" && break; sleep 0.1; done

if sha256sum /dev/null > /dev/null 2>&1; then sha() { sha256sum < "$1" | awk '{ print $1 }'; }
else sha() { shasum -a 256 < "$1" | awk '{ print $1 }'; }; fi
mkpkg() { head -c $((RANDOM + 100)) /dev/urandom > "$plat/packages/$1"; }
publish() { # a new random repo, and a manifest of whatever is in packages/ now
  head -c 3000 /dev/urandom > "$plat/repo"; echo "info $RANDOM" > "$plat/repo.info"
  local h; h=$(sha "$plat/repo"); echo "$h" > "$plat/repo.sha256"
  { echo "# repo-sha256 $h built $(date -u +%Y-%m-%dT%H:%M:%SZ)"
    for f in "$plat"/packages/*.hpkg; do echo "$(sha "$f")  ${f##*/}"; done
  } > "$plat/manifest"
}
hide() { for f; do mv "$plat/packages/$f" "$aside/"; done; }
unhide() { for f; do mv "$aside/$f" "$plat/packages/"; done; }
# shellcheck disable=SC2086 # env_extra is a list of VAR=value words
sync() { env ${env_extra:-} "${MIRROR_SH:-sh}" "$script" "http://127.0.0.1:$port" x86_64 "$dest" 2>> "$work/sync.err"; rc=$?; }
snap() { (cd "$dest" && find . -type f | LC_ALL=C sort | while read -r f; do echo "$(sha "$f") $f"; done); }
pkg_gets() { grep -c 'GET /x86_64/packages/' "$log"; }
all_gets() { grep -c '"GET ' "$log"; }
# shellcheck disable=SC2317 # called through check "$@"
same() { cmp -s "$plat/$1" "$dest/$1"; }

fail=0 ok=
check() { "$@" || { echo "    not true: $*"; ok=0; }; }
begin() { name=$1; ok=1; }
end() { if [ $ok = 1 ]; then echo "PASS $name"; else echo "FAIL $name"; fail=1; fi; }

begin "a. first pull copies everything"
mkpkg a.hpkg; mkpkg b.hpkg; mkpkg c.hpkg; publish
sync
check [ $rc = 0 ]
for f in repo repo.info repo.sha256 manifest packages/a.hpkg packages/b.hpkg packages/c.hpkg; do check same "$f"; done
check cmp -s "$plat/manifest" "$dest/manifests/$(cat "$plat/repo.sha256")"
check [ ! -e "$dest/.lock" ]
end

begin "b. no change: one request, no package fetched"
hide a.hpkg b.hpkg c.hpkg
p=$(pkg_gets) n=$(all_gets); sync
check [ $rc = 0 ]
check [ "$(pkg_gets)" = "$p" ]
check [ "$(all_gets)" = $((n + 1)) ]
unhide a.hpkg b.hpkg c.hpkg
end

begin "c. one new package: only it is fetched"
mkpkg d.hpkg; publish; hide a.hpkg b.hpkg c.hpkg
p=$(pkg_gets); sync
check [ $rc = 0 ]
check [ "$(pkg_gets)" = $((p + 1)) ]
check same packages/d.hpkg
check same repo.sha256
unhide a.hpkg b.hpkg c.hpkg
end

begin "d. name reused with other bytes is replaced"
mkpkg b.hpkg; publish
sync
check [ $rc = 0 ]
check same packages/b.hpkg
check [ "$(sha "$dest/packages/b.hpkg")" = "$(awk '$2 == "b.hpkg" { print $1 }' "$plat/manifest")" ]
end

begin "e. corrupt download is discarded, index untouched, next run completes"
mkpkg e.hpkg; publish; cp "$plat/packages/e.hpkg" "$aside/e.good"; mkpkg e.hpkg
before=$(snap); sync
check [ $rc = 1 ]
check [ "$(snap)" = "$before" ]
check [ ! -e "$dest/packages/e.hpkg" ]
mv "$aside/e.good" "$plat/packages/e.hpkg"; sync
check [ $rc = 0 ]
check same packages/e.hpkg
check same repo.sha256
end

begin "f. 404 on a listed package leaves the index untouched"
mkpkg f.hpkg; publish; hide f.hpkg
before=$(snap); sync
check [ $rc = 1 ]
check [ "$(snap)" = "$before" ]
unhide f.hpkg; sync
check [ $rc = 0 ]
check same repo.sha256
end

begin "g. manifest header not matching repo.sha256 is refused"
publish; echo other | sha /dev/stdin > "$plat/repo.sha256"
before=$(snap); sync
check [ $rc = 1 ]
check [ "$(snap)" = "$before" ]
end

begin "h. path names in the manifest are refused"
# Each bad name is also served upstream, so only the name check stops the run.
head -c 500 /dev/urandom > "$plat/evil.hpkg"; cp "$plat/evil.hpkg" "$up/evil.hpkg"; cp "$plat/evil.hpkg" "$plat/packages/.tmp-a.hpkg"
for bad in ../evil.hpkg /etc/x.hpkg .tmp-a.hpkg; do
  publish; echo "$(sha "$plat/evil.hpkg")  $bad" >> "$plat/manifest"
  before=$(snap); sync
  check [ $rc = 1 ]
  check [ "$(snap)" = "$before" ]
done
check [ ! -e "$dest/evil.hpkg" ]
check [ ! -e "$work/evil.hpkg" ]
check [ ! -e /etc/x.hpkg ]
rm "$plat/evil.hpkg" "$up/evil.hpkg" "$plat/packages/.tmp-a.hpkg"
end

begin "i. dropped package is deleted after a good run, never after a failed one or while young"
touch -t 200001010000 "$dest"/packages/*.hpkg; touch "$dest/packages/b.hpkg"
: > "$dest/packages/.tmp-stale.hpkg"; touch -t 200001010000 "$dest/packages/.tmp-stale.hpkg"
mv "$plat/packages/a.hpkg" "$plat/packages/b.hpkg" "$aside/"; mkpkg g.hpkg; publish; hide g.hpkg
env_extra="KEEP_MANIFESTS=1 KEEP_DAYS=0" sync
check [ $rc = 1 ]
check [ -e "$dest/packages/a.hpkg" ]
unhide g.hpkg
env_extra="KEEP_MANIFESTS=1 KEEP_DAYS=0" sync
check [ $rc = 0 ]
check [ ! -e "$dest/packages/a.hpkg" ]
check [ ! -e "$dest/packages/.tmp-stale.hpkg" ]
check [ -e "$dest/packages/b.hpkg" ]
for f in c d e f g; do check same "packages/$f.hpkg"; done
check [ "$(ls "$dest/manifests")" = "$(cat "$plat/repo.sha256")" ]
end

begin "j. upstream without repo.sha256: exit 0, mirror untouched"
mv "$plat/repo.sha256" "$aside/"
before=$(snap); sync
check [ $rc = 0 ]
check [ "$(snap)" = "$before" ]
mv "$aside/repo.sha256" "$plat/"
end

begin "k. lock held: exit 0, nothing done; bad usage: exit 2"
publish; mkdir "$dest/.lock"
before=$(snap); sync
check [ $rc = 0 ]
check [ "$(snap)" = "$before" ]
rmdir "$dest/.lock"
"${MIRROR_SH:-sh}" "$script" 2> /dev/null; check [ $? = 2 ]
KEEP_DAYS=x "${MIRROR_SH:-sh}" "$script" a b c 2> /dev/null; check [ $? = 2 ]
LOCK_HOURS=1h "${MIRROR_SH:-sh}" "$script" a b c 2> /dev/null; check [ $? = 2 ]
end

begin "l. a stale lock is broken and the run completes"
mkdir "$dest/.lock"; touch -t 200001010000 "$dest/.lock"; publish
: > "$work/sync.err"; sync
check [ $rc = 0 ]
check same repo.sha256
check [ ! -e "$dest/.lock" ]
check grep -q 'breaking a lock' "$work/sync.err"
end

begin "m. a complete leftover .tmp is used without a download"
mkpkg h.hpkg; publish; cp "$plat/packages/h.hpkg" "$dest/packages/.tmp-h.hpkg"; hide h.hpkg
p=$(pkg_gets); sync
check [ $rc = 0 ]
check [ "$(pkg_gets)" = "$p" ]
check cmp -s "$aside/h.hpkg" "$dest/packages/h.hpkg"
check [ ! -e "$dest/packages/.tmp-h.hpkg" ]
unhide h.hpkg
end

begin "n. a partial .tmp whose resume fails is dropped, and the next run starts clean"
# A resume that fails (here a 404; from the app it could be a 416) must not leave the partial behind.
mkpkg i.hpkg; publish; head -c 50 "$plat/packages/i.hpkg" > "$dest/packages/.tmp-i.hpkg"; hide i.hpkg
sync
check [ $rc = 1 ]
check [ ! -e "$dest/packages/.tmp-i.hpkg" ]
check [ "$(cat "$dest/repo.sha256")" != "$(cat "$plat/repo.sha256")" ] # index not moved
unhide i.hpkg; sync
check [ $rc = 0 ]
check same packages/i.hpkg
check same repo.sha256
end

[ $fail = 0 ] || { echo "--- mirror-sync stderr:"; cat "$work/sync.err"; }
exit $fail
