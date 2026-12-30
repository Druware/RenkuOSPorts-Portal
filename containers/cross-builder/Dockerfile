# RenkuPorts cross builder: cross-compiles one port into .hpkg files from Linux, without a guest. One image per target:
#   docker build --build-arg ARCH=arm64 --build-context base=<snapshot>/arm64 -t renkuports-cross-builder:arm64 containers/cross-builder
# The "base" context is a release snapshot: packages/*.hpkg and <arch>.sha256. See README.md.
ARG ARCH
ARG TOOLCHAIN=renkuos-cross-compiler:${ARCH}-clang19

# --- the Haiku host tools the toolchain image lacks (mimeset, rc, xres, ...), built from the snapshot's own source ---
FROM ${TOOLCHAIN} AS tools
ARG ARCH
ARG SOURCE_URL=https://github.com/RenkuOS/Source.git
# The commit of release build00134. Bump it together with the snapshot.
ARG SOURCE_COMMIT=680483f4f6714497240e7b79d3285cb04ee87267
# With setfattr the source's configure lets mimeset and package exchange file types through extended attributes that refer to files in
# generated/attributes, instead of finding those files by inode number, which gets reused.
RUN apt-get update && apt-get install -y --no-install-recommends attr && rm -rf /var/lib/apt/lists/*
RUN git init -q /opt/haiku && cd /opt/haiku && git fetch -q --depth 1 "$SOURCE_URL" "$SOURCE_COMMIT" && git checkout -q FETCH_HEAD \
    && mkdir generated && cd generated && ../configure --cross-tools-prefix "$(echo /tools/cross-tools-$ARCH/bin/*-gcc | sed 's/gcc$//')" \
    && for t in package package_repo mimeset rc xres resattr addattr collectcatkeys linkcatkeys; do HAIKU_REVISION=hrev0 jam -q -j4 "<build>$t" || exit 1; done \
    && mkdir -p /opt/host-tools/bin /opt/host-tools/lib && cp objects/linux/lib/*.so /opt/host-tools/lib/ \
    && for t in package package_repo mimeset rc xres resattr addattr collectcatkeys linkcatkeys; do \
        cp "$(find objects/linux -type f -name $t -perm -100 | head -1)" /opt/host-tools/bin/ || exit 1; done

# --- the builder ---
# The same base image as containers/builder; bump the digest by a deliberate commit only.
FROM debian:trixie-slim@sha256:a72b4433de1cf7d6bae0c4cee74d0547f58601a643b3375f070c51600d63b6b2
ARG ARCH
RUN apt-get update && apt-get install -y --no-install-recommends \
        autoconf autopoint automake bison bzip2 ca-certificates cmake cpio curl file flex g++ gawk gettext git gperf groff help2man \
        intltool itstool libtool m4 make meson nasm ninja-build patch perl pkgconf python3 texinfo unzip wget xsltproc xz-utils zip zstd \
    && rm -rf /var/lib/apt/lists/*

ARG HAIKUPORTER_COMMIT=c078118f1b5d155954bd0f66d0695d4a5848be67
COPY haikuporter.patch /tmp/
RUN git init -q /tmp/hp && cd /tmp/hp && git fetch -q --depth 1 https://github.com/haikuports/haikuporter "$HAIKUPORTER_COMMIT" \
    && git checkout -q FETCH_HEAD && git apply /tmp/haikuporter.patch \
    && mv HaikuPorter /usr/lib/python3/dist-packages/ && install -m 755 haikuporter.py /usr/local/bin/haikuporter && rm -rf /tmp/hp /tmp/haikuporter.patch

COPY --from=tools /tools/cross-tools-${ARCH} /tools/cross-tools-${ARCH}
COPY --from=tools /opt/host-tools/bin/ /usr/local/bin/
COPY --from=tools /opt/host-tools/lib/ /usr/local/lib/
# package(1) looks the system licenses up in the source tree it was built from.
COPY --from=tools /opt/haiku/data/system/data/licenses /opt/haiku/data/system/data/licenses
RUN mkdir -p /opt/haiku/generated/attributes

COPY --from=base . /opt/base/
COPY entrypoint/ /usr/local/bin/
COPY shims/ /opt/shims/
COPY config/ /etc/cross-builder/
RUN ln -s /opt/shims/pkgman /opt/shims/catattr /usr/local/bin/ && ldconfig && verify-base /opt/base "$ARCH" && prepare-image "$ARCH"

ENV XB_ARCH=${ARCH}
ENTRYPOINT ["/usr/local/bin/cross-build"]
