"""Single-account WhatsApp companion. All queue transitions run on one event loop."""
import asyncio
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import sqlite3
import ssl
import time
import uuid
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

ROOT = Path('/var/lib/telesimple')
BRIDGE = '/opt/telesimple/telesimple-wa'


class Queue:
    def __init__(self, root):
        self.root = root
        self.db = sqlite3.connect(root/'queue.db', isolation_level=None)
        self.db.execute("PRAGMA synchronous=FULL")
        self.db.execute("PRAGMA secure_delete=ON")
        self.db.execute("""CREATE TABLE IF NOT EXISTS jobs(
            id TEXT PRIMARY KEY, due INTEGER, state TEXT, sealed BLOB)""")
        self.db.execute("UPDATE jobs SET state='unknown' WHERE state='sending'")
        self.box = AESGCM((root/'key').read_bytes())
        self.me = ''
        self.qr = ''
        self.expiry = 0
        self.process = None
        self.pending = {}
        self.pair_until = 0
        self.paired = root/'linked'

    def unpack(self, job, due, blob):
        return json.loads(self.box.decrypt(blob[:12], blob[12:], f'{job}:{due}'.encode()))

    def request(self, r):
        op = r['op']
        if op in ('pair', 'status'):
            if op == 'pair' and not self.me:
                self.pair_until = time.time()+120
            return dict(me=self.me, qr=self.qr if self.expiry > time.time() and not self.me else '')
        owner, chat = r['owner'], r['chat']
        if not re.fullmatch(r'[0-9]+@s\.whatsapp\.net', owner) or not re.fullmatch(
                r'[0-9]+(?:-[0-9]+)?@(?:s\.whatsapp\.net|lid|g\.us)', chat):
            raise ValueError('Unsupported WhatsApp address.')
        if self.me and self.me != owner:
            raise ValueError('The linked phone differs from the active account.')
        if op == 'list':
            rows = []
            for job, due, state, blob in self.db.execute('SELECT * FROM jobs ORDER BY due'):
                data = self.unpack(job, due, blob)
                if data['owner'] == owner and data['chat'] == chat:
                    rows.append(dict(id=job, due=due, state=state, text=data['text']))
            return dict(jobs=rows, me=self.me)
        job = uuid.UUID(r['id']).hex
        prior = self.db.execute('SELECT due,state,sealed FROM jobs WHERE id=?', (job,)).fetchone()
        if op == 'cancel':
            if prior:
                data = self.unpack(job, prior[0], prior[2])
                if data['owner'] == owner and data['chat'] == chat and prior[1] == 'queued':
                    self.db.execute("DELETE FROM jobs WHERE id=? AND state='queued'", (job,))
                    return dict(cancelled=True)
            raise ValueError('Already processed or cancelled. Refresh the list.')
        if op != 'schedule' or not self.me:
            raise ValueError('Link the companion and wait for it to connect.')
        due, text = r['due'], r['text']
        data = dict(owner=owner, chat=chat, text=text)
        if prior:
            if prior[0] == due and self.unpack(job, due, prior[2]) == data:
                return dict(id=job, state=prior[1])
            raise ValueError('Request ID conflict.')
        if type(due) is not int or not 15 <= due-time.time() <= 366*86400:
            raise ValueError('Choose a future time within one year.')
        if not isinstance(text, str) or not text.strip() or len(text) > 4096:
            raise ValueError('Enter 1 to 4096 characters.')
        if self.db.execute('SELECT COUNT(*) FROM jobs').fetchone()[0] >= 500:
            raise ValueError('Queue is full.')
        nonce = os.urandom(12)
        sealed = nonce+self.box.encrypt(nonce, json.dumps(data).encode(), f'{job}:{due}'.encode())
        self.db.execute("INSERT INTO jobs VALUES(?,?,'queued',?)", (job,due,sealed))
        return dict(id=job, state='queued')

    async def supervise(self):
        while True:
            if not self.paired.exists() and self.pair_until < time.time():
                await asyncio.sleep(1)
                continue
            proc = await asyncio.create_subprocess_exec(
                BRIDGE, '--scheduler', '--db', str(self.root/'session.db'),
                stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.DEVNULL)
            self.process = proc
            try:
                while True:
                    try:
                        line = await asyncio.wait_for(proc.stdout.readline(), 5)
                    except asyncio.TimeoutError:
                        if not self.me and self.pair_until < time.time() and not self.paired.exists():
                            break
                        continue
                    if not line:
                        break
                    e = json.loads(line)
                    kind = e.get('t')
                    if kind == 'connected' and e.get('me'):
                        self.me, self.qr = e['me'], ''
                        self.paired.touch()
                    elif kind == 'qr':
                        self.me = ''
                        self.paired.unlink(missing_ok=True)
                        self.qr, self.expiry = e['code'], time.time()+e['timeout']
                    elif kind == 'resp':
                        f = self.pending.get(e['id'])
                        if f and not f.done():
                            f.set_result(e)
                    elif kind in ('logged_out','replaced','disconnected','banned','outdated','fatal'):
                        if kind in ('logged_out','banned','replaced'):
                            self.paired.unlink(missing_ok=True)
                            self.pair_until = 0
                        break
            finally:
                self.me = self.qr = ''
                self.process = None
                if proc.returncode is None:
                    proc.kill()
                await proc.wait()
            await asyncio.sleep(8)

    async def tick(self, now):
        self.db.execute("DELETE FROM jobs WHERE due<? AND state!='queued'", (now-86400,))
        self.db.execute("UPDATE jobs SET state='expired' WHERE state='queued' AND due<?", (now-900,))
        if not self.me or not self.process:
            return
        for job,due,blob in self.db.execute("SELECT id,due,sealed FROM jobs WHERE state='queued' AND due<=? ORDER BY due",(now,)).fetchall():
            data = self.unpack(job,due,blob)
            if data['owner'] != self.me:
                continue
            # Commit the claim before touching WhatsApp. Never auto-retry an uncertain send.
            self.db.execute("UPDATE jobs SET state='sending' WHERE id=?", (job,))
            result = 'unknown'
            try:
                future = asyncio.get_running_loop().create_future()
                self.pending[job] = future
                payload = dict(id=job, cmd='send_text', chat=data['chat'], text=data['text'])
                self.process.stdin.write(json.dumps(payload).encode()+b'\n')
                await self.process.stdin.drain()
                reply = await asyncio.wait_for(future, 60)
                if reply.get('ok') and reply.get('data',{}).get('message_id'):
                    result = 'sent'
                elif not reply.get('ok'):
                    result = 'failed'
            except (OSError, asyncio.TimeoutError, RuntimeError):
                pass
            finally:
                self.pending.pop(job, None)
                if result == 'sent':
                    data['text'] = ''
                    nonce = os.urandom(12)
                    blob = nonce+self.box.encrypt(nonce,json.dumps(data).encode(),f'{job}:{due}'.encode())
                self.db.execute('UPDATE jobs SET state=?, sealed=? WHERE id=?',(result,blob,job))
            break

    async def worker(self):
        while True:
            await self.tick(int(time.time()))
            await asyncio.sleep(1)


async def main():
    q = Queue(ROOT)
    digest = (ROOT/'token.sha256').read_text().strip()
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_3
    ctx.load_cert_chain(ROOT/'cert.pem', ROOT/'server.pem')

    async def client(reader, writer):
        try:
            try:
                r = json.loads(await asyncio.wait_for(reader.readline(),10))
                if not hmac.compare_digest(hashlib.sha256(r.pop('token').encode()).hexdigest(), digest):
                    return
                answer = q.request(r)
            except (KeyError, TypeError, AttributeError, json.JSONDecodeError, asyncio.TimeoutError):
                return
            except ValueError as e:
                answer = {'error': str(e)}
            writer.write(json.dumps(answer,ensure_ascii=False).encode()+b'\n')
            await writer.drain()
        finally:
            writer.close()

    server = await asyncio.start_server(client,'0.0.0.0',8443,ssl=ctx,ssl_handshake_timeout=8)
    async with server:
        await asyncio.gather(server.serve_forever(),q.supervise(),q.worker())


if __name__ == '__main__':
    asyncio.run(main())
