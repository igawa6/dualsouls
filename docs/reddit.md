# Reddit post — HK: Dual Souls v1.0.0 release

Suggested title:

**Hollow Knight: Dual Souls — my unofficial dual-screen Android port is out (v1.0.0, bring your own game)**

Suggested subreddits: r/HollowKnight, r/EmulationOnAndroid, r/SBCGaming, r/AYNTechnologies,
r/AndroidGaming. Flair as a project/release post where the sub has one.

---

Hi all,

A while back I posted about putting together a proper, unofficial Android port — **Hollow Knight:
Dual Souls**. It's done: **v1.0.0 is out**.

The whole idea is the second screen. Your map, inventory and charms live down there, permanently,
while the game keeps running untouched up top — no pausing to check where you are.

**What it does**

- **Native ARM64 IL2CPP** — real performance, stable.
- **120 FPS + vibration** — every nail swing and pogo bounce.
- **Bring your own game** — supply your own Steam or GOG copy. One patch works for both stores;
  their data is byte-identical (measured: 1,759 of 1,761 files, and the two that differ are store
  DLLs the patch never touches).
- **No PC step.** The patch applier is compiled into the app: point it at your game folder, tap
  Build game data, play. Everything happens on the device.
- **The bottom screen**: live map with the "you are here" compass, pinch-zoom and pan, updating as
  you explore; tap-for-details inventory and charms; NPC dialogue, lore tablets and item popups
  render down there too; both screens fade together on room transitions and deaths.
- **Skins** — imports CustomKnight packs straight from device storage, no mod loader. About 110 of
  the format's ~160 sheets are wired, including the inventory and every charm icon. It also repairs
  packs authored against older builds, so a lot of them look right here even where they were never
  finished.
- **Optional mod menu** — off by default, zero footprint until you tick it. Save states, bench
  teleport from the map, enemy HP bars, damage numbers, boss retry, charm tweaks, and more. All
  toggleable mid-game and fully revertible.

**Disclaimer**

I used AI to handle a lot of the coding labour. The core architecture, the authoritative decisions,
and all the fine-tuning and polish were mine.

You need a legally purchased copy of Hollow Knight. The port ships an APK and a patch — the game's
data is reconstructed on your device from *your* files, and I've published an audit in the repo
saying plainly what each artifact does and doesn't contain. No game art or audio is redistributed;
the app's own art is drawn at runtime or baked from your copy. This is a fan project, not affiliated
with Team Cherry. If they object, it comes down.

**Get it**

Releases and instructions: <GITHUB LINK HERE>

Buy Hollow Knight. Buy Silksong. This exists because the game is worth carrying everywhere.

If you like this, or you've enjoyed my previous dual-screen projects like **Dusklight** (Twilight
Princess) and **Harvest Moon 64**, you can buy me a coffee: https://ko-fi.com/igawa6

What should get the dual-screen treatment next?

---

## Notes before posting

- Replace `<GITHUB LINK HERE>` with `https://github.com/igawa6/dualsouls` once the repo is public.
- Consider attaching a short clip of the bottom screen updating while you walk — the map following
  you is the thing that sells it, and it doesn't come across in text.
- r/HollowKnight rules change; check whether port/mod posts need a specific flair or are restricted
  to a megathread before posting there.
- Don't link the patch directly in the post body; point at the release page so the ownership
  requirement and the audit are read first.
