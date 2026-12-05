import json, subprocess, sys, os, shutil, hashlib, re

ABI='arm64-v8a'
RID='linux-musl-arm64'
LOADER=b'libc.musl-aarch64.so.1'
REPO='/tmp/ohos-test/Avalonia.OpenHarmony'
NET='/tmp/ohos-test/ohos_net-opensource'
NUGET=os.path.join(REPO,'artifacts/cache/nuget')
NATIVE='/Applications/DevEco-Studio.app/Contents/sdk/default/openharmony/native'
DEST=os.path.join(REPO,'artifacts/build/arm64-v8a/Hap/entry/libs/arm64-v8a')
READELF=os.path.join(NATIVE,'llvm/bin/llvm-readelf')

lock=json.load(open(os.path.join(REPO,'scripts/graphics-packages.lock.json')))
hashes=lock['hashes'][ABI]

def sha256(p):
    h=hashlib.sha256()
    with open(p,'rb') as f:
        for c in iter(lambda:f.read(1<<20),b''): h.update(c)
    return h.hexdigest().upper()

def dynstr_span(path):
    out=subprocess.run([READELF,'--section-headers','--wide',path],capture_output=True,text=True).stdout
    for line in out.splitlines():
        if '.dynstr' in line and 'STRTAB' in line:
            # format: [Nr] .dynstr STRTAB <addr> <off> <size> ...
            m=re.search(r'\.dynstr\s+STRTAB\s+[0-9a-f]+\s+([0-9a-f]+)\s+([0-9a-f]+)',line)
            if m: return int(m.group(1),16),int(m.group(2),16)
    raise SystemExit(f'no dynstr in {path}')

def patch(src,dst):
    data=bytearray(open(src,'rb').read())
    off,length=dynstr_span(src)
    table=bytes(data[off:off+length])
    needle=LOADER+b'\0'
    idx=table.find(needle)
    if idx<0: raise SystemExit(f'loader string not found in {src}')
    if table.find(needle,idx+1)>=0: raise SystemExit(f'multiple loader strings in {src}')
    pos=off+idx
    data[pos:pos+len(needle)]=b'\0'*len(needle)
    data[pos:pos+7]=b'libc.so'
    open(dst,'wb').write(bytes(data))

os.makedirs(DEST,exist_ok=True)
for fname,want in hashes.items():
    if fname=='libSkiaSharp.so':
        src=os.path.join(NUGET,lock['skiasharp']['package'],lock['skiasharp']['version'],'runtimes',RID,'native',fname)
    elif fname=='libHarfBuzzSharp.so':
        src=os.path.join(NUGET,lock['harfbuzzsharp']['package'],lock['harfbuzzsharp']['version'],'runtimes',RID,'native',fname)
    else:
        src=os.path.join(NET,'prebuilt','native',ABI,fname)
    if not os.path.exists(src):
        print('MISSING',src); sys.exit(1)
    h=sha256(src)
    if h!=want:
        print(f'HASH MISMATCH {fname}: {h} != {want}'); sys.exit(1)
    dst=os.path.join(DEST,fname)
    patch(src,dst)
    print('patched',fname)
print('OK all graphics libs staged')
