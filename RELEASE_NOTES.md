# TeleSimple Windows 0.9.0-beta.14

- Experimental WhatsApp calls on Windows. Start a voice or video call from a private chat, or start a voice call from a group. Starting a group call asks for confirmation before ringing the group.
- Answer an incoming video call with voice alone or with your camera. Use the camera button during a private call to request or accept video.
- Choose your microphone, speaker and camera in Settings → Calls. Switching accounts, locking the app or closing the call ends it.
- Updated the WhatsApp bridge to whatsapp-rust 0.9.0. Calling has been tested with simulated events and local media only.

# TeleSimple Windows 0.9.0-beta.13

- Consecutive WhatsApp photos from the same sender now share one gallery in chat. Photos stay together across history pages when they arrive up to two minutes apart on the same day.
- Choose **View all** to browse the grid. Open a photo, use the arrow keys to move through the batch, and press Esc to return to the grid.
- **Save all images** saves the gallery to a folder you choose. Existing files are preserved. You can cancel, resume or retry just the missing photos while the viewer stays open.

# TeleSimple Windows 0.9.0-beta.12

- Choose **Send as document** in the photo and video preview to send the selected items as files.
- Add account now opens the service picker even when you already have several accounts.

# TeleSimple Windows 0.9.0-beta.11

- Photos, videos, animations, round videos and PDFs open in the same resizable viewer. F11 switches to full screen. Escape returns to the window, then closes it.
- Use the arrows or thumbnails to move between attachments. Show in chat returns to the original message. WhatsApp now finds nearby attachments in both directions.
- PDFs open with the entire page visible. Page Up and Page Down move through the document. Fit width enlarges text for reading.
- Captions sit below the picture. Voice messages and music still play in chat, with a separate audio gallery available from Preview.

# TeleSimple Windows 0.9.0-beta.10 and macOS 0.10.0-beta.1

- WhatsApp reactions now follow a contact from their private ID to their phone number even when
  the reaction arrives before the photo. A late mute acknowledgement respects a newer phone change.
- Both desktops offer a one-week mute and allow duration changes without unmuting first.
- Mac sends a timed mute with its actual expiry, shows sync progress in Settings → Accounts,
  and updates reactions and receipts without treating them as new incoming messages.

# TeleSimple macOS 0.10.0-beta.1 — native Rust + Swift

- Replaced the reduced Avalonia preview with a native SwiftUI/AppKit interface and Rust service.
- Added Signal, native voice recording/media/PDF viewing, notifications with reply/read actions,
  profiles/settings, message actions, Telegram scheduling/topics/inline bots and native call controls.
- Added Keychain-backed keys and API credentials, encrypted Rust state, account isolation and safe cache eviction.
- Preserved WhatsApp mute/reaction/sent-echo repairs in the new backend, with additional ordering,
  identity-merge, history/unread and media regression coverage. WhatsApp presents as Chrome on Mac OS.
- Actions builds, signs and verifies the Apple-silicon DMG, tests packaged engines/codecs and renders
  offline light/dark conversations. Live account parity requires the checks in
  [MACOS-PARITY.md](docs/MACOS-PARITY.md); the build is not notarized.

# TeleSimple 0.9.0-beta.9 — WhatsApp sync repairs and a macOS desktop preview

- Updated the WhatsApp bridge to pinned whatsapp-rust 0.8.0, including the current encrypted-reaction handling.
- Mute/unmute app-state updates take precedence over older history chunks. Timed mutes refresh the UI when
  they expire; mute timestamps survive restart and LID/phone-number chat merges. The first upgrade replays
  WhatsApp's chat-settings snapshot to repair missed state. Settings → Notifications → **Sync WhatsApp chat
  settings** can request another replay.
- Import reactions from history and embedded message metadata, retain reactions received before their target,
  and ignore older reactions after a newer change/removal.
- Merge early sent-message echoes by WhatsApp message ID instead of retaining two copies of a photo. Existing
  locally duplicated IDs are repaired when that chat's history is loaded, retaining reactions and local files.
- Added regression coverage for these sync paths and platform-specific browser identity.
- Added an Avalonia macOS desktop preview for Telegram and WhatsApp, packaged as a self-contained Apple-silicon
  `.app` in a DMG by GitHub Actions. Mac builds register as Chrome on Mac OS and use Chrome's macOS HTTP and
  WebSocket User-Agent. See [Mac installation and limitations](docs/MACOS.md).

These fixes have automated coverage; signed-in phone-to-desktop behavior still needs account testing.

# TeleSimple 0.9.0-beta.8 — Signal accounts (unofficial, use at your own risk)

- **Signal**, a third account type next to Telegram and WhatsApp. It links to your phone as a linked device,
  like Signal Desktop, and uses the same chat UI as WhatsApp accounts: local history, unread counts, ticks,
  notifications with reply, reactions, replies, edits, delete for everyone, formatting, mentions, media, voice
  notes, groups, profile photos, blocking and forwarding.
- It runs [signal-cli](https://github.com/AsamK/signal-cli), an independent open-source client that Signal doesn't
  make or support, so use it at your own risk. On first setup TeleSimple downloads signal-cli and a Java runtime
  (about 185 MB, SHA-256 checked) and checks for signal-cli updates once a day, because Signal stops accepting
  old clients.
- Signal only gives linked devices messages sent after linking; older chats stay on your phone.

# TeleSimple 0.9.0-beta.7 — PDF previews and inline voice messages

- **PDF previews** (Telegram and WhatsApp): a PDF shows its first page in the chat, and opening it shows every page in
  TeleSimple's own viewer (zoom, page counter, Save as, Open in your PDF app). Pages are drawn by the renderer from
  Carmine, K-CORP's PDF editor.
- **Voice messages play inside TeleSimple**: Ogg/Opus voice notes (and AMR, WebM audio) are decoded by a small bundled
  ffmpeg instead of showing "Ogg not supported" and opening another player. Audio files play inline too.
- The cross-platform core now runs on macOS (Apple silicon) for CI.

# TeleSimple 0.9.0-beta.6 — Apple emoji for everyone

- Setup now shows a disclaimer and downloads Apple Color Emoji (about 256 MB) from its GitHub release every time it
  runs. The app downloads it again by itself if it's ever missing. If a download fails, the Windows emoji font is used.

# TeleSimple 0.9.0-beta.5 — Apple emoji and flags

- Uses a colour emoji font placed in `%LOCALAPPDATA%\TeleSimple\fonts` when there is one, with real country flags.
  It loads privately, without being installed in Windows; without it TeleSimple uses the Windows emoji font.
- Fixed emoji showing as empty boxes in chat-list previews. Search results, link previews, polls, file names, toasts,
  menus and "typing" names now draw colour emoji too.
- Long previews are no longer cut through the middle of an emoji.

# TeleSimple 0.9.0-beta.4 — full emoji

- **Every emoji Windows has**, drawn by the Windows emoji font: 3,944 through Emoji 17, including all skin tones,
  in messages, chat names, reactions and the message box.
- **New emoji picker**: all categories in one scrolling list, search by name, recents that persist, a default
  skin tone, and right-click for an emoji's other skin tones.
- **Reactions**: a **+** on the reaction row opens every emoji; **Customize** edits your quick reactions, saved
  separately for Telegram and WhatsApp. Telegram only accepts the reactions each chat allows, so its picker shows those.
- Windows' font has no country flags: they appear as small code tiles here, and as real flags for people on other devices.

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
