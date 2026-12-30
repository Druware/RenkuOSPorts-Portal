#!/bin/bash
# Runs in the image: writes one small package per case of the check-packages tests in run.sh. Usage: make-fixtures.sh <dir>
set -euo pipefail
out=$1
mkdir -p "$out"
export XB_WORKDIR=/work/x
cd "$(mktemp -d)"
other=x86_64; [ "$XB_ARCH" = x86_64 ] && other=arm64
echo 'int x;' > x.c

# fixture <name> [<architecture>]: packages ./root, then empties it
fixture() {
	printf '%s\n' "name x" "version 1-1" "architecture ${2:-$XB_ARCH}" 'summary "x"' 'description "x"' 'packager "x <x@example.org>"' \
		'vendor "x"' 'licenses { "MIT" }' 'copyrights { "x" }' 'provides { x = 1 }' > root/.PackageInfo
	package create -q -C root "$out/$1.hpkg"
	fresh
}
fresh() { rm -rf root; mkdir -p root/lib root/develop/lib; }
cc() { "/tools/cross-tools-$XB_ARCH/bin/gcc" -shared -nostdlib -o root/lib/libx.so x.c "$@"; }
# An ELF header for the other target's machine.
foreign() { python3 -c 'import sys; sys.stdout.buffer.write(b"\x7fELF\2\1\1" + bytes(9) + bytes([1, 0, int(sys.argv[1]), 0]) + bytes(44))' \
	"$([ "$other" = arm64 ] && echo 183 || echo 62)"; }
fresh

cc; echo 'libdir=/packages/x-1-1/.self/develop/lib' > root/develop/lib/x.pc; fixture clean
foreign > root/lib/libx.so; fixture wrong-machine
foreign > x.o; ar rc root/lib/libx.a x.o; fixture wrong-machine-in-static-library
cp /bin/true root/lib/x; fixture host-program
/opt/shims/build-cc -c x.c -o x.o; ar rc root/lib/libx.a x.o; fixture host-static-library
fixture wrong-architecture "$other"
echo 'libdir=/work/a/b/lib' > root/develop/lib/x.pc; fixture work-path-in-pc
echo "set(CC /tools/cross-tools-$XB_ARCH/bin/gcc)" > root/develop/lib/x.cmake; fixture tools-path-in-cmake
cc -Wl,-rpath,/work/a/b/lib; fixture work-path-in-rpath
