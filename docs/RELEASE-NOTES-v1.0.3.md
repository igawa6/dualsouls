Fixes a Steam copy being rejected with "this patch is for the GOG version". Also moves the port's settings into Hollow Knight's own options screens, so Dual Screen, Touch Controls and the whole mod menu now live where you would look for them, and adds a dual-screen switch and an update check to the launcher.

## Using the Mods menu
Everything from the bottom-screen mod pane, in the game's own settings.
1. Open **Options** → **Mods**.
2. Pick a **Group** on the first row: General, World, Combat, Encounters, Charms, Economy or Save states.
3. The rows below change to that group. **Reset mods** puts everything back to vanilla.

Changing anything here switches the mod engine on by itself, and the bottom-screen pane stays in step — both edit the same settings.

## New
* **Mods in the game's options**, all 24 tweaks grouped on one screen, with the save-state slots as Save, Load and Delete rows.
* **Dual Screen** in Options → Game, and **Touch Controls** in Options → Controller, below Vibration. Touch controls offer Auto, On or Off; Auto shows the on-screen pad only when no controller is connected.
* **Dual screen switch in the launcher**, so it can be set before the game starts. On a device with no second screen it is shown but inert, and the port keeps everything on the one display.
* **Update check in the launcher**, run once in the background when it opens. Finding a newer release offers its page; nothing is downloaded or installed for you.

## Fixes
* **Fixed: a Steam copy rejected as "the GOG version"**, the patch's validation list was built from a GOG scan alone, so it required two GOG-only plugins (`Galaxy64.dll` and `GalaxyCSharpGlue.dll`) that a Steam install does not have. It is back to the 1,759 files that are byte-identical in both stores. Install this APK over the top; your game data stays as it is.
* **Fixed: the speaker's name drifting out of place**, its position was saved and restored in world space while the game positions that card relative to the HUD camera, so it came back slightly off once the camera had moved.

## Known
* After dying and respawning at a bench, the map's "you are here" marker can sit at the room you died in until you change rooms. The shade is drawn at that same spot as a knight-head silhouette, so the two are easy to confuse.
