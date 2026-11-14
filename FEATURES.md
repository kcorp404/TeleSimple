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
| Phone login (real account) | ✅ |
| QR login, code resend, 2FA password, password recovery, email code, registration | 🟡 |
| Wrong DB key → error screen with "reset local data" (no silent data loss) | ✅ tests |
| Session persistence across launches | ✅ (signed-in, many restarts) |
| Network change → `setNetworkType`; connection state shown in title bar | 🟡 |
| Multiple accounts (up to 4), switching, add/cancel account | 🟡 |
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
| Contacts list, call history (read-only), archive | 🟡 |
| New message / group / channel / secret chat | 🟡 |
| Global search (chats, contacts, public usernames, messages) | ✅ real account |

## Messaging
| Feature | Status |
|---|---|
| Virtualised, bottom-anchored history, date separators | ✅ real account |
| Paging both directions, unread separator | 🟡 |
| Text with entities (bold, links, mentions), colour emoji in light/dark | ✅ real account |
| Other entities (code/pre/spoiler/hashtags) | 🟡 |
| Markdown composer via TDLib `parseMarkdown` (bold/italic/strike/code/spoiler/links sent and rendered) | ✅ real account |
| Send (with markdown formatting), reply (Ctrl+↑/↓ picks the target), edit (↑ edits last) | ✅ real account |
| Delete (for me / everyone), forward (multi-target, hide sender), select mode | 🟡 |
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
| Auto-download rules (per chat type, size limits) | 🟡 |
| Documents/audio with live download progress, open, save as, show in folder | 🟡 |
| Dangerous file types require confirmation before opening | 🟡 |
| Media viewer: zoom, pan, navigation, video controls, save, copy, open externally | 🟡 |
| Voice messages: waveform, playback (Media Foundation; falls back to default player) | ✅ waveform tests / 🟡 |
| Upload image by paste with formatted caption | ✅ real account |
| Upload via picker / drag-and-drop, albums, send as file | 🟡 |
| Stickers (static WebP; animated show static thumbnail), saved GIFs | 🟡 |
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

## WhatsApp accounts (unofficial — use at your own risk)

WhatsApp support was added as a code adaptation and **has not been run against a WhatsApp account yet**;
everything below is 🟡 until it is.

| Feature | Status |
|---|---|
| Account-type choice on first run and in "Add account" | 🟡 |
| Link by QR code / by phone-number pairing code | 🟡 |
| Initial history sync, chat list, groups (names, members) | 🟡 |
| Send / receive text with WhatsApp formatting, replies, edits, delete for everyone | 🟡 |
| Photos, videos, GIFs, voice notes, audio, documents, stickers (receive); photos, videos, audio, voice, files (send) | 🟡 |
| Reactions, read receipts (optional), typing indicators, presence | 🟡 |
| Pin, mute, archive, mark unread (synced with the phone) | 🟡 |
| Notifications with reply / mark as read | 🟡 |
| Profile: name and About | 🟡 |
| Unlink (log out) and local data reset | 🟡 |
| Polls (view-only text), locations, contacts | 🟡 |
| Create groups, calls, status/updates, channels (newsletters), communities, profile photos, blocking, forwarding | ⛔ |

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
