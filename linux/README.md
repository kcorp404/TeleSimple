# TeleSimple for Linux · early preview

This is an unofficial, experimental **WhatsApp text-only** client using GTK 3 and TeleSimple's Rust bridge. It supports one linked device, QR pairing, viewing synced text during a session, search by chat and sending text. Linked-device history can be partial or absent on restart. Telegram, Signal, calls, attachments, persistent desktop history and Windows feature parity are unavailable.

WhatsApp does not permit third-party clients and your account could be restricted. Do not use this preview with a critical account or sensitive conversations. Avoid disappearing-message chats. Known expiring conversations are blocked for sending, but incomplete history may hide their settings. Verify the recipient and message state on your phone before resending. Linux packages are unsigned.

## Install

Use an x86-64 Linux desktop with glibc 2.39 or newer. Check the archive against SHA256SUMS-linux.txt from the release. Use the matching command in the download directory.

| System | Command |
| --- | --- |
| Ubuntu 24.04+ or Debian 13+ | `sudo apt install ./telesimple_0.1.0_amd64.deb` |
| Fedora | `sudo dnf install ./telesimple-0.1.0-1.x86_64.rpm` |
| Arch | `sudo pacman -U ./telesimple-0.1.0-1-x86_64.pkg.tar.zst` |
| Other | Install Python 3.10+, GTK 3 with PyGObject, Python qrcode and CA certificates. Extract TeleSimple-0.1.0-linux-x86_64.tar.gz and run `./telesimple.py` in the extracted folder. |

Open TeleSimple, select Connect to WhatsApp and use Linked devices on your phone to scan the code. To start a new conversation, enter an international number and press Enter. Check the full chat identifier before sending.

## Local storage

The Rust process stores linked-device session material in a permission-restricted directory under `$XDG_DATA_HOME/telesimple-linux` (normally `~/.local/share/telesimple-linux`). There is no separate app encryption layer. Protect your operating system account and disk. A session may appear as Chrome on Linux on the phone. To revoke access, unlink that device in WhatsApp on the phone, close TeleSimple, then remove its local data directory. Removing the package alone does not revoke a session.

## Build and test

Run `cargo build --release --locked --manifest-path native/wa-bridge/Cargo.toml` from the source tree, install the package tools in [.github/workflows/linux-desktop.yml](../.github/workflows/linux-desktop.yml), then run `bash linux/package.sh`. The build tests an extracted Debian package offline under Xvfb. Live pairing and delivery require manual testing. Report issues without real chat text, identifiers, QR codes, logs containing personal data, or session files.
