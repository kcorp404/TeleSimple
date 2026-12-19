# Testing

## Automated
```bash
dotnet test tests/TeleSimple.Tests
```
Covers (against the real `tdjson.dll`): TDLib init → `authorizationStateWaitPhoneNumber`, encrypted
database + key persistence across restarts, wrong-key handling, Telegram markdown parsing round-trip,
requests after close; chat ordering and archive moves through `TdCache`; read/unread, user status,
scope mute fallback; message previews and service texts; error mapping (flood wait, auth codes);
settings persistence and corruption recovery; DPAPI secrets; API credential validation; account
registry; log redaction; long-message splitting; voice waveform decoding.

## View self-test
```bash
TeleSimple.exe --selftest-views
```
Exit code is the number of views/templates that failed to load (details in the log).

## Manual checklist (requires a real Telegram account)
Run with a fresh data folder to also test first-run: `set TELESIMPLE_HOME=%TEMP%\ts-test`.

### Sign-in & session
- [ ] First run shows API credentials screen; invalid values are rejected with a message.
- [ ] Phone sign-in: code arrives, wrong code shows "That code is incorrect", correct code signs in.
- [ ] 2FA account: password prompt, hint shown, wrong password error, correct password signs in.
- [ ] QR sign-in from phone (Settings → Devices → Link Desktop Device).
- [ ] Quit (tray → Quit) and relaunch: lands directly in chats, no sign-in.
- [ ] Settings → My account → Log out returns to sign-in; data folder for the slot is cleaned by TDLib.
- [ ] Add a second account, switch between them, cancel adding an account.

### Chats
- [ ] Chat list loads, order matches the phone; pinned chats on top; scrolling loads more.
- [ ] Rail filters (Personal / Groups / Channels / Unread) and your Telegram folders show the right chats.
- [ ] Unread badges, muted grey badge, mention @, draft prefix, delivery ticks, online dot are correct.
- [ ] Context menu: pin/unpin, mute for 1h and unmute, mark unread/read, archive/unarchive, add to folder.
- [ ] Drag a pinned chat to reorder; order syncs to the phone.
- [ ] Typing in another client shows "typing…" in the list and the header.
- [ ] Global search finds chats, contacts, public @usernames and messages; clicking a message jumps to it.

### Messaging
- [ ] Opening a chat with unread messages scrolls to "Unread messages"; reading marks them read on the phone.
- [ ] Send text (Enter), newline (Shift+Enter); formatting shortcuts produce bold/italic/code/spoiler.
- [ ] Reply (double-click or menu), edit (menu or ↑), delete for me / for everyone, forward to 2 chats.
- [ ] Silent send, schedule for +5 min (appears in Scheduled messages, sends on time), send when online.
- [ ] Draft typed here appears on the phone and vice versa.
- [ ] Send while offline (disable network): message shows clock, sends after reconnect; title bar shows "Waiting for network…".
- [ ] Reactions: add from menu, toggle off by clicking the pill.
- [ ] Pin a message: pinned bar appears; unpin.
- [ ] In-chat search (Ctrl+F) with older/newer navigation.
- [ ] Polls: vote, see results.

### Media & files
- [ ] Photo/album thumbnails load; opening shows the viewer; zoom, pan, ←/→, save, copy.
- [ ] Video plays in the viewer with seek/volume; GIF plays inline.
- [ ] Document downloads with progress; open; save as; show in folder; `.exe` asks before opening.
- [ ] Voice message plays with waveform progress.
- [ ] Send photos (album), a PDF, a pasted screenshot, drag-and-drop files; captions; "compress" off sends as files.
- [ ] Stickers and saved GIFs from the emoji panel send correctly.

### Groups, channels, profile
- [ ] Profile panel shows bio/description, members with roles, shared media/files/links.
- [ ] Join a public channel; leave it; channel shows Mute/Unmute bar instead of composer.
- [ ] Start a secret chat; it's labelled end-to-end encrypted and lock icons show.

### Notifications & Windows integration
- [ ] Incoming message while the window is in the background shows a toast; clicking opens the chat.
- [ ] Reply from the toast sends the message; "Mark as read" marks it read.
- [ ] Muted chats don't notify; taskbar badge shows the unread count.
- [ ] Close button hides to tray (setting on); tray click restores; second launch focuses the existing window.
- [ ] Light/dark/system theme and accent change live; font size and compact mode apply.
- [ ] Window resizes down to ~420 px: single-column layout with back button.
- [ ] Hover the maximise button: Windows 11 snap layout flyout appears.
# WhatsApp beta.9 regression checklist

- Mute and unmute a chat on your phone while TeleSimple is open, restart TeleSimple, then repeat
  with TeleSimple offline. Confirm the badge and notification policy agree after reconnecting.
- Set an 8-hour mute from TeleSimple; confirm it on the phone. Check a timed mute expires in the
  desktop UI without reopening the app. Settings → Notifications → Sync WhatsApp chat settings
  should restore the phone's current settings if the local state has drifted.
- React to an old photo on the phone, change the emoji, then remove it. Check after loading older
  history and after restarting. Repeat in a group and a direct chat.
- Send a photo from TeleSimple and react to it immediately from another account/device. Confirm
  one photo bubble remains, including after restarting. Existing duplicate IDs are repaired when
  the affected chat's history is loaded.
- On macOS, check WhatsApp's Linked devices list for Chrome on Mac OS after a fresh link; verify
  text/photo send, received media download, reactions, mute/unmute, account switching and restart.
- Automated tests exercise controlled bridge events; these live-device checks still require real
  accounts. Do not use production session folders for automated smoke tests.
