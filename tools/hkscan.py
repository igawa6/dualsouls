#!/usr/bin/env python3
"""Fingerprint a Hollow Knight install WITHOUT copying any of it.

    python3 hkscan.py "<path to Hollow Knight folder>" --store steam -o hkscan-steam.json

Produces a small JSON (path, size, sha256 for every file under Hollow Knight_Data). That is all
the patch pipeline needs in order to work out which files a GOG copy and a Steam copy share, so a
tester never has to send their game anywhere — a few hundred KB of hashes instead of ~5 GB.

Runs on Windows, macOS and Linux with a stock Python 3; no dependencies.
"""
import argparse, hashlib, json, os, sys

def sha256(path, buf=1 << 20):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for chunk in iter(lambda: f.read(buf), b''):
            h.update(chunk)
    return h.hexdigest()

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('folder', help='the folder CONTAINING "Hollow Knight_Data"')
    ap.add_argument('--store', required=True, help='gog | steam | other label')
    ap.add_argument('-o', '--out', default=None)
    a = ap.parse_args()

    # The data folder is named DIFFERENTLY per store: GOG ships "Hollow Knight_Data" (matching
    # "Hollow Knight.exe"), Steam ships "hollow_knight_Data" (matching "hollow_knight.exe"). Any
    # tooling that hardcodes one name silently rejects the other store's install.
    CANDIDATES = ['Hollow Knight_Data', 'hollow_knight_Data']
    root = None
    for base in (a.folder, os.path.join(a.folder, 'game')):
        for c in CANDIDATES:
            p = os.path.join(base, c)
            if os.path.isdir(p): root = p; break
        if root: break
    if not root:
        sys.exit(f'error: found none of {CANDIDATES} under {a.folder}')
    print(f'data folder: {os.path.basename(root)}', file=sys.stderr)

    files = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames.sort()
        for fn in sorted(filenames):
            full = os.path.join(dirpath, fn)
            if os.path.islink(full) or not os.path.isfile(full):
                continue
            rel = os.path.relpath(full, root).replace(os.sep, '/')
            files.append({'path': rel, 'size': os.path.getsize(full), 'sha256': sha256(full)})
            if len(files) % 200 == 0:
                print(f'  ...{len(files)} files', file=sys.stderr)

    out = a.out or f'hkscan-{a.store}.json'
    with open(out, 'w') as f:
        json.dump({'store': a.store, 'root': os.path.basename(root),
                   'fileCount': len(files), 'bytes': sum(x['size'] for x in files),
                   'files': files}, f, indent=1)
    print(f'{len(files)} files, {sum(x["size"] for x in files)/2**30:.2f} GiB -> {out}')

main()
