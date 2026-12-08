# TeleSimple for macOS — beta preview

Requires an Apple-silicon Mac (M1 or later) with macOS 15 or newer (the bundled TDLib's minimum). Download
`TeleSimple-0.9.0-beta.9-macos-arm64.dmg` from the **TeleSimple-macos-arm64** artifact
on a successful **macOS DMG** GitHub Actions run. Open the disk image and drag
TeleSimple into Applications. The app is self-contained; .NET, Rust and Homebrew are not required.

This build has an ad-hoc signature, not an Apple Developer ID signature or notarization.
On first launch macOS may block it; open System Settings → Privacy & Security and use
**Open Anyway** for TeleSimple after trying to open it. Do this only for a build you trust.
The included `.sha256` file identifies the exact disk image from the build.

## What is available

The Mac app uses an Avalonia desktop interface with TeleSimple's shared messaging core:

- Link WhatsApp with a QR code or phone-number pairing code.
- Sign in to Telegram with your own API credentials, phone number, login code and 2FA.
- Switch accounts, search chats, browse saved history and request older messages.
- Send text, photos and files; download/open received attachments in the default Mac app.
- View/add/remove emoji reactions (right-click a message).
- Mute/unmute, pin/unpin and archive/unarchive chats. **Sync** refreshes WhatsApp chat settings
  from a server snapshot if the local state needs repair.
- Restore saved sessions and history after restarting. Closing the app disconnects the local
  process without unlinking your phone.

This is the first Mac desktop preview. It does not yet match the Windows WPF interface:
calls, Signal, voice recording, desktop notification integration, advanced Telegram settings,
rich inline video/audio/PDF viewers and message editing are not included in the Mac interface.
There is no Intel Mac DMG in this release. Telegram new-account registration is not supported
in this preview; use an existing Telegram account.

WhatsApp registers this build as **Chrome on Mac OS**. Both media HTTP and WebSocket connections
use Chrome's macOS User-Agent. Previously linked sessions may retain the old device label until
relinked. There is no need to unlink to receive the message-sync fixes.

User data stays in the platform's local application-data directory under `TeleSimple` (override
with `TELESIMPLE_HOME` when testing). WhatsApp history is encrypted locally; the non-Windows
secret store uses an owner-only master-key file. It has not yet been migrated to macOS Keychain.
Sessions and keys are never included in the DMG or uploaded by the workflow.

## Build locally

On an Apple-silicon Mac with macOS 15+, .NET 10, Homebrew's `openssl@3` and a stable Rust toolchain (Rust 1.95+):

```sh
cargo test --locked --manifest-path native/wa-bridge/Cargo.toml
cargo build --release --locked --manifest-path native/wa-bridge/Cargo.toml --target aarch64-apple-darwin
dotnet test tests/TeleSimple.Tests -c Release
bash build/macos/package.sh
```

The script creates the app bundle, icon, signature, DMG and SHA-256 checksum under
`artifacts/macos`. GitHub Actions also launches the packaged app with `--smoke-test`,
which renders the welcome window and exits without linking an account.
