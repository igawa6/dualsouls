# Commit and push — quick reference

Everything here runs on **the Linux host host shell** (the one where `~/dualsouls-repo` exists).
Not the build machine, not the Thor. For the full first-time setup and release process, see
[RELEASING.md](RELEASING.md) — this page is just the routine loop.

```bash
cd ~/dualsouls-repo
```

## 1. See what changed

```bash
git status --short          # M = modified, ?? = new and untracked
git diff --stat             # how much moved in each file
```

`.gitignore` already blocks the things that must never be committed — `*.apk`, `*.obb`,
`*.xdelta`, `*.keystore`, the app icon and the game scans. If any of those show up in
`git status`, stop and fix the ignore rules before committing.

## 2. Commit

```bash
git add -A
git commit -m "1.0.3 — cross-store patch fix, in-game Mods menu, launcher options"
```

Git refuses to commit without an identity. If it complains, set it once:

```bash
git config user.name  "igawa6"
git config user.email "you@example.com"
```

## 3. Push

The remote is already set to SSH:

```bash
git remote -v               # origin  git@github.com:igawa6/dualsouls.git
```

Check the key works before pushing — this is the step that usually fails:

```bash
ssh -T git@github.com       # want: "Hi igawa6! You've successfully authenticated"
```

If that fails, either add your key at <https://github.com/settings/keys>, or generate one:

```bash
ssh-keygen -t ed25519 -C "igawa6"      # Enter through the prompts
cat ~/.ssh/id_ed25519.pub              # paste this into the GitHub page above
```

Then push:

```bash
git push -u origin main
```

**If the repo does not exist on GitHub yet**, create it first at
<https://github.com/new> as `dualsouls` — empty, no README, no licence, no .gitignore —
then run the push above.

Password authentication will not work; GitHub removed it. If you see
`Password authentication is not supported`, the remote is on HTTPS. Switch it:

```bash
git remote set-url origin git@github.com:igawa6/dualsouls.git
```

## 4. Attach the build to a release

The APK and patch are deliberately **not** in the repo — they are release assets.

```bash
gh release create v1.0.3 \
  <release-dir>/dualsouls-v1.0.3-thor-arm64.apk \
  <release-dir>/hk-android-gog.xdelta \
  <release-dir>/manifest-gog.json \
  --title "v1.0.3" --notes-file docs/RELEASE-NOTES-v1.0.3.md
```

No `gh`? Upload the same three files by hand at
`https://github.com/igawa6/dualsouls/releases/new`, tag `v1.0.3`, and paste the notes.

The `.xdelta` is ~881 MB, under GitHub's 2 GB per-asset limit.

**v1.0.3 note:** its patch is byte-identical to v1.0.2's — only the APK's baked manifest changed, to
accept Steam copies as well as GOG. Upload it anyway, so the release is complete on its own. Confirm
the two match before you do:

```bash
cmp <release-dir>/hk-android-gog.xdelta <older-release-dir>/hk-android-gog.xdelta && echo identical
```
