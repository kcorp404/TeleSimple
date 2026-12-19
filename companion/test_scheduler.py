import unittest, tempfile, os, time, uuid, json
from pathlib import Path
from types import SimpleNamespace
from scheduler import Queue


class QueueTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        (self.root/'key').write_bytes(os.urandom(32))
        self.q = Queue(self.root)
        self.addCleanup(self.q.db.close)
        self.q.me = '111@s.whatsapp.net'
        self.now = int(time.time())
        self.req = dict(id=uuid.uuid4().hex, owner=self.q.me, chat='222@s.whatsapp.net',
                        text='confidential text 🦁', due=self.now+60, op='schedule')
        self.sent = []
        self.q.process = SimpleNamespace(stdin=self)

    def write(self, row):
        self.sent.append(json.loads(row))

    async def drain(self):
        self.q.pending[self.sent[-1]['id']].set_result(dict(ok=True,data=dict(message_id='abc')))

    def jobs(self):
        return self.q.request(dict(self.req,op='list'))['jobs']

    async def test_one_send(self):
        self.q.request(self.req)
        self.q.request(self.req)
        self.assertNotIn(b'confidential', (self.root/'queue.db').read_bytes())
        await self.q.tick(self.now)
        self.assertFalse(self.sent)
        await self.q.tick(self.now+60)
        await self.q.tick(self.now+61)
        self.assertEqual([r['text'] for r in self.sent], [self.req['text']])
        self.assertEqual(self.jobs()[0]['state'], 'sent')
        self.assertEqual(self.jobs()[0]['text'], '')

    async def test_cancel(self):
        self.q.request(self.req)
        self.q.request(dict(self.req,op='cancel'))
        await self.q.tick(self.now+60)
        self.assertFalse(self.sent)

    async def test_wrong_account_and_expiry(self):
        self.q.request(self.req)
        self.q.me = '333@s.whatsapp.net'
        with self.assertRaises(ValueError):
            self.q.request(self.req)
        await self.q.tick(self.now+60)
        self.q.me = self.req['owner']
        await self.q.tick(self.now+961)
        self.assertFalse(self.sent)
        self.assertEqual(self.jobs()[0]['state'],'expired')

    async def test_uncertain_restart(self):
        self.q.request(self.req)
        self.q.db.execute("UPDATE jobs SET state='sending'")
        self.q.db.close()
        self.q=Queue(self.root)
        self.addCleanup(self.q.db.close)
        self.assertEqual(self.jobs()[0]['state'], 'unknown')

    async def test_disconnected(self):
        self.q.me = ''
        with self.assertRaises(ValueError):
            self.q.request(self.req)
        self.assertFalse(self.jobs())
