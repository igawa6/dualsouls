#!/usr/bin/env python3
"""Work out whether ONE patch can serve two stores, and emit the source slice that makes it possible.

    python3 hkcommon.py hkscan-gog.json hkscan-steam.json --out source-files-common.txt

A patch is a VCDIFF against a virtual source: the user's files concatenated in a frozen order. It
can only serve both stores if every file in that source is BYTE-IDENTICAL on both. GOG and Steam
differ in store plumbing (GalaxyCSharp vs steamworks.net, and usually Assembly-CSharp with it), so
the naive 7-file slice cannot be shared.

That is affordable to fix: measured on this project, the whole 4.84 GiB source improves the patch by
only ~3% over no source at all, so dropping the store-specific files from the slice costs very little
while collapsing two patches into one.
"""
import argparse, json

def load(p):
    m = json.load(open(p))
    return m, {f['path']: f for f in m['files']}

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('scan_a'); ap.add_argument('scan_b')
    ap.add_argument('--out', default='source-files-common.txt')
    ap.add_argument('--min-size', type=int, default=1 << 20, help='ignore files below this in the slice')
    ap.add_argument('--budget', type=int, default=96 << 20, help='target slice size in bytes')
    a = ap.parse_args()

    ma, A = load(a.scan_a); mb, B = load(a.scan_b)
    only_a = sorted(set(A) - set(B)); only_b = sorted(set(B) - set(A))
    both = sorted(set(A) & set(B))
    same = [p for p in both if A[p]['sha256'] == B[p]['sha256']]
    diff = [p for p in both if A[p]['sha256'] != B[p]['sha256']]

    print(f"{ma['store']}: {ma['fileCount']} files   {mb['store']}: {mb['fileCount']} files")
    print(f"  identical in both : {len(same)}  ({sum(A[p]['size'] for p in same)/2**30:.2f} GiB)")
    print(f"  differing content : {len(diff)}")
    print(f"  only in {ma['store']:<9}: {len(only_a)}")
    print(f"  only in {mb['store']:<9}: {len(only_b)}")
    if diff:
        print("\n  differing files (these are why a naive shared patch fails):")
        for p in diff[:20]:
            print(f"    {p}   {A[p]['size']} vs {B[p]['size']}")
        if len(diff) > 20: print(f"    ... and {len(diff)-20} more")

    # Slice = the biggest identical files, up to the budget. Big files give the encoder the most to
    # match against; the store-specific ones are excluded by construction, so ONE patch serves both.
    picked, total = [], 0
    for p in sorted(same, key=lambda p: -A[p]['size']):
        if A[p]['size'] < a.min_size: break
        if total + A[p]['size'] > a.budget: continue
        picked.append(p); total += A[p]['size']
    picked.sort()                                   # frozen order = byte-sorted, same rule as mkpatch

    with open(a.out, 'w') as f:
        f.write(f"# Source slice shared by {ma['store']} and {mb['store']} — every file here is\n")
        f.write("# byte-identical in both, so ONE patch reconstructs the OBB from either store.\n")
        f.write("# Order is FROZEN; the device rebuilds this exact stream by seeking across these files.\n")
        for p in picked: f.write(p + '\n')
    print(f"\nshared slice: {len(picked)} files, {total/2**20:.1f} MiB -> {a.out}")
    if not picked: print("  WARNING: no shared files big enough — a single sourced patch is not possible")

main()
