# TeleSimple — feature status (0.9.0-beta.1)

This inventory covers the Windows application. The native Rust + Swift macOS implementation
and its signed-in acceptance checks are tracked in [MACOS-PARITY.md](docs/MACOS-PARITY.md).

Legend:
- ✅ **Verified** — exercised by automated tests against the real TDLib, or run and observed in the app.
- 🟡 **Implemented, needs account testing** — real TDLib calls are wired end to end, but it has not yet been
  run against a signed-in Telegram account (requires a real account; see `docs/TESTING.md`).
- ⛔ **Not supported** — deliberately absent; the UI says so instead of showing a dead control.

## Foundation
| Feature | Status |
|---|---|
| TDLib initialisation, encrypted DB (DPAPI-protected key), restart persistence | ✅ tests |
| Authorization state machine (parameters → phone → code → password → ready) | ✅ tests up to phone stage; 🟡 beyond |
| API credential setup screen, validation, DPAPI storage | ✅ |
| Invalid API credentials surfaced as a clear error | ✅ observed |
| Phone login (real account) | ✅ |
| QR login, code resend, 2FA password, password recovery, email code, registration | 🟡 |
| Wrong DB key → error screen with "reset local data" (no silent data loss) | ✅ tests |
| Session persistence across launches | ✅ (signed-in, many restarts) |
| Network change → `setNetworkType`; connection state shown in title bar | 🟡 |
| Multiple accounts, switching, add/cancel account | 🟡 |
| Single instance (second launch restores window), tray, close-to-tray | ✅ |
| Start minimised, launch at startup | 🟡 |
| Custom Windows 11 title bar, snap layouts on maximise, DWM dark frame, per-monitor DPI v2 | ✅ observed (snap flyout 🟡) |
| Light / dark / system theme, 6 accents, font size, compact density, 24h clock | ✅ (theme switching observed) |
| Settings persistence + corrupted-settings recovery | ✅ tests |
| Privacy-safe structured logging | ✅ tests |

## Chats
| Feature | Status |
|---|---|
| Chat list from TDLib positions (main/archive/folders), incremental reordering | ✅ real account |
| Filters: All, Personal, Groups, Channels, Unread; Telegram chat folders in the rail | 🟡 |
| Row: avatar (photos + initials), title, preview, timestamp, unread badges, muted, delivery ticks, channel marker, verified | ✅ real account |
| Row: drafts, mention/reaction badges, online dot, secret-chat lock | 🟡 |
| Typing indicators in list and header | 🟡 |
| Context menu: pin, mute (1h/8h/2d/forever), mark read/unread, archive, add to folder, block, clear history, delete/leave | 🟡 |
| Drag-and-drop reordering of pinned chats | 🟡 |
| Saved Messages | ✅ |
| Contacts list, call history, archive | 🟡 |
| New message / group / channel / secret chat | 🟡 |
| Global search (chats, contacts, public usernames, messages) | ✅ real account |

## Messaging
| Feature | Status |
|---|---|
| Virtualised, bottom-anchored history, date separators | ✅ real account |
| Paging both directions, unread separator | 🟡 |
| Text with entities (bold, links, mentions), colour emoji in light/dark | ✅ real account |
| Every emoji in the Windows font (3,944 through Emoji 17, all skin tones) in messages, names and the composer | ✅ rendering and tokenizer tested |
| Apple Color Emoji with real country flags, downloaded by Setup on every install and restored by the app if missing; falls back to the Windows font | ✅ all 3,944 drawn in the self-test |
| Emoji in chat-list previews, search results, link previews, polls, file names, toasts and menus | ✅ previews tested |
| Emoji picker: categories, search, recents, default skin tone, per-emoji skin tones | ✅ tested offline |
| Reactions: + button for any emoji, customizable quick row per network (Telegram limited to what each chat allows) | 🟡 tested on a simulated WhatsApp bridge; not on live accounts |
| Other entities (code/pre/spoiler/hashtags) | 🟡 |
| Markdown composer via TDLib `parseMarkdown` (bold/italic/strike/code/spoiler/links sent and rendered) | ✅ real account |
| Send (with markdown formatting), reply (Ctrl+↑/↓ picks the target), edit (↑ edits last) | ✅ real account |
| Delete (for me / everyone), forward (multi-target, hide sender), select mode | 🟡 |
| Voice messages: record (Opus/OGG, waveform), cancel, send — Telegram and WhatsApp | 🟡 |
| Select part of a message's text (Select Text…) | 🟡 |
| Inline bots (`@bot query` results above the composer) | 🟡 |
| Forum topics: topic picker, topic history, posting into a topic | 🟡 |
| Silent send, schedule, send when online, scheduled-messages list | 🟡 |
| Drafts synced via TDLib (load + debounced save) | 🟡 |
| Long messages split at 4096 chars preserving formatting | ✅ tests |
| Delivery state from TDLib (pending / sent / read / failed + retry) | 🟡 |
| Reactions: display, quick-reaction row (also via keyboard: Shift+F10 on a message) | ✅ real account |
| Pinned bar | ✅ real account |
| Cycling pins, pin/unpin | 🟡 |
| In-chat search with next/previous | 🟡 |
| Link previews, views, edited, pinned marker | ✅ real account |
| Replies (jump to original), forwards, via-bot, signatures | 🟡 |
| Polls (vote/results), locations (open map on click), contacts, calls, dice | 🟡 |
| Service messages (joins, pins, title changes…) | ✅ real account |
| Translate message (Telegram translation) | 🟡 |
| Report (server-driven reasons) | 🟡 |
| Export chat as text | 🟡 |
| Unsupported message types shown with an explicit notice | 🟡 |

## Media & files
| Feature | Status |
|---|---|
| Photos/videos/GIFs with blurred mini-thumbnails, spoilers, albums | 🟡 |
| WhatsApp photo galleries with a compact cover, scrollable grid and Save all images | 🟡 tested with a simulated WhatsApp bridge |
| Auto-download rules (per chat type, size limits) | 🟡 |
| Documents/audio with live download progress, open, save as, show in folder | 🟡 |
| Dangerous file types require confirmation before opening | 🟡 |
| Resizable viewer with full screen, mixed photo/video/PDF navigation, page controls, audio previews, zoom, pan, save and copy | 🟡 |
| Voice messages: waveform, playback (Media Foundation; falls back to default player) | ✅ waveform tests / 🟡 |
| Upload image by paste with formatted caption | ✅ real account |
| Upload via picker / drag-and-drop, albums, send as file | 🟡 |
| Stickers: static WebP, animated TGS (Lottie via Skottie); WebM video stickers show a static frame; saved GIFs | 🟡 |
| Downloads list, storage stats, clear cache | 🟡 |

## Groups, channels, profiles
| Feature | Status |
|---|---|
| Profile panel: description, username, phone, notifications toggle, encryption note, shared tabs | ✅ real account |
| Members with roles, invite link | 🟡 |
| Channel read-only Mute bar; "can't send" state for deleted accounts | ✅ real account |
| Join / leave, join requests | 🟡 |
| Block / unblock, start secret chat | 🟡 |

## Notifications & settings
| Feature | Status |
|---|---|
| Windows toasts from TDLib's notification manager (respects Telegram mute rules); reply & mark-read from toast; click opens chat | 🟡 |
| Taskbar overlay badge, flash, tray tooltip | 🟡 |
| Settings: account profile, privacy rules, blocked users, accent/theme | ✅ real account |
| Settings: sessions, notifications scope, data/storage, proxy, shortcuts | 🟡 |
| Voice and video calls (incoming/outgoing, mute, camera, emoji key, rating), call device settings | 🟡 native engine loads and opens devices in tests; not yet run in a live call |
| Local passcode lock (Ctrl+L, auto-lock on idle, private notifications while locked) | 🟡 |

## Signal accounts

Signal support (through signal-cli) **has not been run against a Signal account yet**; everything below is 🟡 until it is.
The JSON-RPC link flow (`startLink`) was checked against signal-cli 0.14.10 on Windows.

| Feature | Status |
|---|---|
| Signal card in the account-type choice, with an at-your-own-risk note | 🟡 |
| First-run download of signal-cli + Java 25 (SHA-256 checked), daily update check, retry on failure | 🟡 download and hash check tested |
| Link by QR code (Signal → Linked devices), fresh code when one expires | 🟡 |
| Contacts and profile names from the phone; number/UUID merge | 🟡 |
| Send / receive text with formatting (bold, italic, strikethrough, monospace), mentions, replies, edits, delete for everyone | 🟡 |
| Photos, videos, voice notes, audio, files (send and receive), link previews | 🟡 |
| Reactions, delivery/read receipts, typing indicators | 🟡 |
| Read on the phone clears unread here; read here sends read receipts and syncs to the phone | 🟡 |
| Groups: list, members and admins, create, rename, leave | 🟡 |
| Profile photos (contacts, groups, your own), blocking, forwarding | 🟡 |
| Profile: name and About | 🟡 |
| Disappearing-message timer followed | 🟡 |
| Unlink (deletes this PC's data; remove the device on the phone) | 🟡 |
| Older history (Signal never shares it with linked devices), polls, stories, calls | ❌ |

## WhatsApp accounts

WhatsApp support **has not been run against a WhatsApp account yet**; everything below is 🟡 until it is.

| Feature | Status |
|---|---|
| Account-type choice on first run and in "Add account" | 🟡 |
| Link by QR code / by phone-number pairing code | 🟡 |
| Initial history sync, chat list, groups (names, members) | 🟡 |
| Send / receive text with WhatsApp formatting, replies, edits, delete for everyone | 🟡 |
| Photos, videos, GIFs, voice notes, audio, documents, stickers (receive); photos, videos, audio, voice, files (send) | 🟡 |
| Reactions, read receipts (follow the phone's privacy setting), typing indicators, presence | 🟡 |
| Read state synced with the phone (receipts + app-state mark read/unread), so phone notifications clear | 🟡 |
| Contact names from the phone's address book; LID/phone-number merge | 🟡 |
| Profile photos (contacts, groups, your own), blocking, forwarding | 🟡 |
| Groups: create, rename, leave, members | 🟡 |
| Polls: vote and live results; call log; incoming-call notice | 🟡 |
| Links as Chrome on Windows (device props, WebSocket/HTTP headers) | 🟡 |
| Pin, mute, archive, mark unread (synced with the phone) | 🟡 |
| Notifications with reply / mark as read | 🟡 |
| Profile: name and About | 🟡 |
| Unlink (log out) and local data reset | 🟡 |
| Locations, live locations, contacts, group invites, events | 🟡 |
| Albums, round video messages, disappearing messages (timer followed when sending) | 🟡 |
| Older history on demand: scrolling past the local archive asks the phone (rate-limited) | 🟡 |
| Expired media re-requested from the sender's phone; downloads stream to disk | 🟡 |
| Sent media carry size, preview thumbnail, duration and voice waveform; link previews on sent links | 🟡 |
| Mentions shown as names; mentions and replies to you notify even in muted groups | 🟡 |
| Delivered (grey) vs read ticks; optional "one notification per chat, then quiet 10 min" | 🟡 |
| Messages to a chat are sent strictly in order | 🟡 |
| Reconnects on network changes and restarts the bridge if it stops; calm banner when another client takes over | 🟡 |
| Local history encrypted at rest (AES-256-GCM, key protected by DPAPI); only recent chats kept in memory | ✅ (unit-tested) |
| One-to-one voice and video calls, group voice calls on Windows | 🟡 experimental, simulated calls only |
| Group video, call links, screen sharing, Status/Updates, channels (newsletters), communities | ⛔ |

## Not supported in this beta
| Feature | Why / alternative |
|---|---|
| ⛔ Group video chats / live streams | Private calls are supported; group calls need the conference flow. |
| ⛔ Recording round video messages | Voice messages can be recorded; video notes play only. |
| ⛔ WebM video sticker playback | TGS stickers animate; WebM ones show a static frame (VP9-with-alpha has no Windows decoder). |
| ⛔ Stories, bots' web apps | Not built yet; messages state "not supported yet". |
| ⛔ Premium purchases, payments | Deliberately not supported: TeleSimple doesn't handle payments. |
| ⛔ Drag-selecting text directly inside a bubble | Use *Select Text…* (partial selection) or *Copy Text*. |
| ⛔ Interface languages other than English | Region formats follow Windows. |
