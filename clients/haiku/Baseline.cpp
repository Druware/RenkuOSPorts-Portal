/*
 * Parsing for the pinned release ("baseline") check: the lock file, sha256sum's output and pkgman's repository list.
 * MIT License.
 */
#include "Builder.h"

#include <string.h>


/**
 * The pkgman that HaikuPorter finds first in PATH when a release is pinned. `install` first runs the real one without
 * -y and declines, reads what it would change, and refuses if that touches a package of the lock file, or if it
 * cannot tell; otherwise the real command runs unchanged. Refusals go to stderr, which HaikuPorter reports, and to
 * RENKUPORTS_REFUSED. The plan's wording is from RenkuOS src/bin/pkgman/PackageManager.cpp (_PrintResult).
 */
const char* const kPkgmanGuard = R"GUARD(#!/bin/bash
# Written by RenkuPorts Builder for each build: keeps pkgman install from changing the pinned release's packages.
PATH=$RENKUPORTS_PATH
[ "$1" = install ] || exec pkgman "$@"

refuse() {
	echo "$1" | tee -a "$RENKUPORTS_REFUSED" >&2
	[ -z "$2" ] || echo "$2" >&2
	exit 1
}

args=() specs=
for arg in "${@:2}"; do
	case $arg in
		-y) ;;
		-*) refuse "pkgman install $arg is not supported with a pinned release" ;;
		*) args+=("$arg"); specs+="${specs:+ }$arg" ;;
	esac
done

# "no" declines and "q" leaves a solver problem. Never EOF: there pkgman takes the default, which is yes.
output=$(yes $'no\nq' 2> /dev/null | timeout --foreground -k 5 300 pkgman install "${args[@]}" 2>&1 | head -c 1000000)
changes=$(awk '
	NR == FNR { if ($0 !~ /^#/) { sub(/-.*/, "", $2); pinned[$2] = 1 } next }
	$0 == "The following changes will be made:" { plan = 1; next }
	!plan { if ($0 == "Nothing to do.") nothing = 1; next }
	/^Continue\? \[yes\/no\]/ { complete = 1; exit }
	$0 == "  in system:" { next }
	/^    (install|reinstall|upgrade) package [^ ]+ (to [^ ]+ )?from / || /^    uninstall package [^ ]+$/ {
		count++
		name = version = $3
		sub(/-.*/, "", name)
		sub(/^[^-]*-/, "", version)
		if (name in pinned)
			changes = changes (changes == "" ? "" : ", ") ($1 == "upgrade" ? "" : $1 " ") name " " version \
				($1 == "upgrade" ? " to " $5 : "")
		next
	}
	{ exit }
	END {
		if (!plan && nothing) exit 0
		if (!complete || !count) exit 1
		print changes
	}' "$RENKUPORTS_BASELINE" - <<< "$output") \
	|| refuse "cannot tell whether installing $specs would change pinned system packages; not installing it" "$output"
[ -z "$changes" ] || refuse "$specs would change pinned system packages: $changes; rebuild it on the baseline"
exec pkgman "$@"
)GUARD";


/** The value of the lock file's "# <key> <value>" comment line, or "?". */
BString
BaselineField(const BString& lock, const char* key)
{
	BString prefix = BString("# ") << key << " ";
	BStringList lines;
	lock.Split("\n", true, lines);
	for (int32 i = 0; i < lines.CountStrings(); i++) {
		BString line = lines.StringAt(i);
		if (line.StartsWith(prefix))
			return line.Remove(0, prefix.Length()).Trim();
	}
	return "?";
}


/**
 * The kernel revision as `uname -v` starts with it, from the lock file's haiku package:
 * "haiku-r1~beta6_hrev60072_4825-1-arm64.hpkg" gives "hrev60072+4825". Empty if there is none.
 */
BString
BaselineKernel(const BString& lock)
{
	int32 start = lock.FindFirst("  haiku-");
	if (start >= 0)
		start = lock.FindFirst("_hrev", start);
	int32 end = start >= 0 ? lock.FindFirst("-", start) : -1;
	BString revision;
	if (end > 0) {
		lock.CopyInto(revision, start + 1, end - start - 1);
		revision.ReplaceFirst("_", "+");
	}
	return revision;
}


/** The files `sha256sum -c --quiet` reported as missing or different, as "a, b, c and 4 more"; empty if it named none. */
BString
FailedFiles(const BString& output)
{
	BString names;
	BStringList lines;
	int32 failed = 0;
	output.Split("\n", true, lines);
	for (int32 i = 0; i < lines.CountStrings(); i++) {
		BString line = lines.StringAt(i);
		int32 end = line.FindLast(": FAILED");	// or ": FAILED open or read" for a missing file
		if (end < 0)
			continue;
		if (++failed <= 5)
			names << (failed > 1 ? ", " : "") << line.Truncate(end);
	}
	if (failed > 5)
		names << " and " << failed - 5 << " more";
	return names;
}


/**
 * Splits the repositories in `pkgman list-repos` output into the one with base URL @p url (its name, or empty) and the
 * names of all others. It prints " [User] <name>" or "        <name>", then "\t\tbase-url:  <url>" and more
 * tab-indented lines.
 */
BString
FindRepository(const BString& listing, const BString& url, BStringList& others)
{
	BString ourName;
	BStringList lines;
	listing.Split("\n", true, lines);
	for (int32 i = 0; i < lines.CountStrings(); i++) {
		BString line = lines.StringAt(i);
		if (line.StartsWith("\t\tbase-url:")) {
			BString base = line.Remove(0, strlen("\t\tbase-url:")).Trim();
			while (base.EndsWith("/"))
				base.Truncate(base.Length() - 1);
			if (base == url && !others.IsEmpty()) {
				ourName = others.Last();
				others.Remove(others.CountStrings() - 1);
			}
		} else if (!line.StartsWith("\t")) {
			BString name = line.Trim();
			if (name.StartsWith("[User]"))
				name.Remove(0, strlen("[User]")).Trim();
			others.Add(name);
		}
	}
	return ourName;
}
