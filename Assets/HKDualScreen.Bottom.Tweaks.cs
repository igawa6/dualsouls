using System;
using System.Collections.Generic;
using UnityEngine;

// [B8] BOTTOM SCREEN — Tweaks surface: the GEAR icon stacked above the fps readout (tapping either
// opens it) and the Tweaks PANE inside the context box. Pane layout [user, v0.1.159]: LEFT 65% =
// grouped, scrollable list (headers + ALL-CAPS rows, value right-aligned, no checkboxes), RIGHT 35%
// = explanation panel for the selected row; save-state slots 1..4 are individual rows whose
// SAVE/LOAD buttons live in the detail panel with a tap-again confirmation. Gated end-to-end on
// HKTweaks.MenuVisible (hub checkbox, default OFF).
public partial class HKDualScreen
{
    bool tweaksOpen;                       // gear toggles; a tab tap closes (handled in PollTouch)
    Transform gearT; SpriteRenderer gearSR; Texture2D gearTex;   // procedural cog, frameRoot child
    Vector3 hudGearAnchor; float hudGearH; bool hudGearOk;       // fps-text anchor (center.x, row y), set by PositionHudStrip (B3)
    Bounds hudFpsB;                                              // fps text rendered bounds — tapping the readout also opens the pane
    GameObject tweaksRoot;                 // pane root, child of compRoot at its own far anchor
    readonly List<(Component tmp, Renderer r, int id)> tweakRows = new List<(Component, Renderer, int)>();
    readonly List<(Component tmp, Renderer r, int id)> twValRows = new List<(Component, Renderer, int)>();
    readonly List<(Component tmp, Renderer r, int id)> twHdrRows = new List<(Component, Renderer, int)>();
    readonly Dictionary<int, float> twValX = new Dictionary<int, float>();   // measured local-x per value label
    Component twDetTitle, twDetBody;       // right-section TMPs
    Component twActSaveT, twActLoadT, twActDelT; Renderer twActSaveR, twActLoadR, twActDelR;   // state-slot action buttons (detail panel)
    int twArm; float twArmUntil;           // confirmation: 0 none | 1 save armed | 2 load armed | 3 delete armed
    float tweaksRefreshAt;
    int twSel = 0;                         // selected row id (default MASTER); tap again = act
    float twScroll;                        // left-list scroll offset, world units (0 = top)
    float twDragLastY; bool twDragValid; int twLastClean; bool twCleanInit;
    static readonly Vector3 TWEAKS_ANCHOR = new Vector3(0f, -200000f, 0f);   // local offset from compRoot

    // Pane geometry: cam ortho 7.2, half-width 8.27. LEFT section 65% -> boundary at +2.48 [user].
    const float TW_TOP = 3.0f, TW_BOT = -4.4f, TW_STEP = 1.12f, TW_LX = -7.8f;
    const float TW_VAL_RIGHT = 2.1f;       // value column right edge (world, rel. tweaksRoot)
    const float TW_DETX = 2.85f;           // right section left edge

    // Row ids (persisted selections/settings key off these — keep stable).
    const int TW_MASTER = 0, TW_SKINS = 2, TW_CHARMCOST = 3, TW_UNLCHARMS = 4,
              TW_NAIL = 5, TW_RUN = 6, TW_AUTOMAP = 7, TW_COMPASS = 8, TW_MAGNET = 9,
              TW_JOURNAL = 10, TW_KEEPGEO = 11, TW_ONEHIT = 12, TW_DMGCAP = 13, TW_GEOMUL = 14,
              TW_CHARMSANY = 15, TW_SLOT1 = 19, TW_SLOT2 = 20, TW_SLOT3 = 21, TW_SLOT4 = 22,
              TW_DMGRECV = 25, TW_BENCHTP = 26, TW_SOUL = 27, TW_RESET = 28,
              TW_HPBARS = 29, TW_DMGNUM = 30, TW_BOSSRETRY = 31, TW_RADAR = 32, TW_FASTTRANS = 33,
              TW_BLACKBG = 34;

    // Layout order: negative = group header [user: grouping]. Index = scroll position.
    static readonly int[] TW_ENTRIES = {
        -101, TW_MASTER, TW_SKINS, TW_BLACKBG, TW_RESET,
        -102, TW_RUN, TW_FASTTRANS, TW_AUTOMAP, TW_COMPASS, TW_BENCHTP, TW_RADAR,
        -103, TW_NAIL, TW_DMGRECV, TW_SOUL, TW_ONEHIT, TW_DMGCAP, TW_HPBARS, TW_DMGNUM, TW_BOSSRETRY,
        -104, TW_CHARMSANY, TW_CHARMCOST, TW_UNLCHARMS,
        -105, TW_MAGNET, TW_KEEPGEO, TW_JOURNAL, TW_GEOMUL,
        -106, TW_SLOT1, TW_SLOT2, TW_SLOT3, TW_SLOT4 };

    static string HeaderText(int id)
    {
        switch (id)
        {
            case -101: return "GENERAL";
            case -102: return "TRAVERSAL";
            case -103: return "COMBAT";
            case -104: return "CHARMS";
            case -105: return "GEO + JOURNAL";
            case -106: return "SAVE STATES";
            default: return "";
        }
    }

    // Map-area bool NAME for the current zone (HKTweaks auto-map uses it; same table as the
    // companion map's HasMapForCurrentZone, name-form).
    public static string MapBoolForCurrentZone()
    {
        try
        {
            var g = GameManager.instance; if (g == null) return null;
            switch (g.GetCurrentMapZone())
            {
                case "TOWN": case "KINGS_PASS": return "mapDirtmouth";
                case "CROSSROADS": case "SHAMAN_TEMPLE": return "mapCrossroads";
                case "GREEN_PATH": return "mapGreenpath";
                case "FOG_CANYON": case "MONOMON_ARCHIVE": return "mapFogCanyon";
                case "WASTES": case "QUEENS_STATION": return "mapFungalWastes";
                case "ROYAL_GARDENS": return "mapRoyalGardens";
                case "CITY": case "KINGS_STATION": case "SOUL_SOCIETY": case "LURIENS_TOWER": return "mapCity";
                case "WATERWAYS": case "GODSEEKER_WASTE": return "mapWaterways";
                case "MINES": return "mapMines";
                case "DEEPNEST": case "BEASTS_DEN": return "mapDeepnest";
                case "CLIFFS": return "mapCliffs";
                case "OUTSKIRTS": case "HIVE": case "COLOSSEUM": return "mapOutskirts";
                case "RESTING_GROUNDS": return "mapRestingGrounds";
                case "ABYSS": return "mapAbyss";
                default: return null;   // KINGS_PASS / dream world: no map area
            }
        }
        catch { return null; }
    }

    void EnsureGear()
    {
        if (gearT != null || frameRoot == null) return;
        gearTex = Own(MakeGearTex(48));
        var go = new GameObject("F_TweaksGear");
        go.transform.SetParent(frameRoot.transform, false);
        go.layer = ATTR_LAYER;
        gearSR = go.AddComponent<SpriteRenderer>();
        gearSR.sprite = Own(Sprite.Create(gearTex, new Rect(0, 0, 48, 48), new Vector2(0.5f, 0.5f), 100f));
        // BuildFrame sweeps all frameRoot renderers onto "Inventory"+20000 (frame chrome); widgets made
        // AFTER that sweep must claim the layer themselves or the chrome draws over them.
        gearSR.sortingLayerName = "Inventory"; gearSR.sortingOrder = 30060;
        gearT = go.transform;
    }

    Texture2D MakeGearTex(int n)
    {
        var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        var px = new Color32[n * n];
        float c = (n - 1) * 0.5f, rOut = n * 0.34f, rIn = n * 0.22f, rHole = n * 0.10f, tooth = n * 0.115f;
        Color32 white = new Color32(255, 255, 255, 235), clear = new Color32(0, 0, 0, 0);
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float dx = x - c, dy = y - c, d = Mathf.Sqrt(dx * dx + dy * dy);
                bool on = d <= rOut && d >= rHole;
                if (!on && d < rOut + tooth && d > rIn)
                {   // 8 teeth on the ring
                    float ang = Mathf.Atan2(dy, dx); float sect = Mathf.Repeat(ang / (Mathf.PI * 2f) * 8f, 1f);
                    if (sect < 0.30f) on = d <= rOut + tooth;
                }
                px[y * n + x] = on ? white : clear;
            }
        t.SetPixels32(px); t.Apply(false);
        return t;
    }

    // Called from PositionHudStrip (B3). Gear sits STACKED ABOVE the fps text, center-aligned with
    // it (user layout); tapping the fps text itself also opens the pane (GearTapN covers both).
    void PositionGear(float s, float asp, float yRow)
    {
        if (!HKTweaks.MenuVisible)
        {
            if (gearSR != null && gearSR.enabled) { gearSR.enabled = false; tweaksOpen = false; }
            return;
        }
        EnsureGear();
        if (gearT == null) return;
        if (!gearSR.enabled) gearSR.enabled = true;
        float h = 0.065f * s;   // TMP renderer bounds are rect-inflated (~4x glyph height) — size off s alone
        float sc = h / (48f / 100f);
        gearT.localScale = new Vector3(sc, sc, 1f);
        if (hudGearOk)
            gearT.position = new Vector3(hudGearAnchor.x, hudGearAnchor.y + 0.55f + h * 1.2f, 4f);  // fix(180): centred on the readout's STABLE centre, above it
        else
            gearT.localPosition = new Vector3(-0.985f * s * asp + h * 0.55f, yRow, 4f);
        gearSR.color = tweaksOpen ? Color.white : new Color(1f, 1f, 1f, 0.55f);
        CacheGearRects();
        if (cfg.debug == 1 && Time.frameCount % 90 == 0)
            Dbg($"HKTW gear en={gearSR.enabled} wp={gearT.position} sc={sc:F2} s={s:F2} anchOk={hudGearOk} anch={hudGearAnchor} vis={gearSR.isVisible} frw={frameRoot.transform.position}");
    }

    // ---- the pane -------------------------------------------------------------------------------
    void BuildTweaksPane()
    {
        if (tweaksRoot != null || compRoot == null) return;
        var invFsm = GameManager.instance != null ? GameManager.instance.inventoryFSM : null;
        if (invFsm == null) return;                       // gameplay only; retry next frame
        var src = FindDeep(invFsm.transform.root, "Pane Name");
        if (src == null) return;
        tweaksRoot = new GameObject("HKTweaksPane");
        tweaksRoot.transform.SetParent(compRoot, false);
        tweaksRoot.transform.localPosition = TWEAKS_ANCHOR;
        tweaksRoot.layer = ATTR_LAYER;
        tweakRows.Clear(); twValRows.Clear(); twHdrRows.Clear(); twValX.Clear();
        for (int i = 0; i < TW_ENTRIES.Length; i++)
        {
            int id = TW_ENTRIES[i];
            float y = TW_TOP - i * TW_STEP;
            if (id < 0)
                AddTweakLabel(src, HeaderText(id), id, new Vector3(TW_LX, y, 0f), 4.0f, false);
            else
            {
                AddTweakLabel(src, "", id, new Vector3(TW_LX, y, 0f), 5.2f, false);
                AddTweakValue(src, id, new Vector3(TW_VAL_RIGHT - 2.5f, y, 0f), 5.2f);
            }
        }
        // RIGHT: detail section — title, body, and the state-slot SAVE/LOAD buttons.
        twDetTitle = AddTweakLabel(src, "", -99, new Vector3(TW_DETX, 2.55f, 0f), 5.8f, false);
        // body TOP-anchored right under the title (the old midline anchor left a huge gap [user]);
        // TMP TopLeft = 257 — the block grows DOWNWARD from this position.
        twDetBody  = AddTweakLabel(src, "", -98, new Vector3(TW_DETX, 1.45f, 0f), 3.9f, false);   // one text line below the title [user]
        try { twDetBody?.GetType().GetProperty("alignment")?.SetValue(twDetBody, Enum.ToObject(twDetBody.GetType().GetProperty("alignment").PropertyType, 257), null); } catch { }
        twActSaveT = AddTweakLabel(src, "", -97, new Vector3(TW_DETX, -2.35f, 0f), 4.8f, false);
        twActLoadT = AddTweakLabel(src, "", -96, new Vector3(TW_DETX, -3.25f, 0f), 4.8f, false);
        twActDelT  = AddTweakLabel(src, "", -95, new Vector3(TW_DETX, -4.15f, 0f), 4.8f, false);
        twActSaveR = twActSaveT != null ? (twActSaveT as Component).GetComponent<Renderer>() : null;
        twActLoadR = twActLoadT != null ? (twActLoadT as Component).GetComponent<Renderer>() : null;
        twActDelR  = twActDelT != null ? (twActDelT as Component).GetComponent<Renderer>() : null;
        twScroll = 0f; twCleanInit = false; twArm = 0;
        RefreshTweaksPane(true);
        Dbg("HKDS tweaks pane built (grouped 65/35)");
    }

    Component AddTweakLabel(Transform src, string text, int id, Vector3 pos, float font, bool center)
    {
        var go = Instantiate(src.gameObject, tweaksRoot.transform);
        go.name = "TW_" + id;
        foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && !mb.GetType().Name.Contains("TextMeshPro")) mb.enabled = false;
        SetLayerRecursive(go.transform, ATTR_LAYER);
        go.SetActive(true);
        foreach (var r0 in go.GetComponentsInChildren<Renderer>(true)) { r0.gameObject.SetActive(true); r0.enabled = true; }
        Component tmp = null;
        foreach (var comp in go.GetComponentsInChildren<Component>(true))
        {
            if (comp == null || !comp.GetType().Name.Contains("TextMeshPro")) continue;
            tmp = comp;
            try { comp.GetType().GetProperty("text")?.SetValue(comp, text, null); } catch { }
            try { comp.GetType().GetProperty("alignment")?.SetValue(comp, Enum.ToObject(comp.GetType().GetProperty("alignment").PropertyType, center ? 514 : 513), null); } catch { }   // TMP Center/Left midline
            break;
        }
        SetTmpFont(go.transform, font);
        go.transform.localPosition = pos;
        var rr = tmp != null ? (tmp as Component).GetComponent<Renderer>() : null;
        if (id >= 0) tweakRows.Add((tmp, rr, id));
        else if (id <= -100) { twHdrRows.Add((tmp, rr, id)); if (tmp != null) SetTmpColor(tmp, new Color(0.85f, 0.76f, 0.52f, 0.8f)); }
        else if (tmp != null) SetTmpColor(tmp, new Color(1f, 1f, 1f, 0.95f));
        return tmp;
    }

    Component AddTweakValue(Transform src, int id, Vector3 pos, float font)
    {
        var go = Instantiate(src.gameObject, tweaksRoot.transform);
        go.name = "TWV_" + id;
        foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && !mb.GetType().Name.Contains("TextMeshPro")) mb.enabled = false;
        SetLayerRecursive(go.transform, ATTR_LAYER);
        go.SetActive(true);
        foreach (var r0 in go.GetComponentsInChildren<Renderer>(true)) { r0.gameObject.SetActive(true); r0.enabled = true; }
        Component tmp = null;
        foreach (var comp in go.GetComponentsInChildren<Component>(true))
        {
            if (comp == null || !comp.GetType().Name.Contains("TextMeshPro")) continue;
            tmp = comp;
            try { comp.GetType().GetProperty("text")?.SetValue(comp, "", null); } catch { }
            try { comp.GetType().GetProperty("alignment")?.SetValue(comp, Enum.ToObject(comp.GetType().GetProperty("alignment").PropertyType, 513), null); } catch { }
            break;
        }
        SetTmpFont(go.transform, font);
        go.transform.localPosition = pos;
        var rr = tmp != null ? (tmp as Component).GetComponent<Renderer>() : null;
        twValRows.Add((tmp, rr, id));
        return tmp;
    }

    static int SlotOf(int id) { return id - TW_SLOT1 + 1; }
    static bool IsSlot(int id) { return id >= TW_SLOT1 && id <= TW_SLOT4; }

    // Row NAME (left column) — ALL CAPS [user], "> " marks the selection, no checkboxes.
    string TweakRowText(int id)
    {
        string sel = id == twSel ? "> " : "  ";
        switch (id)
        {
            case TW_MASTER: return sel + "MASTER";
            case TW_SKINS: return sel + "SKINS (MODS)";
            case TW_RESET: return sel + "RESET ALL TWEAKS";
            case TW_CHARMSANY: return sel + "CHARMS ANYWHERE";
            case TW_CHARMCOST: return sel + "CHARM COSTS";
            case TW_UNLCHARMS: return sel + "UNLIMITED SLOTS";
            case TW_NAIL: return sel + "NAIL DAMAGE";
            case TW_DMGRECV: return sel + "DAMAGE RECEIVED";
            case TW_SOUL: return sel + "UNLIMITED SOUL";
            case TW_RUN: return sel + "RUN SPEED";
            case TW_BENCHTP: return sel + "BENCH TELEPORT";
            case TW_AUTOMAP: return sel + "AUTO-MAP";
            case TW_COMPASS: return sel + "BUILT-IN COMPASS";
            case TW_MAGNET: return sel + "BUILT-IN GEO MAGNET";
            case TW_JOURNAL: return sel + "JOURNAL: ONE KILL";
            case TW_KEEPGEO: return sel + "KEEP GEO ON DEATH";
            case TW_ONEHIT: return sel + "ONE-HIT KILLS";
            case TW_DMGCAP: return sel + "DAMAGE CAP";
            case TW_HPBARS: return sel + "ENEMY HP BARS";
            case TW_DMGNUM: return sel + "DAMAGE NUMBERS";
            case TW_BOSSRETRY: return sel + "BOSS RETRY";
            case TW_RADAR: return sel + "SECRET RADAR";
            case TW_FASTTRANS: return sel + "FAST TRANSITIONS";
            case TW_BLACKBG: return sel + "BLACK BACKGROUND";
            case TW_GEOMUL: return sel + "GEO ×N";
            case TW_SLOT1: case TW_SLOT2: case TW_SLOT3: case TW_SLOT4: return sel + "STATE " + SlotOf(id);
            default: return "";
        }
    }

    // Row VALUE (right-aligned in the left section) — ALL CAPS.
    string TweakRowValue(int id)
    {
        var s = HKTweaks.S;
        Func<int, string> oo = v => v == 1 ? "ON" : "OFF";
        switch (id)
        {
            case TW_MASTER: return oo(s.master);
            case TW_SKINS: return !HKMods.AnyEnabled() ? "NONE" : oo(s.skinsOff == 1 ? 0 : 1);
            case TW_RESET: return "";
            case TW_CHARMSANY: return oo(s.charmsAnywhere);
            case TW_CHARMCOST: return s.charmCosts == 0 ? "VANILLA" : s.charmCosts == 1 ? "ALL 1" : "FREE";
            case TW_UNLCHARMS: return oo(s.unlimitedCharms);
            case TW_NAIL: return "×" + s.nailMul;
            case TW_DMGRECV: return s.damageRecv == 0 ? "VANILLA" : s.damageRecv == 1 ? "NO MASK LOSS" : "INVINCIBLE";
            case TW_SOUL: return oo(s.unlimitedSoul);
            case TW_RUN: return s.runSpeed == 0 ? "VANILLA" : s.runSpeed == 1 ? "+25%" : "+50%";
            case TW_BENCHTP: return oo(s.benchTeleport);
            case TW_AUTOMAP: return oo(s.autoMap);
            case TW_COMPASS: return oo(s.innateCompass);
            case TW_MAGNET: return oo(s.innateGeoMagnet);
            case TW_JOURNAL: return oo(s.journalOneKill);
            case TW_KEEPGEO: return oo(s.keepGeo);
            case TW_ONEHIT: return oo(s.oneHitKills);
            case TW_DMGCAP: return s.dmgCap == 1 ? "1 MASK MAX" : "VANILLA";
            case TW_GEOMUL: return "×" + (s.geoMul > 1 ? s.geoMul : 1);
            case TW_HPBARS: return oo(s.hpBars);
            case TW_DMGNUM: return oo(s.dmgNumbers);
            case TW_BOSSRETRY: return oo(s.bossRetry);
            case TW_RADAR: return oo(s.secretRadar);
            case TW_FASTTRANS: return oo(s.fastTrans);
            case TW_BLACKBG: return oo(s.blackBg);
            case TW_SLOT1: case TW_SLOT2: case TW_SLOT3: case TW_SLOT4:
                return HKTweaks.HasStateSlot(SlotOf(id)) ? "SAVED" : "EMPTY";
            default: return "";
        }
    }

    (string title, string body) TweakDetail(int id)
    {
        const string TAP = "\n\n<alpha=#88>Tap the row again\nto change.";
        switch (id)
        {
            case TW_MASTER: return ("MASTER", "The gate for every\ngameplay tweak.\nOFF reverts everything\nto vanilla instantly." + TAP);
            case TW_SKINS: return ("SKINS", "Mirrors the launcher's\nSkins page — skins apply\neven with the Mod menu\nunchecked. NONE: enable\na skin in the launcher\nfirst." + TAP);
            case TW_RESET: return ("RESET ALL TWEAKS", "Every tweak back to its\nvanilla default value.\nMASTER, SKINS and your\nsave states are kept.\n\n<alpha=#88>Tap the row again\nto reset.");
            case TW_CHARMSANY: return ("CHARMS ANYWHERE", "(Un)equip charms from\nthe inventory anywhere,\nno bench needed." + TAP);
            case TW_CHARMCOST: return ("CHARM COSTS", "VANILLA, ALL 1 notch,\nor FREE. Originals are\nsnapshotted per save\nand restored exactly." + TAP);
            case TW_UNLCHARMS: return ("UNLIMITED SLOTS", "Equip every charm;\novercharm never triggers.\nOff while over-equipped:\nkept until next bench." + TAP);
            case TW_NAIL: return ("NAIL DAMAGE", "×1 ×2 ×3 ×5 — recomputed\nfrom your real smith\nupgrades, revert exact." + TAP);
            case TW_DMGRECV: return ("DAMAGE RECEIVED", "NO MASK LOSS: hits still\nknock you back with\ni-frames, but the masks\nrefill instantly.\nINVINCIBLE: hits pass\nthrough entirely." + TAP);
            case TW_RUN: return ("RUN SPEED", "VANILLA, +25% or +50%.\nAlways-run walking\nspeed too." + TAP);
            case TW_BENCHTP: return ("BENCH TELEPORT", "On the map, tap a bench\npin to travel to it —\ntap the pin again to\nconfirm. Only benches\nyou have SAT ON at\nleast once." + TAP);
            case TW_AUTOMAP: return ("AUTO-MAP", "Rooms appear on the map\nas you enter them — no\nQuill needed. Revealed\nrooms stay (progress)." + TAP);
            case TW_COMPASS: return ("BUILT-IN COMPASS", "Position marker without\nequipping Wayward\nCompass (forced at zero\nnotch cost)." + TAP);
            case TW_MAGNET: return ("GEO MAGNET", "Geo pulls to you without\nGathering Swarm (forced\nat zero notch cost)." + TAP);
            case TW_JOURNAL: return ("JOURNAL: ONE KILL", "Hunter's Journal entries\ncomplete on the first\nkill." + TAP);
            case TW_KEEPGEO: return ("KEEP GEO ON DEATH", "Dying costs no geo —\nit returns on respawn,\nthe Shade holds nothing." + TAP);
            case TW_SOUL: return ("UNLIMITED SOUL", "The soul gauge keeps\nitself full — focus and\nspells always available.\nUses the game's own\nrefill (orb animates)." + TAP);
            case TW_ONEHIT: return ("ONE-HIT KILLS", "Regular enemies die in\none hit. Bosses excluded.\nDisabling restores their\nlive HP." + TAP);
            case TW_DMGCAP: return ("DAMAGE CAP", "Every hit costs at most\n1 mask — double-damage\nfoes and spikes tamed.\n(Patched game code.)" + TAP);
            case TW_GEOMUL: return ("GEO ×N", "Geo pickups multiplied\n×1 ×2 ×5 ×10.\n(Patched game code.)" + TAP);
            case TW_HPBARS: return ("ENEMY HP BARS", "A small red bar over\nevery enemy's head on\nthe main screen." + TAP);
            case TW_DMGNUM: return ("DAMAGE NUMBERS", "Floating numbers show\nthe damage of each of\nyour hits." + TAP);
            case TW_BOSSRETRY: return ("BOSS RETRY", "Entering a boss room\nauto-saves a practice\nstate; dying there jumps\nyou straight back to the\narena — no bench run." + TAP);
            case TW_RADAR: return ("SECRET RADAR", "Pulsing dots mark\nbreakable walls and\ncollapsing floors in\nthe current room." + TAP);
            case TW_BLACKBG: return ("BLACK BACKGROUND", "Bottom screen sits on\npure black instead of\nthe dimmed mirror of\nthe main screen." + TAP);
            case TW_FASTTRANS: return ("FAST TRANSITIONS", "Room changes run at\n2.5x speed — fades,\nload waits and the\nwalk-in all shorter." + TAP);
            case TW_SLOT1: case TW_SLOT2: case TW_SLOT3: case TW_SLOT4:
            {
                int n = SlotOf(id);
                string st = HKTweaks.HasStateSlot(n) ? "holds a snapshot." : "is empty.";
                return ("STATE " + n, "Slot " + n + " " + st + "\nLOAD replaces current\nprogress. Works with\nMASTER off.\n<alpha=#88>Buttons below confirm\non a second tap.");
            }
            default: return ("", "");
        }
    }

    void RefreshTweaksPane(bool force)
    {
        if (tweaksRoot == null) return;
        if (!force && Time.unscaledTime < tweaksRefreshAt) return;
        tweaksRefreshAt = Time.unscaledTime + 0.5f;
        var s = HKTweaks.S;
        foreach (var (tmp, r, id) in tweakRows)
        {
            if (tmp == null) continue;
            try { tmp.GetType().GetProperty("text")?.SetValue(tmp, TweakRowText(id), null); } catch { }
            try { tmp.GetType().GetMethod("ForceMeshUpdate", Type.EmptyTypes)?.Invoke(tmp, null); } catch { }
            SetTmpColor(tmp, RowColor(id, s));
        }
        foreach (var (tmp, r, id) in twValRows)
        {
            if (tmp == null) continue;
            try { tmp.GetType().GetProperty("text")?.SetValue(tmp, TweakRowValue(id), null); } catch { }
            try { tmp.GetType().GetMethod("ForceMeshUpdate", Type.EmptyTypes)?.Invoke(tmp, null); } catch { }
            SetTmpColor(tmp, RowColor(id, s));
            // right-justify by measurement: shift so the rendered right edge sits on the value column.
            try
            {
                if (r != null && r.enabled)
                {
                    var b = r.bounds;
                    if (!float.IsNaN(b.max.x) && b.size.sqrMagnitude > 1e-6f)
                    {
                        float targetRight = tweaksRoot.transform.position.x + TW_VAL_RIGHT;
                        var root = tweaksRoot.transform.Find("TWV_" + id);
                        if (root != null)
                        {
                            float newX = root.localPosition.x + (targetRight - b.max.x);
                            twValX[id] = newX;
                            root.localPosition = new Vector3(newX, root.localPosition.y, root.localPosition.z);
                        }
                    }
                }
            }
            catch { }
        }
        var det = TweakDetail(twSel);
        try { twDetTitle?.GetType().GetProperty("text")?.SetValue(twDetTitle, det.title, null); } catch { }
        try { twDetBody?.GetType().GetProperty("text")?.SetValue(twDetBody, det.body, null); } catch { }
        // state-slot action buttons: visible only while a STATE row is selected [user: confirmation]
        bool slotSel = IsSlot(twSel);
        int slot = slotSel ? SlotOf(twSel) : 0;
        bool has = slotSel && HKTweaks.HasStateSlot(slot);
        string saveTxt = !slotSel ? "" : twArm == 1 ? (has ? "> TAP AGAIN: OVERWRITE" : "> TAP AGAIN: SAVE") : "[ SAVE HERE ]";
        string loadTxt = !slotSel ? "" : twArm == 2 ? "> TAP AGAIN: LOAD" : has ? "[ LOAD ]" : "[ LOAD ] (empty)";
        string delTxt  = !slotSel ? "" : twArm == 3 ? "> TAP AGAIN: DELETE" : has ? "[ DELETE ]" : "[ DELETE ] (empty)";
        try { twActSaveT?.GetType().GetProperty("text")?.SetValue(twActSaveT, saveTxt, null); } catch { }
        try { twActLoadT?.GetType().GetProperty("text")?.SetValue(twActLoadT, loadTxt, null); } catch { }
        try { twActDelT?.GetType().GetProperty("text")?.SetValue(twActDelT, delTxt, null); } catch { }
        try { twActDelT?.GetType().GetMethod("ForceMeshUpdate", Type.EmptyTypes)?.Invoke(twActDelT, null); } catch { }
        if (twActDelT != null) SetTmpColor(twActDelT, twArm == 3 ? new Color(1f, 0.55f, 0.35f, 1f) : has ? new Color(1f, 0.75f, 0.65f, 0.95f) : new Color(1f, 1f, 1f, 0.40f));
        if (twActDelR != null) twActDelR.enabled = slotSel;
        try { twActSaveT?.GetType().GetMethod("ForceMeshUpdate", Type.EmptyTypes)?.Invoke(twActSaveT, null); } catch { }
        try { twActLoadT?.GetType().GetMethod("ForceMeshUpdate", Type.EmptyTypes)?.Invoke(twActLoadT, null); } catch { }
        if (twActSaveT != null) SetTmpColor(twActSaveT, twArm == 1 ? new Color(1f, 0.85f, 0.35f, 1f) : new Color(1f, 1f, 1f, 0.95f));
        if (twActLoadT != null) SetTmpColor(twActLoadT, twArm == 2 ? new Color(1f, 0.85f, 0.35f, 1f) : has ? new Color(1f, 1f, 1f, 0.95f) : new Color(1f, 1f, 1f, 0.40f));
        if (twActSaveR != null) twActSaveR.enabled = slotSel;
        if (twActLoadR != null) twActLoadR.enabled = slotSel;
    }

    Color RowColor(int id, HKTweaks.State s)
    {
        bool greyed = false;   // T2 landed — nothing is greyed any more
        bool stateRow = IsSlot(id);
        bool masterDim = s.master == 0 && !stateRow && id != TW_MASTER && id != TW_SKINS;
        return id == twSel ? new Color(1f, 1f, 0.82f, 1f)
             : greyed ? new Color(1f, 1f, 1f, 0.30f)
             : masterDim ? new Color(1f, 1f, 1f, 0.45f)
             : new Color(1f, 1f, 1f, 0.95f);
    }

    // Scroll offsets + row visibility, every open tick.
    void PositionTweakRows()
    {
        float max = Mathf.Max(0f, (TW_ENTRIES.Length - 1) * TW_STEP - (TW_TOP - TW_BOT));
        twScroll = Mathf.Clamp(twScroll, 0f, max);
        for (int i = 0; i < TW_ENTRIES.Length; i++)
        {
            int id = TW_ENTRIES[i];
            float y = TW_TOP - i * TW_STEP + twScroll;
            var root = tweaksRoot.transform.Find("TW_" + id);
            if (root != null) root.localPosition = new Vector3(TW_LX, y, 0f);
            if (id >= 0)
            {
                var vroot = tweaksRoot.transform.Find("TWV_" + id);
                if (vroot != null)
                {
                    float vx; if (!twValX.TryGetValue(id, out vx)) vx = TW_VAL_RIGHT - 2.5f;
                    vroot.localPosition = new Vector3(vx, y, 0f);
                }
            }
        }
        // fix(1.0.0/P4): SetRowVis re-found each id with Array.IndexOf every frame; the layout
        // index is constant per id, so resolve it once into idxOf and pass it in.
        foreach (var (t2, r2, id2) in tweakRows) SetRowVis(r2, RowIndex(id2));
        foreach (var (t2, r2, id2) in twValRows) SetRowVis(r2, RowIndex(id2));
        foreach (var (t2, r2, id2) in twHdrRows) SetRowVis(r2, RowIndex(id2));
    }

    // Layout index for a row id, memoised (TW_ENTRIES is a fixed table, so this never changes).
    static Dictionary<int, int> twIdx;
    static int RowIndex(int id)
    {
        if (twIdx == null)
        {
            twIdx = new Dictionary<int, int>(TW_ENTRIES.Length);
            for (int i = 0; i < TW_ENTRIES.Length; i++) twIdx[TW_ENTRIES[i]] = i;
        }
        int li; return twIdx.TryGetValue(id, out li) ? li : -1;
    }

    void SetRowVis(Renderer r, int li)
    {
        if (r == null || li < 0) return;
        float y = TW_TOP - li * TW_STEP + twScroll;
        bool show = y <= TW_TOP + 0.5f && y >= TW_BOT - 0.5f;
        if (r.enabled != show) r.enabled = show;
    }

    // Touch for the open pane: one-finger DRAG on the LEFT section scrolls; CLEAN taps select rows,
    // act on the selected row, or press the detail-panel SAVE/LOAD buttons (with tap-again confirm).
    void TweaksTouchTick()
    {
        if (aux == null || attrCam == null) return;
        try
        {
            if (twArm != 0 && Time.unscaledTime > twArmUntil) { twArm = 0; RefreshTweaksPane(true); }
            int tc = aux.CallStatic<int>("getTouchCount");
            if (tc == 1)
            {
                float nx = aux.CallStatic<float>("getT0X"), ny = aux.CallStatic<float>("getT0Y");
                if (ny < cfg.compTabBandY && nx < 0.64f)   // left section (65%) only
                {
                    if (twDragValid)
                        twScroll += (twDragLastY - ny) * 2f * attrCam.orthographicSize;   // finger up (ny shrinks) = rows slide up
                    twDragLastY = ny; twDragValid = true;
                }
                else twDragValid = false;
            }
            else twDragValid = false;

            int cts = aux.CallStatic<int>("getCleanTapSeq");
            if (!twCleanInit) { twLastClean = cts; twCleanInit = true; }
            if (cts != twLastClean)
            {
                twLastClean = cts;
                float tx = aux.CallStatic<float>("getCleanTapX"), ty = aux.CallStatic<float>("getCleanTapY");
                if (ty < cfg.compTabBandY)   // tab-band taps stay PollTouch's business (gear/tabs)
                {
                    Vector3 wp = TouchToWorld(tx, ty);
                    if (IsSlot(twSel) && ActionButtonTap(wp)) { RefreshTweaksPane(true); return; }
                    // hit-test NAME labels and VALUE labels alike — the value column acts as the row [user]
                    int hit = -1;
                    foreach (var (tmp, r, id) in tweakRows)
                    {
                        if (r == null || !r.enabled) continue;
                        var b = r.bounds; b.Expand(new Vector3(0.5f, 0.30f, 10f));
                        if (wp.x >= b.min.x && wp.x <= b.max.x && wp.y >= b.min.y && wp.y <= b.max.y) { hit = id; break; }
                    }
                    if (hit < 0)
                        foreach (var (tmp, r, id) in twValRows)
                        {
                            if (r == null || !r.enabled) continue;
                            var b = r.bounds; b.Expand(new Vector3(0.7f, 0.30f, 10f));
                            if (wp.x >= b.min.x && wp.x <= b.max.x && wp.y >= b.min.y && wp.y <= b.max.y) { hit = id; break; }
                        }
                    if (hit >= 0)
                    {
                        if (hit == twSel) TweakRowAction(hit);
                        else
                        {
                            twSel = hit; twArm = 0;
                            if (IsSlot(hit)) { HKTweaks.S.stateSlot = SlotOf(hit); HKTweaks.Save(); }
                        }
                        RefreshTweaksPane(true);
                    }
                }
            }
        }
        catch { }
    }

    // SAVE/LOAD buttons in the detail panel (state slots only). First tap arms, second confirms.
    bool ActionButtonTap(Vector3 wp)
    {
        int slot = SlotOf(twSel);
        if (twActSaveR != null && twActSaveR.enabled)
        {
            var b = twActSaveR.bounds; b.Expand(new Vector3(0.5f, 0.35f, 10f));
            if (wp.x >= b.min.x && wp.x <= b.max.x && wp.y >= b.min.y && wp.y <= b.max.y)
            {
                if (twArm == 1) { twArm = 0; HKTweaks.SaveState(slot); }
                else { twArm = 1; twArmUntil = Time.unscaledTime + 3f; }
                return true;
            }
        }
        if (twActLoadR != null && twActLoadR.enabled)
        {
            var b = twActLoadR.bounds; b.Expand(new Vector3(0.5f, 0.35f, 10f));
            if (wp.x >= b.min.x && wp.x <= b.max.x && wp.y >= b.min.y && wp.y <= b.max.y)
            {
                if (!HKTweaks.HasStateSlot(slot)) { twArm = 0; return true; }   // empty: inert
                if (twArm == 2) { twArm = 0; if (HKTweaks.LoadState(slot)) CloseTweaksPane(); }
                else { twArm = 2; twArmUntil = Time.unscaledTime + 3f; }
                return true;
            }
        }
        if (twActDelR != null && twActDelR.enabled)
        {
            var b = twActDelR.bounds; b.Expand(new Vector3(0.5f, 0.35f, 10f));
            if (wp.x >= b.min.x && wp.x <= b.max.x && wp.y >= b.min.y && wp.y <= b.max.y)
            {
                if (!HKTweaks.HasStateSlot(slot)) { twArm = 0; return true; }   // empty: inert
                if (twArm == 3) { twArm = 0; HKTweaks.DeleteStateSlot(slot); }
                else { twArm = 3; twArmUntil = Time.unscaledTime + 3f; }
                return true;
            }
        }
        return false;
    }

    // Companion-slot tick while the pane is open (UpdateCompanion routes here and returns).
    void TweaksPaneTick(Camera src)
    {
        EnsureCompRoot();
        // stow whatever content pane was showing (the normal path's self-heal is skipped while open)
        if (mapClone != null && mapClone.activeSelf) { mapStowStamp = MapContentStamp(); mapClone.SetActive(false); }
        if (paneClone != null && paneClone.activeSelf) paneClone.SetActive(false);
        BuildTweaksPane();
        if (tweaksRoot != null && !tweaksRoot.activeSelf) tweaksRoot.SetActive(true);
        PositionTweakRows();
        TweaksTouchTick();
        RefreshTweaksPane(false);
        // fixed framing at the pane's own anchor
        attrCam.orthographic = true;
        attrCam.rect = new Rect(0f, 0f, 1f, 1f); attrCam.aspect = (float)BOTTOM_W / BOTTOM_H;
        attrCam.orthographicSize = 7.2f;
        attrCam.transform.position = compRoot.position + TWEAKS_ANCHOR + new Vector3(0f, 0f, -10f);
        attrCam.transform.rotation = Quaternion.identity;
        if (cfg.compFrame == 1) { BuildFrame(); PositionFrame(); }
    }

    void CloseTweaksPane()
    {
        tweaksOpen = false; twDragValid = false; twCleanInit = false; twArm = 0;
        if (tweaksRoot != null) tweaksRoot.SetActive(false);
    }

    // ---- gear tap surface -----------------------------------------------------------------------
    // While the pane is open, attrCam is parked at the pane anchor, so world-space tests against the
    // gear (which lives in FRAME space) are meaningless. Instead the gear + fps rects are cached in
    // NORMALIZED PANEL coords whenever the camera is in its normal framing, and taps are tested in
    // panel space — valid in both states, both touch bands.
    Rect gearNR, fpsNR; bool gearNROk;

    Vector2 WorldToPanelN(Vector3 w)
    {
        var v = attrCam.WorldToViewportPoint(w); var r = attrCam.rect;
        return new Vector2(r.x + v.x * r.width, 1f - (r.y + v.y * r.height));
    }

    void CacheGearRects()
    {
        if (tweaksOpen || attrCam == null || gearSR == null || !gearSR.enabled) return;
        var b = gearSR.bounds;
        Vector2 a = WorldToPanelN(new Vector3(b.min.x, b.min.y, 0f)), c = WorldToPanelN(new Vector3(b.max.x, b.max.y, 0f));
        gearNR = Rect.MinMaxRect(Mathf.Min(a.x, c.x) - 0.02f, Mathf.Min(a.y, c.y) - 0.02f,
                                 Mathf.Max(a.x, c.x) + 0.02f, Mathf.Max(a.y, c.y) + 0.02f);
        if (hudGearOk)
        {
            Vector2 f0 = WorldToPanelN(new Vector3(hudFpsB.min.x, hudFpsB.min.y, 0f)), f1 = WorldToPanelN(new Vector3(hudFpsB.max.x, hudFpsB.max.y, 0f));
            fpsNR = Rect.MinMaxRect(Mathf.Min(f0.x, f1.x) - 0.01f, Mathf.Min(f0.y, f1.y) - 0.01f,
                                    Mathf.Max(f0.x, f1.x) + 0.01f, Mathf.Max(f0.y, f1.y) + 0.01f);
        }
        gearNROk = true;
    }

    // Called from PollTouch for EVERY tap, before band handling. True = the tap was the gear/fps.
    bool GearTapN(float nx, float ny)
    {
        if (!HKTweaks.MenuVisible || !gearNROk || gearSR == null || !gearSR.enabled) return false;
        var p = new Vector2(nx, ny);
        return gearNR.Contains(p) || (hudGearOk && fpsNR.Contains(p));
    }

    void ToggleTweaksPane()
    {
        if (tweaksOpen) CloseTweaksPane(); else { tweaksOpen = true; twCleanInit = false; }
        Dbg($"HKDS gear -> tweaks {(tweaksOpen ? "OPEN" : "closed")}");
    }

    void TweakRowAction(int id)
    {
        var s = HKTweaks.S;
        switch (id)
        {
            case TW_MASTER: s.master = s.master == 1 ? 0 : 1; if (s.master == 0) { HKTweaks.Save(); HKTweaks.RevertAll(); return; } break;
            case TW_SKINS: if (!HKMods.AnyEnabled()) return; s.skinsOff = s.skinsOff == 1 ? 0 : 1; break;
            case TW_RESET: HKTweaks.ResetTweaks(); return;
            case TW_CHARMSANY: s.charmsAnywhere ^= 1; break;
            case TW_CHARMCOST: s.charmCosts = (s.charmCosts + 1) % 3; break;
            case TW_UNLCHARMS: s.unlimitedCharms ^= 1; break;
            case TW_NAIL: s.nailMul = s.nailMul == 1 ? 2 : s.nailMul == 2 ? 3 : s.nailMul == 3 ? 5 : 1; break;
            case TW_DMGRECV: s.damageRecv = (s.damageRecv + 1) % 3; break;
            case TW_SOUL: s.unlimitedSoul ^= 1; break;
            case TW_RUN: s.runSpeed = (s.runSpeed + 1) % 3; break;
            case TW_BENCHTP: s.benchTeleport ^= 1; break;
            case TW_AUTOMAP: s.autoMap ^= 1; break;
            case TW_COMPASS: s.innateCompass ^= 1; break;
            case TW_MAGNET: s.innateGeoMagnet ^= 1; break;
            case TW_JOURNAL: s.journalOneKill ^= 1; break;
            case TW_KEEPGEO: s.keepGeo ^= 1; break;
            case TW_ONEHIT: s.oneHitKills ^= 1; break;
            case TW_DMGCAP: s.dmgCap ^= 1; break;
            case TW_GEOMUL: s.geoMul = s.geoMul <= 1 ? 2 : s.geoMul == 2 ? 5 : s.geoMul == 5 ? 10 : 1; break;
            case TW_HPBARS: s.hpBars ^= 1; break;
            case TW_DMGNUM: s.dmgNumbers ^= 1; break;
            case TW_BOSSRETRY: s.bossRetry ^= 1; break;
            case TW_RADAR: s.secretRadar ^= 1; break;
            case TW_FASTTRANS: s.fastTrans ^= 1; break;
            case TW_BLACKBG: s.blackBg ^= 1; break;
            default: return;   // state slots: buttons in the detail panel act, the row only selects
        }
        HKTweaks.Save();
    }
}
