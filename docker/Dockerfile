# CeGCC (arm-mingw32ce) 0.59.1 のビルド環境。
# 配布されているのは 2009 年ごろの i386 Linux 向けバイナリなので、i386 のイメージで動かす。
FROM i386/debian:bookworm-slim

RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl bzip2 make file \
 && rm -rf /var/lib/apt/lists/*

# cc1 は libgmp.so.3 と libmpfr.so.1 (2009 年ごろの版) にリンクされている。
# いまの Debian には無いので、lenny/squeeze のパッケージを archive.debian.org から取って展開する。
ARG DEB_ARCHIVE=https://archive.debian.org/debian/pool/main
RUN cd /tmp \
 && curl -fL --retry 3 -O "$DEB_ARCHIVE/g/gmp/libgmp3c2_4.3.2+dfsg-1_i386.deb" \
 && curl -fL --retry 3 -O "$DEB_ARCHIVE/m/mpfr/libmpfr1ldbl_2.3.1.dfsg.1-2_i386.deb" \
 && for d in *.deb; do dpkg-deb -x "$d" /; done \
 && rm -f *.deb \
 && ldconfig \
 && ldconfig -p | grep -E 'libgmp.so.3|libmpfr.so.1'

ARG CEGCC_URL=https://downloads.sourceforge.net/project/cegcc/cegcc/0.59.1/mingw32ce-0.59.1.tar.bz2
RUN curl -fL --retry 3 -o /tmp/mingw32ce.tar.bz2 "$CEGCC_URL" \
 && tar -xjf /tmp/mingw32ce.tar.bz2 -C / \
 && rm /tmp/mingw32ce.tar.bz2 \
 && test -x /opt/mingw32ce/bin/arm-mingw32ce-gcc

ENV PATH=/opt/mingw32ce/bin:$PATH
WORKDIR /work
CMD ["make"]
