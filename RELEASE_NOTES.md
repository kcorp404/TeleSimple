# TeleSimple 0.9.0-beta.3 — WhatsApp daily-use update

WhatsApp accounts behave more like a full replacement client:

- **Older history**: scrolling past what's stored asks your phone for older messages (phone online; rate-limited).
- **Media**: expired photos/videos are re-requested from the sender's phone; large files stream to disk instead of
  memory; what you send now carries dimensions, a preview thumbnail, duration and the voice waveform, and replies
  with media keep their quote.
- **More message types**: albums, round video messages, live locations, group invites, events, disappearing-message
  changes. Invisible housekeeping messages no longer show as "unsupported".
- **Link previews** on links you send (fetched from this PC; uses the existing setting).
- **Mentions** show names; mentions and replies to you notify even in muted groups. Optional quiet mode: one
  notification per chat, then silence for 10 minutes.
- **Ticks**: delivered (grey) and read are now distinct.
- **Stability**: messages to a chat send in order; history sync no longer resets pins/mute/archive/unread; duplicate
  chats for the same person are merged; reconnects after network changes; the WhatsApp component restarts itself if
  it stops; a calm banner (with "Use here") when the same link becomes active elsewhere.
- **Privacy**: local WhatsApp history is now encrypted at rest with a key protected by Windows.

# TeleSimple 0.9.0-beta.1 — release notes

First public beta of TeleSimple, an unofficial native Windows Telegram client built on TDLib 1.8.69.

## Highlights
- Native WPF client with a restrained, premium design; light, dark and system themes; six accent colours.
- Sign in by phone, QR code, two-step verification, email code, or create a new account.
- Full chat list with folders, filters, pins (drag to reorder), archive, mute, typing indicators.
- Messaging: formatting, replies, edits, deletes, forwards, reactions, pins, schedule / silent send,
  drafts synced with your other devices, in-chat and global search.
- Media: photos, albums, videos, GIFs, files, voice messages, stickers; media viewer; uploads via
  picker, drag-and-drop and paste.
- Windows integration: toasts with reply and mark-as-read, taskbar badge, tray, Snap Layouts, startup launch.
- Privacy: encrypted local database, DPAPI-protected secrets, no telemetry.

## Requirements
Windows 10 version 1809 or later, or Windows 11 (x64). Your own Telegram API ID and hash from my.telegram.org.

## Known limitations
- Calls, video chats, stories, payments and bot web apps are not supported.
- Voice/video message recording is not available yet (playback is).
- Animated stickers display as static images.
- Text inside a message bubble can't be partially selected; use Copy Text or multi-select.
- English interface only.
- Ogg/Opus voice playback uses Windows' codecs; on systems without them TeleSimple hands the file
  to your default player.
- This beta has been verified with automated tests and on the sign-in path; the signed-in workflows
  are implemented against TDLib but still need wider real-account testing — see FEATURES.md.

Please report problems with the log file from *Settings → Advanced → Open logs* (logs never contain
message text, codes or passwords).
