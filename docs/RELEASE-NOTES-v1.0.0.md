# HK: Dual Souls — v1.0.0 (2026-08-22)

**APK-only release.** Install over any 0.1.x build; your saves and built game data are kept, and the
patch shipped here is byte-identical to the one from v0.1.166 — if you already built your game data,
there is nothing to rebuild.

First release numbered 1.0.0: the feature work is done, the code has had a cleanup pass, and the
published artifacts have been audited for what they contain.

## Fixed in 1.0.0

- **Fresh installs could never start the game.** The build let Unity pick its own `targetSdk`, which
  resolved to API 36, and from API 33 Android permanently ignores `READ_EXTERNAL_STORAGE` — the
  permission Unity requires before it will mount the game data. A new install sat there logging
  "No permission to read external storage. Skipping OBB loading." with no way for the user to grant
  anything. It went unnoticed for months because a grant from an early build survived every update
  and only an uninstall clears it. `targetSdk` is now pinned to 32, where Android asks for the
  permission normally; verified on a genuine fresh install.
- **New installs were broken since v0.1.168.** The generated manifest that tells the app which of
  your game files form the patch source had been overwritten with a stale copy, so a fresh install
  would assemble the wrong source stream and fail at *Build game data*. Existing installs were
  unaffected (their data was already built). The correct manifest is restored and verified against
  the shipped patch.
- **Skins could not always be switched off.** The restore path only ran if a skin had touched tk2d
  sprite collections; a pack that only replaced atlases, hero objects, inventory or charm icons left
  nothing to trigger it, so it could not be turned off from the pane.
- **Phantom damage refund.** With *damage received* set to "no mask loss", loading a save or a save
  state whose health was lower than the previous frame's refunded a hit that never happened.
- **Secret radar found almost nothing.** Three of its six detection names do not exist anywhere in
  the game; it now matches on keywords across both the FSM and object names, filters the decoys
  (break *effects*, scenery chains) and marks each wall once.
- **Gear icon drifted** as the fps digits changed, then sat off-centre after the first fix; it now
  centres on a stable width that converges and stops moving.
- **Memory**: atlas backups (up to 64 MB each) are freed when their scene unloads, the notch
  fallback sprites are built once instead of per equip change, and the atlas sweep stops once every
  sheet is resolved instead of rescanning every texture forever.

## Redistribution

- **No Team Cherry art is baked into the build any more.** The context-box divider used to ship as a
  PNG traced from a game atlas (it also ended up as a literal inside `global-metadata.dat`); it is
  now drawn from primitives at runtime.
- **The app icon is original artwork.** Earlier builds used the GOG launcher icon.
- `REDISTRIBUTION-AUDIT.md` in this folder states plainly what the APK and the patch do contain.

## Under the hood

Dead code removed (the orphaned `_AlphaTex` swap path, a vanilla-mode entry point with no caller,
several write-only fields), and per-frame work trimmed in the mod pane's row layout.

## Carried over from 0.1.166–0.1.180

Full CustomKnight coverage push (~110 of ~160 sheets, including the inventory family, all charm
icons and the FSM-driven glass/royal variants), the soul orb re-wired to the target CustomKnight
actually uses, skin-sheet repair for packs authored against older builds, map marker and pin audit
(shade and dream gate markers, the Dreamer pin, live refresh), bench teleport, fast room
transitions, boss retry, enemy HP bars, damage numbers, secret radar, damage cap and geo multiplier,
four save-state slots, and the notch row using the game's own art.
