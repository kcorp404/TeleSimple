#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
test "$(uname -s)" = Darwin
test "$(uname -m)" = arm64
version=0.10.0-beta.1
out="$PWD/artifacts/macos"
stage="$out/stage"
[[ "$stage" = "$PWD/artifacts/macos/stage" ]] || exit 1
if [[ -d "$stage" ]]; then rm -rf -- "$stage"; fi
app="$stage/TeleSimple.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$app/Contents/Frameworks"
cp macos/.build/release/TeleSimple "$app/Contents/MacOS/"
cp -R macos/.build/release/TeleSimple_TeleSimpleKit.bundle "$app/Contents/Resources/"
ln -s ../Resources/TeleSimple_TeleSimpleKit.bundle "$app/Contents/MacOS/TeleSimple_TeleSimpleKit.bundle"
cp native/desktop-engine/target/release/telesimple-engine "$app/Contents/MacOS/"
cp native/wa-bridge/target/aarch64-apple-darwin/release/telesimple-wa "$app/Contents/MacOS/"
cp "$out/ffmpeg/bin/ffmpeg" "$app/Contents/MacOS/"
cp "$out/native/"*.dylib "$app/Contents/Frameworks/"
cp "$out/native/"*.txt "$out/native/"*.md "$out/ffmpeg/bin/"*.txt "$app/Contents/Resources/"
cp "$out/native/lottie.min.js" "$app/Contents/Resources/"
cp macos/Sources/TeleSimpleKit/Resources/parity.json "$app/Contents/Resources/"
cp build/macos/Info.plist "$app/Contents/Info.plist"
cp LICENSE LICENSE-NOTICE.txt "$app/Contents/Resources/"
ssl="$(brew --prefix openssl@3)"
cp -L "$ssl/lib/libssl.3.dylib" "$ssl/lib/libcrypto.3.dylib" "$app/Contents/Frameworks/"
ssl_license="$(find -L "$ssl" -type f \( -name LICENSE.txt -o -name LICENSE \) -print -quit)"
cp "$ssl_license" "$app/Contents/Resources/OpenSSL-LICENSE.txt"
for lib in "$app/Contents/Frameworks/"*.dylib; do
  while IFS= read -r dep; do
    case "$dep" in
      */libssl.3.dylib) install_name_tool -change "$dep" @loader_path/libssl.3.dylib "$lib";;
      */libcrypto.3.dylib) install_name_tool -change "$dep" @loader_path/libcrypto.3.dylib "$lib";;
    esac
  done < <(otool -L "$lib" | tail -n +2 | awk '{print $1}')
  install_name_tool -id "@rpath/$(basename "$lib")" "$lib"
done
while IFS= read -r dep; do
  case "$dep" in *libntgcalls.dylib) install_name_tool -change "$dep" @rpath/libntgcalls.dylib "$app/Contents/MacOS/telesimple-engine";; esac
done < <(otool -L "$app/Contents/MacOS/telesimple-engine" | tail -n +2 | awk '{print $1}')
if otool -L "$app/Contents/Frameworks/"*.dylib "$app/Contents/MacOS/"* 2>/dev/null | grep -E '/opt/homebrew/|/usr/local/|/Users/runner/'; then
  echo 'A binary still depends on a developer-machine path.' >&2; exit 1
fi
iconset="$out/TeleSimple.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" src/TeleSimple.App/Assets/Logo.png --out "$iconset/icon_${size}x${size}.png" >/dev/null
  twice=$((size * 2)); sips -z "$twice" "$twice" src/TeleSimple.App/Assets/Logo.png --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/TeleSimple.icns"
plutil -lint "$app/Contents/Info.plist"
for binary in "$app/Contents/Frameworks/"*.dylib "$app/Contents/MacOS/"*; do
  if [[ -f "$binary" ]] && file "$binary" | grep -q 'Mach-O'; then codesign --force --sign - --options runtime --entitlements build/macos/entitlements.plist "$binary"; fi
done
codesign --force --sign - --options runtime --entitlements build/macos/entitlements.plist "$app"
codesign --verify --deep --strict --verbose=2 "$app"
ln -sfn /Applications "$stage/Applications"
cp docs/MACOS.md "$stage/Read Me.md"
dmg="$out/TeleSimple-$version-macos-arm64.dmg"
# Spotlight can briefly hold the staging volume open on hosted runners.
for attempt in 1 2 3 4; do
  if hdiutil create -volname TeleSimple -srcfolder "$stage" -ov -format UDZO "$dmg" 2>"$out/hdiutil.log"; then
    break
  fi
  cat "$out/hdiutil.log" >&2
  if [[ $attempt == 4 ]] || ! grep -qi 'resource busy' "$out/hdiutil.log"; then exit 1; fi
  sleep "$((attempt * 3))"
done
hdiutil verify "$dmg"
(cd "$out" && shasum -a 256 "$(basename "$dmg")" > "$(basename "$dmg").sha256")
echo "Built $dmg"
