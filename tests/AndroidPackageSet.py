"""Run against a local Ashura.exe and the self-authored Garden.apk fixture."""
from pathlib import Path
import hashlib
import os
import re
import subprocess
import sys
import tempfile
from io import BytesIO
from zipfile import ZIP_DEFLATED, ZipFile

exe, source = (Path(p).resolve() for p in sys.argv[1:])
with ZipFile(source) as z:
    files = {n:z.read(n) for n in z.namelist() if not n.endswith('/')}

def pack(entries):
    data = BytesIO()
    with ZipFile(data, 'w', ZIP_DEFLATED) as z:
        for k, v in entries.items():
            z.writestr(k, v)
    return data.getvalue()

def normalize(archive):
    with ZipFile(archive) as z:
        assert z.testzip() is None
        contents = {name:z.read(name) for name in z.namelist()}
    ids = {}
    for name, data in contents.items():
        if name.endswith('.meta'):
            m = re.search(rb'(?m)^guid: ([0-9a-f]{32})\r?$', data)
            if m:
                assert m[1] not in ids
                ids[m[1]] = name.encode()
    for name, data in contents.items():
        if name.endswith('.meta') or data.startswith(b'%YAML'):
            data = re.sub(rb'(?m)^timeCreated: \d+', b'timeCreated: <export>', data)
            data = re.sub(rb'(?<=guid: )[0-9a-f]{32}\b', lambda m:ids.get(m[0],m[0]), data)
        contents[name] = hashlib.sha256(data).digest()
    return contents

def convert(name, content, error=None):
    path = work / name
    path.write_bytes(content)
    dest = work / (path.stem + '_out')
    env = dict(os.environ, TEMP=str(work), TMP=str(work), DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(work/'runtime'))
    proc = subprocess.run([exe,path,'--out',dest,'--zip','--no-open','--no-pause'],
                          cwd=work, env=env, capture_output=True, timeout=180)
    log = (proc.stdout + proc.stderr).decode('utf-8','replace')
    archive = dest.with_suffix('.zip')
    if error:
        assert proc.returncode and error in log and not archive.exists() and not dest.exists(), log[-800:]
        print(name, 'rejected as expected', flush=True)
        return
    assert proc.returncode == 0 and archive.exists(), log[-800:]
    assert not list(work.glob('.ashura_tmp_*'))
    result = normalize(archive)
    print(name, len(result), 'entries', flush=True)
    return result

a,b,c,d = {},{},{},{}
for k,v in files.items():
    part = b if k.endswith('.split1') else c if k.endswith(('.split2','/level0')) else d if k.endswith('/sharedassets0.assets') else a
    part[k] = v
assert b and c and d
parts = {'splits/base-master.apk':pack(a),'splits/data1.apk':pack(b),
         'splits/data2.apk':pack(c),'asset-slices/levels.apk':pack(d)}
with tempfile.TemporaryDirectory(prefix='AshuraSplit-') as temp:
    work = Path(temp)
    baseline = convert('full.apk',source.read_bytes())
    assert len(baseline) >= 56 and 'Assets/Scenes/Demo.unity' in baseline
    assert convert('fragments.apks',pack(parts)) == baseline
    assert convert('expansion.xapk',pack({'base.apk':pack(a),'Android/obb/test/main.1.test.obb':pack({**b,**c,**d})})) == baseline
    assert convert('multi.apks',pack({**parts,'standalones/standalone-arm64_v8a.apk':pack(files)})) == baseline
    assert convert('same.apkm',pack({**parts,'extra.apk':pack(b)})) == baseline
    payload = b'{"level":42}'
    extra = convert('stream.zip',pack({**parts,'levels.apk':pack({'assets/levels/42.json':payload})}))
    assert extra.pop('Assets/StreamingAssets/levels/42.json') == hashlib.sha256(payload).digest()
    assert extra == baseline
    convert('missing.apks',pack({k:v for k,v in parts.items() if k!='splits/data1.apk'}),'缺少分片')
    convert('conflict.apks',pack({**parts,'bad.apk':pack({next(iter(b)):b'conflict'})}),'分包资源冲突')
    assert not list(work.glob('.ashura_tmp_*'))
print('All package checks passed.')
