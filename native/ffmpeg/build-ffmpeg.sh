#!/usr/bin/env bash
# Builds the small, audio-only, LGPL ffmpeg.exe TeleSimple uses to play voice messages inline
# (Ogg/Opus from Telegram and WhatsApp, AMR, AAC, MP3, FLAC, Vorbis ... decoded to WAV).
#
# Run from an MSYS2 UCRT64 shell (needs mingw-w64-ucrt-x86_64-gcc and make):
#   bash native/ffmpeg/build-ffmpeg.sh
# Output: native/ffmpeg/bin/ffmpeg.exe (static, no DLLs). Both src/ and bin/ are git-ignored.
set -euo pipefail

VERSION=8.1.1
URL="https://ffmpeg.org/releases/ffmpeg-${VERSION}.tar.xz"
SHA256_FILE="$(dirname "$0")/ffmpeg-${VERSION}.sha256"

HERE="$(cd "$(dirname "$0")" && pwd)"
SRC="$HERE/src"
OUT="$HERE/bin"
mkdir -p "$SRC" "$OUT"

TARBALL="$SRC/ffmpeg-${VERSION}.tar.xz"
if [ ! -f "$TARBALL" ]; then
  curl -fL --retry 3 -o "$TARBALL.part" "$URL"
  mv "$TARBALL.part" "$TARBALL"
fi
# Pinned hash: the build refuses a tarball that isn't the one this script was written for.
if [ -f "$SHA256_FILE" ]; then
  (cd "$SRC" && echo "$(cat "$SHA256_FILE")  ffmpeg-${VERSION}.tar.xz" | sha256sum -c -)
else
  sha256sum "$TARBALL" | cut -d' ' -f1 > "$SHA256_FILE"
  echo "Recorded the tarball hash in $SHA256_FILE (commit it)."
fi

BUILD="$SRC/ffmpeg-${VERSION}"
[ -d "$BUILD" ] || tar -xf "$TARBALL" -C "$SRC"
cd "$BUILD"

# Audio decoding only: demux, decode, resample, write 16-bit WAV. LGPL (no --enable-gpl/nonfree),
# no network, no hardware/autodetected libraries, so the binary depends on nothing but Windows.
./configure \
  --prefix="$BUILD/install" \
  --target-os=mingw32 --arch=x86_64 \
  --disable-everything --disable-autodetect --disable-network --disable-doc --disable-debug \
  --disable-x86asm --enable-small --disable-shared --enable-static \
  --disable-ffplay --disable-ffprobe --enable-ffmpeg \
  --disable-avdevice --disable-swscale \
  --enable-avformat --enable-avcodec --enable-swresample --enable-avfilter \
  --enable-protocol=file,pipe \
  --enable-demuxer=ogg,matroska,mov,mp3,aac,amr,wav,flac,caf,w64 \
  --enable-decoder=opus,vorbis,aac,aac_latm,mp3,mp3float,mp2,amrnb,amrwb,flac,alac,pcm_s16le,pcm_s24le,pcm_f32le,pcm_mulaw,pcm_alaw \
  --enable-parser=opus,vorbis,aac,aac_latm,mpegaudio,flac,amr \
  --enable-encoder=pcm_s16le --enable-muxer=wav \
  --enable-filter=aresample,aformat,anull,atrim \
  --extra-cflags="-O2" --extra-ldflags="-static -s"

make -j"$(nproc)"
cp ffmpeg.exe "$OUT/ffmpeg.exe"
cp COPYING.LGPLv2.1 "$OUT/FFMPEG-COPYING.LGPLv2.1.txt"
echo "Built $OUT/ffmpeg.exe ($(du -h "$OUT/ffmpeg.exe" | cut -f1))"
