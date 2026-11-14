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
