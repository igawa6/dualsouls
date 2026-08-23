#!/usr/bin/env python3
"""Build the deterministic source manifest for the HK Android patch pipeline.

The patch is applied against a VIRTUAL SOURCE: the user's game files concatenated
in a fixed order.  Both the host (patch generation) and the device (patch apply)
must agree on that order byte-for-byte, so the order is frozen here and recorded
in the manifest: relative POSIX path, byte-sorted.  The device looks each entry up
by name in the folder the user picked; a missing/short file means "not the build
this patch was made for" and is reported before any work starts.
"""
import hashlib, json, os, sys

def sha256(path, buf=1 << 20):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        while True:
            b = f.read(buf)
            if not b:
                break
            h.update(b)
    return h.hexdigest()

def main():
    depot, out = sys.argv[1], sys.argv[2]
    root = os.path.join(depot, 'Hollow Knight_Data')
    if not os.path.isdir(root):
        sys.exit(f'no "Hollow Knight_Data" under {depot}')
    files = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames.sort()
        for fn in sorted(filenames):
            full = os.path.join(dirpath, fn)
            if os.path.islink(full) or not os.path.isfile(full):
                continue
            rel = os.path.relpath(full, root).replace(os.sep, '/')
            files.append((rel, os.path.getsize(full), full))
    files.sort(key=lambda t: t[0].encode('utf-8'))   # byte-wise, locale-independent
    entries, off = [], 0
    for rel, size, full in files:
        entries.append({'path': rel, 'size': size, 'offset': off, 'sha256': sha256(full)})
        off += size
    man = {'variant': 'gog', 'root': 'Hollow Knight_Data', 'sourceBytes': off,
           'fileCount': len(entries), 'files': entries}
    with open(out, 'w') as f:
        json.dump(man, f, indent=1)
    print(f'{len(entries)} files, virtual source = {off} bytes ({off/2**30:.2f} GiB)')

main()
