# TeleSimple

**An unofficial, native Windows Telegram client built on TDLib.** Calm, premium design; real
Telegram underneath. TeleSimple is not made or endorsed by Telegram.

- Native WPF / .NET 10 application — no Electron, no WebView, no Telegram Web.
- Telegram protocol handled by **TDLib 1.8.69** (Telegram's official client library).
- Encrypted local database (key protected by Windows DPAPI), no telemetry, no third-party servers.
- Light / dark / system themes, six accent colours, compact density, adjustable message size.
- **WhatsApp accounts too (unofficial, use at your own risk)** — link WhatsApp as a companion device
  through [whatsapp-rust](https://github.com/oxidezap/whatsapp-rust) and switch between Telegram and
  WhatsApp accounts like in a unified messenger. Each account keeps its own chats; there is no merged inbox.

> Status: **beta (0.9.0-beta.1)**. See [FEATURES.md](FEATURES.md) for exactly what is implemented
> and verified, and [ROADMAP.md](ROADMAP.md) for known gaps.

## Install

1. Run `TeleSimple-0.9.0-beta.1-win-x64-setup.exe` (per-user install, no administrator rights, Windows 10 1809+ / Windows 11, x64).
2. On first launch TeleSimple asks for **your own Telegram API credentials**:
   - Open <https://my.telegram.org> → *API development tools* → create an app (any name, platform *Desktop*).
   - Paste `api_id` and `api_hash`. They are stored DPAPI-encrypted for your Windows user only.
3. Sign in with your phone number (or scan the QR code from *Telegram → Settings → Devices*).
   Two-step verification, email login codes and new-account registration are supported.

Portable mode: place an empty `portable.txt` next to `TeleSimple.exe`; data is then kept in `UserData\` beside it.

### Uninstall

*Settings → Apps → TeleSimple → Uninstall*. The uninstaller asks whether to also delete your local
data (`%LOCALAPPDATA%\TeleSimple`: session, cache, settings, logs). Your Telegram account is never affected.

## Build from source

Requirements: Windows 10/11 x64, .NET SDK 10.0, (optional) Inno Setup 6 for the installer,
Visual Studio 2022 C++ redistributable files (used app-local for TDLib; `build/publish.ps1` copies them),
and a stable Rust toolchain for the WhatsApp bridge (`rustup`; MSVC target).

```bash
cargo build --release --manifest-path native/wa-bridge/Cargo.toml
```

The app build copies `native/wa-bridge/target/release/telesimple-wa.exe` next to `TeleSimple.exe`
when it exists; without it TeleSimple still runs, and the WhatsApp option is disabled.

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
src/TeleSimple.App    WPF app: design system, views, view-models, Windows integration
tests/                xUnit tests (run against the real tdjson.dll)
build/                publish script, Inno Setup script, icon generator
docs/                 dev log, manual test checklist
```

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the design and trade-offs.

## Privacy

- Talks only to Telegram (via TDLib). Opening `my.telegram.org` or a map link happens only when you click it.
- TDLib database encrypted at rest; key and API credentials protected with DPAPI.
- Logs (`%LOCALAPPDATA%\TeleSimple\logs`) never contain message text, codes or passwords; phone-number-like digits are redacted.
- Cloud chats use Telegram's client-server encryption and live on Telegram's servers. **Only Secret Chats are end-to-end encrypted**, and TeleSimple labels them as such.
- WhatsApp accounts talk only to WhatsApp's servers (via the local bridge process). Messages are end-to-end
  encrypted by WhatsApp's Signal protocol; the history TeleSimple shows is kept in that account's folder on this PC.

### WhatsApp: use at your own risk

WhatsApp doesn't offer an API for personal accounts and its Terms of Service don't allow third-party
clients. TeleSimple's WhatsApp support uses the unofficial, open-source whatsapp-rust implementation of
the WhatsApp Web multi-device protocol. It works like WhatsApp Web (your phone stays the primary device),
but WhatsApp can restrict accounts that use unofficial clients. The app says this quietly where it
matters (account choice, sign-in, title bar, settings) rather than in a banner.

## Legal

Telegram is a trademark of Telegram FZ-LLC. WhatsApp is a trademark of WhatsApp LLC. TeleSimple is an
independent project and is not affiliated with Telegram, WhatsApp or Meta. Third-party licences: [LICENSE-NOTICE.txt](LICENSE-NOTICE.txt).
