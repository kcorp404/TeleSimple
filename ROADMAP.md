# Roadmap

## Done — 0.9.0-beta.1
- [x] Phase 1 — architecture, TDLib integration strategy, docs
- [x] Phase 2 — shell, design system, theming, TDLib session, auth flow, persistence
- [x] Phase 3 — chat list, history, composer, send/receive, drafts, delivery state, search, attachments
- [x] Phase 4 — media viewer, reactions, forwarding, pins, groups/channels panel, notifications, settings, multi-account
- [x] Phase 6 — self-contained publish + per-user installer, release notes

## Next — beta 2 (priority order)
1. **Signed-in verification pass** on a real account (see `docs/TESTING.md`) and fixes from it.
2. Voice message recording (Opus encoder) and video-note playback polish.
3. Message text selection inside bubbles.
4. Forum topics browser; message threads/comments view for channels.
5. Local passcode lock (Ctrl+L) with DPAPI-wrapped key.
6. Animated stickers (Lottie/WebM) with a lightweight renderer.
7. UI automation tests (FlaUI) for the signed-in shell.
8. Localisation framework (strings are already centralised in views).

## Calls, WhatsApp and recent additions

- Place real Telegram calls (audio + video) and fix what that turns up.
- Run the WhatsApp path against a real account (names, read sync, avatars, polls, groups).
- Run the Signal path against a real account (linking, receipts, read sync, groups, attachments); Signal polls,
  stickers as images, and pin/mute/archive sync once signal-cli exposes them.
- Stories viewer, bot web apps (WebView2), group video chats, WebM video stickers, round video recording.
- WhatsApp calls in TeleSimple (whatsapp-rust has a VoIP module; needs audio I/O and UI).

## Later
- Chat folder editor, archive settings, auto-delete timers, admin rights editor.
- Code signing for the installer.
