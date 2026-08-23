# Redistribution audit — v1.0.0 (2026-08-22)

What this project publishes, and what is inside each artifact. Written to be checkable: every claim
below was verified against the built APK and the release files in this folder, not assumed.

## Verdicts

| Artifact | Publish? | What it actually contains |
|---|---|---|
| `dualsouls-v1.0.0-thor-arm64.apk` | **Gray — published knowingly** | Team Cherry's **compiled game code**: `lib/arm64-v8a/libil2cpp.so` (67.6 MB, Assembly-CSharp transpiled) and `assets/bin/Data/Managed/Metadata/global-metadata.dat` (13.7 MB, its type/string metadata). No game art, audio, scenes, atlases or level data. Same species of artifact as the PS Vita port's `.vpk`. |
| `hk-android-gog.xdelta` | **Gray — published knowingly** | 720,499,626 bytes that reconstruct the game's data. Measured: using the player's own files as the delta source improves it by only 0.19–3%, so it carries the content itself. It must never be described as "just a diff". |
| `manifest-gog.json` | **Safe** | File names, sizes and hashes only. ~400 KB of metadata. |
| `tools/hkapply.sh`, `SHA256SUMS.txt`, README, notes, docs | **Safe** | Ours. |
| `main.1.igawa6.dualsouls.obb` | **Never publish** | The finished game data. Must be built by each user from their own copy. Not present in this folder by design. |
| Signing keystore | **Never publish** | Losing or leaking it is unrecoverable: users would have to uninstall (destroying saves) to take a later update. |
| Source tree | **Clean** | See below. |

## Source tree — what changed for 1.0.0

Two findings from the previous audit were still outstanding. Both are now fixed:

1. **Embedded divider art (fixed).** `HKEmbedded.cs` shipped a 7,128-byte PNG (1170×37) as a base64
   constant — the context-box divider, traced by hand from an exported game atlas. Because il2cpp
   interns string literals, it also appeared verbatim **inside `global-metadata.dat`**. It is now
   drawn at runtime from primitives (a faded hairline rule, a diamond ornament, flanking dots) —
   original artwork, 1,625 bytes when cached, visually verified on device.
   *Check:* `grep -r "iVBORw0KGgo" Assets/*.cs` → no matches;
   `unzip -p <apk> assets/bin/Data/Managed/Metadata/global-metadata.dat | strings | grep -c iVBORw0KGgo` → 0.
2. **App icon (fixed).** `Assets/HKAppIcon.png` was the GOG launcher icon extracted from
   `goggame-1308320804.ico`, shipping as 12 scaled `res/*.png` (268 KB) in the APK. It is now
   original artwork. The icon file is `.gitignore`d so the repository never carries an icon binary,
   and the build tolerates its absence (building without it yields the stock Unity icon).

Everything else in the tree was already clean and remains so: the tab fleurs are cut from the
user's own live Menu atlas at runtime (`TryBakeTabFleurs`), the title logo is baked from a loaded
game texture, glows and rings are generated with `SetPixels32`, and there is no `Resources.Load` of
any game asset anywhere. All of it lands in `persistentDataPath` as a regenerable cache.

What the source unavoidably does contain is the *shape* of the game: script and type names, sprite
and PlayMaker FSM identifiers, sprite-collection names, charm and inventory object names, and the
1,761-entry file list the patch is built against. That is interface, not content, and it is not
removable from a port.

## Never publish (working files on the build machine)

`data.unity3d`; any game DLL, original or Cecil-patched; the AssetRipper `ExportedProject` tree;
exported atlases, audio or language sheets; save files; `hklogo.png` (the game's title logo, ripped
for reference and not used by the build); and the OBB from any earlier release folder.

## Note for anyone reusing this

The port bundles `libhkxd.so`, built from **xdelta3** (Josh MacDonald), which is Apache-2.0 and
requires attribution — see the credits in the README.
