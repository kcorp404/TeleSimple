# Native macOS implementation coverage

Baseline: Windows 0.9.0-beta.9 and its [feature inventory](../FEATURES.md).
The Mac port is native SwiftUI/AppKit over `telesimple-engine` (Rust). Telegram requests use
TDLib JSON directly; WhatsApp uses the pinned whatsapp-rust bridge; Signal uses JSON-RPC over
private stdio to signal-cli. There is no Windows process or .NET UI dependency in the Mac DMG.

This is an implementation inventory, not a claim that every feature has been tested on real
accounts. Build, model, cryptography, protocol loading and offline UI checks are automated.
Features requiring authentication, a phone, another participant, permissions or network state
must pass the account checks below before they are labeled verified.

| Windows feature area | Native macOS implementation |
|---|---|
| Authentication and multiple accounts | `Views.swift` authorization forms; `Store.swift` state machine; Keychain credentials; Rust per-account sessions |
| Telegram phone/QR/password/email/recovery/registration | TDLib authorization states and corresponding requests in `AuthView` |
| WhatsApp QR/phone pairing and settings replay | Rust bridge, snapshot resync on connection and manual Sync in Accounts |
| Signal linking and runtime maintenance | Rust Java/signal-cli installer with publisher SHA-256 validation and daily checks |
| Main/archive/folders, filters, pin/mute/read | Swift sidebar/context menus, timed mute expiry, TDLib folder APIs and linked adapters |
| Pinned ordering | Native drag/drop, TDLib `setPinnedChats`; local linked-network ordering |
| Contacts, saved messages, groups/channels/secret chats | `NewConversationView`, `SearchView` and native profile screens |
| History, unread markers, reply jumps and search | Stable per-account message cache, paging, anchors, conversation/global search |
| Text, formatting, emoji and long messages | Int64-preserving JSON, TDLib Markdown, entity rendering, Unicode-safe splits, system emoji picker |
| Reply/edit/delete/forward/selection/retry | Message context menus and TDLib-shaped Rust adapters |
| Reactions and sync repair | Stable network IDs, embedded/history/pending reaction ingestion, timestamp ordering and canonical identity merges |
| Photos/video/GIF/audio/voice/documents | AVFoundation/AVKit, native image views, PDFKit and bundled LGPL FFmpeg/Opus |
| File picker, paste, drag/drop, albums and metadata | Native composer with thumbnails, dimensions, duration and waveform metadata |
| Stickers, animated TGS and saved GIFs | Swift library browser, pinned local Lottie renderer, WebM playback/conversion |
| Polls, locations, contacts, service notices and calls | Native content views; WhatsApp encrypted poll-vote tally through the bridge |
| Telegram scheduling, silent/online sends, drafts | Native composer and scheduled-message list |
| Telegram topics and inline bots | Native topic/inline-result selectors with TDLib requests |
| Profiles, members, invites, join requests, blocking | `ProfileView`, `JoinRequestsView`, settings and native protocol adapters |
| Privacy, sessions, proxies, storage and downloads | Native settings panels and TDLib requests; cache eviction excludes session databases and source files |
| Notifications, reply/read, badges and background operation | UserNotifications, Dock, menu-bar item and AppKit window lifecycle |
| Theme/accent/density/font/clock/login preferences | SwiftUI preferences, Apple Color Emoji and ServiceManagement login items |
| Local lock and private notifications | Native passcode screen, idle lock, hidden previews and notification removal on lock |
| Telegram voice/video calls | Rust NTgCalls C ABI, Swift controls/video surfaces, device selection, signaling, encryption emoji and rating |
| Call history and WhatsApp incoming-call notices | Native call-history sheet and linked call event handling; answer WhatsApp calls on the phone |

## Platform substitutions

| Windows component | macOS replacement |
|---|---|
| WPF, custom DWM frame and snap controls | SwiftUI/AppKit windows and macOS window management |
| DPAPI | Keychain key and API credential storage |
| Windows toasts/taskbar/tray | UserNotifications, Dock badge and menu-bar item |
| Media Foundation/Windows audio capture | AVFoundation/AVKit and bundled FFmpeg/Opus |
| Windows PDF helper | PDFKit |
| Windows call-device metadata | Native NTgCalls macOS device enumeration |
| Windows startup registry entry | ServiceManagement login item |
| Chrome Windows device identity | Chrome Mac OS device identity, HTTP and WebSocket headers |

## Signed-in acceptance checks

Use test conversations and consenting participants. Do not upload session files or keys to CI.

1. Link WhatsApp on a Mac. Mute/unmute on the phone and Mac, restart, and confirm both ends.
   Include a timed mute, an archived chat and a PN/LID contact alias. Repeat with a delayed
   history import and the manual settings snapshot.
2. Send a photo from the Mac. React on the phone and another linked device; edit/remove the
   reaction and reconnect. Confirm one photo throughout. Repeat for a received photo and a
   historical reaction whose target arrives later.
3. Run Telegram login and each authorization path applicable to the account. Verify switching,
   folders, reply jumps, edits, media, scheduling, reactions, topics and inline results.
4. Link Signal; verify contacts/groups, formatting, attachments, replies, reaction changes,
   read state on the phone, disappearing messages, restart and unlink.
5. Grant microphone/camera access. Record/cancel/send/play a voice message on every supported
   network. Place and receive Telegram voice/video calls; test mute, device choices, camera,
   encryption emoji, hangup and rating with another participant.
6. Check notifications while active, inactive, muted and locked; reply/read from a notification.
   Verify Dock badge, menu-bar restoration, close-to-background, login/start-minimized behavior,
   local auto-lock, proxy/session controls and cache clearing without session loss.

Network exclusions remain those documented for Windows. The packaged native dependencies in
this release target Apple silicon and macOS 15+. Signing is ad hoc; notarization is not part
of this build.
