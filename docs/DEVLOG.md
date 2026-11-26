# Development log

## 2026-11-13 — beta 1

**Environment.** Windows 11 26200, .NET SDK 10.0.402, VS 2022 C++ redist (for TDLib's MSVC runtime),
Inno Setup 6. Telegram Desktop installed at `%APPDATA%\Telegram Desktop` (used as reference).

**TDLib strategy.** Building TDLib from source (vcpkg + OpenSSL + gperf, ~1 h) was unnecessary:
`tdlib.native.win-x64 1.8.69` ships `tdjson.dll` + OpenSSL 3 + zlib built from the same commit as the
`TDLib 1.8.69` .NET bindings (tdsharp). TDLib needs the MSVC runtime, which is deployed app-local.

**Stack.** WPF on .NET 10 chosen over WinUI 3 (deployment complexity, list virtualisation for
reverse-scrolling chat) and Rust/C++ (UI toolkit maturity, velocity). See ARCHITECTURE.md.

### Reference findings (REA skill on the installed Telegram Desktop)
The shipped `Telegram.exe` (250 MB, Qt, x64) was inspected with REA (`inspect_pe_resources`:
icon group + version resources only) and its embedded English string table and shortcut table
were extracted from the binary. Native UI observation in REA is macOS-only, so behaviour came from
the shipped artifact's data rather than runtime capture. Findings applied:

- **Message context menu order:** Reply · Quote & Reply · Edit · Forward · Send Now/Reschedule (scheduled) ·
  Delete · Select · Report · Pin/Unpin · Copy Selected Text · Copy Text · Copy Message Link · Save As… /
  Show in Folder / Copy Image (media). TeleSimple uses: reactions row, Reply, Edit, Copy Text, Copy Message
  Link, Pin, Forward, Select, Translate, file actions, Report, Delete (destructive last, in red).
- **Multi-select actions:** Forward Selected · Delete Selected · Clear Selection → TeleSimple's selection bar.
- **Chat list menu:** Pin/Unpin, Mark as read/unread, Archive, Mute notifications, Add to folder,
  Clear history, Delete chat / Leave group / Block user.
- **Send button menu:** "Send without sound", "Schedule message", "Send when online" (private chats);
  schedule dialog = day + time.
- **Composer placeholder:** "Write a message…", "Broadcast a message…" for channels.
- **Pinned bar:** "Pinned message #N"; clicking cycles to the previous pin.
- **Shortcut table** (strings in the binary): ctrl+0 (Saved Messages), ctrl+1…9 (folders), ctrl+pgup/pgdown
  and alt+up/down (switch chats), ctrl+f, ctrl+w/ctrl+f4, ctrl+m, ctrl+q, ctrl+k, ctrl+shift+x/m/p
  (strike/mono/spoiler formatting). TeleSimple uses the same defaults, rebindable in Settings.
- **Settings structure:** My Account · Notifications · Privacy and Security · Chat Settings · Folders ·
  Advanced (Data and storage, Version) · Active sessions · Language. TeleSimple mirrors this grouping.
- **Profile tabs:** Media · Files · Links · Music · Voice · Groups in common → TeleSimple's "Shared" tabs.

### Decisions & notes
- History list is a vertically flipped virtualised ListBox (newest = index 0) so new messages never
  cause scroll jumps and older pages append at the end. Wheel and PageUp/Down are re-inverted with a
  small smooth-scroll animator.
- WPF can't draw colour emoji; Emoji.Wpf renders Segoe UI Emoji COLR glyphs inline.
- Notifications use TDLib's own notification manager so Telegram's mute/scope/mention rules apply.
- Message capabilities (edit/delete-for-all/pin/forward…) come from `getMessageProperties` (TDLib 1.8.69
  moved them off the Message object), queried when the context menu opens.
- A style key collided with a brush key (`Text.Secondary`) and crashed the first launch; styles that
  share names with brushes are now avoided (`Text.Muted`).

### Measurements (Release, self-contained, R2R, this machine)
- Cold start to window: ~0.7 s. Private memory at the sign-in screen: ~100 MB. Idle CPU: <0.5 %.
- Installer 68 MB; installed size 253 MB (self-contained .NET + TDLib).

### End-to-end attempt on Telegram's test data centre
- Launched the real UI with `TELESIMPLE_TEST_DC=1` and TDLib's published sample API id, driven by
  Windows UI Automation. Verified against Telegram's servers: phone submission → `authorizationStateWaitCode`
  (code length 5), wrong code → "That code is incorrect", "Wrong number?" back-navigation, and session
  persistence across an app restart (resumed at the code step).
- The documented test code (DC digit ×5) was rejected with `PHONE_CODE_INVALID` on DC 1 and DC 2. Telegram
  disabled test-DC test accounts in 2025 (tdlib/td#3083, #3564); a real phone number is now required.
  Signed-in screens therefore still need a real-account pass (docs/TESTING.md).
- Added `TeleSimple.exe --selftest-views`: instantiates every view, message/media template and dialog in
  light and dark themes and fails on XAML resource/template errors. Passes (0 failures).
- Manual review of signed-in paths found and fixed: composer hidden when empty (binding resolved against
  the composer's own `CanSend`), media-only bubbles not using the overlay timestamp (empty captions).

### Real-account verification (user signed in; read-only, nothing sent)
Verified live: phone sign-in, chat list and folder counts, opening chats, channel rendering (pinned bar,
links, link preview, reactions, views, edited/pinned markers, service messages, Mute bar), profile panel,
Settings (account, privacy rules, blocked users), Saved Messages, global search, single-instance restore,
session persistence. Sending/editing/uploading were deliberately not exercised on the user's account.

Fixed during the pass:
- Emoji drew as white silhouettes in dark theme: Emoji.Wpf tints colour glyphs with the inherited
  foreground on the GPU path → emoji inlines now get their own black foreground (reproduced and verified
  with an on-screen probe); emoji also inherit font size instead of freezing it.
- Emoji matcher was cached before `EmojiData.Load()`; now loads on demand and is pre-warmed at idle.
- Text inputs ~19 px too tall (scroll host reserved a scrollbar row) → minimal text-host template.
- Reaction pills centred instead of left-aligned; Log-out card text overlapped its button; profile
  encryption note clipped.
- Rail action items (Saved/Settings) stayed highlighted; rail, settings navigation and header toggles
  only worked via mouse commands → now driven by their selected/checked state, so keyboard and screen
  readers (UI Automation) work. Chat rows, messages and settings sections got accessible names.
- Saved Messages used a list glyph; now a drawn bookmark in the rail and avatar.

### Sending test (with the user's alt account, at the user's request)
Sent to the user's second account: formatted text (bold/italic/strike/code/spoiler,
colour emoji, link + link preview), an edit via ↑, a pasted PNG with an italic caption, a reply via
Ctrl+↑, and a ❤ reaction via Shift+F10 → React. All confirmed by TDLib (delivery ticks, edited marker,
reply header, reaction state survives restart).

Fixed: chat-list prefix lost its space ("You:text" — XAML StringFormat trims trailing spaces); header
status went stale on full `updateUser` (now also listens to UserChanged; profile panel too); media
without caption sat in a padded frame (now edge-to-edge, images flush with bubble edges); link preview
card text was centred and the timestamp overlapped it; timestamp collided with text when "edited"/views
were shown (reserve is now computed from the stamp's contents); composer showed a focus outline.
Added: Ctrl+↑/↓ reply targeting (Telegram Desktop behaviour) and keyboard/screen-reader message menu
(Shift+F10 / Menu key on a focused message).


## 2026-11-20 — WhatsApp daily-use pass (beta 3)

Benchmarked against ZapFast (native Rust WhatsApp client on whatsapp-rust) and, conceptually, Serein (Rust
Discord client). Kept what TeleSimple already did better (read state synced to the phone so its notifications
clear). Adopted the ideas that make those clients feel complete:

- From ZapFast: on-demand older history from the phone (rate-limited, never repeated once exhausted), expired-media
  re-upload, streaming downloads, link previews built locally, mention/reply notifications in muted groups, a
  "limit repeat notifications" option, encrypted local archive, LID chat merging.
- From Serein (architecture, not code): bounded in-memory working set with history read from disk, coalesced UI
  updates, a supervised connection with backoff, ordered single-attempt sends.

Glitch sources fixed from a code audit (no WhatsApp account was linked on this machine, so nothing was run live):
partial history chunks resetting chat state to defaults; housekeeping messages rendered as "unsupported";
concurrent sends reordering; `Update` leaving the store's indexes inconsistent after a reload; network changes
leaving the title bar on "Connecting…"; presence never re-announced after a reconnect (so typing indicators
stopped); "played on my other device" receipts counted as the contact reading; media replies dropping the quote.


## 2026-11-22 — Full emoji (beta 4)

The installed Segoe UI Emoji (1.70) is COLRv1 and reaches Emoji 17; Emoji.Wpf's parser and its Emoji 15.0 table
couldn't show all of it. Replaced it with a DirectWrite/Direct2D renderer (no new dependency), a generated catalogue
(`build/tools/make_emoji_catalog.py`, Emoji 15.0 data plus 15.1/16/17 additions) and a tokenizer. Coverage is checked
against the font at runtime: all 3,944 entries are showable here, 262 of them as flag tiles because Windows has no
flag glyphs. The reaction flow was exercised in the real chat view against an offline stand-in bridge
(`TELESIMPLE_WA_BRIDGE` + `TELESIMPLE_EMOJI_PROBE`), never against a live account.


## 2026-11-22 — Local colour emoji font and preview fix (beta 5)

The supplied font is a 256 MB CBDT font (12 strikes, 20-96 ppem) whose name table still says "Segoe UI Emoji", so
installing it would collide with the system font. `ColorBitmapFont` memory-maps it and reads cmap, GSUB ligatures and
PNG strikes directly. All 3,944 catalogue entries resolve and draw (0.2 ms each versus about 5 ms through Direct2D).

The "box" in chat-list previews came from plain `Run`s bypassing the emoji renderer; `RichText.Plain` now also works on
`Span`s. Previews were additionally truncated by UTF-16 unit, which could leave half a surrogate pair.


## 2026-11-22 — Emoji font download (beta 6)

Setup shows a disclaimer page and downloads the font from its GitHub release on every run, verifying a pinned SHA-256.
The app restores it in the background if it's missing or the wrong size.
