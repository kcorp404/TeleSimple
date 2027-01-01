# TeleSimple

**Telegram, WhatsApp and Signal in one desktop window.** Pick an account and its own chat list opens. Windows and Mac are in beta. The Linux preview handles WhatsApp text only.

[Website](https://kcorp404.github.io/TeleSimple/) · [Downloads and checksums](https://github.com/kcorp404/TeleSimple/releases/tag/desktop-preview-1) · [Which version?](https://kcorp404.github.io/TeleSimple/desktop-versions.html) · [Report an issue](https://github.com/kcorp404/TeleSimple/issues)

[![TeleSimple on Windows with fictional conversations](docs/hero.webp)](https://kcorp404.github.io/TeleSimple/)

| Switch accounts | Search a conversation |
| --- | --- |
| [![Choose a messaging service](docs/accounts.webp)](docs/accounts.webp) | [![Search within a chat](docs/search.webp)](docs/search.webp) |

Screenshots use Windows views with fictional data. Before linking, read the [account risks](#privacy). WhatsApp may restrict accounts using unofficial clients.

TeleSimple is not made or endorsed by Telegram, WhatsApp or Signal.

- Native WPF / .NET 10 on Windows; native SwiftUI/AppKit with a Rust backend on macOS. No Electron or Telegram Web.
- Telegram protocol handled by **TDLib 1.8.69** (Telegram's official client library).
- Encrypted local message cache; keys protected by DPAPI on Windows and Keychain on macOS. No telemetry. Optional runtimes are downloaded from their publishers with checksum validation.
- Light / dark / system themes, six accent colours, compact density, adjustable message size.
- **Telegram voice and video calls** — TDLib handles call signalling and key exchange; media runs on
  [NTgCalls](https://github.com/pytgcalls/ntgcalls) (WebRTC/tgcalls), using native NTgCalls libraries on each platform.
- **WhatsApp accounts too (unofficial, use at your own risk)** — link WhatsApp as a companion device
  through [whatsapp-rust](https://github.com/oxidezap/whatsapp-rust) and switch between Telegram and
  WhatsApp accounts like in a unified messenger. Each account keeps its own chats; there is no merged inbox.
- **Signal accounts too (unofficial, use at your own risk)** — link Signal as a linked device through
  [signal-cli](https://github.com/AsamK/signal-cli), with the same WhatsApp-style chat UI. signal-cli and a Java
  runtime are downloaded on first use (about 185 MB) and kept up to date; nothing extra ships in the installer.

> Status: **beta (Windows 0.9.0-beta.10; native macOS 0.10.0-beta.1)**. The [Windows feature checklist](FEATURES.md) covers an earlier beta. See [ROADMAP.md](ROADMAP.md) for known gaps.

## Downloads

| Platform | Build | Before you install |
| --- | --- | --- |
| Windows x64 | [Setup](https://github.com/kcorp404/TeleSimple/releases/download/desktop-preview-1/TeleSimple-0.9.0-beta.10-win-x64-setup.exe) | Unsigned. [Telegram setup](https://kcorp404.github.io/TeleSimple/telegram-setup.html) |
| macOS 15+, Apple silicon | [DMG](https://github.com/kcorp404/TeleSimple/releases/download/desktop-preview-1/TeleSimple-0.10.0-beta.1-macos-arm64.dmg) | Ad hoc signed, unnotarized. [Account checks still needed](docs/MACOS-PARITY.md) |
| Linux x86-64 | [DEB, RPM, Arch and portable](https://kcorp404.github.io/TeleSimple/#download) | [Experimental WhatsApp text only](linux/README.md), glibc 2.39+ |

## Install on Windows

1. Run `TeleSimple-0.9.0-beta.10-win-x64-setup.exe` (per-user install, no administrator rights, Windows 10 1809+ / Windows 11, x64).
2. On first launch TeleSimple asks for **your own Telegram API credentials**:
   - Open <https://my.telegram.org> → *API development tools* → create an app (any name, platform *Desktop*).
   - Paste `api_id` and `api_hash`. They are stored DPAPI-encrypted for your Windows user only.
3. Sign in with your phone number (or scan the QR code from *Telegram → Settings → Devices*).
   Two-step verification, email login codes and new-account registration are supported.

Portable mode: place an empty `portable.txt` next to `TeleSimple.exe`; data is then kept in `UserData\` beside it.

### Uninstall

*Settings → Apps → TeleSimple → Uninstall*. The uninstaller asks whether to also delete your local
data (`%LOCALAPPDATA%\TeleSimple`: session, cache, settings, logs). Your Telegram account is never affected.

## Continuous integration

- **macOS Rust + Swift DMG** (`.github/workflows/macos-arm64.yml`): builds/tests the native Swift frontend,
  Rust service and WhatsApp bridge; bundles TDLib, NTgCalls and LGPL media tools; signs/verifies the app and
  DMG, tests packaged IPC/codecs, and renders offline light/dark conversation fixtures. Download the
  `TeleSimple-macos-arm64` artifact from a successful run. See [Mac installation](docs/MACOS.md) and
  [implementation coverage and account testing](docs/MACOS-PARITY.md).
- **Windows** (`.github/workflows/windows.yml`, run manually): tests, bridge, and a self-contained `win-x64` zip.

## Licence

TeleSimple's source is MIT-licensed ([LICENSE](LICENSE)). Third-party components keep their own licences
([LICENSE-NOTICE.txt](LICENSE-NOTICE.txt)).

## Build from source

Requirements: Windows 10/11 x64, .NET SDK 10.0, (optional) Inno Setup 6 for the installer,
Visual Studio 2022 C++ redistributable files (used app-local for TDLib; `build/publish.ps1` copies them),
and a stable Rust toolchain for the WhatsApp bridge (`rustup`; MSVC target).

```bash
cargo build --release --manifest-path native/wa-bridge/Cargo.toml
```

Two more helpers are bundled when present: `native/pdf-preview` (PDF previews with Carmine's renderer:
`cargo build --release` there) and `native/ffmpeg` (audio-only LGPL ffmpeg for inline voice playback: run
`build-ffmpeg.sh` in an MSYS2 UCRT64 shell). `build/publish.ps1` builds all of them.

The app build copies `native/wa-bridge/target/release/telesimple-wa.exe` next to `TeleSimple.exe`
when it exists; without it TeleSimple still runs, and the WhatsApp option is disabled.

Calls need `ntgcalls.dll` (NTgCalls 3.0.5, LGPL-3.0). Fetch the pinned, SHA-256-verified build once:

```bash
pwsh native/ntgcalls/fetch.ps1
```

```bash
dotnet build TeleSimple.slnx
```

```bash
dotnet test tests/TeleSimple.Tests
```

```bash
pwsh build/publish.ps1
```

`publish.ps1` runs the tests, publishes a self-contained ReadyToRun build to `artifacts/publish`, and
builds `artifacts/dist/TeleSimple-<version>-win-x64-setup.exe`.

Developer environment variables:

| Variable | Purpose |
|---|---|
| `TELESIMPLE_HOME` | Use a different data folder (tests, side-by-side instances) |
| `TELESIMPLE_API_ID`, `TELESIMPLE_API_HASH` | Supply API credentials without storing them |
| `TELESIMPLE_TEST_DC=1` | Connect to Telegram's **test** data centres |
| `TELESIMPLE_WA_BRIDGE` | Path to a `telesimple-wa.exe` to use instead of the bundled one |

## Project layout

```
src/TeleSimple.Core   TDLib session, auth state machine, update cache, services, storage (no UI)
                      WhatsApp/: WaSession (WhatsApp behind the same session API), local store, formatting
native/wa-bridge      Rust bridge around whatsapp-rust, JSON lines over stdio (telesimple-wa.exe)
macos/               Native SwiftUI/AppKit macOS frontend (Telegram, WhatsApp, Signal)
native/desktop-engine Rust TDLib/WhatsApp/Signal service, encrypted state and call-media bridge
src/TeleSimple.App    WPF app: design system, views, view-models, Windows integration
tests/                xUnit tests (run against the real tdjson.dll)
build/                publish script, Inno Setup script, icon generator
docs/                 dev log, manual test checklist
```

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the design and trade-offs.

## Privacy

These notes describe the Windows app. See the [Mac guide](docs/MACOS.md) and [Linux limitations](linux/README.md) for other platforms.

- Telegram accounts use TDLib. Other services and optional runtime downloads use their own network connections. Opening `my.telegram.org` or a map link happens only when you click it.
- TDLib database encrypted at rest; key and API credentials protected with DPAPI.
- Logs (`%LOCALAPPDATA%\TeleSimple\logs`) never contain message text, codes or passwords; phone-number-like digits are redacted.
- Cloud chats use Telegram's client-server encryption and live on Telegram's servers. **Only Secret Chats are end-to-end encrypted**, and TeleSimple labels them as such.
- WhatsApp accounts talk only to WhatsApp's servers (via the local bridge process). Messages are end-to-end
  encrypted by WhatsApp's Signal protocol; the history TeleSimple shows is kept in that account's folder on this PC.
- Signal accounts talk only to Signal's servers, through signal-cli running locally over stdin/stdout (no
  network port is opened). signal-cli's keys and attachments live in that account's `signal-data` folder.

### Connecting to each service


- **Telegram:** only Telegram's own TDLib talks to Telegram, with your own API ID (using an official app's
  API ID would break Telegram's API terms, so TeleSimple doesn't). Calls use the same createCall/acceptCall/
  discardCall flow, protocol layers and tgcalls library versions as official apps; call ratings are sent
  when Telegram asks for them.
- **WhatsApp:** the linked device registers as **Chrome on Windows** on Windows and **Chrome on Mac OS** on macOS; the WebSocket and HTTP requests carry
  Chrome's User-Agent and headers and the `web.whatsapp.com` origin. Read receipts follow the account's
  privacy setting (as WhatsApp Web sends them), and marking read/unread, deleting and clearing chats and
  "delete for me" are synced as app-state mutations with message ranges, the way WhatsApp Web does it.
  Profile photos are fetched on demand and cached for a week; presence is only sent while the window is
  focused and only subscribed for the chat you're viewing.

### WhatsApp: use at your own risk

WhatsApp doesn't offer an API for personal accounts and its Terms of Service don't allow third-party
clients. TeleSimple's WhatsApp support uses the unofficial, open-source whatsapp-rust implementation of
the WhatsApp Web multi-device protocol. It works like WhatsApp Web (your phone stays the primary device),
but WhatsApp can restrict accounts that use unofficial clients — looking like WhatsApp Web reduces that
risk; it doesn't remove it. The app says so once, in the account-type wizard.

### Signal: use at your own risk

Signal has no API for third-party apps and doesn't support them. TeleSimple drives
[signal-cli](https://github.com/AsamK/signal-cli) (GPL-3.0), an independent command-line client, as a linked
device: your phone stays the primary device, and like Signal Desktop it only gets messages sent after linking.
On first use TeleSimple downloads the latest signal-cli release from GitHub and Eclipse Temurin's Java 25
runtime from Adoptium, and checks both against the SHA-256 their publishers list. Signal stops accepting
clients older than about three months, so TeleSimple checks for a newer signal-cli once a day.

TeleSimple talks to signal-cli directly over JSON-RPC instead of running
[signal-cli-rest-api](https://github.com/bbernhard/signal-cli-rest-api): that project wraps the same signal-cli
in a Docker-oriented HTTP server, and an unauthenticated localhost HTTP API would let any local program read
and send your messages.

Not supported on Signal yet: polls, stories, calls, payments, and syncing pin/mute/archive with the phone
(those apply on this PC only). To unlink, remove "TeleSimple (Windows)" under Signal → Settings → Linked devices.

## Legal

Telegram is a trademark of Telegram FZ-LLC. WhatsApp is a trademark of WhatsApp LLC. Signal is a trademark of
the Signal Technology Foundation. TeleSimple is an independent project and is not affiliated with Telegram,
WhatsApp, Meta or Signal. Third-party licences: [LICENSE-NOTICE.txt](LICENSE-NOTICE.txt).

## Support TeleSimple

If you use TeleSimple and want to support my work on it, you can [buy me a coffee ☕](https://buymeacoffee.com/KPMUSIC).

[Contribute](CONTRIBUTING.md) · [More from K-CORP](https://kcorp404.github.io/) · [KLC](https://github.com/kcorp404/KLC) · [Carmine](https://github.com/kcorp404/CarminePDF)
