#!/usr/bin/python3
"""TeleSimple experimental Linux front end for the Rust linked-device bridge."""
import collections
import fcntl
import json
import os
from pathlib import Path
import subprocess
import sys
import threading

import gi
gi.require_version("Gtk", "3.0")
from gi.repository import GdkPixbuf, GLib, Gtk
import qrcode

HERE = Path(__file__).resolve().parent
DISCLAIMER = """Unofficial WhatsApp client. Third-party clients can put your account at risk.
This preview supports one linked device and text only. Session data is stored on
this computer without a separate app password. Unlink from your phone to revoke access."""


def qr_image(code):
    qr = qrcode.QRCode(box_size=1, border=4)
    qr.add_data(code)
    qr.make(fit=True)
    rows = qr.get_matrix()
    n = len(rows)
    data = bytes(0 if dark else 255 for row in rows for dark in row for _ in range(3))
    pix = GdkPixbuf.Pixbuf.new_from_bytes(GLib.Bytes.new(data),
        GdkPixbuf.Colorspace.RGB, False, 8, n, n, 3 * n)
    size = n * max(1, 280 // n)
    return pix.scale_simple(size, size, GdkPixbuf.InterpType.NEAREST)


class Desktop(Gtk.Window):
    def __init__(self):
        super().__init__(title="TeleSimple  ·  Linux preview")
        self.set_default_size(930, 620)
        self.set_icon_from_file(str(HERE / "Logo.png"))
        self.process = None
        self.lock = None
        self.current = None
        self.connected = False
        self.chats = {}
        self.pending = {}
        self.counter = 0
        self.history = collections.defaultdict(dict)
        self.blocked = set()
        self.connect("destroy", self.close)
        self.stack = Gtk.Stack()
        self.add(self.stack)
        welcome = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=18,
                          halign=Gtk.Align.CENTER, valign=Gtk.Align.CENTER)
        self.stack.add_named(welcome, "welcome")
        self.qr = Gtk.Image.new_from_pixbuf(GdkPixbuf.Pixbuf.new_from_file_at_scale(
            str(HERE / "Logo.png"), 84, 84, True))
        welcome.add(self.qr)
        self.notice = Gtk.Label(label="TeleSimple for WhatsApp  ·  Experimental")
        welcome.add(self.notice)
        welcome.add(Gtk.Label(label=DISCLAIMER, justify=Gtk.Justification.CENTER))
        self.start = Gtk.Button(label="Connect to WhatsApp")
        self.start.get_style_context().add_class("suggested-action")
        self.start.connect("clicked", self.connect_device)
        welcome.add(self.start)
        body = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10, margin=14)
        self.stack.add_named(body, "messages")
        self.status = Gtk.Label(xalign=0)
        body.add(self.status)
        pane = Gtk.Paned(orientation=Gtk.Orientation.HORIZONTAL)
        body.pack_start(pane, True, True, 0)
        sidebar = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        pane.pack1(sidebar, False, False)
        pane.set_position(265)
        self.search = Gtk.SearchEntry(placeholder_text="Search conversations")
        sidebar.add(self.search)
        self.list = Gtk.ListBox()
        self.list.set_filter_func(lambda row: self.search.get_text().casefold() in
            row.get_child().get_text().casefold())
        self.list.connect("row-selected", self.selected)
        self.search.connect("search-changed", lambda _: self.list.invalidate_filter())
        scroll = Gtk.ScrolledWindow()
        scroll.add(self.list)
        sidebar.pack_start(scroll, True, True, 0)
        panel = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10, margin_start=14)
        pane.pack2(panel, True, False)
        self.title_label = Gtk.Label(label="Choose a chat or enter a phone number", xalign=0)
        panel.add(self.title_label)
        self.view = Gtk.TextView(editable=False, cursor_visible=False,
            wrap_mode=Gtk.WrapMode.WORD_CHAR, pixels_below_lines=10,
            left_margin=14, right_margin=14, top_margin=14)
        scroll = Gtk.ScrolledWindow()
        scroll.add(self.view)
        panel.pack_start(scroll, True, True, 0)
        row = Gtk.Box(spacing=6)
        panel.add(row)
        self.entry = Gtk.Entry(placeholder_text="Message", max_length=4000)
        self.entry.connect("activate", self.send)
        row.pack_start(self.entry, True, True, 0)
        self.submit = Gtk.Button(label="Send")
        self.submit.get_style_context().add_class("suggested-action")
        self.submit.connect("clicked", self.send)
        row.add(self.submit)
        number = Gtk.Entry(placeholder_text="New chat  ·  +country code and number")
        sidebar.add(number)
        number.connect("activate", self.new_chat)
        self.stack.set_visible_child_name("welcome")
        self.refresh()

    def new_chat(self, entry):
        digits = entry.get_text().strip().removeprefix("+")
        if not digits.isascii() or not digits.isdigit() or not 7 <= len(digits) <= 15:
            self.status.set_text("Enter the full international phone number, digits only.")
            return
        jid = digits + "@s.whatsapp.net"
        self.search.set_text("")
        self.chat(jid, "+" + digits)
        self.list.select_row(self.chats[jid])
        entry.set_text("")

    def close(self, *_):
        if self.process:
            self.process.terminate()
        if Gtk.main_level():
            Gtk.main_quit()

    def connect_device(self, *_):
        self.start.set_sensitive(False)
        self.notice.set_text("Connecting…")
        root = Path(GLib.get_user_data_dir()) / "telesimple-linux"
        try:
            root.mkdir(mode=0o700, exist_ok=True, parents=True)
            if root.is_symlink() or root.stat().st_uid != os.getuid():
                raise PermissionError()
            root.chmod(0o700)
            self.lock = (root / "session.lock").open("a")
            fcntl.flock(self.lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.process = subprocess.Popen([str(HERE / "telesimple-wa"),
                "--db", str(root / "whatsapp.db")], stdin=subprocess.PIPE,
                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, cwd=root)
        except OSError:
            self.notice.set_text("Cannot start. Check for another open window or a storage error.")
            return
        threading.Thread(target=self.read, daemon=True).start()

    def read(self):
        for line in self.process.stdout:
            try:
                item = json.loads(line)
            except ValueError:
                continue
            GLib.idle_add(self.event, item)
        GLib.idle_add(self.event, {"t": "stopped"})

    def chat(self, jid, name=""):
        if jid not in self.chats:
            row = Gtk.ListBoxRow()
            row.jid = jid
            row.add(Gtk.Label(xalign=0, margin=10, max_width_chars=28, ellipsize=3))
            self.chats[jid] = row
            self.list.add(row)
            row.show_all()
        row = self.chats[jid]
        if name or not row.get_child().get_text():
            row.get_child().set_text((name + "  ·  " if name else "") + jid.split("@")[0])
            row.changed()

    def selected(self, _, row):
        if row is None:
            return
        self.current = row.jid
        self.entry.set_text("")
        self.title_label.set_text(row.jid)
        self.refresh()

    def refresh(self):
        allowed = bool(self.connected and self.current and self.current not in self.blocked)
        self.entry.set_sensitive(allowed)
        self.submit.set_sensitive(allowed)
        if self.current:
            buf = self.view.get_buffer()
            lines = sorted(self.history[self.current].values(), key=lambda x: x[0])
            buf.set_text("\n".join(text for _, text in lines[-300:]))
            self.view.scroll_to_mark(buf.get_insert(), 0.0, True, 0, 1)

    def send(self, *_):
        text = self.entry.get_text().strip()
        if not text or not self.submit.get_sensitive():
            return
        self.counter += 1
        cmd = dict(cmd="send_text", id=self.counter, chat=self.current, text=text)
        try:
            self.process.stdin.write((json.dumps(cmd) + "\n").encode())
            self.process.stdin.flush()
        except OSError:
            self.status.set_text("Connection lost. Check your phone before trying again.")
            return
        self.pending[self.counter] = self.current, text
        self.entry.set_text("")
        self.status.set_text("Sending…")

    def message(self, jid, item):
        history = self.history[jid]
        kind = item.get("kind")
        if kind == "ephemeral" or item.get("expiration"):
            if item.get("expiration"):
                self.blocked.add(jid)
            return
        if kind in ("revoke", "edit"):
            key = item.get("target")
            if key in history:
                stamp, _ = history[key]
                history[key] = stamp, ("Deleted" if kind == "revoke" else
                                      "Edited  ·  " + item.get("text", ""))
            return
        if kind != "text":
            return
        who = "You" if item.get("from_me") else (item.get("sender") or jid).split("@")[0]
        history[item["id"]] = item.get("ts") or 0, who + "   " + item.get("text", "")
        if len(history) > 500:
            del history[min(history, key=lambda key: history[key][0])]

    def event(self, item):
        t = item.get("t")
        if t == "qr":
            self.notice.set_text("On your phone, open Linked devices → Link a device")
            self.qr.set_from_pixbuf(qr_image(item["code"]))
        elif t == "connected":
            self.connected = True
            self.qr.clear()
            self.stack.set_visible_child_name("messages")
            self.status.set_text("WhatsApp connected  ·  Text preview  ·  History may be incomplete")
            self.refresh()
        elif t in ("disconnected", "outdated", "banned", "pair_error", "fatal",
                   "replaced", "logged_out", "stopped"):
            self.connected = False
            self.qr.clear()
            msg = "WhatsApp  ·  " + t.replace("_", " ") + ". Check your phone."
            self.notice.set_text(msg)
            self.status.set_text(msg)
            if t in ("logged_out", "banned", "replaced"):
                self.stack.set_visible_child_name("welcome")
                self.destroy()
                return
            self.refresh()
        elif t in ("chat", "msg"):
            jid = item.get("jid") or item.get("chat") or ""
            if not jid.endswith(("@s.whatsapp.net", "@lid", "@g.us")):
                return
            self.chat(jid, item.get("name"))
            if item.get("read_only") or item.get("ephemeral"):
                self.blocked.add(jid)
            for m in item["messages"] if t == "chat" else [item]:
                self.message(jid, m)
            if self.current == jid:
                self.refresh()
        elif t == "resp" and item.get("id") in self.pending:
            jid, text = self.pending.pop(item["id"])
            if item.get("ok"):
                self.message(jid, dict(kind="text", text=text, from_me=True,
                    id=item["data"]["message_id"], ts=GLib.get_real_time() // 1000000))
                self.status.set_text("Sent  ·  Delivery unconfirmed")
                self.refresh()
            else:
                self.status.set_text("Send failed. Check your phone before trying again.")
                if jid == self.current and not self.entry.get_text():
                    self.entry.set_text(text)


if __name__ == "__main__":
    os.umask(0o077)
    window = Desktop()
    window.show_all()
    if "--self-test" in sys.argv:
        window.event(dict(t="qr", code="offline-test"))
        window.event(dict(t="connected"))
        window.event(dict(t="chat", jid="42@lid", name="Test", messages=[
            dict(id="a", kind="text", text="Hello", ts=1)]))
        window.list.select_row(window.chats["42@lid"])
        assert window.current == "42@lid" and window.submit.get_sensitive()
        assert window.history["42@lid"]["a"][1].endswith("Hello")
        window.event(dict(t="msg", chat="42@lid", kind="revoke", target="a"))
        assert window.history["42@lid"]["a"][1] == "Deleted"
        import io
        from types import SimpleNamespace
        window.process = SimpleNamespace(stdin=io.BytesIO(), terminate=lambda: None)
        window.entry.set_text("A local test only")
        window.send()
        assert json.loads(window.process.stdin.getvalue()) == dict(
            cmd="send_text", id=1, text="A local test only", chat="42@lid")
        window.event(dict(t="resp", id=1, ok=True, data=dict(message_id="b")))
        assert window.history["42@lid"]["b"][1].endswith("A local test only")
        window.event(dict(t="msg", chat="42@lid", kind="ephemeral", expiration=60))
        assert not window.submit.get_sensitive()
        window.destroy()
    else:
        Gtk.main()
