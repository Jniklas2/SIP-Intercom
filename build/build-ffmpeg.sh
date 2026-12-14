#!/usr/bin/env bash
# Baut eine minimale FFmpeg-Version (LGPL, nur Video-Decoder) als Windows-x64-DLLs.
# Läuft unter Linux (Ubuntu) mit mingw-w64 und nasm:
#   sudo apt-get install -y mingw-w64 nasm
#   build/build-ffmpeg.sh <Ausgabeordner>
# Die Version muss zu FFmpeg.AutoGen in SIPSorceryMedia.FFmpeg passen (8.1 -> avcodec-62.dll usw.).
set -euo pipefail

FFMPEG_TAG="${FFMPEG_TAG:-n8.1.4}"
OUT="$(realpath -m "${1:-ffmpeg-win64}")"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$FFMPEG_TAG" https://github.com/FFmpeg/FFmpeg.git "$WORK/src"
cd "$WORK/src"

# Nur was SIPSorceryMedia.FFmpeg zum Anzeigen braucht: Decoder für die angebotenen Video-Codecs
# und swscale zum Umrechnen in BGR. avformat/avdevice/avfilter/swresample werden leer mitgebaut,
# weil FFmpegInit avdevice_register_all aufruft.
./configure \
  --prefix="$WORK/install" \
  --target-os=mingw32 --arch=x86_64 --cross-prefix=x86_64-w64-mingw32- \
  --enable-shared --disable-static \
  --disable-programs --disable-doc --disable-debug \
  --disable-everything --disable-autodetect --disable-network --disable-pthreads --enable-w32threads \
  --enable-decoder=h264,hevc,vp8,vp9 \
  --enable-parser=h264,hevc,vp8,vp9 \
  --enable-small --enable-x86asm \
  --extra-ldflags="-static-libgcc -static" \
  > "$WORK/configure.log" || { tail -50 "$WORK/configure.log"; exit 1; }

make -j"$(nproc)" > "$WORK/make.log" 2>&1 || { tail -50 "$WORK/make.log"; exit 1; }
make install > /dev/null

mkdir -p "$OUT"
cp "$WORK"/install/bin/*.dll "$OUT/"
x86_64-w64-mingw32-strip --strip-unneeded "$OUT"/*.dll
cp LICENSE.md "$OUT/LICENSE-FFmpeg.md"
cp COPYING.LGPLv2.1 "$OUT/COPYING.LGPLv2.1"
echo "FFmpeg $FFMPEG_TAG gebaut:"
ls -l "$OUT"
