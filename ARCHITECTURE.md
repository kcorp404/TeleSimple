# TeleSimple — Architecture

TeleSimple is an unofficial, native Windows Telegram client. Telegram protocol work is done
entirely by **TDLib** (Telegram Database Library); TeleSimple is the presentation and
application-service layer on top of it.

## Stack decision

| Option | Verdict |
|---|---|
| **C# / .NET 10 + WPF** | **Chosen.** Mature, fully native Win32 windowing (DWM, WindowChrome, snap layouts, taskbar, tray), UI virtualization built in, fast iteration, no packaging requirements, battle-tested TDLib bindings (`TDLib` / tdsharp) with prebuilt `tdjson.dll` (`tdlib.native`). |
| C# + WinUI 3 | Rejected for the beta: Windows App SDK runtime/bootstrapper adds deployment complexity, ItemsRepeater/ListView reverse-scroll chat patterns are less mature, slower cold start than WPF in unpackaged mode. |
| Rust + native UI | Rejected: no mature native Windows UI toolkit with virtualization, rich text, and accessibility on par with WPF; TDLib bindings less maintained. |
| C++ + WinUI/Win32 | Rejected: development speed and maintainability cost far exceed the performance gain for a client whose heavy lifting is already native (TDLib). |
| Electron / WebView | Explicitly excluded by product requirements. |

Trade-offs accepted:

* WPF does not render colour emoji natively, and the current Segoe UI Emoji is COLRv1 → `EmojiRenderer`
  draws emoji through DirectWrite/Direct2D into cached bitmaps, so TeleSimple shows whatever the installed
  Windows font contains. `EmojiCatalog` holds the full Unicode list (through Emoji 17) and tokenizes text;
  entries the installed font can't merge into one glyph are hidden. Windows has no country-flag glyphs, so
  flags are drawn as code tiles (the real flag is what's sent). If a CBDT colour font exists at
  `%LOCALAPPDATA%\TeleSimple\fonts\AppleColorEmoji-Windows.ttf`, `ColorBitmapFont` memory-maps it and it takes
  priority, flags included. It's never installed in Windows. Setup downloads it from its GitHub release on every
  install (SHA-256 pinned, with a disclaimer page), and the app restores it if it's missing. The composer stays a plain `TextBox` with
  an adorner painting colour emoji over it.
* No built-in Lottie/WebM support → animated stickers display their static thumbnail
  (documented limitation).
* Self-contained publish is ~150 MB uncompressed (≈55 MB installer). Framework-dependent builds
  are supported for users who already have the .NET 10 Desktop Runtime.

## Layering

```
┌──────────────────────────────────────────────────────────────┐
│ TeleSimple (WPF app, net10.0-windows)                         │
│  Views (XAML)  ←→  ViewModels (CommunityToolkit.Mvvm)          │
│  Shell/Windowing (WindowChrome, DWM, tray, toasts, taskbar)   │
│  Design system (Themes/*.xaml tokens + control templates)     │
├──────────────────────────────────────────────────────────────┤
│ TeleSimple.Core (net10.0, no UI dependency, unit-tested)      │
│  TdSession      – one TdClient per account, auth state machine│
│  TdCache        – users/chats/groups/files/options from updates│
│  ChatOrderIndex – ordered chat lists (main/archive/folders)   │
│  Services       – chats, messages, files, search, settings…   │
│  Storage        – paths, DPAPI secrets, JSON settings, logs   │
├──────────────────────────────────────────────────────────────┤
│ TDLib (tdjson.dll 1.8.69) via TDLib .NET bindings             │
└──────────────────────────────────────────────────────────────┘
```

Rules:

1. **TDLib is the source of truth.** The UI only displays state that came from TDLib updates
   or responses. No optimistic "fake success": a sent message appears because TDLib emitted
   `updateNewMessage` (pending state), then flips via `updateMessageSendSucceeded/Failed`.
2. **Updates flow one way.** TDLib's receiver thread → `TdSession.UpdateReceived` →
   `TdCache` (thread-safe, mutates cached TDLib objects) → typed .NET events → ViewModels marshal
   to the dispatcher. ViewModels never poll.
3. **Requests are async.** Every TDLib call goes through `TdSession.SendAsync<T>()` which wraps
   errors in `TdRequestException` with a user-presentable message (`TdErrors`).
4. **Core has no WPF reference** so it can be tested headless against the real `tdjson.dll`.

## Threading

* TDLib bindings run a dedicated receive loop thread. Update handlers in Core are short and
  lock-protected; they never block.
* ViewModels subscribe to Core events and marshal with `Dispatcher.BeginInvoke` at
  `DispatcherPriority.Background`, coalescing bursts (e.g. thousands of `updateFile` on large
  downloads are throttled per file).
* Image decoding (`BitmapImage` with `DecodePixelWidth`, `OnLoad`, `Freeze()`) happens on the
  thread pool; only frozen bitmaps cross into the UI thread.

## Persistence & security

| Data | Location | Protection |
|---|---|---|
| TDLib database / files | `%LOCALAPPDATA%\TeleSimple\accounts\<n>\` | TDLib database encrypted with a random 32-byte key; key stored DPAPI-protected (CurrentUser) |
| API id / hash | `%LOCALAPPDATA%\TeleSimple\api.bin` | DPAPI (CurrentUser); never in source or logs |
| App settings | `%LOCALAPPDATA%\TeleSimple\settings.json` | plain JSON (no secrets) |
| Logs | `%LOCALAPPDATA%\TeleSimple\logs\` | redacted: no message text, phone numbers, codes or passwords; TDLib verbosity 1 |

No telemetry, no analytics, no network requests other than TDLib's own MTProto traffic.
(Exception: the Settings page links to `my.telegram.org` and opens it in the user's browser on
click only.)

## Message list

The chat history is a WPF `ListBox` flipped vertically (`ScaleY=-1`, items flipped back) so
that index 0 is the newest message and sits at the bottom. This gives:

* bottom-anchored scrolling with no jump when new messages arrive,
* older history appended at the end of the collection (no scroll-offset compensation),
* `VirtualizingStackPanel` with recycling + pixel scrolling → only visible bubbles exist.

History is paged 50 messages at a time with `getChatHistory`; at most a sliding window of
loaded messages is kept per open chat and released when the chat closes.

## Accounts

`AccountRegistry` stores numbered account slots, each tagged with a `Platform` (Telegram or
WhatsApp; files written before WhatsApp support default to Telegram). Each slot has its own data
folder and session; only the active session is connected. Switching accounts disposes the current
session and opens the selected one, so the app behaves like a unified messenger without a merged
inbox. First run and "Add account" start with an account-type choice (`PlatformChoiceViewModel`).

## WhatsApp

WhatsApp is added **behind the existing session API** rather than as a second UI:

```
WPF views/view-models (unchanged, plus a few IsWhatsApp checks)
        │  TdApi functions / TdApi updates
TdSession (TDLib)          WaSession : TdSession
                                 │  JSON lines over stdin/stdout
                           telesimple-wa.exe (Rust, whatsapp-rust 0.7, Signal store in whatsapp.db)
```

- `WaSession` overrides `SendAsync<T>` and answers the TDLib functions the UI uses (history,
  send/edit/delete, reactions, read state, drafts, pin/mute/archive, downloads, profile, search)
  from the bridge and a local store; anything else fails with a clear "isn't available for
  WhatsApp" message. Incoming WhatsApp traffic is turned into ordinary TDLib updates
  (`updateNewChat`, `updateNewMessage`, `updateChatReadInbox`, `updateFile`, …) so `TdCache`,
  the chat list, the timeline and notifications work unchanged.
- Identity mapping: a JID's FNV-1a hash (53-bit) is the user id and private chat id; groups use the
  negated hash as chat id and the hash as basic-group id. Message ids are time-ordered
  (`unix_seconds * 1000 + n`) and mapped to WhatsApp message ids in the store.
- `WaStore` persists chats (`chats.json`), names (`names.json`), the profile (`me.json`) and one
  append-only JSON-lines file per chat (last record wins; compacted on load). WhatsApp gives a
  linked device an initial history sync and live traffic only, so this local copy *is* the history.
- Formatting: the composer keeps TDLib markdown; `WaFormatting` converts entities to WhatsApp
  markup (`*bold*`, `_italic_`, `~strike~`, `` `code` ``, ```` ``` ````) and parses incoming markup back.
- Daily-use behaviour (`WaSession.Daily.cs`): the bridge is supervised (auto-restart with backoff,
  reconnect on network change, no reconnect fight after "stream replaced"); sends are queued per
  chat so they leave in order; history-sync chunks only change fields that are present and
  on-demand chunks only add messages; unread totals are coalesced (150 ms) during sync; a LID chat
  is merged into the phone-number chat as soon as WhatsApp reveals the mapping.
- Local store: AES-256-GCM sealed files and history lines (DPAPI-protected key in `wa.key`,
  plaintext from older versions migrated once); at most 24 chats' messages in memory, others read
  from disk; searches stream from disk without caching.
- Linking: QR (`qr` events) or the 8-character phone pairing code (`pair_phone`). A linked account
  opens offline-first from its local store and reconnects in the background.
- Names come from the phone's address book (app-state `contact` mutations), then push names;
  LIDs are mapped to phone-number JIDs from history-sync mappings and contact actions so one person
  is one chat. Profile photos, blocking, group create/leave/rename, forwarding, poll voting and
  tallies (via whatsapp-rust's poll crypto) and the call log (history sync + live call stanzas) are
  supported; calls themselves are answered on the phone.
- Identity: device props register as Chrome on Windows; a custom transport adds Chrome's upgrade
  headers; the HTTP client uses Chrome's User-Agent (version derived from Chrome's release cadence).
- UI differences are limited to where WhatsApp genuinely differs: no channels, folders, secret
  chats, usernames, last names, privacy/session/proxy pages, scheduled/silent sends or sticker/GIF
  panels; a single name + About in the profile; "Message yourself" instead of Saved Messages.

## Calls (Telegram)

```
CallManager (App)  ── TDLib: createCall / acceptCall / discardCall / sendCallSignalingData / sendCallRating
      │ updateCall, updateNewCallSignalingData
CallEngine (Core)  ── P/Invoke → ntgcalls.dll (NTgCalls 3.0.5: WebRTC + tgcalls)
```

TDLib performs the Diffie-Hellman exchange and returns `callStateReady` (encryption key, servers,
protocol, custom parameters). `CallEngine` feeds that to NTgCalls with `ntg_skip_exchange` +
`ntg_connect_p2p`, relays tgcalls signalling both ways, and returns decoded video frames (I420 →
BGRA) for the call window. The protocol advertised to TDLib comes from `ntg_get_protocol`, so the
layers and library versions match the engine. Devices are enumerated by the app (Core Audio
endpoints, DirectShow cameras) and passed in NTgCalls' metadata format, because the library's own
device listing aborts on some Windows setups. After call media has run, the process is ended with
TerminateProcess at quit, since NTgCalls' WebRTC threads deadlock in DLL unload.

## Notifications

TDLib's notification manager is enabled (`notification_group_count_max`), so mute rules,
scope settings, mention overrides and "show preview" come from Telegram itself.
`updateNotificationGroup` → Windows toast (via `Microsoft.Toolkit.Uwp.Notifications`, which
registers the unpackaged COM activator) with click-through to the chat; removed TDLib
notifications remove the toast.

## Reference research

Behaviour was benchmarked against the installed Telegram Desktop build using the REA
reverse-engineering skill: PE resource inspection plus the English string table extracted
from the shipped `Telegram.exe` (menus, composer actions, shortcut table). See
`docs/DEVLOG.md` → "Reference findings".
