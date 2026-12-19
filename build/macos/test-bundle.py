"""Exercise the shipped Rust binary and codecs without connecting any account."""
import base64, json, math, os, pathlib, queue, struct, subprocess, tempfile, threading, wave
app = pathlib.Path('artifacts/macos/stage/TeleSimple.app/Contents').resolve()
with tempfile.TemporaryDirectory(prefix='telesimple-bundle-') as directory:
    root = pathlib.Path(directory)
    process = subprocess.Popen([str(app/'MacOS/telesimple-engine'), '--root', directory,
        '--tdlib', str(app/'Frameworks/libtdjson.dylib'), '--wa', str(app/'MacOS/telesimple-wa')],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
    output = queue.Queue()
    def reader():
        for line in process.stdout: output.put(json.loads(line))
    threading.Thread(target=reader, daemon=True).start()
    serial = 0
    def call(method, args=None):
        global serial
        serial += 1
        process.stdin.write(json.dumps({'id':serial, 'method':method, 'args':args or {}})+'\n')
        process.stdin.flush()
        while True:
            response = output.get(timeout=45)
            if response.get('id') == serial:
                assert response['ok'], response.get('error')
                return response['result']
    try:
        call('initialize', {'key':base64.b64encode(os.urandom(32)).decode()})
        parsed = call('td.execute', {'@type':'parseMarkdown','text':{'@type':'formattedText','text':'Hello **Mac** 😀','entities':[]}})
        assert parsed['text'] == 'Hello Mac 😀' and parsed['entities'][0]['type']['@type'] == 'textEntityTypeBold', parsed
        protocol = call('calls', {'command':'protocol'})
        assert protocol['library_versions'] and protocol['native_version']
        call('settings', {'fixture':'private fixture text'})
        assert (root/'state.enc').read_bytes().startswith(b'TSR1')
        assert b'private fixture text' not in (root/'state.enc').read_bytes()
        assert (root/'state.enc').stat().st_mode & 0o777 == 0o600
        source = root/'source.wav'
        with wave.open(str(source),'wb') as audio:
            audio.setparams((1,2,16000,16000,'NONE','not compressed'))
            audio.writeframes(b''.join(struct.pack('<h',int(5000*math.sin(2*math.pi*440*i/16000))) for i in range(16000)))
        encoded = pathlib.Path(call('media.convert', {'path':str(source),'voice':True})['path'])
        assert encoded.read_bytes().startswith(b'OggS')
        decoded = call('media.convert', {'path':str(encoded),'voice':False})['path']
        with wave.open(decoded,'rb') as audio: assert audio.getnframes() > 40000 and audio.getframerate() == 48000
        # A GIF's logical screen may be larger than its subimage; use a 16x16 canvas so
        # the system H.264 encoder receives valid even dimensions, without another tool.
        gif = bytearray(base64.b64decode('R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=='))
        gif[6:10] = struct.pack('<HH',16,16)
        source_gif = root/'animation.gif';source_gif.write_bytes(gif)
        video = pathlib.Path(call('media.convert', {'path':str(source_gif),'video':True})['path'])
        assert video.read_bytes()[4:8] == b'ftyp'
        call('shutdown')
        print('Packaged Rust/TDLib/NTgCalls IPC, encrypted storage, Opus and H.264 conversion passed')
    finally:
        process.stdin.close()
        try: process.wait(timeout=10)
        except subprocess.TimeoutExpired: process.kill(); process.wait()
