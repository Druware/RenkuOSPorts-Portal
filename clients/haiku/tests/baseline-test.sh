#!/usr/bin/env bash
# Tests the worker's pinned release check on RenkuOS/Haiku: the real worker against the macOS client's stub server, with
# fake pkgman and haikuporter commands, and lock files made from a few of this machine's packages. Needs haiku_devel, gcc,
# git and python3. It changes nothing outside a temporary directory and takes about a minute.
# Usage: clients/haiku/tests/baseline-test.sh
set -uo pipefail
export LC_ALL=C
here=$(cd "$(dirname "$0")" && pwd)
stub=$here/../../macos/Tests/e2e/stub_server.py
work=$(mktemp -d)
srv=
trap '[ -n "$srv" ] && { kill "$srv"; wait "$srv"; } 2> /dev/null; rm -rf "$work"' EXIT

headers=$(findpaths -e B_FIND_PATH_HEADERS_DIRECTORY private/netservices)
shared=$(findpaths -e B_FIND_PATH_HEADERS_DIRECTORY private/shared)
g++ -std=c++20 -Wall -I"${headers%%$'\n'*}" -I"${shared%%$'\n'*}" -o "$work/worker_run" "$here/WorkerRun.cpp" \
  "$here"/../{Worker,Baseline,ApiClient,Settings}.cpp -lbe -lbnetapi -lnetservices -lshared || exit 1

mkdir "$work/bin"
export FAKE=$work PATH=$work/bin:$PATH
cat > "$work/bin/pkgman" <<'END'
#!/bin/sh
echo "$*" >> "$FAKE/pkgman.log"
[ "$1" = "${FAIL_PKGMAN:-}" ] && exit 1
if [ "$1" = install ]; then
  # Like the real one: the plan and the question; -y or "yes" (also at EOF) applies it.
  shift; yes=; [ "$1" = -y ] && { yes=1; shift; }
  cat "$FAKE/plan"
  grep -q "will be made" "$FAKE/plan" || exit 0
  printf 'Continue? [yes/no] (yes) : '
  [ -n "$yes" ] || { read -r answer || answer=yes; [ "$answer" != no ] || exit 1; }
  echo yes; echo "$1" >> "$FAKE/installed"
  echo "Validating checksum for https://example.invalid/packages/$1.hpkg...done."
  exit 0
fi
[ "$1" = list-repos ] || exit 0
printf '        Ours\n\t\tbase-url:  %s/repo/arm64\n\t\tpriority:  1\n' "$(cat "$FAKE/url")"
[ -z "${EXTRA_REPO:-}" ] || printf ' [User] Haiku\n\t\tbase-url:  https://example.invalid/haiku/\n\t\tpriority:  1\n'
END
cat > "$work/bin/haikuporter" <<'END'
#!/bin/sh
case " $* " in *" -c "*) exit 0 ;; esac
if [ -s "$FAKE/plan" ]; then # --get-dependencies, as DependencyResolver.py does it
  pkgman install -y 'groff>=1.2' > "$FAKE/out" 2> "$FAKE/err" || { echo "failed to install package for groff"; cat "$FAKE/err"; exit 1; }
fi
echo built >> "$FAKE/built"
mkdir -p "$FAKE/tree/packages"; echo hpkg > "$FAKE/tree/packages/libfoo-1.2-1-arm64.hpkg"
# As if a package had been replaced: the lock file no longer matches.
[ -z "${CHANGE_SYSTEM:-}" ] || sed -i 's/^[0-9a-f]\{8\}/00000000/' "$FAKE/tree/renkuos/baseline/arm64.sha256"
END
chmod +x "$work"/bin/*

# The ports repository; the stub's portsRepo URL is redirected to it.
origin=$work/origin lock=$work/origin/renkuos/baseline/arm64.sha256
mkdir -p "$origin/renkuos/baseline" "$origin/dev-libs/libfoo"
echo recipe > "$origin/dev-libs/libfoo/libfoo-1.2.recipe"
git -C "$origin" init -q -b main
export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0="url.file://$origin.insteadOf" GIT_CONFIG_VALUE_0=https://example.invalid/ports.git
: > "$work/plan"
good_lock() {
  printf '# release build1\n# commit abc\n# platform arm64\n'
  (cd /boot/system/packages && sha256sum haiku-*.hpkg haiku_devel-*.hpkg zlib-*.hpkg)
}

plan() { printf 'The following changes will be made:\n  in system:\n'; printf '    %s\n' "$@"; }

run() { # [VAR=value...]: one worker run on the origin as it is now, with haikuporter installing what $work/plan says
  rm -rf "$work/installed" "$work/tree/packages" "$work/built" "$work/port" "$work/events" "$work/pkgman.log"; : > "$work/events"
  git -C "$origin" add -A
  git -C "$origin" -c user.name=t -c user.email=t@t commit -q --allow-empty -m x
  python3 "$stub" "$work/port" "$work/events" &
  srv=$!
  for _ in $(seq 100); do [ -s "$work/port" ] && break; sleep 0.1; done
  echo "http://127.0.0.1:$(cat "$work/port")" > "$work/url"
  env "$@" "$work/worker_run" "$(cat "$work/url")/" "$work/tree" haikuporter "$work/w" > "$work/log" 2>&1
  rc=$?
  : > "$work/plan"
  kill "$srv"; wait "$srv" 2> /dev/null; srv=
}
calls() { grep -c "jobs/$1\"" "$work/events"; }

fail=0 ok=
check() { "$@" || { echo "    not true: $*"; ok=0; }; }
begin() { name=$1; ok=1; }
end() { if [ $ok = 1 ]; then echo "PASS $name"; else echo "FAIL $name"; fail=1; cat "$work/log" "$work/events"; fi; }
built() { # the job was built and completed, and the client went on polling
  check [ $rc = 0 ]
  check [ -e "$work/built" ]
  check [ "$(calls 42/packages)" = 1 ]
  check [ "$(calls 42/complete)" = 1 ]
  check [ "$(calls next)" -ge 2 ]
}
install_refused() { # <reason>: nothing installed, the job failed with that reason, and the client went on polling
  check [ $rc = 0 ]
  check [ ! -e "$work/built" ]
  check [ ! -e "$work/installed" ]
  check [ "$(calls 42/fail)" = 1 ]
  check [ "$(calls 42/release)" = 0 ]
  check [ "$(calls next)" -ge 2 ]
  check grep -q "\"summary\": \"build command exited with code 1; $1\"" "$work/events"
  check grep -q "^$1$" "$work/w/job-42/build.log" # from pkgman's stderr, through HaikuPorter
}
given_back() { # <reason>: not built, released once with that reason, and never asked for another job
  check [ $rc = 0 ]
  check [ ! -e "$work/built" ]
  check [ "$(calls 42/release)" = 1 ]
  check [ "$(calls 42/fail)" = 0 ]
  check [ "$(calls next)" = 1 ]
  check grep -q "\"reason\": \"[^\"]*$1" "$work/events"
  check grep -q " paused$" "$work/log"
}

begin "a. no lock file: builds as before"
run EXTRA_REPO=1
built
check grep -q "no baseline is pinned for arm64" "$work/log"
end

good_lock > "$lock"
begin "b. matching lock: builds, logs the baseline"
run
built
check grep -q "baseline: release build1, commit abc" "$work/log"
end

begin "c. another package repository"
run EXTRA_REPO=1
given_back "other package repositories.*: Haiku\."
end

begin "d. pkgman cannot list the repositories"
run FAIL_PKGMAN=list-repos
given_back "pkgman list-repos failed"
end

begin "e. pkgman refresh fails: only a warning"
run FAIL_PKGMAN=refresh
built
check grep -q "warning: pkgman refresh Ours failed" "$work/log"
end

begin "f. a dependency that adds packages is installed, with pkgman's output unchanged"
plan "install package groff-1.23.0-2 from repository Ours" "upgrade package tree-1-1 to 2-1 from local file" > "$work/plan"
{ cat "$work/plan"; echo "Continue? [yes/no] (yes) : yes"
  echo "Validating checksum for https://example.invalid/packages/groff>=1.2.hpkg...done."; } > "$work/expected"
run
built
check [ "$(cat "$work/installed")" = "groff>=1.2" ]
check cmp "$work/expected" "$work/out"
check [ ! -s "$work/err" ]
end

begin "g. a dependency already installed"
echo "Nothing to do." > "$work/plan"
run
built
end

begin "h. a dependency that would change pinned packages is refused"
plan "install package groff-1.23.0-2 from repository Ours" "upgrade package zlib-1.3.2-1 to 1.4-1 from repository Ours" \
  "reinstall package haiku_devel-r1-1 from repository Ours" "uninstall package haiku-r1-1" > "$work/plan"
run
install_refused "groff>=1.2 would change pinned system packages: zlib 1.3.2-1 to 1.4-1, reinstall haiku_devel r1-1, uninstall haiku r1-1; rebuild it on the baseline"
end

begin "i. a plan that cannot be read is refused"
for line in "replace package groff-1.23.0-2 with something" ""; do
  plan "install package groff-1.23.0-2 from repository Ours" "$line" > "$work/plan"
  run
  install_refused "cannot tell whether installing groff>=1.2 would change pinned system packages; not installing it"
done
echo "Encountered problems:" > "$work/plan"
run
install_refused "cannot tell whether installing groff>=1.2 would change pinned system packages; not installing it"
end

begin "j. system packages change during the build: failed, nothing uploaded or kept, paused"
run CHANGE_SYSTEM=1
check [ $rc = 0 ]
check [ -e "$work/built" ]
check [ "$(calls 42/packages)" = 0 ]
check [ "$(calls 42/release)" = 0 ]
check [ "$(calls 42/fail)" = 1 ]
check [ "$(calls next)" = 1 ]
check grep -q '"summary": "system packages changed during the build: .*haiku_devel' "$work/events"
check [ ! -e "$work/tree/packages/libfoo-1.2-1-arm64.hpkg" ]
end

begin "k. missing package"
{ good_lock; echo "$(printf 'x' | sha256sum | cut -c -64)  nosuch-1.0-1-arm64.hpkg"; } > "$lock"
run
given_back "pinned release build1: missing or different in /boot/system/packages: nosuch-1.0-1-arm64.hpkg\."
end

begin "l. wrong hash"
good_lock | sed '/  zlib-/s/^.\{8\}/00000000/' > "$lock"
run
given_back "missing or different in /boot/system/packages: zlib-[^,]*\.hpkg\."
end

begin "m. right packages, another kernel running"
# A comment sha256sum skips but the client reads as the haiku package, since the real one must match the running kernel.
{ echo "#  haiku-r1~beta6_hrev60072_9999-1-arm64.hpkg"; good_lock; } > "$lock"
run
given_back "running kernel is $(uname -v | cut -d ' ' -f 1), the pinned release build1 has hrev60072+9999"
end
exit $fail
