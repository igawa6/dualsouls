# Publishing to GitHub — igawa6/dualsouls

Copy-paste walkthrough. The repo does **not** exist yet; step 3 creates it.

## Which machine runs what

Three boxes are involved, and the paths only exist on their own machine. Every command block below
is labelled with the one it belongs to.

| Label | Machine | What lives there |
|---|---|---|
| **[host]** | the Linux host, `<host>` — where you run Claude | `<release-dir>/` (release folder), `<patch-tooling>/` (patch tooling), `<native>/`, `adb` at `/opt/android-sdk/platform-tools/adb`, your GOG copy at `<path to your Hollow Knight install>` |
| **[box]** | the build machine, `<user>@<build-box>` | `~/hk/ExportedProject` (the Unity project), `~/hk/build` (APK/OBB output), `~/hk/hkbuild-safe.sh`, the signing keystore |
| **[thor]** | the AYN Thor, over adb-WiFi at `<thor-ip>:5555` | the installed app, its game data, your saves |

**Run everything below on [host]** unless a block says otherwise. It already has `adb`, the release
folder and the patch tooling; the few files that live on [box] are fetched over `ssh`/`scp`. If
`adb` is not on your PATH there: `export PATH=$PATH:/opt/android-sdk/platform-tools`.

The repository holds **source only**. The APK and the 687 MiB patch are attached to a GitHub
*Release*, because a file in the repo itself is capped at 100 MB while a release asset may be 2 GB.

## 1. Set up the working tree — **[host]**

Put the sources somewhere sane (this is what you push — not the Unity project):

```bash
mkdir -p ~/dualsouls-repo && cd ~/dualsouls-repo
mkdir -p Assets/Editor Assets/Plugins/Android native tools docs
# runtime scripts + build script + Java/native plugins + patch tooling
# The runtime scripts, build script and Java plugins live on [box]. Two gotchas, both verified:
# its login shell is fish (so wrap in bash), and Assets/ is root-owned (so cd under sudo, which
# also makes the HK*.cs glob expand in the right directory).
BOX=<user>@<build-box>
ssh "$BOX" "sudo bash -c 'cd $HOME/hk/ExportedProject/Assets && tar czf - --exclude=*.meta --exclude=libs HK*.cs Editor/HKBuild.cs Plugins/Android'" | tar xzf - -C Assets/
# -> 20 HK*.cs + Editor/HKBuild.cs + 3 .java, ~892 KB. The prebuilt .so files are excluded on
#    purpose: they are build output, rebuilt from native/hkgpu.c.

cp <native>/hkgpu.c                       native/
cp <patch-tooling>/tools/*.py                 tools/
cp <patch-tooling>/tools/hkapply.sh           tools/
cp <release-dir>/README.md              .
cp <release-dir>/REDISTRIBUTION-AUDIT.md .
cp <release-dir>/docs/BUILDING.md       docs/
cp <release-dir>/docs/RELEASING.md      docs/
cp <release-dir>/RELEASE-NOTES-v1.0.0.md docs/
```

Write `.gitignore` **before** the first `git add`:

```bash
cat > .gitignore <<'EOF'
# build outputs and game-derived data — never commit
*.apk
*.aab
*.obb
*.xdelta
*.keystore
*.jks
HKAppIcon.png
hklogo.png
hkscan-*.json
manifest-*.json
ExportedProject/
Library/
Temp/
build/
work*/
*.log
EOF
```

`HKAppIcon.png` is ignored on purpose: the icon lives on the build machine only, and
`Editor/HKBuild.cs` builds fine without it.

Add a licence for **your** code (the game's code is not yours to license — say so):

```bash
cat > LICENSE <<'EOF'
MIT License — applies to the source code in this repository only.

This repository contains no Hollow Knight assets or game code. Hollow Knight is
© Team Cherry. Using this port requires a legally purchased copy of the game.
EOF
```

## 2. First commit — **[host]**

```bash
cd ~/dualsouls-repo
git init -b main

# identity: user.name is already "igawa6" on this host, but user.email is EMPTY and git will
# refuse to commit without it. Set it once (any address you're happy to have in the log):
git config --global user.email "you@example.com"

git add -A
git status            # LOOK at this list before committing
git commit -m "HK: Dual Souls 1.0.0 — dual-screen Hollow Knight port for the AYN Thor"
```

Sanity check that nothing large or game-derived slipped in:

```bash
git ls-files | xargs -d '\n' du -ch 2>/dev/null | tail -1     # expect a few hundred KB
git ls-files | grep -Ei '\.(apk|obb|xdelta|png|keystore)$'    # expect NO output
```

## 3. Create the repo and push — **[host]**

**Authentication is already working on [host]** — both ways, checked:

```bash
ssh -T git@github.com     # -> "Hi igawa6! You've successfully authenticated..."
gh auth status            # -> "Logged in to github.com account igawa6"
```

So you do **not** need to run `gh auth login`. Use whichever you prefer; the SSH route is below,
with the `gh` equivalent after it.

**SSH route (no gh).** Create an empty `igawa6/dualsouls` on github.com first — no README, no
.gitignore, no licence, or the first push will be rejected as non-fast-forward. Then:

```bash
cd ~/dualsouls-repo
git remote add origin git@github.com:igawa6/dualsouls.git
git push -u origin main
```

**If `origin` already exists** (`error: remote origin already exists`), `git remote add` does
nothing and your push goes out over whatever URL is already there — usually HTTPS, which GitHub
rejects with *"Password authentication is not supported"*. Repoint it instead of adding:

```bash
git remote set-url origin git@github.com:igawa6/dualsouls.git
git remote -v          # BOTH lines must start with git@github.com: — not https://
git push -u origin main
```

Any password prompt at all means you are still on an HTTPS remote; SSH never asks for one.

**Check the key on the machine you are actually pushing from.** SSH access is per-machine, and the
the Linux host host and the Claude container are different boxes:

```bash
ssh -T git@github.com   # want: "Hi igawa6! You've successfully authenticated..."
```

If that fails there, either push from the box where it does work, use `gh` (`gh auth status`) if it
is installed, or copy a key over and add its `.pub` to github.com → Settings → SSH and GPG keys.

**gh route (one command, creates the repo too):**

```bash
gh repo create igawa6/dualsouls --public --source=. --remote=origin --push
```

## 3b. Test the build the way a NEW user gets it — **[host]** driving **[thor]**

This is not optional, and it is not the same as installing over your existing copy.

```bash
cd <local path>
adb connect <thor-ip>:5555
adb -s <thor-ip>:5555 pull /sdcard/Android/data/igawa6.dualsouls/files ./save-backup  # uninstall deletes saves
adb -s <thor-ip>:5555 uninstall igawa6.dualsouls     # NOT `install -r` — see why below
adb -s <thor-ip>:5555 install dualsouls-v1.0.0-thor-arm64.apk
# then, on the device: Import Game -> folder -> patch -> Build game data -> START GAME
```

**Why an uninstall specifically.** Android keeps a package's granted permissions across updates and
only clears them on uninstall. A storage-permission grant from an early build survived every
`install -r` for months and hid a bug that made the app **unusable for every new user**: the build
had `targetSdkVersion = Auto`, Unity resolved that to API 36, and from API 33 Android permanently
ignores `READ_EXTERNAL_STORAGE` — Unity gates OBB mounting on exactly that permission, so a fresh
install looped "No permission to read external storage. Skipping OBB loading." and the game could
never start. `targetSdk` is now pinned to 32 in `Editor/HKBuild.cs`; keep it there.

Check the two things that prove it:

```bash
adb -s <thor-ip>:5555 shell dumpsys package igawa6.dualsouls | grep -E 'targetSdk|READ_EXTERNAL_STORAGE'
# want: targetSdk=32   and   READ_EXTERNAL_STORAGE: granted=true, flags=[ USER_SET ... ]
adb -s <thor-ip>:5555 shell md5sum /sdcard/Android/obb/igawa6.dualsouls/main.1.igawa6.dualsouls.obb
# want: a3d87c1c766b1f8292f785bf6cad3176   (the known-good game data)
```

`USER_SET` means the system actually showed the dialog and the user granted it. `granted=false` on a
fresh install means the release is broken no matter how well it runs on your own device.

Afterwards, push `save-backup/` back into the same folder to restore your saves.

## 4. Cut the 1.0.0 release — **[host]**

Git itself only carries the source. The APK and the patch are **release assets**, and how you
upload them depends on which tool you use.

**Tag it first (SSH route, no gh):**

```bash
cd ~/dualsouls-repo
git tag -a v1.0.0 -m "HK: Dual Souls v1.0.0"
git push origin v1.0.0
```

Then on github.com: **Releases → Draft a new release**, pick the existing `v1.0.0` tag, paste
`RELEASE-NOTES-v1.0.0.md` as the body, and drag these four files from
`<release-dir>/` into the attachment box:

    dualsouls-v1.0.0-thor-arm64.apk      36 MB
    hk-android-gog.xdelta               687 MB
    manifest-gog.json                   400 KB
    SHA256SUMS.txt                      429 B

A browser upload of 687 MB is the one genuinely slow step; leave the tab open until it finishes.
(The per-asset limit is 2 GB, so the patch fits comfortably.)

**gh route — the whole thing in one command**, and far more reliable for the big file:

```bash
cd <local path>
gh release create v1.0.0 \
  dualsouls-v1.0.0-thor-arm64.apk \
  hk-android-gog.xdelta \
  manifest-gog.json \
  SHA256SUMS.txt \
  --repo igawa6/dualsouls \
  --title "HK: Dual Souls v1.0.0" \
  --notes-file RELEASE-NOTES-v1.0.0.md
```

If the patch upload dies partway, resume just that file:
`gh release upload v1.0.0 hk-android-gog.xdelta --clobber`

Do **not** attach `main.1.igawa6.dualsouls.obb`. That is the finished game data.

## 5. Shipping an update later — build on **[box]**, publish from **[host]**

This is the part that keeps updates cheap. As long as you only change C#, Java or native code:

```bash
# [box] — build (push your edited Assets/*.cs up first)
ssh <user>@<build-box> '~/hk/hkbuild-safe.sh 01101 "HK_VERSION=1.0.1 HK_SCRIPTS_ONLY=1 HK_ARCH=arm64"'

# [box] — the data pairing must not change: this md5 has to match the 1.0.0 one
ssh <user>@<build-box> 'md5sum ~/hk/build/hollowknight-thor-il2cpp-arm64-v01101-split.main.obb'

# [host] — fetch the built APK into a new release folder
scp <user>@<build-box>:$HOME/hk/build/hollowknight-thor-il2cpp-arm64-v01101-split.apk \
    <release-dir>/dualsouls-v1.0.1-thor-arm64.apk
```

If the OBB md5 is unchanged, ship **the APK alone**:

```bash
# gh route
gh release create v1.0.1 dualsouls-v1.0.1-thor-arm64.apk \
  --repo igawa6/dualsouls --title "HK: Dual Souls v1.0.1" --notes "..."

# SSH route: tag, push, then attach the single 36 MB APK on the website
git tag -a v1.0.1 -m "HK: Dual Souls v1.0.1" && git push origin v1.0.1
```

An APK-only update is a 36 MB upload, so the browser route is painless here — the 687 MB patch is
**not** re-uploaded; point users at the 1.0.0 release for it, or leave that asset in place.

and say in the notes: *"APK-only — install over 1.0.0, your saves and game data are kept."*
Users need nothing else; the patch from 1.0.0 stays valid.

**The one thing that breaks this:** any *full* Unity build. It regenerates `unity_obb_guid`, so the
OBB changes, the old patch no longer produces matching data, and every user must re-run
*Build game data* with a newly generated patch. If you must do it, regenerate the patch and
`HKManifest.cs` together (see `docs/BUILDING.md`), attach the new patch to that release, and label
it **"game data rebuild required"**.

## 6. Release checklist — **[host]**

Run through this before attaching anything. Every line is here because it went wrong once.

- [ ] `Assets/HKManifest.cs` on the build machine is the one **mkpatch generated for the patch you
      are shipping** — never the copy sitting in the source tree. Verify by reading the hash out of
      the built APK itself:
      `unzip -p <apk> assets/bin/Data/Managed/Metadata/global-metadata.dat | strings -a | grep -c <target sha>`
      (must be 1). A stale manifest shipped silently in 0.1.168–0.1.180 and broke every new install.
- [ ] The patch is **cross-store**: `manifest-gog.json` reads `"stores": ["gog","steam"]` and lists
      **1759** install files, not 1761. mkpatch must be run with `--common-with hkscan-steam.json`.
      Without it the validation list is built from the GOG scan alone and demands two GOG-only plugins
      (`Plugins/x86_64/Galaxy64.dll`, `GalaxyCSharpGlue.dll`); every Steam player is then told "this
      patch is for the GOG version" and cannot get past the folder step. That shipped in v1.0.2.
      Check: `python3 -c "import json;m=json.load(open('manifest-gog.json'));print(m['stores'],len(m['install']))"`
- [ ] `targetSdk=32` and, on a fresh install, `READ_EXTERNAL_STORAGE granted=true [USER_SET]`.
- [ ] OBB md5 matches the release it pairs with — otherwise this is a data-rebuild release and needs
      a new patch, new manifest and a loud note.
- [ ] APK contains no game data and no traced art:
      `unzip -l <apk> | grep -cE '\.obb|\.bundle|\.assets'` → 0, and
      `unzip -p <apk> assets/bin/Data/Managed/Metadata/global-metadata.dat | strings -a | grep -c iVBORw0KGgo` → 0.
- [ ] Fresh-install test passed end to end (§3b), including the built OBB's md5.
- [ ] `sha256sum -c SHA256SUMS.txt` passes in the release folder.
- [ ] The folder you are about to upload from contains **no `.obb`**.

## 7. Keystore — **[box]**

`~/hk/dualsouls-signing.keystore` signs every build. Back it up somewhere private and never commit
it. Android refuses to install an update signed with a different key, so losing it means every user
must uninstall — which deletes their saves and built game data — before they can take an update.
