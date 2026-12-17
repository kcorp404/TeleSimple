#!/usr/bin/env bash
# LGPL FFmpeg + BSD Opus, built from verified source. No GPL/nonfree components.
set -euo pipefail
cd "$(dirname "$0")/../.."
root="$PWD/artifacts/macos/ffmpeg"
mkdir -p "$root"
if [[ -x "$root/bin/ffmpeg" ]]; then exit 0; fi
curl -fL --retry 3 https://downloads.xiph.org/releases/opus/opus-1.5.2.tar.gz -o "$root/opus.tar.gz"
echo "65c1d2f78b9f2fb20082c38cbe47c951ad5839345876e46941612ee87f9a7ce1  $root/opus.tar.gz" | shasum -a 256 -c -
tar -xf "$root/opus.tar.gz" -C "$root"
cmake -S "$root/opus-1.5.2" -B "$root/opus-build" -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="$root/install" -DBUILD_SHARED_LIBS=OFF -DOPUS_BUILD_TESTING=OFF -DOPUS_BUILD_PROGRAMS=OFF
cmake --build "$root/opus-build" --parallel 3
cmake --install "$root/opus-build"
curl -fL --retry 3 https://ffmpeg.org/releases/ffmpeg-8.1.1.tar.xz -o "$root/ffmpeg.tar.xz"
echo "$(cat native/ffmpeg/ffmpeg-8.1.1.sha256)  $root/ffmpeg.tar.xz" | shasum -a 256 -c -
tar -xf "$root/ffmpeg.tar.xz" -C "$root"
cd "$root/ffmpeg-8.1.1"
PKG_CONFIG_PATH="$root/install/lib/pkgconfig" ./configure --prefix="$root/install" \
  --disable-everything --disable-autodetect --disable-network --disable-doc --disable-debug \
  --enable-small --disable-shared --enable-static --disable-ffplay --disable-ffprobe \
  --enable-ffmpeg --enable-libopus --enable-videotoolbox --enable-audiotoolbox \
  --enable-protocol=file,pipe --enable-swscale --enable-swresample --enable-avfilter \
  --enable-demuxer=ogg,matroska,mov,mp3,aac,amr,wav,flac,caf,w64,gif,image2 \
  --enable-decoder=opus,vorbis,aac,aac_latm,mp3,mp3float,mp2,amrnb,amrwb,flac,alac,pcm_s16le,pcm_s24le,pcm_f32le,pcm_mulaw,pcm_alaw,h264,hevc,vp8,vp9,av1,gif,png,webp,mjpeg \
  --enable-parser=opus,vorbis,aac,aac_latm,mpegaudio,flac,amr,h264,hevc,vp8,vp9,av1,png \
  --enable-encoder=pcm_s16le,libopus,h264_videotoolbox,aac --enable-muxer=wav,ogg,mov,mp4 \
  --enable-filter=aresample,aformat,anull,atrim,scale,format,null,fps \
  --extra-cflags="-O2 -I$root/install/include" --extra-ldflags="-L$root/install/lib"
make -j3
mkdir -p "$root/bin"
cp ffmpeg "$root/bin/ffmpeg"
cp COPYING.LGPLv2.1 "$root/bin/FFmpeg-LICENSE.txt"
cp "$root/opus-1.5.2/COPYING" "$root/bin/Opus-LICENSE.txt"
