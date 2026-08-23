using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// ============================================================================================
// [MODS] Asset-mod store + runtime skin engine (Phase M1+M2 — see the mods-feasibility notes (kept outside this repo)).
//
// WHAT THIS IS
// Hollow Knight's most-installed mod class — Custom Knight skins — is just a folder of PNGs named
// after the game's tk2d sprite sheets (Knight.png, Sprint.png, Baldur.png, DeathNail.png, …).
// This engine applies those AT RUNTIME by swapping the mainTexture on every tk2d sprite
// collection whose spriteCollectionName matches an enabled mod's sheet, exactly the technique
// CustomKnight uses on PC. No OBB rebuild, survives port updates, toggles live, and the whole
// feature is C#-only — an APK-only update that keeps the released game data + patch valid.
//
// WHAT THIS DELIBERATELY IS NOT
// Runtime CODE mods (Modding API / MonoMod DLLs) need the Mono JIT backend and cannot run on this
// IL2CPP build — see the feasibility doc for the honest breakdown and the per-mod build-time
// escape hatch.
//
// Store layout (persistentDataPath/mods/):
//   mods.json               enabled-state registry (order = apply order; later mods win a sheet)
//   <modId>/<Sheet>.png     the mod's replacement sheets (subfolders allowed; filename is the key)
//
// Lifecycle: HKBoot's Mods page imports/enables/deletes (main thread, file ops); HKDualScreen's
// Tick() calls Tick() every frame — internally throttled, re-applies on scene load (scene-owned
// collections are fresh instances each load). Disable restores the remembered original textures.
// ============================================================================================
public static class HKMods
{
    [Serializable] public class ModEntry { public string id; public string name; public int enabled; public int sheets; }
    [Serializable] class ModRegistry { public List<ModEntry> entries = new List<ModEntry>(); }

    public static string ModsRoot { get { return Path.Combine(Application.persistentDataPath, "mods"); } }
    public static int SkinStamp;   // bumped on every texture apply/restore — the companion clones rebuild on change
    static string RegPath { get { return Path.Combine(ModsRoot, "mods.json"); } }

    static ModRegistry reg;
    static bool dirty = true;           // want-map must be rebuilt (enable/disable/import/delete)
    static float nextScan;              // periodic re-assert throttle
    static bool sceneHooked;
    static int lastSelfTestN;           // config-edge trigger for the built-in test skin

    // sheetKey(lower, no extension) -> the replacement texture + owning mod (for the page UI)
    class Sheet { public Texture2D tex; public string modId; public string file; }
    static readonly Dictionary<string, Sheet> want = new Dictionary<string, Sheet>();
    // every material we touched -> its ORIGINAL texture, so Disable/Delete restores live. Keys go
    // Unity-fake-null when their scene unloads; pruned during Apply.
    static readonly Dictionary<Material, Texture> orig = new Dictionary<Material, Texture>();
    static readonly List<Material> deadMats = new List<Material>();   // scratch

    // ---- registry ------------------------------------------------------------------------------
    public static List<ModEntry> List()
    {
        LoadRegistry();
        return reg.entries;
    }

    static void LoadRegistry()
    {
        if (reg != null) return;
        try
        {
            Directory.CreateDirectory(ModsRoot);
            reg = File.Exists(RegPath) ? JsonUtility.FromJson<ModRegistry>(File.ReadAllText(RegPath)) : null;
        }
        catch (Exception e) { Debug.Log($"HKMODS registry load err {e.Message}"); }
        if (reg == null) reg = new ModRegistry();
        // adopt folders that exist on disk but aren't in the registry (hand-pushed mods via adb)
        try
        {
            foreach (var d in Directory.GetDirectories(ModsRoot))
            {
                string id = Path.GetFileName(d);
                if (reg.entries.FindIndex(x => x.id == id) < 0)
                    reg.entries.Add(new ModEntry { id = id, name = id, enabled = 0, sheets = CountSheets(d) });
            }
            reg.entries.RemoveAll(x => !Directory.Exists(Path.Combine(ModsRoot, x.id)));   // deleted on disk
        }
        catch { }
    }

    static void SaveRegistry()
    {
        try { Directory.CreateDirectory(ModsRoot); File.WriteAllText(RegPath, JsonUtility.ToJson(reg, true)); }
        catch (Exception e) { Debug.Log($"HKMODS registry save err {e.Message}"); }
    }

    static int CountSheets(string dir)
    {
        try { return Directory.GetFiles(dir, "*.png", SearchOption.AllDirectories).Length; } catch { return 0; }
    }

    // Any skin enabled in the launcher's Skins page? (The tweaks pane mirrors this.)
    public static bool AnyEnabled()
    {
        try { LoadRegistry(); return reg.entries.Find(x => x.enabled == 1) != null; } catch { return false; }
    }

    public static long ModBytes(string id)
    {
        long t = 0;
        try { foreach (var f in Directory.GetFiles(Path.Combine(ModsRoot, id), "*", SearchOption.AllDirectories)) t += new FileInfo(f).Length; } catch { }
        return t;
    }

    public static void SetEnabled(string id, bool on)
    {
        LoadRegistry();
        var e = reg.entries.Find(x => x.id == id);
        if (e == null) return;
        e.enabled = on ? 1 : 0;
        SaveRegistry();
        RestoreAll();      // drop every swap, then re-apply the remaining enabled set next Tick
        dirty = true;
        SkinStamp++;   // config-level change: clones rebuild ONCE
        // The LAUNCHER is the source of truth [user]: enabling a skin there also clears the
        // tweaks-pane suppression so the pane shows ON and the skin applies immediately.
        if (on) { try { HKTweaks.S.skinsOff = 0; HKTweaks.Save(); } catch { } }
        Debug.Log($"HKMODS '{id}' {(on ? "enabled" : "disabled")}");
    }

    public static void Delete(string id)
    {
        SkinStamp++;
        LoadRegistry();
        RestoreAll();
        try { Directory.Delete(Path.Combine(ModsRoot, id), true); } catch (Exception e) { Debug.Log($"HKMODS delete err {e.Message}"); }
        reg.entries.RemoveAll(x => x.id == id);
        SaveRegistry();
        dirty = true;
        Debug.Log($"HKMODS '{id}' deleted");
    }

    // Called by the import flow after files landed in mods/<id>/.
    public static void RegisterImported(string id, string name)
    {
        LoadRegistry();
        var e = reg.entries.Find(x => x.id == id);
        if (e == null) { e = new ModEntry { id = id, name = name }; reg.entries.Add(e); }
        e.name = name; e.sheets = CountSheets(Path.Combine(ModsRoot, id)); e.enabled = 1;   // imported = enabled (the visible default a user expects)
        SkinStamp++;
        SaveRegistry();
        dirty = true;
    }

    // ---- runtime engine ------------------------------------------------------------------------
    // Called every frame from HKDualScreen.Tick (Android) — internally throttled. debugLog gates
    // the verbose lines; selfTestN is the config-edge trigger for the built-in test skin.
    public static void Tick(bool enabled, bool debugLog, int selfTestN)
    {
        if (!sceneHooked)
        {
            sceneHooked = true;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (s, m) => { nextScan = 0f; };   // fresh collections next Tick (HK has its own SceneManager type — always qualify)
        }
        if (selfTestN != lastSelfTestN)
        {
            bool fire = lastSelfTestN != 0 || selfTestN != 0;   // ignore the very first config read only when both are 0
            lastSelfTestN = selfTestN;
            if (fire && selfTestN > 0) GenerateSelfTestSkin();
        }
        if (!enabled)
        {
            // fix(1.0.0/B1): `orig` only fills from the tk2d COLLECTION pass. A skin that touched
            // only atlases / hero objects / inventory / charms / the hudCanvas left it empty, so
            // RestoreAll never ran and that skin could not be switched off. Gate on every store.
            if (orig.Count > 0 || atlasOrig.Count > 0 || origObj.Count > 0 || origLiquid.Count > 0
                || invBak.Count > 0 || fsmBak.Count > 0 || orbFullSR != null || charmOrig != null)
                RestoreAll();
            return;
        }
        if (Time.unscaledTime < nextScan && !dirty) return;
        nextScan = Time.unscaledTime + 2f;
        try
        {
            if (dirty) RebuildWant(debugLog);
            if (want.Count > 0) { Apply(debugLog); AtlasPass(debugLog); }
        }
        catch (Exception e) { Debug.Log($"HKMODS tick err {e.GetType().Name}: {e.Message}"); }
    }

    static void RebuildWant(bool debugLog)
    {
        dirty = false;
        // keep textures that are still wanted (avoid re-decode); destroy the rest
        var keep = new Dictionary<string, Sheet>();
        LoadRegistry();
        foreach (var e in reg.entries)
        {
            if (e.enabled != 1) continue;
            string dir = Path.Combine(ModsRoot, e.id);
            string[] files;
            try { files = Directory.GetFiles(dir, "*.png", SearchOption.AllDirectories); } catch { continue; }
            foreach (var f in files)
            {
                string key = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                Sheet old;
                if (want.TryGetValue(key, out old) && old.file == f && old.tex != null) { keep[key] = old; continue; }
                var tex = LoadPng(f);
                if (tex != null) keep[key] = new Sheet { tex = tex, modId = e.id, file = f };   // later mods overwrite = later wins
            }
        }
        foreach (var kv in want) if (!keep.ContainsKey(kv.Key) || !ReferenceEquals(keep[kv.Key], kv.Value)) { if (kv.Value.tex != null && !IsStillUsed(keep, kv.Value.tex)) UnityEngine.Object.Destroy(kv.Value.tex); }
        want.Clear();
        foreach (var kv in keep) want[kv.Key] = kv.Value;
        atlasSettled = false; atlasQuiet = 0;   // fix(1.0.0/P1): new sheet set -> sweep again
        if (debugLog) Debug.Log($"HKMODS want rebuilt: {want.Count} sheets [{string.Join(", ", new List<string>(want.Keys).ToArray())}]");
    }

    static bool IsStillUsed(Dictionary<string, Sheet> map, Texture2D t)
    {
        foreach (var kv in map) if (ReferenceEquals(kv.Value.tex, t)) return true;
        return false;
    }

    static Texture2D LoadPng(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 16 || bytes.Length > 96 * 1024 * 1024) return null;
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, name = "HKMODS_" + Path.GetFileNameWithoutExtension(path) };
            if (!t.LoadImage(bytes)) { UnityEngine.Object.Destroy(t); return null; }
            return t;
        }
        catch (Exception e) { Debug.Log($"HKMODS png load err {path}: {e.Message}"); return null; }
    }

    // Swap mainTexture on every tk2d collection whose name matches a wanted sheet. Cheap when
    // steady: FindObjectsOfTypeAll runs at most every 2 s (and immediately after scene loads),
    // and per material we only write when the texture actually differs.
    // CustomKnight names its sheets after PC-modding conventions, not HK's real collection names —
    // "Hud.png" must reach collection "HUD Cln", "OrbFull.png" the soul-orb fills [user's Dead
    // Cells skin: knight worked, HUD didn't]. Conservative aliases only; extend as reports come in.
    static readonly Dictionary<string, string> COL_ALIAS = new Dictionary<string, string>
    {
        { "hud cln", "hud" },
        // fix(168): NO soul-orb aliases here — CK's OrbFull.png is a single 129x126 frame that
        // replaces the orb material's _AlphaTex slot (see OrbFull pass in Apply), NOT the 512x1024
        // fill-animation atlas. Mapping it to _MainTex smeared one frame over the whole HUD [user].
        // full-skin pass [user]: every CustomKnight sheet mapped to HK's real collection names
        { "knight hatchling cln", "hatchling" },
        { "grimmchild cln", "grimm" },
        { "weaverling cln", "weaver" },
        { "fluke spell cln", "fluke" },
        { "knight slug cln", "unn" },
        // audit(169): corrected/added via alpha-layout correlation against the decomp atlases —
        // "Spell Effects Black" is a 16x16 DUMMY collection (old voidspells alias hit nothing);
        // VoidSpells art really lives in "Spell Effects Neutral" (corr .72); Wraiths=="Spell
        // Effects 2" confirmed (.97); DreamArrival=="Knight Dream Cutscene Cln" (.93);
        // Baldur=="Charm Blocker Cln" (.95, dims exact).
        { "spell effects neutral", "voidspells" },
        { "spell effects 2", "wraiths" },
        { "knight dream cutscene cln", "dreamarrival" },
        { "charm blocker cln", "baldur" },
    };

    // Multi-page collections: CK ships ONE PNG PER ATLAS PAGE. The hero's "Knight" collection has
    // two material pages — Knight.png is page 0, Sprint.png page 1. Smearing Knight.png over both
    // (the old behaviour) corrupted the dash/sprint animations.
    static readonly Dictionary<string, string[]> COL_PAGES = new Dictionary<string, string[]>
    {
        { "knight", new[] { "knight", "sprint" } },
    };

    static void Apply(bool debugLog)
    {
        // prune dead material keys (their scene unloaded)
        deadMats.Clear();
        foreach (var kv in orig) if (kv.Key == null) deadMats.Add(kv.Key);
        for (int i = 0; i < deadMats.Count; i++) orig.Remove(deadMats[i]);

        int applied = 0;
        var cols = Resources.FindObjectsOfTypeAll<tk2dSpriteCollectionData>();
        for (int i = 0; i < cols.Length; i++)
        {
            var c = cols[i];
            if (c == null || string.IsNullOrEmpty(c.spriteCollectionName)) continue;
            string key = c.spriteCollectionName.ToLowerInvariant();
            string mapped; if (COL_ALIAS.TryGetValue(key, out mapped)) key = mapped;
            // fix(174): the soul-orb collections are handled by HudObjectPass, NOT here. CustomKnight
            // (the format's reference implementation) targets OrbFull.png at the hudCanvas
            // SpriteRenderer named "Orb Full", and ships a SEPARATE Liquid.png for the fill material —
            // v168's _AlphaTex swap was aiming at the liquid's MASK, which is neither of those.
            if (key == "hud_soulorb_fills" || key == "hud_soulorb_prefab") continue;
            string[] pages;
            if (COL_PAGES.TryGetValue(key, out pages))
            {   // page-aware: material index i gets its own sheet (falls back to the last page's sheet)
                applied += SwapMatsPaged(c.materials, pages);
                applied += SwapMatsPaged(c.materialInsts, pages);
                Sheet sh0; if (c.material != null && want.TryGetValue(pages[0], out sh0) && sh0.tex != null) applied += SwapOne(c.material, sh0.tex);
                continue;
            }
            Sheet sh;
            if (!want.TryGetValue(key, out sh) || sh.tex == null) continue;
            if (key == "hud") RepairHudSheet(c, sh.tex);   // fix(170): BEFORE the swap — needs the vanilla atlas
            applied += SwapMats(c.materials, sh.tex);
            applied += SwapMats(c.materialInsts, sh.tex);
            if (c.material != null) applied += SwapOne(c.material, sh.tex);
        }
        HudObjectPass(debugLog);   // fix(174): hudCanvas-by-name targets (OrbFull / Liquid)
        HeroObjectPass();          // fix(175): hero-by-name particle/effect sheets
        CharmIconPass();           // fix(175/177): Charm_N + charm variant fields
        InventoryPass();           // fix(177): the Inventory/* sheet family
        if (debugLog && applied > 0) Debug.Log($"HKMODS applied {applied} material swaps ({want.Count} sheets wanted)");
    }

    // ---- Unity-sprite atlas skinning (fix#4, 163-fb) --------------------------------------------
    // The charm icons (CharmIconList), HUD art and inventory sheets are UNITY sprites, not tk2d —
    // the collection swap never touched them, so skins with those sheets showed nowhere (incl. the
    // bottom screen's captured charm row). CustomKnight's trick, GPU edition: overwrite the ATLAS
    // TEXTURE IN PLACE so every Sprite pointing at it updates instantly; a readable GPU copy of the
    // original is kept so RestoreAll can put it back.
    class AtlasBak { public Texture2D copy; }
    static readonly Dictionary<Texture2D, AtlasBak> atlasOrig = new Dictionary<Texture2D, AtlasBak>();
    static readonly HashSet<Texture2D> atlasDone = new HashSet<Texture2D>();
    static readonly List<Texture2D> deadAtlases = new List<Texture2D>();   // fix(1.0.0/B2) prune scratch
    static bool atlasSettled; static int atlasQuiet;                       // fix(1.0.0/P1) sweep terminator

    static Texture2D GpuReadableCopy(Texture2D src)
    {
        var rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(src, rt);
        var prev = RenderTexture.active; RenderTexture.active = rt;
        var c = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false);
        c.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0); c.Apply(false);
        RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
        c.name = "HKMODS_bak_" + src.name;
        return c;
    }

    static void AtlasPass(bool debugLog)
    {
        try
        {
            // fix(1.0.0/B2): drop backups whose atlas was unloaded with its scene. A GpuReadableCopy
            // is a full RGBA32 CPU copy (4096^2 = 64 MB), and unlike `orig` these were never pruned.
            if (atlasOrig.Count > 0)
            {
                deadAtlases.Clear();
                foreach (var kv in atlasOrig) if (kv.Key == null) deadAtlases.Add(kv.Key);
                for (int i = 0; i < deadAtlases.Count; i++)
                {
                    AtlasBak b;
                    if (atlasOrig.TryGetValue(deadAtlases[i], out b) && b.copy != null)
                        { try { UnityEngine.Object.Destroy(b.copy); } catch { } }
                    atlasOrig.Remove(deadAtlases[i]);
                }
            }
            if (atlasSettled) return;   // fix(1.0.0/P1): the sweep is O(all textures); stop once settled
            var all = Resources.FindObjectsOfTypeAll<Texture2D>();
            int matched = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == null || string.IsNullOrEmpty(t.name)) continue;
                if (t.width < 64 || t.width > 4096 || t.name.StartsWith("HKMODS")) continue;
                string tkey = t.name.ToLowerInvariant();
                if (tkey == "icon") continue;   // skin THUMBNAIL, not a sheet — and a dangerously generic texture name
                Sheet sh;
                if (!want.TryGetValue(tkey, out sh) || string.IsNullOrEmpty(sh.file)) continue;
                matched++;
                if (atlasDone.Contains(t)) continue;
                try
                {
                    if (!atlasOrig.ContainsKey(t)) atlasOrig[t] = new AtlasBak { copy = GpuReadableCopy(t) };
                    var srcTex = LoadPng(sh.file);
                    if (srcTex == null) { atlasDone.Add(t); continue; }
                    Texture2D fitted = srcTex;
                    if (srcTex.width != t.width || srcTex.height != t.height)
                    {   // scale to the atlas dimensions (ConvertTexture needs equal size)
                        var rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32);
                        Graphics.Blit(srcTex, rt);
                        var prev = RenderTexture.active; RenderTexture.active = rt;
                        fitted = new Texture2D(t.width, t.height, TextureFormat.RGBA32, false);
                        fitted.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0); fitted.Apply(false);
                        RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
                        UnityEngine.Object.Destroy(srcTex);
                    }
                    Graphics.ConvertTexture(fitted, t);   // GPU write — works on non-readable atlases
                    UnityEngine.Object.Destroy(fitted);
                    atlasDone.Add(t);
                    Debug.Log($"HKMODS atlas '{t.name}' skinned in place ({t.width}x{t.height})");
                }
                catch (Exception e) { Debug.Log($"HKMODS atlas '{t.name}' err {e.Message}"); atlasDone.Add(t); }
            }
            // fix(1.0.0/P1): once every wanted atlas that exists has been handled, stop sweeping.
            // 8 quiet passes (~16 s) covers late scene loads; RebuildWant re-arms it.
            if (matched > 0 && matched <= atlasDone.Count) { if (++atlasQuiet >= 8) atlasSettled = true; }
            else atlasQuiet = 0;
        }
        catch (Exception e) { Debug.Log($"HKMODS atlas pass err {e.Message}"); }
    }

    static int SwapMatsPaged(Material[] ms, string[] pages)
    {
        if (ms == null) return 0;
        int n = 0;
        for (int i = 0; i < ms.Length; i++)
        {
            if (ms[i] == null) continue;
            string pk = pages[i < pages.Length ? i : pages.Length - 1];
            Sheet sh;
            if (!want.TryGetValue(pk, out sh) || sh.tex == null) continue;
            n += SwapOne(ms[i], sh.tex);
        }
        return n;
    }

    static int SwapMats(Material[] ms, Texture2D tex)
    {
        if (ms == null) return 0;
        int n = 0;
        for (int i = 0; i < ms.Length; i++) if (ms[i] != null) n += SwapOne(ms[i], tex);
        return n;
    }

    // fix(170): CK Hud sheets are imperfect ports of this build's atlas. Two defect classes [user]:
    //  (a) BLANK sprite regions (the *_v02 standard-mask frames + stray anim frames) — masks vanished;
    //  (b) WRONG-ART regions where the author's layout drifted (HUD_coin_v020003=bomb, 0004=white
    //      pearl — the static geo icon!) — icon showed a white circle instead of the blue crystal.
    // Repair = SKIN-TEXTURE pixel surgery only (defs/uvs are NEVER touched — the v169 uv-redirect
    // leaked lifeblood art into non-skin state and is reverted):
    //  (a) blank def rect -> copy the VANILLA atlas pixels in (honest fallback, masks visible);
    //  (b) within an animation family (base name + 4-digit frames, 3+ members), frames are compared
    //      by an alpha-premultiplied RGBA grid correlation; if 2+ frames are mutually consistent,
    //      outlier frames get the medoid frame's pixels (bomb/pearl -> the author's crystal).
    static readonly HashSet<Texture2D> hudRepaired = new HashSet<Texture2D>();

    // Blank family -> the family to borrow from, both animated by the SAME HUD object (verified
    // against HUD Anim's clip->sprite map: "Health Idle"=idle_v02, "Health Appear"=appear_v02).
    static readonly Dictionary<string, string> FAMILY_SUB = new Dictionary<string, string>
    {
        { "idle_v02", "appear_v02" },   // standard mask: idle art missing in CK sheets, appear art present
    };

    static float[] RectSig(Texture2D t, float u0, float v0, float u1, float v1, int n)
    {
        var sig = new float[n * n * 4];
        int k = 0;
        for (int gy = 0; gy < n; gy++)
            for (int gx = 0; gx < n; gx++)
            {
                var px = t.GetPixelBilinear(u0 + (u1 - u0) * (gx + 0.5f) / n, v0 + (v1 - v0) * (gy + 0.5f) / n);
                sig[k++] = px.r * px.a; sig[k++] = px.g * px.a; sig[k++] = px.b * px.a; sig[k++] = px.a;
            }
        return sig;
    }

    static float SigCorr(float[] a, float[] b)
    {
        float ma = 0, mb = 0;
        for (int i = 0; i < a.Length; i++) { ma += a[i]; mb += b[i]; }
        ma /= a.Length; mb /= b.Length;
        float num = 0, da = 0, db = 0;
        for (int i = 0; i < a.Length; i++)
        {
            float xa = a[i] - ma, xb = b[i] - mb;
            num += xa * xb; da += xa * xa; db += xb * xb;
        }
        return num / (Mathf.Sqrt(da * db) + 1e-6f);
    }

    static void CopyRect(Texture2D dst, float du0, float dv0, float du1, float dv1,
                         Texture2D src, float su0, float sv0, float su1, float sv1)
    {
        int x0 = Mathf.Clamp(Mathf.FloorToInt(du0 * dst.width), 0, dst.width - 1);
        int y0 = Mathf.Clamp(Mathf.FloorToInt(dv0 * dst.height), 0, dst.height - 1);
        int x1 = Mathf.Clamp(Mathf.CeilToInt(du1 * dst.width), 0, dst.width);
        int y1 = Mathf.Clamp(Mathf.CeilToInt(dv1 * dst.height), 0, dst.height);
        int w = x1 - x0, h = y1 - y0;
        if (w <= 0 || h <= 0) return;
        var px = new Color[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                px[y * w + x] = src.GetPixelBilinear(su0 + (su1 - su0) * (x + 0.5f) / w, sv0 + (sv1 - sv0) * (y + 0.5f) / h);
        dst.SetPixels(x0, y0, w, h, px);
    }

    // Alpha bounding box of the art inside a uv rect, returned as fractions OF THAT RECT.
    static bool AlphaBBox(Texture2D t, float u0, float v0, float u1, float v1,
                          out float bu0, out float bv0, out float bu1, out float bv1)
    {
        bu0 = 0f; bv0 = 0f; bu1 = 1f; bv1 = 1f;
        int x0 = Mathf.Clamp(Mathf.FloorToInt(u0 * t.width), 0, t.width - 1);
        int y0 = Mathf.Clamp(Mathf.FloorToInt(v0 * t.height), 0, t.height - 1);
        int x1 = Mathf.Clamp(Mathf.CeilToInt(u1 * t.width), x0 + 1, t.width);
        int y1 = Mathf.Clamp(Mathf.CeilToInt(v1 * t.height), y0 + 1, t.height);
        int w = x1 - x0, h = y1 - y0;
        var px = t.GetPixels(x0, y0, w, h);
        int mnx = w, mny = h, mxx = -1, mxy = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (px[y * w + x].a > 0.06f)
                {
                    if (x < mnx) mnx = x; if (x > mxx) mxx = x;
                    if (y < mny) mny = y; if (y > mxy) mxy = y;
                }
        if (mxx < 0) return false;
        bu0 = (float)mnx / w; bu1 = (float)(mxx + 1) / w;
        bv0 = (float)mny / h; bv1 = (float)(mxy + 1) / h;
        return true;
    }

    // Copy src's ART (alpha bbox) into dst's rect so it lands exactly where dref's (the vanilla
    // atlas') art sits, scaled to that footprint with the source aspect preserved.
    static void CopyRectFitted(Texture2D dst, float[] dr, Texture2D dref, Texture2D src, float[] sr)
    {
        float du0, dv0, du1, dv1, su0, sv0, su1, sv1;
        if (!AlphaBBox(dref, dr[0], dr[1], dr[2], dr[3], out du0, out dv0, out du1, out dv1)) { du0 = dv0 = 0f; du1 = dv1 = 1f; }
        if (!AlphaBBox(src, sr[0], sr[1], sr[2], sr[3], out su0, out sv0, out su1, out sv1)) { su0 = sv0 = 0f; su1 = sv1 = 1f; }
        int x0 = Mathf.Clamp(Mathf.FloorToInt(dr[0] * dst.width), 0, dst.width - 1);
        int y0 = Mathf.Clamp(Mathf.FloorToInt(dr[1] * dst.height), 0, dst.height - 1);
        int x1 = Mathf.Clamp(Mathf.CeilToInt(dr[2] * dst.width), x0 + 1, dst.width);
        int y1 = Mathf.Clamp(Mathf.CeilToInt(dr[3] * dst.height), y0 + 1, dst.height);
        int w = x1 - x0, h = y1 - y0;
        float dcx0 = du0 * w, dcy0 = dv0 * h, dcw = (du1 - du0) * w, dch = (dv1 - dv0) * h;
        float srcW = (sr[2] - sr[0]) * src.width * (su1 - su0);
        float srcH = (sr[3] - sr[1]) * src.height * (sv1 - sv0);
        float ar = srcW / Mathf.Max(1e-4f, srcH);
        float fw = dcw, fh = dcw / Mathf.Max(1e-4f, ar);
        if (fh > dch) { fh = dch; fw = dch * ar; }
        float fx0 = dcx0 + (dcw - fw) * 0.5f, fy0 = dcy0 + (dch - fh) * 0.5f;
        var outPx = new Color[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float fx = (x + 0.5f - fx0) / Mathf.Max(1e-4f, fw);
                float fy = (y + 0.5f - fy0) / Mathf.Max(1e-4f, fh);
                if (fx < 0f || fx >= 1f || fy < 0f || fy >= 1f) continue;
                float su = sr[0] + (sr[2] - sr[0]) * (su0 + (su1 - su0) * fx);
                float sv = sr[1] + (sr[3] - sr[1]) * (sv0 + (sv1 - sv0) * fy);
                outPx[y * w + x] = src.GetPixelBilinear(su, sv);
            }
        dst.SetPixels(x0, y0, w, h, outPx);
    }

    // ---- hudCanvas named-object pass (fix 174) --------------------------------------------------
    // CustomKnight never matches sprite-collection NAMES — it walks from GameCameras.hudCanvas /
    // HeroController and assigns per OBJECT. Two HUD sheets are only reachable that way:
    //   OrbFull.png -> SpriteRenderer "Orb Full"  (+ CK destroys the "Pulse Sprite" sibling;
    //                                              we DISABLE it instead so skin-off can restore it)
    //   Liquid.png  -> the "Liquid" object's material (the soul fill itself)
    static SpriteRenderer orbFullSR; static Sprite orbFullOrig; static GameObject pulseGO;
    static Sprite orbSkinSprite;
    static readonly Dictionary<Material, Texture> origLiquid = new Dictionary<Material, Texture>();
    static int hudScanT;

    static Transform FindChildDeep(Transform root, string name)
    {
        if (root == null) return null;
        if (root.name == name) return root;
        for (int i = 0; i < root.childCount; i++)
        {
            var r = FindChildDeep(root.GetChild(i), name);
            if (r != null) return r;
        }
        return null;
    }

    // fix(175): the rest of CustomKnight's sheet catalogue that our collection-name engine can't
    // reach — these targets are identified only by OBJECT NAME under the hero (verified present in
    // the decomp's Knight_0.prefab child list). Material swap, original cached for skin-off.
    static readonly Dictionary<string, string[]> HERO_OBJ = new Dictionary<string, string[]>
    {
        { "wraiths",        new[] { "Scr Heads", "Scr Base" } },
        { "voidspells",     new[] { "Scr Heads 2", "Scr Base 2" } },
        { "vs",             new[] { "Heal Anim" } },
        { "qorbs",          new[] { "Q Orbs" } },
        { "qorbs2",         new[] { "Q Orbs 2" } },
        { "scrorbs",        new[] { "Scr Orbs" } },
        { "scrorbs2",       new[] { "Scr Orbs 2" } },
        { "hitpt",          new[] { "Hit Pt 1", "Hit Pt 2" } },
        { "leak",           new[] { "Leak", "Low Health Leak" } },
        { "sdcrystalburst", new[] { "SD Crystal Burst GL", "SD Crystal Burst GR", "SD Crystal Burst W" } },
        { "doublejfeather", new[] { "Double J Feather" } },
        { "shadowdashblobs",new[] { "Shadow Dash Blobs" } },
        { "baldur",         new[] { "Shell Anim" } },
        { "deathash",       new[] { "Ash L", "Ash R" } },
        { "deathpt",        new[] { "Particle Wave" } },
        { "ddeathpt",       new[] { "Dream Burst Pt" } },
        { "brummshield",    new[] { "grimm_flame_particle" } },
        { "flowerbreak",    new[] { "white_petal_break_particle" } },
    };
    static readonly Dictionary<Material, Texture> origObj = new Dictionary<Material, Texture>();
    static readonly HashSet<string> objDone = new HashSet<string>();

    static void HeroObjectPass()
    {
        try
        {
            var hc = HeroController.instance; if (hc == null) return;
            var root = hc.transform;
            foreach (var kv in HERO_OBJ)
            {
                Sheet sh;
                if (!want.TryGetValue(kv.Key, out sh) || sh.tex == null) continue;
                if (objDone.Contains(kv.Key)) continue;
                bool all = true;
                for (int i = 0; i < kv.Value.Length; i++)
                {
                    var t = FindChildDeep(root, kv.Value[i]);
                    if (t == null) { all = false; continue; }
                    var r = t.GetComponent<Renderer>();
                    if (r == null || r.material == null) { all = false; continue; }
                    if (ReferenceEquals(r.material.mainTexture, sh.tex)) continue;
                    if (!origObj.ContainsKey(r.material)) origObj[r.material] = r.material.mainTexture;
                    r.material.mainTexture = sh.tex;
                }
                if (all) { objDone.Add(kv.Key); Debug.Log($"HKMODS obj sheet '{kv.Key}' -> {kv.Value.Length} target(s)"); }
            }
        }
        catch (Exception e) { Debug.Log("HKMODS hero object pass err: " + e.Message); }
    }

    // ---- PlayMaker-driven sheets (fix 178) -------------------------------------------------------
    // A few CustomKnight sheets aren't a renderer swap at all: the sprite lives inside a PlayMaker
    // ACTION on a specific FSM state (spell levels, the equipment list's cloak/map/quill entries).
    // Verified API in the decomp: PlayMakerFSM.FsmStates -> FsmState{.Name,.Actions,.LoadActions()},
    // and PlayMaker wraps object refs in FsmObject{.Value}.
    class FsmBak { public HutongGames.PlayMaker.FsmObject fo; public object act; public System.Reflection.FieldInfo fi; public UnityEngine.Object orig; }
    static readonly List<FsmBak> fsmBak = new List<FsmBak>();

    static PlayMakerFSM FindFsm(Transform t, string fsmName)
    {
        if (t == null) return null;
        var fs = t.GetComponents<PlayMakerFSM>();
        for (int i = 0; i < fs.Length; i++) if (fs[i] != null && fs[i].FsmName == fsmName) return fs[i];
        return null;
    }

    static bool FsmSetSprite(PlayMakerFSM fsm, string stateName, int actionIdx, Sprite spr)
    {
        if (fsm == null || spr == null) return false;
        var states = fsm.FsmStates; if (states == null) return false;
        for (int i = 0; i < states.Length; i++)
        {
            var st = states[i];
            if (st == null || st.Name != stateName) continue;
            try { st.LoadActions(); } catch { }
            var acts = st.Actions;
            if (acts == null || actionIdx < 0 || actionIdx >= acts.Length) return false;
            var a = acts[actionIdx]; if (a == null) return false;
            var flds = a.GetType().GetFields();
            for (int k = 0; k < flds.Length; k++)
            {
                var fi = flds[k];
                if (fi.FieldType == typeof(Sprite))
                {
                    fsmBak.Add(new FsmBak { act = a, fi = fi, orig = fi.GetValue(a) as UnityEngine.Object });
                    fi.SetValue(a, spr); return true;
                }
                if (typeof(HutongGames.PlayMaker.FsmObject).IsAssignableFrom(fi.FieldType))
                {
                    var fo = fi.GetValue(a) as HutongGames.PlayMaker.FsmObject;
                    if (fo == null) continue;
                    if (!(fo.Value is Sprite)) continue;   // only a slot that ALREADY holds a Sprite —
                                                           // a null slot could be any object type
                    fsmBak.Add(new FsmBak { fo = fo, orig = fo.Value });
                    fo.Value = spr; return true;
                }
            }
            return false;
        }
        return false;
    }

    static void RestoreFsmSprites()
    {
        for (int i = 0; i < fsmBak.Count; i++)
        {
            var b = fsmBak[i];
            try
            {
                if (b.fo != null) b.fo.Value = b.orig;
                else if (b.act != null && b.fi != null) b.fi.SetValue(b.act, b.orig);
            }
            catch { }
        }
        fsmBak.Clear();
    }

    // sheet -> "ObjectName>FsmName>StateName>ActionIndex" (object searched under the Inv root)
    static readonly Dictionary<string, string> FSM_TARGETS = new Dictionary<string, string>
    {
        { "fireball_1", "Spell Fireball>Check Active>Lv 1>0" },
        { "fireball_2", "Spell Fireball>Check Active>Lv 2>0" },
        { "quake_1",    "Spell Quake>Check Active>Lv 1>0" },
        { "quake_2",    "Spell Quake>Check Active>Lv 2>0" },
        { "scream_1",   "Spell Scream>Check Active>Lv 1>0" },
        { "scream_2",   "Spell Scream>Check Active>Lv 2>0" },
        { "cloak_2",    "Equipment>Build Equipment List>Dash>16" },
        { "map",        "Equipment>Build Equipment List>Map>1" },
        { "quill",      "Equipment>Build Equipment List>Quill>1" },
        { "mapquill",   "Equipment>Build Equipment List>Map and Quill>1" },
    };
    static readonly HashSet<string> fsmDone = new HashSet<string>();

    // Charm glass/royal variants (fix 179): CustomKnight writes the SAME state+index on TWO FSMs —
    // "charm_show_if_collected" on the GameObject named after the charm number (literally "23"…"36",
    // under hudCamera) and "Update Sprite" on "Detail Sprite". Five of them additionally land on
    // CharmDisplay fields. All names/states verified against _GameCameras.prefab + CharmDisplay.cs.
    // sheet -> "GOname>StateName>ActionIndex>CharmDisplayField(optional)"
    static readonly Dictionary<string, string> CHARM_FSM = new Dictionary<string, string>
    {
        { "charm_23_broken", "23>Glass HP>2>brokenGlassHP" },
        { "charm_24_broken", "24>Glass Geo>2>brokenGlassGeo" },
        { "charm_25_broken", "25>Glass Attack>2>brokenGlassAttack" },
        { "charm_36_left",   "36>R Queen>0>" },
        { "charm_36_right",  "36>R King>0>" },
        { "charm_36_full",   "36>R Final>0>whiteCharm" },
        { "charm_36_black",  "36>R Shade>0>blackCharm" },
        { "charm_0",         "36>Check>7>" },
    };
    static readonly HashSet<string> charmFsmDone = new HashSet<string>();

    static void CharmFsmPass()
    {
        if (charmFsmDone.Count >= CHARM_FSM.Count) return;
        try
        {
            var gc = GameCameras.instance;
            if (gc == null || gc.hudCamera == null) return;
            var hudRoot = gc.hudCamera.transform;
            var detail = FindChildDeep(hudRoot, "Detail Sprite");
            var updFsm = detail != null ? FindFsm(detail, "Update Sprite") : null;
            foreach (var kv in CHARM_FSM)
            {
                if (charmFsmDone.Contains(kv.Key)) continue;
                Sheet sh; if (!want.TryGetValue(kv.Key, out sh) || sh.tex == null) continue;
                var parts = kv.Value.Split('>'); if (parts.Length < 3) continue;
                int idx; if (!int.TryParse(parts[2], out idx)) continue;
                var go = FindChildDeep(hudRoot, parts[0]); if (go == null) continue;
                var fsm = FindFsm(go, "charm_show_if_collected"); if (fsm == null) continue;
                var spr = SheetSprite(sh, null);
                bool ok = FsmSetSprite(fsm, parts[1], idx, spr);
                if (ok && updFsm != null) FsmSetSprite(updFsm, parts[1], idx, spr);   // CK mirrors both
                if (ok && parts.Length > 3 && parts[3].Length > 0)
                {
                    try
                    {
                        var cd = UnityEngine.Object.FindObjectOfType<CharmDisplay>();
                        if (cd != null)
                        {
                            var fi = cd.GetType().GetField(parts[3]);
                            if (fi != null && fi.FieldType == typeof(Sprite))
                            {
                                invBak.Add(new SprBak { comp = cd, fi = fi, orig = fi.GetValue(cd) as Sprite });
                                fi.SetValue(cd, spr);
                            }
                        }
                    }
                    catch { }
                }
                if (ok) { charmFsmDone.Add(kv.Key); Debug.Log($"HKMODS charm fsm '{kv.Key}' -> {parts[0]}/{parts[1]}[{idx}]"); }
            }
        }
        catch (Exception e) { Debug.Log("HKMODS charm fsm pass err: " + e.Message); }
    }

    static void FsmSheetPass(Transform invT)
    {
        if (fsmDone.Count >= FSM_TARGETS.Count) return;
        foreach (var kv in FSM_TARGETS)
        {
            if (fsmDone.Contains(kv.Key)) continue;
            Sheet sh; if (!want.TryGetValue(kv.Key, out sh) || sh.tex == null) continue;
            var parts = kv.Value.Split('>'); if (parts.Length != 4) continue;
            int idx; if (!int.TryParse(parts[3], out idx)) continue;
            var t = FindChildDeep(invT, parts[0]); if (t == null) continue;
            var fsm = FindFsm(t, parts[1]); if (fsm == null) continue;
            if (FsmSetSprite(fsm, parts[2], idx, SheetSprite(sh, null)))
            {
                fsmDone.Add(kv.Key);
                Debug.Log($"HKMODS fsm sheet '{kv.Key}' -> {parts[0]}/{parts[1]}/{parts[2]}[{idx}]");
            }
        }
    }

    // ---- Inventory family (fix 177) --------------------------------------------------------------
    // CustomKnight's Inventory/*.png sheets. Every object name and component field below was
    // verified present in the decomp (_GameCameras.prefab / InvNailSprite / InvVesselFragments /
    // InvItemDisplay) before wiring — no guessed targets.
    // Value form: "ObjectName" (replace SpriteRenderer.sprite) or "ObjectName|fieldName"
    // (assign a public Sprite field on any component of that object).
    static readonly Dictionary<string, string> INV_TARGETS = new Dictionary<string, string>
    {
        // --- equipment (plain sprite swaps) ---
        { "claw", "Mantis Claw" },            { "crheart", "Super Dash" },
        { "djump", "Double Jump" },           { "lantern", "Lantern" },
        { "tear", "Acid Armour" },            { "ore", "Ore" },
        { "slykey", "Store Key" },            { "elegentkey", "White Key" },
        { "citykey", "City Key" },            { "lovekey", "Love Key" },
        { "simplekey", "Simple Key" },        { "trampass", "Tram Pass" },
        { "brand", "Kings Brand" },           { "rancidegg", "Rancid Egg" },
        { "wjournal", "Trinket1" },           { "hseal", "Trinket2" },
        { "idol", "Trinket3" },               { "blackegg", "Trinket4" },
        { "cloak_1", "Dash Cloak" },
        // --- inv items ---
        { "dslash", "Art Uppercut" },         { "cslash", "Art Cyclone" },
        { "gslash", "Art Dash" },             { "geo", "Geo" },
        { "focus", "Spell Focus" },           { "artbg", "Art Backboard" },
        { "relicbg", "trinket_backboard" },
        // --- typed component fields ---
        { "nail_1", "Nail|level1" },          { "nail_2", "Nail|level2" },
        { "nail_3", "Nail|level3" },          { "nail_4", "Nail|level4" },
        { "nail_5", "Nail|level5" },
        { "vessel_0", "Soul Orb|backboardSprite" },   { "vessel_1", "Soul Orb|singlePieceSprite" },
        { "vessel_2", "Soul Orb|doublePieceSprite" }, { "vessel_3", "Soul Orb|fullSprite" },
        { "dreamnail_0", "Dream Nail|inactiveSprite" }, { "dreamnail_1", "Dream Nail|activeSprite" },
        { "dreamgate", "Dream Gate|activeSprite" },
        { "flower_0", "Xun Flower|inactiveSprite" },  { "flower_1", "Xun Flower|activeSprite" },
        { "godfinder_0", "Godfinder|normalSprite" },  { "godfinder_1", "Godfinder|newBossSprite" },
        { "godfinder_2", "Godfinder|allBossesSprite" },
        { "heart_0", "Heart Pieces" },        { "heart_1", "Pieces 1" },
        { "heart_2", "Pieces 2" },            { "heart_3", "Pieces 3" },
        { "heart_4", "Pieces 4" },
    };
    // sheet -> CharmIconList field (the charm variants that aren't in spriteList)
    static readonly Dictionary<string, string> CHARM_FIELDS = new Dictionary<string, string>
    {
        { "charm_23_unbreakable", "unbreakableHeart" },
        { "charm_24_unbreakable", "unbreakableGreed" },
        { "charm_25_unbreakable", "unbreakableStrength" },
        { "charm_40_1", "grimmchildLevel1" }, { "charm_40_2", "grimmchildLevel2" },
        { "charm_40_3", "grimmchildLevel3" }, { "charm_40_4", "grimmchildLevel4" },
        { "charm_40_5", "nymmCharm" },
    };

    class SprBak { public SpriteRenderer sr; public object comp; public System.Reflection.FieldInfo fi; public Sprite orig; }
    static readonly List<SprBak> invBak = new List<SprBak>();
    static readonly HashSet<string> invDone = new HashSet<string>();
    static int invScanT;

    // NOTE: Own() is HKDualScreen's helper — HKMods tracks its own generated sprites so skin-off
    // can destroy them (build v176 failed on exactly this: CS0103 'Own' in HKMods).
    static readonly List<Sprite> ownedSprites = new List<Sprite>();
    static Sprite OwnSpr(Sprite sp) { if (sp != null) ownedSprites.Add(sp); return sp; }

    static Sprite SheetSprite(Sheet sh, Sprite likeThis)
    {
        float ppu = likeThis != null ? likeThis.pixelsPerUnit : 100f;
        return OwnSpr(Sprite.Create(sh.tex, new Rect(0, 0, sh.tex.width, sh.tex.height), new Vector2(0.5f, 0.5f), ppu));
    }

    static void InventoryPass()
    {
        if (invDone.Count >= INV_TARGETS.Count && fsmDone.Count >= FSM_TARGETS.Count
            && charmFsmDone.Count >= CHARM_FSM.Count) return;
        if (invScanT++ % 60 != 0) return;
        try
        {
            var gc = GameCameras.instance; if (gc == null) return;
            var invT = FindChildDeep(gc.transform.root, "Inv"); if (invT == null) return;
            int n = 0;
            foreach (var kv in INV_TARGETS)
            {
                if (invDone.Contains(kv.Key)) continue;
                Sheet sh; if (!want.TryGetValue(kv.Key, out sh) || sh.tex == null) continue;
                string obj = kv.Value, fld = null;
                int bar = obj.IndexOf('|');
                if (bar > 0) { fld = obj.Substring(bar + 1); obj = obj.Substring(0, bar); }
                var t = FindChildDeep(invT, obj); if (t == null) continue;
                if (fld == null)
                {
                    var sr = t.GetComponent<SpriteRenderer>(); if (sr == null) continue;
                    invBak.Add(new SprBak { sr = sr, orig = sr.sprite });
                    sr.sprite = SheetSprite(sh, sr.sprite);
                }
                else
                {
                    bool set = false;
                    var comps = t.GetComponents<Component>();
                    for (int i = 0; i < comps.Length && !set; i++)
                    {
                        if (comps[i] == null) continue;
                        var fi = comps[i].GetType().GetField(fld);
                        if (fi == null || fi.FieldType != typeof(Sprite)) continue;
                        var cur = fi.GetValue(comps[i]) as Sprite;
                        invBak.Add(new SprBak { comp = comps[i], fi = fi, orig = cur });
                        fi.SetValue(comps[i], SheetSprite(sh, cur));
                        set = true;
                    }
                    if (!set) continue;
                }
                invDone.Add(kv.Key); n++;
            }
            FsmSheetPass(invT);   // fix(178): PlayMaker-action sheets share the Inv root lookup
            CharmFsmPass();       // fix(179): charm glass/royal variants (two FSMs + CharmDisplay)
            if (n > 0) Debug.Log($"HKMODS inventory -> {n} sheet(s) applied ({invDone.Count}/{INV_TARGETS.Count} wired)");
        }
        catch (Exception e) { Debug.Log("HKMODS inventory pass err: " + e.Message); }
    }

    static void RestoreInventory()
    {
        for (int i = 0; i < invBak.Count; i++)
        {
            var b = invBak[i];
            try
            {
                if (b.sr != null) b.sr.sprite = b.orig;
                else if (b.comp != null && b.fi != null) b.fi.SetValue(b.comp, b.orig);
            }
            catch { }
        }
        invBak.Clear(); invDone.Clear();
        RestoreFsmSprites(); fsmDone.Clear(); charmFsmDone.Clear();
        for (int i = 0; i < ownedSprites.Count; i++) { try { if (ownedSprites[i] != null) UnityEngine.Object.Destroy(ownedSprites[i]); } catch { } }
        ownedSprites.Clear();
    }

    // Charms/Charm_N.png -> CharmIconList.Instance.spriteList[N] (CustomKnight's charm mechanism).
    static Sprite[] charmOrig; static int charmDone;
    static void CharmIconPass()
    {
        if (charmDone == 2) return;
        try
        {
            var cil = CharmIconList.Instance; if (cil == null || cil.spriteList == null) return;
            if (charmOrig == null) charmOrig = (Sprite[])cil.spriteList.Clone();
            int n = 0;
            for (int i = 0; i < cil.spriteList.Length; i++)
            {
                Sheet sh;
                // NOTE: the sheet scan is recursive but keys by FILE NAME only, so CK's
                // "Charms/Charm_7.png" lands in `want` as "charm_7" (no folder prefix).
                if (!want.TryGetValue("charm_" + i, out sh) || sh.tex == null) continue;
                var baseSpr = charmOrig[i] != null ? charmOrig[i] : cil.spriteList[i];
                float ppu = baseSpr != null ? baseSpr.pixelsPerUnit : 100f;
                cil.spriteList[i] = OwnSpr(Sprite.Create(sh.tex, new Rect(0, 0, sh.tex.width, sh.tex.height), new Vector2(0.5f, 0.5f), ppu));
                n++;
            }
            // variants that live on named CharmIconList fields, not in spriteList
            foreach (var kv in CHARM_FIELDS)
            {
                Sheet sh; if (!want.TryGetValue(kv.Key, out sh) || sh.tex == null) continue;
                var fi = cil.GetType().GetField(kv.Value);
                if (fi == null || fi.FieldType != typeof(Sprite)) continue;
                var cur = fi.GetValue(cil) as Sprite;
                invBak.Add(new SprBak { comp = cil, fi = fi, orig = cur });
                fi.SetValue(cil, SheetSprite(sh, cur));
                n++;
            }
            charmDone = 2;
            if (n > 0) Debug.Log($"HKMODS charm icons -> {n} replaced");
        }
        catch (Exception e) { Debug.Log("HKMODS charm icon pass err: " + e.Message); }
    }

    static void HudObjectPass(bool debugLog)
    {
        Sheet orb = null, liq = null;
        bool wantOrb = want.TryGetValue("orbfull", out orb) && orb.tex != null;
        bool wantLiq = want.TryGetValue("liquid", out liq) && liq.tex != null;
        if (!wantOrb && !wantLiq) return;
        if (hudScanT++ % 60 != 0 && orbFullSR == null) return;   // cheap retry until the HUD exists
        try
        {
            var gc = GameCameras.instance; if (gc == null || gc.hudCanvas == null) return;
            var root = gc.hudCanvas.transform;
            if (wantOrb)
            {
                if (orbFullSR == null)
                {
                    var t = FindChildDeep(root, "Orb Full");
                    if (t != null) { orbFullSR = t.GetComponent<SpriteRenderer>(); if (orbFullSR != null) orbFullOrig = orbFullSR.sprite; }
                }
                if (orbFullSR != null && orbFullOrig != null && !ReferenceEquals(orbFullSR.sprite, orbSkinSprite))
                {
                    if (orbSkinSprite == null)
                        orbSkinSprite = Sprite.Create(orb.tex, new Rect(0, 0, orb.tex.width, orb.tex.height),
                                                      new Vector2(0.5f, 0.5f), orbFullOrig.pixelsPerUnit);
                    orbFullSR.sprite = orbSkinSprite;
                    if (pulseGO == null) { var pt = FindChildDeep(root, "Pulse Sprite"); if (pt != null) pulseGO = pt.gameObject; }
                    if (pulseGO != null && pulseGO.activeSelf) pulseGO.SetActive(false);
                    Debug.Log("HKMODS orbfull -> 'Orb Full' sprite");
                }
            }
            if (wantLiq)
            {
                var lt = FindChildDeep(root, "Liquid");
                if (lt != null)
                {
                    var lr = lt.GetComponent<Renderer>();
                    if (lr != null && lr.material != null && !ReferenceEquals(lr.material.mainTexture, liq.tex))
                    {
                        if (!origLiquid.ContainsKey(lr.material)) origLiquid[lr.material] = lr.material.mainTexture;
                        lr.material.mainTexture = liq.tex;
                        Debug.Log("HKMODS liquid -> 'Liquid' material");
                    }
                }
            }
        }
        catch (Exception e) { Debug.Log("HKMODS hud object pass err: " + e.Message); }
    }

    static void RestoreHudObjects()
    {
        try { if (orbFullSR != null && orbFullOrig != null) orbFullSR.sprite = orbFullOrig; } catch { }
        try { if (pulseGO != null && !pulseGO.activeSelf) pulseGO.SetActive(true); } catch { }
        foreach (var kv in origLiquid) { try { if (kv.Key != null) kv.Key.mainTexture = kv.Value; } catch { } }
        origLiquid.Clear();
        foreach (var kv in origObj) { try { if (kv.Key != null) kv.Key.mainTexture = kv.Value; } catch { } }
        origObj.Clear(); objDone.Clear();
        try
        {
            var cil = CharmIconList.Instance;
            if (cil != null && charmOrig != null && cil.spriteList != null && cil.spriteList.Length == charmOrig.Length)
                for (int i = 0; i < charmOrig.Length; i++) cil.spriteList[i] = charmOrig[i];
        }
        catch { }
        RestoreInventory();
        charmOrig = null; charmDone = 0;
        orbFullSR = null; orbFullOrig = null; pulseGO = null;
        hudRepaired.Clear();   // fix(1.0.0/B11): was never cleared — grew fake-null keys per toggle
        if (orbSkinSprite != null) { try { UnityEngine.Object.Destroy(orbSkinSprite); } catch { } orbSkinSprite = null; }
    }

    static void RepairHudSheet(tk2dSpriteCollectionData c, Texture2D skin)
    {
        if (c == null || skin == null || c.spriteDefinitions == null || hudRepaired.Contains(skin)) return;
        hudRepaired.Add(skin);
        Texture2D vanRead = null;
        try
        {
            // the vanilla atlas: whatever the collection material shows pre-swap (or its saved original)
            Material m0 = c.material;
            if (m0 == null && c.materials != null && c.materials.Length > 0) m0 = c.materials[0];
            Texture vt = null;
            if (m0 != null) { Texture o; vt = orig.TryGetValue(m0, out o) ? o : m0.mainTexture; }
            var van = vt as Texture2D;
            if (van == null || ReferenceEquals(van, skin)) return;
            vanRead = GpuReadableCopy(van);

            var defs = c.spriteDefinitions;
            int nBlank = 0, nOutlier = 0, nSkinSrc = 0;
            var blankRects = new Dictionary<string, float[]>();
            var rects = new Dictionary<string, float[]>();     // def name -> uv rect
            var filled = new HashSet<string>();                // blank-filled (vanilla art now) — skip in family pass
            for (int i = 0; i < defs.Length; i++)
            {
                var d = defs[i];
                if (d == null || string.IsNullOrEmpty(d.name) || d.uvs == null || d.uvs.Length < 3) continue;
                float u0 = 1, v0 = 1, u1 = 0, v1 = 0;
                for (int k = 0; k < d.uvs.Length; k++)
                {
                    var u = d.uvs[k];
                    if (u.x < u0) u0 = u.x; if (u.x > u1) u1 = u.x;
                    if (u.y < v0) v0 = u.y; if (u.y > v1) v1 = u.y;
                }
                if (rects.ContainsKey(d.name)) continue;
                rects[d.name] = new[] { u0, v0, u1, v1 };
                // blank test on the skin sheet: MEAN alpha (a couple of stray pixels still count
                // as blank — idle_v020001 has a few, max-based tests miss it; thinnest real art is
                // mean ~0.24, so 0.01 is a wide margin)
                float sumA = 0f;
                for (int gy = 0; gy < 8; gy++)
                    for (int gx = 0; gx < 8; gx++)
                        sumA += skin.GetPixelBilinear(u0 + (u1 - u0) * (gx + 0.5f) / 8f, v0 + (v1 - v0) * (gy + 0.5f) / 8f).a;
                if (sumA / 64f < 0.01f) { blankRects[d.name] = rects[d.name]; }
            }

            // fix(171): resolve the blanks. The CK sheet DOES carry standard-mask art [user: "skins
            // is had standard mask, it had red color ... when healing focus it blips the correct red
            // one"] — HUD Anim clip data proves why the blip: clip "Health Idle" plays idle_v02*
            // (blank in CK) while clip "Health Appear" plays appear_v02* (PAINTED red) on the SAME
            // mask object, so the red art flashes during the appear and then settles onto a blank.
            // So: a blank family with a painted SIBLING FAMILY on the same object borrows the
            // sibling's LAST frame (the settled look). Everything else falls back to vanilla art.
            foreach (var kv in blankRects)
            {
                var r = kv.Value;
                string srcFam;
                string fam = kv.Key.Length > 4 ? kv.Key.Substring(0, kv.Key.Length - 4) : kv.Key;
                if (FAMILY_SUB.TryGetValue(fam, out srcFam))
                {
                    string bestName = null; int bestIdx = -1;
                    foreach (var n2 in rects.Keys)
                    {
                        if (n2.Length <= 4 || blankRects.ContainsKey(n2)) continue;
                        if (n2.Substring(0, n2.Length - 4) != srcFam) continue;
                        int idx; if (!int.TryParse(n2.Substring(n2.Length - 4), out idx)) continue;
                        if (idx > bestIdx) { bestIdx = idx; bestName = n2; }
                    }
                    if (bestName != null)
                    {
                        var sr = rects[bestName];
                        // fix(172): FIT BY CONTENT, not by rect [user: "red mask far smaller than the
                        // broken mask"]. The CK bomb fills only ~45%x49% of appear_v020004's rect while
                        // the vanilla mask fills ~99%x95% of idle's, so a rect-to-rect stretch rendered
                        // it ~58% too small. Map the skin art's alpha bbox onto the VANILLA art's alpha
                        // bbox in the destination rect, preserving aspect.
                        CopyRectFitted(skin, r, vanRead, skin, sr);
                        filled.Add(kv.Key); nSkinSrc++;
                        continue;
                    }
                }
                CopyRect(skin, r[0], r[1], r[2], r[3], vanRead, r[0], r[1], r[2], r[3]);
                filled.Add(kv.Key); nBlank++;
            }

            // coin-family outlier pass ONLY (sim on the real sheet: a general family pass
            // false-positives on legitimately-varying anims, while the pearl-vs-crystal case needs
            // a 0.55 cutoff). The HUD_coin_v02 frames are the geo counter's icon — the one family
            // where a drifted frame sits statically on screen.
            {
                var l = new List<string>();
                foreach (var name in rects.Keys)
                    if (name.StartsWith("HUD_coin_v02") && !filled.Contains(name)) l.Add(name);
                if (l.Count >= 3)
                {
                    var sigs = new Dictionary<string, float[]>();
                    foreach (var n in l) { var r = rects[n]; sigs[n] = RectSig(skin, r[0], r[1], r[2], r[3], 12); }
                    string med = null; float medScore = -2f;
                    foreach (var n in l)
                    {
                        float sum = 0;
                        foreach (var o in l) if (o != n) sum += SigCorr(sigs[n], sigs[o]);
                        float mean = sum / (l.Count - 1);
                        if (mean > medScore) { medScore = mean; med = n; }
                    }
                    if (med != null && medScore >= 0.4f)
                    {
                        var mr = rects[med];
                        foreach (var n in l)
                        {
                            if (n == med || SigCorr(sigs[n], sigs[med]) >= 0.55f) continue;
                            var r = rects[n];
                            CopyRect(skin, r[0], r[1], r[2], r[3], skin, mr[0], mr[1], mr[2], mr[3]);
                            nOutlier++;
                        }
                    }
                }
            }
            if (nBlank + nOutlier + nSkinSrc > 0) { skin.Apply(false); Debug.Log($"HKMODS hud sheet repair: {nSkinSrc} blank->skin-sibling, {nBlank} blank->vanilla, {nOutlier} outlier->medoid"); }
        }
        catch (Exception e) { Debug.Log("HKMODS hud repair err: " + e.Message); }
        finally { if (vanRead != null) UnityEngine.Object.Destroy(vanRead); }
    }

    static int SwapOne(Material m, Texture2D tex)
    {
        if (ReferenceEquals(m.mainTexture, tex)) return 0;
        if (!orig.ContainsKey(m)) orig[m] = m.mainTexture;   // remember the original once
        m.mainTexture = tex;
        return 1;
    }

    static void RestoreAllAtlases()
    {
        foreach (var kv in atlasOrig)
        {
            try { if (kv.Key != null && kv.Value.copy != null) Graphics.ConvertTexture(kv.Value.copy, kv.Key); } catch { }
            try { if (kv.Value.copy != null) UnityEngine.Object.Destroy(kv.Value.copy); } catch { }
        }
        atlasOrig.Clear(); atlasDone.Clear(); atlasSettled = false; atlasQuiet = 0;
    }

    static void RestoreAll()
    {
        RestoreAllAtlases();
        RestoreHudObjects();
        foreach (var kv in orig)
        {
            var m = kv.Key;
            if (m == null) continue;
            try { m.mainTexture = kv.Value; } catch { }
        }
        orig.Clear();
    }

    // ---- built-in self-test skin ----------------------------------------------------------------
    // Bakes the LIVE Knight sheet (works on compressed textures via a RenderTexture blit), rotates
    // its color channels (unmistakable), installs it as mod "_selftest" and enables it — proving the
    // full import->apply pipeline on any device with zero downloads. Needs a game session (the
    // Knight collection loads with the hero). Trigger: debug=1 + bump modsSelfTestN in the config.
    public static void GenerateSelfTestSkin()
    {
        try
        {
            var cols = Resources.FindObjectsOfTypeAll<tk2dSpriteCollectionData>();
            tk2dSpriteCollectionData knight = null;
            for (int i = 0; i < cols.Length; i++)
                if (cols[i] != null && string.Equals(cols[i].spriteCollectionName, "Knight", StringComparison.OrdinalIgnoreCase)) { knight = cols[i]; break; }
            Texture src = null;
            if (knight != null)
            {
                if (knight.materials != null && knight.materials.Length > 0 && knight.materials[0] != null) src = knight.materials[0].mainTexture;
                if (src == null && knight.material != null) src = knight.material.mainTexture;
            }
            if (src == null)
            {
                // name the collections that ARE loaded, so a naming mismatch is diagnosable from logcat
                var names = new List<string>();
                for (int i = 0; i < cols.Length && names.Count < 24; i++)
                    if (cols[i] != null && !string.IsNullOrEmpty(cols[i].spriteCollectionName) && !names.Contains(cols[i].spriteCollectionName)) names.Add(cols[i].spriteCollectionName);
                Debug.Log($"HKMODS selftest: Knight collection/texture not loaded (start a game session first). Loaded collections: [{string.Join(", ", names.ToArray())}]");
                return;
            }

            // GPU blit -> readable RGBA32 (identical technique to the logo bake)
            var rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32);
            var prev = RenderTexture.active;
            Graphics.Blit(src, rt);
            RenderTexture.active = rt;
            var tex = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false);
            tex.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0); tex.Apply(false);
            RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);

            var px = tex.GetPixels32();
            for (int i = 0; i < px.Length; i++) { var p = px[i]; px[i] = new Color32(p.g, p.b, p.r, p.a); }   // channel rotation: dramatic, alpha untouched
            tex.SetPixels32(px); tex.Apply(false);

            string dir = Path.Combine(ModsRoot, "_selftest");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "Knight.png"), tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
            RegisterImported("_selftest", "Self-test skin (recolored Knight)");
            Debug.Log($"HKMODS selftest skin generated from '{src.name}' {src.width}x{src.height} -> mods/_selftest/Knight.png (enabled)");
        }
        catch (Exception e) { Debug.Log($"HKMODS selftest err {e.GetType().Name}: {e.Message}"); }
    }

    // ---- import flow (driven from HKBoot's Mods page; HKProvision owns the SAF plumbing) --------
    public static void ImportFolder(HKBoot ui) { ui.StartCoroutine(ImportFlow(ui)); }

    static IEnumerator ImportFlow(HKBoot ui)
    {
        if (!HKProvision.Ready()) { ui.OnFailed("Android picker unavailable."); yield break; }
        var picker = HKProvision.Picker; var activity = HKProvision.Activity;
        string res = Path.Combine(Application.persistentDataPath, HKProvision.PICK_FOLDER_RESULT);
        try { File.Delete(res); } catch { }
        try { picker.CallStatic("pick", activity, Application.persistentDataPath); }
        catch (Exception e) { ui.OnFailed("Could not open the folder picker: " + e.Message); yield break; }
        ui.OnPicking("Pick the mod / skin folder (the one with the PNGs)…");
        string uri = null;
        yield return HKProvision.WaitForPick(res, r => uri = r);
        if (uri == null) { ui.OnFailed("The folder picker timed out."); yield break; }
        if (uri.Length == 0) { ui.OnCancelled(); yield break; }

        string index = "";
        try { index = picker.CallStatic<string>("indexTree", activity, uri); }
        catch (Exception e) { ui.OnFailed("Could not read that folder: " + e.Message); yield break; }
        var lines = index.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);

        // keep PNG sheets (+ small info files); size-capped so a mispicked game folder can't flood us
        var files = new List<string[]>();   // relpath, size, docId
        long total = 0; int pngs = 0;
        foreach (var ln in lines)
        {
            var p = ln.Split('\t');
            if (p.Length < 3) continue;
            string rel = p[0]; long sz; long.TryParse(p[1], out sz);
            string ext = Path.GetExtension(rel).ToLowerInvariant();
            bool isPng = ext == ".png";
            bool isInfo = ext == ".json" || ext == ".txt" || ext == ".ini";
            if (!isPng && !isInfo) continue;
            if (sz <= 0 || sz > 96L * 1024 * 1024) continue;
            files.Add(p); total += sz; if (isPng) pngs++;
        }
        if (pngs == 0) { ui.OnFailed("No PNG sheets in that folder.\n\nA skin/mod folder contains PNGs named after sprite sheets (Knight.png, Sprint.png, …)."); yield break; }
        if (total > 768L * 1024 * 1024) { ui.OnFailed($"That folder holds {total / 1048576} MB of sheets — too big to be a skin. Pick the mod's own folder."); yield break; }

        // mod id from the picked folder's name (last path segment of the tree docId)
        string id = "mod";
        try
        {
            using (var uriCls = new AndroidJavaClass("android.net.Uri"))
            using (var u = uriCls.CallStatic<AndroidJavaObject>("parse", uri))
            using (var dc = new AndroidJavaClass("android.provider.DocumentsContract"))
            {
                string docId = dc.CallStatic<string>("getTreeDocumentId", u);
                int cut = Mathf.Max(docId.LastIndexOf('/'), docId.LastIndexOf(':'));
                id = cut >= 0 && cut < docId.Length - 1 ? docId.Substring(cut + 1) : docId;
            }
        }
        catch { }
        foreach (var ch in Path.GetInvalidFileNameChars()) id = id.Replace(ch, '_');
        if (string.IsNullOrEmpty(id)) id = "mod-" + DateTime.Now.ToString("HHmmss");
        string destRoot = Path.Combine(ModsRoot, id);

        int done = 0;
        foreach (var p in files)
        {
            string rel = p[0], docId = p[2];
            string dest = Path.Combine(destRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            string childUri;
            try
            {
                using (var uriCls = new AndroidJavaClass("android.net.Uri"))
                using (var u = uriCls.CallStatic<AndroidJavaObject>("parse", uri))
                using (var dc = new AndroidJavaClass("android.provider.DocumentsContract"))
                using (var cu = dc.CallStatic<AndroidJavaObject>("buildDocumentUriUsingTree", u, docId))
                    childUri = cu.Call<string>("toString");
            }
            catch (Exception e) { ui.OnFailed("Could not address '" + rel + "': " + e.Message); yield break; }
            try { picker.CallStatic("installFile", activity, childUri, dest); }
            catch (Exception e) { ui.OnFailed("Copy failed to start: " + e.Message); yield break; }
            while (true)
            {
                bool fin = false;
                try { fin = picker.CallStatic<bool>("isCopyFinished"); } catch { }
                ui.OnProgress($"Importing '{id}'… {done + 1}/{files.Count}  ({rel})", files.Count > 0 ? (float)done / files.Count : 0f);
                if (fin) break;
                yield return new WaitForSecondsRealtime(0.1f);
            }
            string cerr = "";
            try { cerr = picker.CallStatic<string>("getCopyError"); } catch { }
            if (!string.IsNullOrEmpty(cerr) && cerr != "null") { ui.OnFailed($"Import failed on '{rel}': {cerr}"); yield break; }
            done++;
        }
        RegisterImported(id, id);
        Debug.Log($"HKMODS imported '{id}': {done} files, {total / 1024} KB");
        ui.OnDone($"Mod '{id}' imported ({pngs} sheets) and enabled.");
    }
}
