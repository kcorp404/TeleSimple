#!/usr/bin/env bash
# Run on an Apple-silicon Mac after building the WhatsApp bridge.
set -euo pipefail
cd "$(dirname "$0")/../.."
test "$(uname -s)" = Darwin
test "$(uname -m)" = arm64
version=0.9.0-beta.9
out="$PWD/artifacts/macos"
stage="$out/stage"
[[ "$stage" = "$PWD/artifacts/macos/stage" ]] || exit 1
if [[ -d "$stage" ]]; then rm -rf -- "$stage"; fi
app="$stage/TeleSimple.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources/runtime" "$app/Contents/Frameworks"
dotnet publish src/TeleSimple.Desktop/TeleSimple.Desktop.csproj \
  -c Release -r osx-arm64 --self-contained true -p:DebugType=none \
  -o "$app/Contents/MacOS"
cp native/wa-bridge/target/aarch64-apple-darwin/release/telesimple-wa "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/TeleSimple.Desktop" "$app/Contents/MacOS/telesimple-wa"
cp build/macos/Info.plist "$app/Contents/Info.plist"
cp LICENSE LICENSE-NOTICE.txt "$app/Contents/Resources/"
# tdlib.native.osx-arm64 links OpenSSL at Homebrew's absolute install path.
# Bundle its ABI-compatible libraries and rewrite those dependencies before signing.
ssl_prefix="$(brew --prefix openssl@3)"
cp -L "$ssl_prefix/lib/libssl.3.dylib" "$ssl_prefix/lib/libcrypto.3.dylib" "$app/Contents/MacOS/"
ssl_license="$(find -L "$ssl_prefix" -type f \( -name LICENSE.txt -o -name LICENSE \) -print -quit)"
test -n "$ssl_license"
cp "$ssl_license" "$app/Contents/Resources/OpenSSL-LICENSE.txt"
for library in "$app/Contents/MacOS/"*.dylib; do
  while IFS= read -r dependency; do
    case "$dependency" in
      */libssl.3.dylib) install_name_tool -change "$dependency" @loader_path/libssl.3.dylib "$library" ;;
      */libcrypto.3.dylib) install_name_tool -change "$dependency" @loader_path/libcrypto.3.dylib "$library" ;;
    esac
  done < <(otool -L "$library" | tail -n +2 | awk '{print $1}')
done
install_name_tool -id @rpath/libssl.3.dylib "$app/Contents/MacOS/libssl.3.dylib"
install_name_tool -id @rpath/libcrypto.3.dylib "$app/Contents/MacOS/libcrypto.3.dylib"
if otool -L "$app/Contents/MacOS/"*.dylib | grep -E '/opt/homebrew/|/usr/local/'; then
  echo 'A native library still depends on a developer-machine installation.' >&2
  exit 1
fi
iconset="$out/TeleSimple.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" src/TeleSimple.App/Assets/Logo.png --out "$iconset/icon_${size}x${size}.png" >/dev/null
  twice=$((size * 2))
  sips -z "$twice" "$twice" src/TeleSimple.App/Assets/Logo.png --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/TeleSimple.icns"
plutil -lint "$app/Contents/Info.plist"
# Apple's MacOS directory is for executables. Keep managed assemblies and data
# in Resources, native libraries in Frameworks, and relative lookup links beside
# the apphost so .NET can resolve its published files normally.
for entry in "$app/Contents/MacOS/"*; do
  name="$(basename "$entry")"
  if [[ "$name" = *.dylib ]]; then
    mv "$entry" "$app/Contents/Frameworks/$name"
    ln -s "../Frameworks/$name" "$entry"
    ln -s "../../Frameworks/$name" "$app/Contents/Resources/runtime/$name"
  elif ! file "$entry" | grep -q 'Mach-O'; then
    mv "$entry" "$app/Contents/Resources/runtime/$name"
    ln -s "../Resources/runtime/$name" "$entry"
  else
    # The host resolves the managed entry assembly's real path. Keep both its
    # runtime/native-library lookup and AppContext.BaseDirectory helper lookup valid.
    ln -s "../../MacOS/$name" "$app/Contents/Resources/runtime/$name"
  fi
done
# Ad-hoc signing makes the arm64 bundle runnable. Developer ID notarization is a
# separate release step and requires the maintainer's Apple Developer credentials.
while IFS= read -r -d '' binary; do
  codesign --force --sign - "$binary"
done < <(find "$app/Contents/Frameworks" -type f -print0)
while IFS= read -r -d '' binary; do
  if [[ "$(basename "$binary")" != TeleSimple.Desktop ]] && file "$binary" | grep -q 'Mach-O'; then
    codesign --force --sign - --options runtime --entitlements build/macos/entitlements.plist "$binary"
  fi
done < <(find "$app/Contents/MacOS" -type f -print0)
codesign --force --sign - --options runtime --entitlements build/macos/entitlements.plist "$app/Contents/MacOS/TeleSimple.Desktop"
codesign --force --sign - --options runtime --entitlements build/macos/entitlements.plist "$app"
codesign --verify --deep --strict --verbose=2 "$app"
ln -sfn /Applications "$stage/Applications"
cp docs/MACOS.md "$stage/Read Me.md"
dmg="$out/TeleSimple-$version-macos-arm64.dmg"
hdiutil create -volname TeleSimple -srcfolder "$stage" -ov -format UDZO "$dmg"
hdiutil verify "$dmg"
(cd "$out" && shasum -a 256 "$(basename "$dmg")" > "$(basename "$dmg").sha256")
echo "Built $dmg"
