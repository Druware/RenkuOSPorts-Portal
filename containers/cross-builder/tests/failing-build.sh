#!/bin/bash
# Runs in the image: cross-build of a tiny recipe against a repository on localhost, with one thing broken.
# Usage: failing-build.sh <mode>; the modes are the cases below, used by run.sh.
set -uo pipefail
mode=$1 url=http://127.0.0.1:8000
web=/srv/web repo=/srv/web/repo ports=/srv/ports
mkdir -p $repo/packages $ports/a-b/foo

# The repository: one package, libbar.
mkdir /srv/bar && printf '%s\n' "name bar_devel" "version 1-1" "architecture $XB_ARCH" 'summary "x"' 'description "x"' 'packager "x <x@example.org>"' \
	'vendor "x"' 'licenses { "MIT" }' 'copyrights { "x" }' 'provides { bar_devel = 1 }' > /srv/bar/.PackageInfo
package create -q -C /srv/bar "$repo/packages/bar_devel-1-1-$XB_ARCH.hpkg"
printf '%s\n' "name Test" 'vendor "x"' 'summary "x"' "priority 1" "baseurl $url/repo" "identifier tag:example.org,2026:test" "architecture $XB_ARCH" > $repo/repo.info
package_repo create $repo/repo.info $repo/packages/*.hpkg > /dev/null
sha256sum < $repo/repo | cut -c1-64 > $repo/repo.sha256

# The ports tree: a recipe that needs libbar and a source archive, and then fails.
mkdir /srv/foo-1.0 && touch /srv/foo-1.0/x && tar -czf $web/foo.tar.gz -C /srv foo-1.0
sha=$(sha256sum < $web/foo.tar.gz | cut -c1-64) source=$url/foo.tar.gz build='echo building foo; false'
html='<!doctype html><title>RenkuOSPorts</title>'
case $mode in
	recipe) ;;
	source-404) source=$url/gone.tar.gz ;;
	source-down) source=http://127.0.0.1:1/foo.tar.gz ;;
	source-changed) sha=${sha//[0-9]/0} ;;
	killed) build='echo "gcc: fatal error: Killed signal terminated program cc1"; false' ;;
	repo-gone) build="rm $repo/repo.sha256; false" ;;
	repo-down) url=http://127.0.0.1:1 ;;
	repo-html) echo "$html" > $repo/repo.sha256 ;;
	index-html) echo "$html" > $repo/repo ;;
	index-damaged) echo >> $repo/repo ;;
	package-404) rm $repo/packages/* ;;
	package-html) for p in "$repo"/packages/*; do echo "$html" > "$p"; done ;;
	package-damaged) for p in "$repo"/packages/*; do echo >> "$p"; done ;;
	*) echo "unknown mode $mode" >&2; exit 99 ;;
esac
cat > $ports/a-b/foo/foo-1.0.recipe <<-EOF
	SUMMARY="A test recipe"
	DESCRIPTION="Test."
	HOMEPAGE="http://example.org"
	COPYRIGHT="2026 x"
	LICENSE="MIT"
	REVISION="1"
	SOURCE_URI="$source"
	CHECKSUM_SHA256="$sha"
	ARCHITECTURES="all"
	PROVIDES="foo = \$portVersion"
	REQUIRES="haiku"
	BUILD_REQUIRES="haiku_devel
		bar_devel"
	BUILD_PREREQUIRES="cmd:gcc"
	BUILD() { $build; }
	INSTALL() { true; }
EOF
echo RecipeFormatVersion=1 > $ports/FormatVersions
git -C $ports init -q -b main && git -C $ports add . && git -C $ports -c user.name=x -c user.email=x@example.org commit -qm x

python3 -m http.server -b 127.0.0.1 -d $web 8000 > /dev/null 2>&1 &
until curl -fs -o /dev/null http://127.0.0.1:8000/; do sleep 0.1; done
RENKUPORTS_PORTS_URL=$ports RENKUPORTS_REPO_URL=$url/repo exec cross-build foo 1.0 /out
