#!/usr/bin/env python3
"""Generate the release patch that turns a user's Hollow Knight install into our Android OBB.

    tools/mkpatch.py --depot "<path to your Hollow Knight install>" --obb <built.obb> --out release/

The patch is a standard VCDIFF (xdelta3) taking a VIRTUAL SOURCE — the user's game files
concatenated in the manifest's frozen order — to the OBB. The same file is applied either by
the app itself on the device, or by `xdelta3 -d` on a PC / in Termux (see hkapply.sh).

Order is frozen in the manifest and must never be changed casually: the device reproduces
that byte stream by seeking across the user's files, so any reordering invalidates every
patch already released.
"""
import argparse, hashlib, json, os, subprocess, sys, time, zipfile

def sha256(path, buf=1 << 20):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for chunk in iter(lambda: f.read(buf), b''):
            h.update(chunk)
    return h.hexdigest()

def scan(depot):
    """Frozen enumeration: every file under Hollow Knight_Data, byte-sorted by relative path."""
    root = os.path.join(depot, 'Hollow Knight_Data')
    if not os.path.isdir(root):
        sys.exit(f'error: no "Hollow Knight_Data" under {depot}')
    out = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames.sort()
        for fn in sorted(filenames):
            full = os.path.join(dirpath, fn)
            if os.path.islink(full) or not os.path.isfile(full):
                continue
            out.append((os.path.relpath(full, root).replace(os.sep, '/'), full))
    out.sort(key=lambda t: t[0].encode('utf-8'))
    return root, out

def obb_guid(obb):
    """Unity stamps a random GUID into both the APK and the OBB and refuses a mismatched pair,
    so it is recorded here: it is the fastest way to prove a rebuilt OBB still matches an APK."""
    try:
        with zipfile.ZipFile(obb) as z:
            for n in ('unity_obb_guid', 'assets/unity_obb_guid'):
                if n in z.namelist():
                    return z.read(n).decode('ascii', 'replace').strip()
    except Exception as e:
        print(f'warn: could not read unity_obb_guid ({e})')
    return ''

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--depot', required=True, help='the reference Hollow Knight install')
    ap.add_argument('--obb', required=True, help='the OBB this patch must reconstruct')
    ap.add_argument('--out', required=True, help='output directory')
    ap.add_argument('--variant', default='gog')
    ap.add_argument('--game-version', default='1.5.12620', help='shown to the user when their copy does not match')
    ap.add_argument('--package', default='igawa6.dualsouls', help='app id; decides the OBB filename')
    ap.add_argument('--keep-source', action='store_true', help='keep the concatenated source file')
    ap.add_argument('--level', default='-9', help='xdelta3 compression level (default -9)')
    ap.add_argument('--secondary', default='djw', choices=['djw', 'fgk', 'none', 'lzma'],
                    help='xdelta3 secondary compressor; MUST be supported by libhkxd (default djw)')
    ap.add_argument('--common-with', action='append', default=[],
                    help='an hkscan JSON from ANOTHER store; the validation list becomes only the files '
                         'that are byte-identical in every scan given, so one patch + one manifest serves '
                         'all of them (GOG vs Steam differ in exactly 4 plugin files, none of which the '
                         'patch source touches)')
    ap.add_argument('--files', help='newline-separated list of relative paths to use as the source '
                                    '(default: every file). Measured: the full 4.84 GiB folder improves '
                                    'the patch by only 0.19%% over no source at all, so a small '
                                    'identifying subset costs nothing and spares the user a huge copy.')
    a = ap.parse_args()

    os.makedirs(a.out, exist_ok=True)
    src_bin = os.path.join(a.out, 'source.bin')
    patch = os.path.join(a.out, f'hk-android-{a.variant}.xdelta')
    man_path = os.path.join(a.out, f'manifest-{a.variant}.json')

    root, files = scan(a.depot)

    # EVERY file in the install, recorded so the app can prove the user handed over a complete,
    # unmodified copy — separate from, and much larger than, the slice the patch is built against.
    # (Measured: a 4.84 GiB source stream makes the patch 22 MB WORSE than the 82 MB slice, because
    # xdelta3's 256 MB source window slides past the files that actually match. So the folder is
    # validated in full and encoded from a slice.)
    install = [{'path': rel, 'size': os.path.getsize(full)} for rel, full in files]

    # Cross-store validation: keep only files that are byte-identical in every scanned store, so a
    # Steam player is not told their copy is "wrong" because it lacks GOG's Galaxy plugins (and vice
    # versa). Extra store-specific files in the user's folder are ignored by the app anyway.
    stores = ['gog']
    for scan_path in a.common_with:
        # NB: not named `scan` — that would shadow the module-level scan() for the whole of main(),
        # which Python resolves at compile time and turns the earlier scan(depot) call into an
        # UnboundLocalError.
        other_scan = json.load(open(scan_path))
        other = {f['path']: f['sha256'] for f in other_scan['files']}
        by_path = {rel: full for rel, full in files}
        before = len(install)
        keep = []
        for e in install:
            h = other.get(e['path'])
            if h is None:
                continue                                   # absent in the other store
            if h != sha256(by_path[e['path']]):
                continue                                   # present but different bytes
            keep.append(e)
        install = keep
        stores.append(other_scan['store'])
        print(f"[1/4] cross-store: {scan_path} ({other_scan['store']}) -> {len(install)} of {before} files "
              f"are identical in both")

    if a.files:
        want = [ln.strip() for ln in open(a.files) if ln.strip() and not ln.startswith('#')]
        have = {rel: full for rel, full in files}
        missing = [w for w in want if w not in have]
        if missing:
            sys.exit(f'error: not in the depot: {missing}')
        files = [(w, have[w]) for w in want]     # subset keeps the LISTED order, which is the frozen one
    print(f'[1/4] {len(files)} source files under {root}')

    entries, off, t0 = [], 0, time.time()
    with open(src_bin, 'wb') as o:
        for rel, full in files:
            size = os.path.getsize(full)
            h = hashlib.sha256()
            with open(full, 'rb') as f:
                for chunk in iter(lambda: f.read(1 << 22), b''):
                    h.update(chunk); o.write(chunk)
            entries.append({'path': rel, 'size': size, 'offset': off, 'sha256': h.hexdigest()})
            off += size
    print(f'[2/4] virtual source {off} bytes ({off/2**30:.2f} GiB) in {time.time()-t0:.0f}s')

    t0 = time.time()
    # SECONDARY COMPRESSOR: must be one the on-device decoder was built with. libhkxd is compiled
    # -DSECONDARY_DJW=1 -DSECONDARY_LZMA=0 (lzma would need liblzma bundled into the APK), so
    # encoding with lzma produces a patch the phone refuses with
    # "unavailable secondary compressor: LZMA". Measured cost of djw vs lzma here: ~0.2%.
    cmd = ['xdelta3', '-e', '-f', a.level, '-S', a.secondary, '-B', str(256 << 20), '-s', src_bin, a.obb, patch]
    print('[3/4] ' + ' '.join(cmd))
    if subprocess.call(cmd) != 0:
        sys.exit('error: xdelta3 failed')
    psz, osz = os.path.getsize(patch), os.path.getsize(a.obb)
    print(f'[3/4] patch {psz/2**20:.1f} MiB = {100*psz/osz:.1f}% of the {osz/2**20:.1f} MiB OBB '
          f'({time.time()-t0:.0f}s)')

    man = {
        'variant': a.variant,
        'stores': stores,
        'gameVersion': a.game_version,
        'package': a.package,
        'root': 'Hollow Knight_Data',
        'sourceBytes': off,
        'fileCount': len(entries),
        'installFileCount': len(install),
        'installBytes': sum(e['size'] for e in install),
        'patch': {'name': os.path.basename(patch), 'size': psz, 'sha256': sha256(patch)},
        'target': {'name': os.path.basename(a.obb), 'size': osz, 'sha256': sha256(a.obb),
                   'unityObbGuid': obb_guid(a.obb)},
        'files': entries,      # the source stream, in frozen order
        'install': install,    # every file the user's folder must contain, for validation
    }
    with open(man_path, 'w') as f:
        json.dump(man, f, indent=1)

    # Emit the same facts as C#, so the app and the patch can never drift apart: the app's copy of
    # the manifest IS this file, regenerated with every patch.
    cs = os.path.join(a.out, 'HKManifest.cs')
    def arr(vals, q=True):
        # Escape properly: one unescaped backslash or quote in a filename would emit C# that does
        # not compile, and the failure would surface as a confusing build error, not a bad path.
        def cs(v):
            return '"' + str(v).replace('\\', '\\\\').replace('"', '\\"') + '"'
        return ', '.join(cs(v) if q else str(v) for v in vals)
    with open(cs, 'w') as f:
        f.write('// GENERATED by tools/mkpatch.py — do not edit by hand.\n')
        f.write('// Describes the patch shipped with this build: which of the user\'s game files form\n')
        f.write('// the source stream (in this exact order), and what the finished game data must be.\n')
        f.write('public static class HKManifest\n{\n')
        f.write(f'    public const string Variant      = "{a.variant}";\n')
        f.write(f'    public const string Root         = "{man["root"]}";\n')
        f.write(f'    public const string GameVersion  = "{a.game_version}";\n')
        f.write(f'    public const long   SourceBytes  = {off}L;\n')
        f.write(f'    public const long   TargetSize   = {osz}L;\n')
        f.write(f'    public const string TargetSha256 = "{man["target"]["sha256"]}";\n')
        f.write(f'    public const string PatchName    = "{man["patch"]["name"]}";\n')
        f.write(f'    public const long   PatchSize    = {psz}L;\n')
        f.write(f'    public const int    InstallFiles = {len(install)};\n')
        f.write(f'    public const long   InstallBytes = {man["installBytes"]}L;\n\n')
        f.write('    // The slice the patch is encoded against, in FROZEN order — the device rebuilds\n')
        f.write('    // this exact byte stream by seeking across these files.\n')
        f.write('    public static readonly string[] Paths = { ' + arr(e['path'] for e in entries) + ' };\n')
        f.write('    public static readonly long[]   Sizes = { '
                + ', '.join(str(e['size']) + 'L' for e in entries) + ' };\n\n')
        f.write('    // Every file a genuine, unmodified install contains. Checked before anything is\n')
        f.write('    // built, so "wrong version" or "half a copy" is caught by name instead of as a\n')
        f.write('    // corrupt result. Extra files in the user\'s folder are ignored.\n')
        f.write('    public static readonly string[] CheckPaths = { ' + arr(e['path'] for e in install) + ' };\n')
        f.write('    public static readonly long[]   CheckSizes = { '
                + ', '.join(str(e['size']) + 'L' for e in install) + ' };\n')
        f.write('}\n')
    print(f'[4/4] manifest -> {man_path}')
    print(f'      C# manifest -> {cs}')
    print(f'      target obb sha256 {man["target"]["sha256"]}')
    print(f'      unity_obb_guid    {man["target"]["unityObbGuid"] or "(unknown)"}')

    if not a.keep_source:
        os.remove(src_bin)
        print('      removed source.bin (pass --keep-source to keep it)')

main()
