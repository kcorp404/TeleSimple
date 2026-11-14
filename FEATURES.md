# TeleSimple — feature status (0.9.0-beta.1)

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
| Phone login, QR login, code resend, 2FA password, password recovery, email code, registration | 🟡 |
| Wrong DB key → error screen with "reset local data" (no silent data loss) | ✅ tests |
| Session persistence across launches | ✅ tests (DB) / 🟡 (signed-in) |
| Network change → `setNetworkType`; connection state shown in title bar | 🟡 |
| Multiple accounts (up to 4), switching, add/cancel account | 🟡 |
| Single instance, tray icon, close-to-tray, start minimised, launch at startup | ✅ (single instance, tray) / 🟡 |
| Custom Windows 11 title bar, snap layouts on maximise, DWM dark frame, per-monitor DPI v2 | ✅ observed (snap flyout 🟡) |
| Light / dark / system theme, 6 accents, font size, compact density, 24h clock | ✅ (theme switching observed) |
| Settings persistence + corrupted-settings recovery | ✅ tests |
| Privacy-safe structured logging | ✅ tests |

## Chats
| Feature | Status |
|---|---|
| Chat list from TDLib positions (main/archive/folders), incremental reordering | ✅ ordering logic tests / 🟡 UI |
| Filters: All, Personal, Groups, Channels, Unread; Telegram chat folders in the rail | 🟡 |
| Row: avatar, title, preview with sender prefix, draft, timestamp, unread / mention / reaction badges, muted, pinned, online dot, delivery ticks, secret-chat lock, verified | 🟡 |
| Typing indicators in list and header | 🟡 |
| Context menu: pin, mute (1h/8h/2d/forever), mark read/unread, archive, add to folder, block, clear history, delete/leave | 🟡 |
| Drag-and-drop reordering of pinned chats | 🟡 |
| Contacts list, call history (read-only), Saved Messages, archive | 🟡 |
| New message / group / channel / secret chat | 🟡 |
| Global search (chats, contacts, public usernames, messages) | 🟡 |

## Messaging
| Feature | Status |
|---|---|
| Virtualised, bottom-anchored history with paging both directions, date + unread separators | 🟡 |
| Text with entities (bold/italic/underline/strike/code/pre/spoiler/links/mentions/hashtags), colour emoji | 🟡 |
| Markdown composer via TDLib `parseMarkdown`; shortcuts Ctrl+B/I, Ctrl+Shift+X/M/P, Ctrl+K | ✅ parsing tests / 🟡 UI |
| Send, reply, edit (incl. ↑ to edit last), delete (for me / everyone), forward (multi-target, hide sender), select mode | 🟡 |
| Silent send, schedule, send when online, scheduled-messages list | 🟡 |
| Drafts synced via TDLib (load + debounced save) | 🟡 |
| Long messages split at 4096 chars preserving formatting | ✅ tests |
| Delivery state from TDLib (pending / sent / read / failed + retry) | 🟡 |
| Reactions (display, toggle, quick-reaction row) | 🟡 |
| Pinned bar (cycle through pins), pin/unpin with options | 🟡 |
| In-chat search with next/previous | 🟡 |
| Link previews, replies (jump to original), forwards, via-bot, signatures, views, edited | 🟡 |
| Polls (vote/results), locations (open map on click), contacts, calls, dice | 🟡 |
| Service messages (joins, pins, title changes…) | ✅ text tests / 🟡 UI |
| Translate message (Telegram translation) | 🟡 |
| Report (server-driven reasons) | 🟡 |
| Export chat as text | 🟡 |
| Unsupported message types shown with an explicit notice | 🟡 |

## Media & files
| Feature | Status |
|---|---|
| Photos/videos/GIFs with blurred mini-thumbnails, spoilers, albums | 🟡 |
| Auto-download rules (per chat type, size limits) | 🟡 |
| Documents/audio with live download progress, open, save as, show in folder | 🟡 |
| Dangerous file types require confirmation before opening | 🟡 |
| Media viewer: zoom, pan, navigation, video controls, save, copy, open externally | 🟡 |
| Voice messages: waveform, playback (Media Foundation; falls back to default player) | ✅ waveform tests / 🟡 |
| Upload photos/videos/files (picker, drag-and-drop, paste image), caption, album grouping, compression toggle | 🟡 |
| Stickers (static WebP; animated show static thumbnail), saved GIFs | 🟡 |
| Downloads list, storage stats, clear cache | 🟡 |

## Groups, channels, profiles
| Feature | Status |
|---|---|
| Profile panel: bio/description, username, phone (per privacy), invite link, members with roles, shared media/files/links/music/voice | 🟡 |
| Join / leave, mute bar for channels, join requests | 🟡 |
| Block / unblock, start secret chat | 🟡 |

## Notifications & settings
| Feature | Status |
|---|---|
| Windows toasts from TDLib's notification manager (respects Telegram mute rules); reply & mark-read from toast; click opens chat | 🟡 |
| Taskbar overlay badge, flash, tray tooltip | 🟡 |
| Settings: account, notifications (local + Telegram scope), privacy rules, blocked users, sessions, appearance, chat, data/storage, proxy, shortcuts (rebindable), language, advanced | 🟡 (local settings ✅) |

## Not supported in this beta
| Feature | Why / alternative |
|---|---|
| ⛔ Voice/video calls, video chats | Requires tgcalls media stack. Call history is shown; calls must be placed from an official app. |
| ⛔ Recording voice/video messages | Needs an Opus encoder; playback works. Planned. |
| ⛔ Animated (TGS/WebM) sticker playback | Static thumbnail shown. |
| ⛔ Stories, Premium purchases, payments, bots' web apps, inline bot queries | Out of beta scope; messages state "not supported yet". |
| ⛔ Forum topic navigation | Topics' messages appear in the main history. |
| ⛔ Message text selection inside a bubble | Use *Copy Text* or multi-select → Copy. |
| ⛔ Interface languages other than English | Region formats follow Windows. |
| ⛔ Local passcode lock | Planned. |
