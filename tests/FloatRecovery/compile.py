from pathlib import Path
import os, struct, subprocess
from fractions import Fraction
clang=os.environ.get('ANDROID_CLANG', 'clang')
source=[]
names=[]
for typ,suffix in [('float','f'),('double','d')]:
    for i,v in enumerate(sorted({s*Fraction(m,16)*Fraction(2)**e for s in [-1,1] for m in range(16,32) for e in range(-3,5)})):
        name=suffix+str(i)
        names.append((name,typ,str(float(v))))
        source.append(f'{typ} {name}(void) {{ return {float(v)}; }}')
    name='speed'+suffix
    source.append(f'{typ} {name}({typ} x, {typ} y) {{ {typ} a=__builtin_fabs{("f" if suffix=="f" else "")}(x); return (a * ({typ})-0.75) + (y * ({typ})1.5); }}')
    names.append((name,typ,''))
Path('sample.c').write_text('\n'.join(source))
subprocess.run([clang,'--target=aarch64-linux-android21','-O2','-ffp-contract=off','-ffunction-sections','-c','sample.c','-o','sample.o'],check=True)
b=Path('sample.o').read_bytes()
start=struct.unpack_from('<Q',b,40)[0]
size,n,idx=struct.unpack_from('<HHH',b,58)
sections=[struct.unpack_from('<IIQQQQIIQQ',b,start+j*size) for j in range(n)]
strings=b[sections[idx][4]:][:sections[idx][5]]
code={}
for sect in sections:
    name=strings[sect[0]:].split(b'\0')[0].decode()
    if name.startswith('.text.'):code[name[6:]]=b[sect[4]:][:sect[5]].hex()
Path('methods.tsv').write_text('\n'.join('\t'.join((name,typ,v,code[name])) for name,typ,v in names))

