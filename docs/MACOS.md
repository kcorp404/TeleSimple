# TeleSimple for macOS — Rust + Swift

The macOS application uses a native SwiftUI/AppKit frontend and a Rust messaging service.
The earlier Avalonia preview has been replaced. It supports Telegram, WhatsApp and Signal
accounts and implements the Windows feature areas listed in [the parity matrix](MACOS-PARITY.md).
Live account behavior still needs the signed-in checks in that matrix; an offline build test
cannot establish complete network parity.

## Install

Requires **macOS 15 or newer on Apple silicon** (M1 or later). Download
`TeleSimple-0.10.0-beta.1-macos-arm64.dmg` from the **TeleSimple-macos-arm64** artifact
on a successful **macOS Rust + Swift DMG** Actions run. Open the image and drag TeleSimple
into Applications. The application includes its native libraries and codecs; .NET, Rust,
Homebrew and a separate Telegram installation are not required on the destination Mac.

The build is ad-hoc signed, not Developer ID signed or notarized. If macOS blocks the first
launch, use System Settings → Privacy & Security → Open Anyway after attempting to open
TeleSimple. Compare the included SHA-256 checksum with the downloaded image. There is no
Intel build in this release: the pinned macOS call-media binary targets Apple silicon.

Signal downloads a publisher-verified Java 25 runtime and signal-cli on first use. A network
connection is required for that installation. It checks for updates daily and retains a working
installation if an update cannot be downloaded.

WhatsApp identifies the linked device as **Chrome on Mac OS**, including its HTTP and
WebSocket User-Agent. A previously linked device's displayed label may persist until relinking.

## Native features

- Up to four accounts; complete Telegram authorization states, WhatsApp QR/phone pairing,
  and Signal QR linking.
- Chat filters, archive, Telegram folders, contacts, global and conversation search, group
  creation, profile information, members, invites, join requests and blocking.
- Formatted text, emoji, replies, edits, forwarding, selection, deletion, reactions, polls,
  drafts, scheduled/silent sends, Telegram inline bots, topics, stickers and saved GIFs.
- Photos, video, animations, voice recording/playback, audio, documents, PDFKit viewing,
  drag-and-drop attachments, image paste, downloads and cache management.
- Desktop notifications with reply/read actions, Dock badge, menu-bar controls, appearance,
  account privacy/session settings, Telegram proxies, local lock and login-item preferences.
- Telegram private voice/video calls through NTgCalls: incoming/outgoing calls, microphone,
  speaker and camera choices, mute/camera controls, encryption emoji and call rating.

The network limitations match Windows: WhatsApp calls are answered on the phone; WhatsApp
Status, newsletters and communities are unavailable. Signal linked devices do not expose
older history, polls, stories or calls through this integration. Signal pin/mute/archive
preferences are local, as on Windows.

## Storage and upgrading

Data is under `~/Library/Application Support/TeleSimple` (or `TELESIMPLE_HOME` for testing).
The native application protects its encryption key and Telegram API credentials with macOS
Keychain. The Rust message/settings cache uses authenticated AES-256-GCM encryption. Protocol
engines maintain their own session databases inside owner-only account directories. Sessions,
keys and account data are never included in Actions artifacts or the DMG.

The retired Avalonia preview used a different storage format. Sign in/link accounts again
when moving from that preview; its old files are left intact. Native Swift builds retain
accounts across restarts. Unlink removes the selected native account's local session; for
Signal, also remove TeleSimple under Linked Devices on the phone.

## Build and verify

On an Apple-silicon Mac, install Xcode command-line tools, a stable Rust toolchain, CMake,
pkg-config and Homebrew `openssl@3`. From the repository root:

```sh
python3 build/macos/fetch-native.py
swift test --package-path macos
swift build --package-path macos -c release
cargo test --locked --manifest-path native/wa-bridge/Cargo.toml
cargo build --release --locked --manifest-path native/wa-bridge/Cargo.toml --target aarch64-apple-darwin
export NTGCALLS_LIB_DIR="$PWD/artifacts/macos/native"
export DYLD_LIBRARY_PATH="$NTGCALLS_LIB_DIR"
cargo test --locked --manifest-path native/desktop-engine/Cargo.toml
cargo build --release --locked --manifest-path native/desktop-engine/Cargo.toml
bash build/macos/ffmpeg.sh
bash build/macos/package.sh
python3 build/macos/test-bundle.py
```

GitHub Actions runs these checks plus the shared .NET regression suite. It verifies the
bundle's signatures and DMG, exercises the packaged engines and Opus conversion, then launches
the native interface with an isolated offline fixture. Light/dark screenshots and test results
are uploaded separately from the DMG. Smoke tests require a fresh `TELESIMPLE_HOME` and never
read a person's Keychain or authenticate a messaging account.
