#!/usr/bin/env python3
"""Materialise the virtual source (host side only; the device streams it instead)."""
import json, sys, os
man = json.load(open(sys.argv[1])); depot, out = sys.argv[2], sys.argv[3]
root = os.path.join(depot, man['root'])
with open(out, 'wb') as o:
    for e in man['files']:
        with open(os.path.join(root, e['path']), 'rb') as f:
            while True:
                b = f.read(1 << 22)
                if not b: break
                o.write(b)
print(f"wrote {os.path.getsize(out)} bytes (expected {man['sourceBytes']})")
