import os
import sys
import zipfile

src, out = sys.argv[1], sys.argv[2]
skip = {'\u5b89\u88c5\u7ed3\u679c.txt'}
if os.path.exists(out):
    os.remove(out)
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for root, _, files in os.walk(src):
        for f in sorted(files):
            p = os.path.join(root, f)
            rel = os.path.relpath(p, src).replace('\\', '/')
            if rel.lower().endswith('.log') or rel in skip:
                continue
            z.write(p, rel)
print('payload 条目:', len(zipfile.ZipFile(out).namelist()))
