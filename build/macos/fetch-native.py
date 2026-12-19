"""Fetch publisher artifacts using pinned hashes without executing downloaded scripts."""
import base64, hashlib, io, pathlib, tarfile, urllib.request, zipfile
root = pathlib.Path(__file__).resolve().parents[2]
out = root / 'artifacts/macos/native'
out.mkdir(parents=True, exist_ok=True)
def fetch(url, digest, algorithm='sha256'):
    data = urllib.request.urlopen(url, timeout=180).read()
    expected = base64.b64decode(digest) if algorithm == 'sha512' else bytes.fromhex(digest)
    if hashlib.new(algorithm, data).digest() != expected: raise RuntimeError(f'Checksum mismatch: {url}')
    return data
td = fetch('https://api.nuget.org/v3-flatcontainer/tdlib.native.osx-arm64/1.8.69/tdlib.native.osx-arm64.1.8.69.nupkg', 'f3d55e6fe0110e855180202c09d138bdced59ba0a5d3428e46eed71ac39da3dd')
with zipfile.ZipFile(io.BytesIO(td)) as z:
    (out/'libtdjson.dylib').write_bytes(z.read('runtimes/osx-arm64/native/libtdjson.dylib'))
    (out/'TDLib-LICENSE.txt').write_bytes(z.read('LICENSE.txt'))
ntg = fetch('https://github.com/pytgcalls/ntgcalls/releases/download/v3.0.5/ntgcalls.macos-arm64-shared_libs.zip', 'a0e0cbb56a0161f7aba49e03da5bdb7454fbe30f229f4cd7403107ba91d17e5d')
with zipfile.ZipFile(io.BytesIO(ntg)) as z:
    (out/'libntgcalls.dylib').write_bytes(z.read('lib/libntgcalls.dylib'))
    (out/'NTgCalls-LICENSE.txt').write_bytes(z.read('LICENSE'))
    (out/'NTgCalls-THIRD_PARTY_NOTICES.md').write_bytes(z.read('THIRD_PARTY_NOTICES.md'))
lottie = fetch('https://registry.npmjs.org/lottie-web/-/lottie-web-5.13.0.tgz', '+gfBXl6sxXMPe8tKQm7qzLnUy5DUPJPKIyRHwtpCpyUEYjHYRJC/5gjUvdkuO2c3JllrPtHXH5UJJK8LRYl5yQ==', 'sha512')
with tarfile.open(fileobj=io.BytesIO(lottie), mode='r:gz') as t:
    (out/'lottie.min.js').write_bytes(t.extractfile('package/build/player/lottie.min.js').read())
    (out/'Lottie-LICENSE.txt').write_bytes(t.extractfile('package/LICENSE.md').read())
print(f'Verified native dependencies in {out}')
