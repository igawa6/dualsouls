#!/bin/bash
# Apply the Hollow Knight Android patch on a PC or in Termux.
# The app can do this itself; this script is the manual route.
#
#   ./hkapply.sh "/path/to/Hollow Knight" hk-android-gog.xdelta manifest-gog.json
#
# Produces main.1.com.radit.hollowknight.obb, which you copy to the device and select in the app.
set -e
DEPOT="$1"; PATCHF="$2"; MAN="$3"
[ -z "$MAN" ] && { echo "usage: $0 <Hollow Knight folder> <patch.xdelta> <manifest.json>"; exit 1; }
command -v xdelta3 >/dev/null || { echo "xdelta3 not found (Termux: pkg install xdelta3)"; exit 1; }
command -v python3  >/dev/null || { echo "python3 not found"; exit 1; }
# Output name must match what Unity looks for: main.<versionCode>.<package>.obb.
# versionCode is pinned at 1 (see HKBuild.cs), so only the package varies.
PKG=$(python3 -c "import json,sys;m=json.load(open(sys.argv[1]));print(m.get('package','igawa6.dualsouls'))" "$MAN")
OUT=main.1.$PKG.obb
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
echo "[1/3] rebuilding the source stream from your game files"
python3 - "$DEPOT" "$MAN" "$TMP/source.bin" <<'PY'
import json, os, sys
depot, man_path, out = sys.argv[1], sys.argv[2], sys.argv[3]
man = json.load(open(man_path))
# The data folder is named per-store: GOG "Hollow Knight_Data", Steam "hollow_knight_Data".
# The patch itself is store-agnostic (the source files are byte-identical in both), so accept either
# rather than rejecting a perfectly good Steam install on a filename.
root = None
for cand in (man.get('root', 'Hollow Knight_Data'), 'Hollow Knight_Data', 'hollow_knight_Data'):
    p = os.path.join(depot, cand)
    if os.path.isdir(p): root = p; break
if root is None: sys.exit(f'no "Hollow Knight_Data" or "hollow_knight_Data" under {depot}')
missing = []
with open(out, 'wb') as o:
    for e in man['files']:
        p = os.path.join(root, e['path'])
        if not os.path.isfile(p) or os.path.getsize(p) != e['size']:
            missing.append(e['path']); continue
        with open(p, 'rb') as f:
            while True:
                b = f.read(1 << 22)
                if not b: break
                o.write(b)
if missing:
    sys.exit(f'{len(missing)} file(s) missing or the wrong size, e.g. {missing[:3]}\n'
             'This patch is for a different build of the game.')
PY
echo "[2/3] applying the patch (a few minutes)"
xdelta3 -d -f -s "$TMP/source.bin" "$PATCHF" "$OUT"
echo "[3/3] verifying"
WANT=$(python3 -c "import json,sys;print(json.load(open(sys.argv[1]))['target']['sha256'])" "$MAN")
GOT=$(sha256sum "$OUT" | cut -d' ' -f1)
[ "$WANT" = "$GOT" ] || { echo "VERIFY FAILED: got $GOT, expected $WANT"; exit 1; }
echo "OK -> $OUT  ($(du -h "$OUT" | cut -f1))"
echo "Copy it to your device and pick it in the app."
