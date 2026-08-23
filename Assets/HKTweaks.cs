using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

// ============================================================================================
// [TWEAKS] Native gameplay tweaks (plan: design notes kept outside this repo, spec:
// the tweaks-spec notes (kept outside this repo)). Every tweak is LIVE-toggleable and fully revertible ("vanilla"
// is a real state, not a hope):
//   - recompute reverts (nail damage from nailSmithUpgrades),
//   - per-save SNAPSHOT reverts (charm costs/slots, map bools — captured before first change),
//   - stop-doing-it reverts (per-frame forces restore captured originals).
//
// UI surfaces (see HKDualScreen.Bottom.Tweaks.cs + HKBoot):
//   - The hub's single checkbox = MenuVisible (DEFAULT OFF, user decision 2026-08-21): off means
//     no gear icon AND everything effectively vanilla, regardless of the stored toggle set.
//   - The bottom-screen GEAR (next to the fps readout) opens a Tweaks pane in the context box.
//   - VANILLA button = master off + skins suppressed (HKMods reads SkinsSuppressed) in one tap.
//
// State lives in persistentDataPath/tweaks.json (app-written — hkds_layout.json stays a pure
// external override, untouched). Damage cap + Geo xN intentionally absent until the T2 IL-patch
// release [user decision]. All game-API surfaces verified public in the decompiled source.
// ============================================================================================
public static class HKTweaks
{
    [Serializable] public class SlotSnap
    {
        public int slot = -1;
        public int charmSlots = -1;          // -1 = not captured
        public int[] charmCosts;             // 40 entries, captured before the first cost change
        public int hasMap = -1, hasQuill = -1;
        public int cost1 = -1, cost2 = -1;   // innate magnet/compass: original notch costs
        public int weEquipped1, weEquipped2; // charms WE force-equipped (so revert unequips only ours)
    }

    [Serializable] public class State
    {
        public int menuVisible = 0;      // hub checkbox — DEFAULT OFF (fresh install = vanilla, no gear)
        public int master = 0;           // pane MASTER row (effective only while menuVisible)
        public int skinsOff = 0;         // VANILLA also suppresses the skin engine (HKMods reads this)
        public int charmCosts = 0;       // 0 vanilla | 1 all cost 1 | 2 all free
        public int unlimitedCharms = 0;
        public int nailMul = 1;          // 1 | 2 | 3 | 5
        public int runSpeed = 0;         // 0 off | 1 +25% | 2 +50%
        public int autoMap = 0;
        public int innateCompass = 0;
        public int innateGeoMagnet = 0;
        public int journalOneKill = 0;
        public int keepGeo = 0;
        public int oneHitKills = 0;
        public int charmsAnywhere = 0;   // force pd.atBench so the charm UI allows (un)equip anywhere
        public int stateSlot = 1;        // quick save/load state slot 1..4 (last SELECTED slot row)
        public int damageRecv = 0;       // damage received: 0 vanilla | 1 no mask loss | 2 invincible
        public int benchTeleport = 0;    // map bench-pin tap-to-travel (recorded benches only)
        public int unlimitedSoul = 0;    // keep the soul gauge topped up (hero.AddMPCharge, the game's own path)
        public int dmgCap = 0;           // T2 IL: cap any hit to 1 mask (PlayerData.HKTW_dmgCap)
        public int geoMul = 1;           // T2 IL: geo multiplier 1|2|5|10 (PlayerData.HKTW_geoMul)
        public int hpBars = 0;           // enemy health bars over their heads (main screen)
        public int dmgNumbers = 0;       // floating damage numbers on hits (main screen)
        public int bossRetry = 0;        // auto-snapshot at boss-arena entry; death auto-loads it
        public int secretRadar = 0;      // pulse markers on breakable walls / secret floors
        public int fastTrans = 0;      // speed up room transitions (2.5x timescale while transitioning)
        public int blackBg = 0;        // fix(1.0.1) [user]: pure black bottom background instead of the dimmed gameplay mirror
        public List<BenchRec> benches = new List<BenchRec>();   // every bench the player has SAT on
        public List<SlotSnap> snaps = new List<SlotSnap>();
    }

    [Serializable] public class BenchRec { public string scene; public string marker; public int type; public bool facingRight; }

    // Quick save/load states (DebugMod-style): a full PlayerData+SceneData JSON snapshot plus the
    // scene and hero position; loading swaps the live instances and re-enters via the dreamgate
    // warp path (spawn point = pd.dreamGateX/Y in pd.dreamGateScene — GameManager.WarpToDreamGate).
    [Serializable] public class StateEnvelope
    {
        public string scene; public float x, y;
        public string pd, sd;            // nested JSON kept as strings (JsonUtility can't nest raw)
    }

    static State st; static bool stLoaded;
    static string StatePath { get { return Path.Combine(Application.persistentDataPath, "tweaks.json"); } }

    public static State S { get { Load(); return st; } }
    public static bool MenuVisible { get { return S.menuVisible == 1; } }
    // Read by the GPU push each frame; MASTER-gated like every other tweak.
    public static bool BlackBg { get { return S.menuVisible == 1 && S.master == 1 && S.blackBg == 1; } }
    public static bool SkinsSuppressed { get { return S.skinsOff == 1; } }
    static bool EffectiveOn { get { return S.menuVisible == 1 && S.master == 1; } }

    static void Load()
    {
        if (stLoaded) return;
        stLoaded = true;
        try { if (File.Exists(StatePath)) st = JsonUtility.FromJson<State>(File.ReadAllText(StatePath)); }
        catch (Exception e) { Debug.Log($"HKTWEAKS state load err {e.Message}"); }
        if (st == null) st = new State();
    }

    public static void Save()
    {
        try { File.WriteAllText(StatePath, JsonUtility.ToJson(S, true)); }
        catch (Exception e) { Debug.Log($"HKTWEAKS state save err {e.Message}"); }
    }

    // Hub checkbox. Off = hide the gear AND go vanilla NOW (user: "if it off, make it vanilla also").
    // The stored toggle set survives, so re-enabling + MASTER restores the previous setup.
    public static void SetMenuVisible(bool on)
    {
        S.menuVisible = on ? 1 : 0;
        Save();
        if (!on) RevertAll();
        Debug.Log($"HKTWEAKS menu {(on ? "visible" : "hidden -> vanilla")}");
    }


    // ---- per-frame driver (called from HKDualScreen.Tick on Android) ---------------------------
    static float nextSlow; static bool anyApplied;
    static object pdFor;                      // PlayerData identity (plain class, not UnityEngine.Object) — save-load resets applied trackers
    static float heroRunOrig = -1f, heroWalkOrig = -1f; static UnityEngine.Object heroFor;
    static readonly Dictionary<HealthManager, int> hpSnap = new Dictionary<HealthManager, int>();
    static readonly List<HealthManager> hpDead = new List<HealthManager>();
    static FieldInfo[] killFields; static string[] killNames;   // PlayerData public int kills* (one-time reflection)
    static int appliedCosts = -1, appliedRun = -1;   // last-applied values (appliedNail was write-only: removed 1.0.0)
    static int lastGeoPool;
    static bool sceneHooked; static string sceneAtHook;

    public static void Tick(bool debug)
    {
        TickGateRestore();   // restore a real dream gate clobbered by a savestate warp
        TickGateScrub();     // and repair saves already polluted by the old behaviour
        Load();
        var gm = GameManager.instance; var pd = PlayerData.instance;
        if (gm == null || pd == null) return;
        if (!ReferenceEquals(pdFor, pd))
        {   // new save session: re-apply everything against the fresh PlayerData
            pdFor = pd; appliedCosts = appliedRun = -1; hpSnap.Clear(); lastGeoPool = pd.geoPool;
        }
        if (!sceneHooked)
        {
            sceneHooked = true;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (s, m) => { hpSnap.Clear(); appliedRun = -1; sceneAtHook = s.name; };
        }
        BenchRecordTick(pd);   // passive — records benches even with MASTER off

        if (!EffectiveOn)
        {
            PlayerData.HKTW_dmgCap = 0; PlayerData.HKTW_geoMul = 1;
            if (anyApplied) RevertAll();
            CombatOverlayOff(); RadarOff(); FastTransOff();
            return;
        }
        anyApplied = true;

        // cheap per-frame forces
        KeepGeoTick(pd);
        CharmsAnywhereTick(pd);
        DamageRecvTick(pd);
        SoulTick(pd);
        // T2 IL flags: the PATCHED game DLL reads these statics per hit / per geo pickup
        PlayerData.HKTW_dmgCap = S.dmgCap == 1 ? 1 : 0;
        PlayerData.HKTW_geoMul = S.geoMul > 1 ? S.geoMul : 1;
        CombatOverlayTick(pd);
        BossRetryTick(gm, pd);
        SecretRadarTick();
        FastTransTick(gm);

        if (Time.unscaledTime < nextSlow) return;   // value engines ~2x/s
        nextSlow = Time.unscaledTime + 0.5f;
        try
        {
            ApplyCharmCosts(pd, debug);
            ApplyUnlimitedCharms(pd);
            ApplyNail(pd);
            ApplyRunSpeed();
            ApplyAutoMap(gm, pd);
            ApplyInnate(pd, 2, S.innateCompass == 1, snapGet(pd).weEquipped2 == 1, (sn, v) => sn.weEquipped2 = v, (sn, c) => sn.cost2 = c, sn => sn.cost2);
            ApplyInnate(pd, 1, S.innateGeoMagnet == 1, snapGet(pd).weEquipped1 == 1, (sn, v) => sn.weEquipped1 = v, (sn, c) => sn.cost1 = c, sn => sn.cost1);
            ApplyJournal(pd);
            ApplyOneHit();
        }
        catch (Exception e) { Debug.Log($"HKTWEAKS tick err {e.GetType().Name}: {e.Message}"); }
    }

    // ---- bench teleport -------------------------------------------------------------------------
    // The port can only warp to benches whose RESPAWN DATA it has seen — recorded automatically the
    // moment the player sits (pd.atBench rising edge captures respawnScene/Marker/Type/Facing).
    // Warp = pd.SetBenchRespawn(recorded) + gm.ReadyForRespawn(false): HK's own continue-from-bench
    // transition, spawning seated at that bench. Triggered from the companion map's bench pins.
    static bool lastAtBench;
    static void BenchRecordTick(PlayerData pd)
    {
        try
        {
            bool ab = pd.atBench && !forcedBench;
            if (ab && !lastAtBench)
            {
                string sc = pd.respawnScene, mk = pd.respawnMarkerName;
                if (!string.IsNullOrEmpty(sc) && !string.IsNullOrEmpty(mk) &&
                    S.benches.Find(b => b.scene == sc && b.marker == mk) == null)
                {
                    S.benches.Add(new BenchRec { scene = sc, marker = mk, type = pd.respawnType, facingRight = pd.respawnFacingRight });
                    Save();
                    Debug.Log($"HKTWEAKS bench recorded {sc}/{mk} ({S.benches.Count} known)");
                }
            }
            lastAtBench = ab;
        }
        catch { }
    }

    public static BenchRec BenchFor(string scene) { try { return S.benches.Find(b => b.scene == scene); } catch { return null; } }

    public static bool BenchWarp(BenchRec rec)
    {
        try
        {
            var gm = GameManager.instance; var pd = PlayerData.instance;
            if (gm == null || pd == null || rec == null) return false;
            pd.SetBenchRespawn(rec.marker, rec.scene, rec.type, rec.facingRight);
            pdFor = null;   // engines re-apply after the transition
            gm.ReadyForRespawn(false);
            Debug.Log($"HKTWEAKS bench warp -> {rec.scene}/{rec.marker}");
            return true;
        }
        catch (Exception e) { Debug.Log($"HKTWEAKS bench warp err {e.Message}"); return false; }
    }

    // ---- unlimited soul -------------------------------------------------------------------------
    // Top the gauge up through HeroController.AddMPCharge — the game's own refill path, so the soul
    // orb UI animates and reserves fill exactly as if hitting enemies.
    static float soulNext;
    static void SoulTick(PlayerData pd)
    {
        try
        {
            if (S.unlimitedSoul != 1 || Time.unscaledTime < soulNext) return;
            soulNext = Time.unscaledTime + 0.4f;
            if (pd.MPCharge < 99) { var hero = HeroController.instance; if (hero != null) hero.AddMPCharge(33); }
        }
        catch { }
    }

    // ---- charms anywhere ------------------------------------------------------------------------
    // The charm UI's (un)equip gate is a PlayMaker test of pd.atBench (public bool, decomp-verified).
    // v0.1.157 forced it true PERMANENTLY, which made the inventory's CLOSE sequence take the
    // "seated at a bench" branch — control was never handed back (only Start/menu responded) [user
    // bug report]. Now the force lives ONLY while HK's own inventory is open, and because the close
    // FSM can still sample atBench mid-close (invOpen stays true until fully Closed), a short
    // recovery watch un-sticks the hero if control was left relinquished after the close.
    static bool forcedBench; static float benchRecoverUntil;
    static void CharmsAnywhereTick(PlayerData pd)
    {
        try
        {
            bool invOpen = HKDualScreen.GameInventoryOpen;
            if (S.charmsAnywhere == 1 && invOpen) { if (!pd.atBench) pd.atBench = true; forcedBench = true; }
            else if (forcedBench)
            {
                pd.atBench = false; forcedBench = false;
                benchRecoverUntil = Time.unscaledTime + 1.2f;   // watch for the stuck-control aftermath
            }
            if (benchRecoverUntil > 0f && !invOpen)
            {
                if (Time.unscaledTime >= benchRecoverUntil) { benchRecoverUntil = 0f; return; }
                var hero = HeroController.instance; var gm = GameManager.instance;
                if (hero != null && gm != null && hero.controlReqlinquished && !gm.isPaused && !hero.cState.transitioning)
                {
                    hero.RegainControl(); hero.StartAnimationControl();
                    benchRecoverUntil = 0f;
                    Debug.Log("HKTWEAKS charms-anywhere: control recovery after inventory close");
                }
            }
        }
        catch { }
    }

    // ---- damage received ------------------------------------------------------------------------
    // Modes [user, v0.1.160]: 0 VANILLA | 1 NO MASK LOSS | 2 INVINCIBLE.
    // NO MASK LOSS: the hit happens for real (knockback, hit-flash, i-frames) but the FULL damage is
    // refunded via hero.AddHealth right after — masks visibly refill. (The old HALF/QUARTER refunds
    // rounded to zero on HK's usual 1-mask hits — useless in practice [user report].) INVINCIBLE
    // rides HK's own pd.isInvincible: TakeDamage exits early, so hits pass through entirely.
    static bool forcedInvinc; static int lastHealth = -1;
    // fix(1.0.0/B4): call whenever PlayerData.instance is replaced (save load / savestate load) —
    // otherwise the damage-received watch compares the NEW save's health against the OLD save's and
    // refunds a hit the player never took.
    public static void ResetHealthWatch() { lastHealth = -1; }

    static void DamageRecvTick(PlayerData pd)
    {
        try
        {
            if (S.damageRecv > 2) { S.damageRecv = 2; Save(); }   // legacy 157/159 value 3 = invincible
            int mode = S.damageRecv;
            if (mode == 2) { if (!pd.isInvincible) pd.isInvincible = true; forcedInvinc = true; }
            else if (forcedInvinc) { pd.isInvincible = false; forcedInvinc = false; }
            int h = pd.health;
            if (mode == 1 && lastHealth > 0 && h > 0 && h < lastHealth)
            {
                int dmg = lastHealth - h;
                if (dmg <= 4)   // normal hits only — never soften scripted drains
                {
                    var hero = HeroController.instance;
                    if (hero != null) { hero.AddHealth(dmg); h += dmg; }
                }
            }
            lastHealth = h;
        }
        catch { }
    }

    // ---- quick save/load states (4 slots, independent of MASTER) --------------------------------
    static string StateSlotPath(int n) { return Path.Combine(Application.persistentDataPath, "tweakstate_" + n + ".json"); }

    public static bool HasStateSlot(int n) { try { return File.Exists(StateSlotPath(n)); } catch { return false; } }

    public static bool DeleteStateSlot(int n)
    {
        try { if (File.Exists(StateSlotPath(n))) File.Delete(StateSlotPath(n)); Debug.Log($"HKTWEAKS state {n} DELETED"); return true; }
        catch (Exception e) { Debug.Log($"HKTWEAKS state delete err {e.Message}"); return false; }
    }

    // RESET row [user]: every tweak back to its vanilla default — MASTER, SKINS, states and the
    // recorded benches are left alone. RevertAll then restores any live-applied values exactly.
    public static void ResetTweaks()
    {
        var s = S;
        s.charmCosts = 0; s.unlimitedCharms = 0; s.nailMul = 1; s.runSpeed = 0; s.autoMap = 0;
        s.innateCompass = 0; s.innateGeoMagnet = 0; s.journalOneKill = 0; s.keepGeo = 0;
        s.oneHitKills = 0; s.charmsAnywhere = 0; s.damageRecv = 0; s.benchTeleport = 0; s.unlimitedSoul = 0;
        s.dmgCap = 0; s.geoMul = 1; s.hpBars = 0; s.dmgNumbers = 0; s.bossRetry = 0; s.secretRadar = 0; s.fastTrans = 0;
        s.blackBg = 0;   // fix(1.0.1): RESET restores the dimmed gameplay backdrop too
        Save();
        RevertAll();
        Debug.Log("HKTWEAKS reset to defaults (master/skins kept)");
    }

    public static bool SaveState(int n)
    {
        try
        {
            var gm = GameManager.instance; var pd = PlayerData.instance; var hero = HeroController.instance;
            if (gm == null || pd == null || hero == null) return false;
            bool benchWas = pd.atBench; if (forcedBench) pd.atBench = false;   // never bake our force into a state
            var env = new StateEnvelope
            {
                scene = gm.sceneName,
                x = hero.transform.position.x, y = hero.transform.position.y,
                pd = JsonUtility.ToJson(pd),
                sd = SceneData.instance != null ? JsonUtility.ToJson(SceneData.instance) : ""
            };
            if (forcedBench) pd.atBench = benchWas;
            File.WriteAllText(StateSlotPath(n), JsonUtility.ToJson(env));
            Debug.Log($"HKTWEAKS state {n} SAVED scene={env.scene} pos=({env.x:F1},{env.y:F1})");
            return true;
        }
        catch (Exception e) { Debug.Log($"HKTWEAKS state save err {e.Message}"); return false; }
    }

    // Put the player's real dream gate back after a savestate warp has used the fields to spawn us.
    static string gateSaveScene; static float gateSaveX, gateSaveY, gateRestoreAt = -1f;
    static void TickGateRestore()
    {
        if (gateRestoreAt < 0f || Time.unscaledTime < gateRestoreAt) return;
        try
        {
            var pd = PlayerData.instance;
            if (pd != null) { pd.dreamGateScene = gateSaveScene ?? ""; pd.dreamGateX = gateSaveX; pd.dreamGateY = gateSaveY; }
        }
        catch { }
        gateRestoreAt = -1f; gateSaveScene = null;
    }

    // fix(1.0.1g) [user: "LB map main screen still show"]: the restore above only protects FUTURE savestate
    // loads — a save that already took the old behaviour keeps a dreamGateScene forever, and HK's own quick-map
    // (main screen) reads that directly, so it kept drawing a gate there. Without the Dream Gate ability the
    // field cannot mean anything, so clearing it is safe and repairs the save. Never while a warp is pending.
    static void TickGateScrub()
    {
        if (gateRestoreAt >= 0f) return;
        try
        {
            var pd = PlayerData.instance;
            if (pd == null || pd.hasDreamGate || string.IsNullOrEmpty(pd.dreamGateScene)) return;
            Debug.Log($"HKTWEAKS clearing stale dreamGateScene '{pd.dreamGateScene}' (hasDreamGate=false)");
            pd.dreamGateScene = ""; pd.dreamGateX = 0f; pd.dreamGateY = 0f;
        }
        catch { }
    }

    public static bool LoadState(int n)
    {
        try
        {
            var gm = GameManager.instance; var hero = HeroController.instance;
            if (gm == null || hero == null || !HasStateSlot(n)) return false;
            var env = JsonUtility.FromJson<StateEnvelope>(File.ReadAllText(StateSlotPath(n)));
            if (env == null || string.IsNullOrEmpty(env.scene) || string.IsNullOrEmpty(env.pd)) return false;
            var pd = JsonUtility.FromJson<PlayerData>(env.pd);
            if (pd == null) return false;
            pd.atBench = false;
            // spawn point: the dreamgate warp path spawns at (dreamGateX, dreamGateY) in dreamGateScene.
            // fix(1.0.1g) [user: "dreamgate icon render even though i still dont have it"]: hijacking that
            // path OVERWRITES the player's own dream gate and never restored it, so after any savestate load
            // pd.dreamGateScene stayed set — and the bottom map showed a dream-gate marker on a save that has
            // never had the spell. It also destroyed a real gate's location. Stash the true values here and
            // put them back once the warp has consumed them (TickGateRestore).
            gateSaveScene = pd.dreamGateScene; gateSaveX = pd.dreamGateX; gateSaveY = pd.dreamGateY;
            gateRestoreAt = Time.unscaledTime + 2f;
            pd.dreamGateScene = env.scene; pd.dreamGateX = env.x; pd.dreamGateY = env.y;
            PlayerData.instance = pd; gm.playerData = pd; hero.playerData = pd;
            if (!string.IsNullOrEmpty(env.sd))
            {
                var sd = JsonUtility.FromJson<SceneData>(env.sd);
                if (sd != null) { SceneData.instance = sd; gm.sceneData = sd; }
            }
            try { var gc = hero.geoCounter; if (gc != null) gc.playerData = pd; } catch { }
            pdFor = null; anyApplied = true;   // tweak engines re-apply against the fresh PlayerData
            forcedBench = false;
            gm.WarpToDreamGate();
            Debug.Log($"HKTWEAKS state {n} LOADING scene={env.scene} pos=({env.x:F1},{env.y:F1})");
            return true;
        }
        catch (Exception e) { Debug.Log($"HKTWEAKS state load err {e.Message}"); return false; }
    }

    // ---- enemy HP bars + damage numbers (main screen) -------------------------------------------
    // Bars: two 1x1-sprite quads (dark back, red fill) parented to each live HealthManager, fill
    // scaled by hp/firstSeenHp. Numbers: pooled TextMesh objects that float up and fade on each
    // observed hp drop. Both are overlays only — nothing gameplay-side is touched.
    class BarRec { public Transform root, fill; public int max; public int lastHp; }
    static readonly Dictionary<HealthManager, BarRec> bars = new Dictionary<HealthManager, BarRec>();
    static readonly List<HealthManager> barsDead = new List<HealthManager>();
    static float combatScanNext; static Texture2D whiteTex; static Sprite whiteSprite;
    class FloatNum { public Transform t; public TextMesh tm; public float until; }
    static readonly List<FloatNum> nums = new List<FloatNum>();
    static Font legacyFont;

    static Sprite WhiteSprite()
    {
        if (whiteSprite != null) return whiteSprite;
        whiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        whiteTex.SetPixels32(new[] { new Color32(255,255,255,255), new Color32(255,255,255,255), new Color32(255,255,255,255), new Color32(255,255,255,255) });
        whiteTex.Apply(false);
        whiteSprite = Sprite.Create(whiteTex, new Rect(0, 0, 2, 2), new Vector2(0.5f, 0.5f), 2f);   // 1x1 world unit
        return whiteSprite;
    }

    static void CombatOverlayTick(PlayerData pd)
    {
        bool wantBars = S.hpBars == 1, wantNums = S.dmgNumbers == 1;
        if (!wantBars && !wantNums && bars.Count == 0 && nums.Count == 0) return;
        try
        {
            if ((wantBars || wantNums) && Time.unscaledTime >= combatScanNext)
            {
                combatScanNext = Time.unscaledTime + 0.5f;
                var hms = UnityEngine.Object.FindObjectsOfType<HealthManager>();
                for (int i = 0; i < hms.Length; i++)
                {
                    var hm = hms[i];
                    if (hm == null || hm.hp <= 0 || hm.hp >= 5000) continue;
                    if (!bars.ContainsKey(hm))
                        bars[hm] = new BarRec { max = hm.hp, lastHp = hm.hp };
                }
            }
            barsDead.Clear();
            foreach (var kv in bars)
            {
                var hm = kv.Key; var rec = kv.Value;
                if (hm == null || hm.gameObject == null || !hm.gameObject.activeInHierarchy || hm.hp <= 0)
                { if (rec.root != null) UnityEngine.Object.Destroy(rec.root.gameObject); barsDead.Add(hm); continue; }
                if (hm.hp < rec.lastHp)
                {
                    if (wantNums) SpawnNum(hm.transform.position + Vector3.up * 1.6f, rec.lastHp - hm.hp);
                    rec.lastHp = hm.hp;
                }
                else if (hm.hp > rec.lastHp) { rec.lastHp = hm.hp; if (hm.hp > rec.max) rec.max = hm.hp; }
                if (wantBars)
                {
                    if (rec.root == null)
                    {
                        var root = new GameObject("HKTW_bar");
                        root.transform.SetParent(hm.transform, false);
                        root.transform.localPosition = new Vector3(0f, 1.35f, 0f);
                        var bg = new GameObject("bg"); bg.transform.SetParent(root.transform, false);
                        var bgsr = bg.AddComponent<SpriteRenderer>(); bgsr.sprite = WhiteSprite();
                        bgsr.color = new Color(0f, 0f, 0f, 0.62f); bgsr.sortingOrder = 3200;
                        bg.transform.localScale = new Vector3(1.5f, 0.16f, 1f);
                        var fl = new GameObject("fill"); fl.transform.SetParent(root.transform, false);
                        var flsr = fl.AddComponent<SpriteRenderer>(); flsr.sprite = WhiteSprite();
                        flsr.color = new Color(0.92f, 0.25f, 0.2f, 0.92f); flsr.sortingOrder = 3201;
                        fl.transform.localScale = new Vector3(1.44f, 0.10f, 1f);
                        rec.root = root.transform; rec.fill = fl.transform;
                    }
                    float f = Mathf.Clamp01(rec.max > 0 ? (float)hm.hp / rec.max : 0f);
                    rec.fill.localScale = new Vector3(1.44f * f, 0.10f, 1f);
                    rec.fill.localPosition = new Vector3(-0.72f * (1f - f), 0f, 0f);
                    // undo enemy flips/scales so the bar stays screen-sized and readable
                    var pl = hm.transform.lossyScale;
                    rec.root.localScale = new Vector3(pl.x == 0 ? 1f : 1f / pl.x, pl.y == 0 ? 1f : 1f / pl.y, 1f);
                    if (!rec.root.gameObject.activeSelf) rec.root.gameObject.SetActive(true);
                }
                else if (rec.root != null && rec.root.gameObject.activeSelf) rec.root.gameObject.SetActive(false);
            }
            foreach (var d in barsDead) bars.Remove(d);
            // float + fade the numbers
            for (int i = nums.Count - 1; i >= 0; i--)
            {
                var n = nums[i];
                if (n.t == null || Time.unscaledTime > n.until) { if (n.t != null) UnityEngine.Object.Destroy(n.t.gameObject); nums.RemoveAt(i); continue; }
                n.t.position += Vector3.up * (Time.unscaledDeltaTime * 1.6f);
                float rem = n.until - Time.unscaledTime;
                var c = n.tm.color; c.a = Mathf.Clamp01(rem / 0.5f); n.tm.color = c;
            }
        }
        catch { }
    }

    static void SpawnNum(Vector3 pos, int dmg)
    {
        try
        {
            if (legacyFont == null) legacyFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            var go = new GameObject("HKTW_dmg");
            go.transform.position = pos;
            var tm = go.AddComponent<TextMesh>();
            tm.text = dmg.ToString();
            tm.font = legacyFont; tm.fontSize = 44; tm.characterSize = 0.14f;
            tm.anchor = TextAnchor.MiddleCenter; tm.color = new Color(1f, 0.92f, 0.5f, 1f);
            var mr = go.GetComponent<MeshRenderer>();
            if (mr != null && legacyFont != null) { mr.material = legacyFont.material; mr.sortingOrder = 3210; }
            nums.Add(new FloatNum { t = go.transform, tm = tm, until = Time.unscaledTime + 1.1f });
        }
        catch { }
    }

    static void CombatOverlayOff()
    {
        foreach (var kv in bars) if (kv.Value.root != null) { try { UnityEngine.Object.Destroy(kv.Value.root.gameObject); } catch { } }
        bars.Clear();
        for (int i = 0; i < nums.Count; i++) if (nums[i].t != null) { try { UnityEngine.Object.Destroy(nums[i].t.gameObject); } catch { } }
        nums.Clear();
    }

    // ---- boss retry -----------------------------------------------------------------------------
    // Entering a room that contains a BOSS (any HealthManager with hp >= 200) auto-saves an internal
    // practice state (slot 9). Dying in that same room auto-loads it once you are back in control —
    // straight back to the arena entrance with your pre-fight stats, no bench run.
    const int BOSS_SLOT = 9;
    static string bossScene; static bool bossDeathArmed; static float bossCheckNext; static string bossCheckedScene;
    static void BossRetryTick(GameManager gm, PlayerData pd)
    {
        if (S.bossRetry != 1) { bossScene = null; bossDeathArmed = false; return; }
        try
        {
            string sc = gm.sceneName;
            if (sc != bossCheckedScene && Time.unscaledTime >= bossCheckNext)
            {
                bossCheckNext = Time.unscaledTime + 1.5f;   // give the room a moment to spawn its actors
                var hms = UnityEngine.Object.FindObjectsOfType<HealthManager>();
                bool boss = false;
                for (int i = 0; i < hms.Length; i++) if (hms[i] != null && hms[i].hp >= 200 && hms[i].hp < 5000) { boss = true; break; }
                if (boss && bossScene != sc && pd.health > 0)
                {
                    if (SaveState(BOSS_SLOT)) { bossScene = sc; Debug.Log($"HKTWEAKS boss retry: snapshot at '{sc}'"); }
                    bossCheckedScene = sc;
                }
                else if (!boss) bossCheckedScene = sc;
            }
            if (bossScene != null)
            {
                if (!bossDeathArmed && pd.health <= 0 && sc == bossScene) bossDeathArmed = true;   // died IN the arena
                else if (bossDeathArmed && pd.health > 0)
                {
                    var hero = HeroController.instance;
                    if (hero != null && !hero.controlReqlinquished && !gm.IsInSceneTransition)
                    {   // respawn finished -> jump straight back to the arena snapshot
                        bossDeathArmed = false;
                        Debug.Log("HKTWEAKS boss retry: auto-loading arena snapshot");
                        LoadState(BOSS_SLOT);
                    }
                }
            }
        }
        catch { }
    }

    // ---- secret radar ---------------------------------------------------------------------------
    // Pulsing dots over breakable walls / collapsing floors in the CURRENT room, found by their
    // well-known FSM names. Scanned once per room; markers destroyed on scene change / disable.
    static readonly List<Transform> radarMarks = new List<Transform>();
    static string radarScene; static float radarPulseT;
    // fix(176) [user: "secret radar seems not work"]. The old exact-name list was mostly FICTION:
    // dumping every PlayMaker FSM name out of the exported scenes shows the real vocabulary is
    // `breakable_wall_v2`, `break_floor`, `collapse tute`, `Quake Detect`, `Break` — while
    // "quake_floor", "Collapse Small", "collapse_small" and "FSM_break_rock" appear NOWHERE, so in
    // most rooms nothing was ever marked. Match on keywords instead, over BOTH the FSM name and the
    // object name, minus the known decoys (`final_chain_break` is scenery; dust/rubble/particle
    // objects are the break EFFECTS, not the wall).
    static bool RadarMatch(string fsmName, string goName)
    {
        string f = (fsmName ?? "").ToLowerInvariant();
        string g = (goName ?? "").ToLowerInvariant();
        if (f.Contains("chain") || g.Contains("chain")) return false;
        if (g.Contains("dust") || g.Contains("rubble") || g.Contains("particle") || g.Contains("puff")
            || g.Contains("plant") || g.Contains("corpse")) return false;
        if (f.Contains("break") || f.Contains("collaps") || f.Contains("quake")) return true;
        if (g.Contains("breakable") || g.Contains("break wall") || g.Contains("break floor")
            || g.StartsWith("collapser") || g.Contains("secret") || g.Contains("hidden")) return true;
        return false;
    }
    static void SecretRadarTick()
    {
        if (S.secretRadar != 1) { if (radarMarks.Count > 0) RadarOff(); return; }
        try
        {
            string sc = sceneAtHook ?? "";
            if (sc != radarScene)
            {
                RadarOff(); radarScene = sc; radarSeen.Clear();
                var fsms = UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>();
                for (int i = 0; i < fsms.Length; i++)
                {
                    var f = fsms[i]; if (f == null) continue;
                    if (!RadarMatch(f.FsmName, f.gameObject.name)) continue;
                    if (radarSeen.Contains(f.gameObject)) continue;   // one mark per object (walls carry several FSMs)
                    radarSeen.Add(f.gameObject);
                    var go = new GameObject("HKTW_radar");
                    go.transform.position = f.transform.position + Vector3.up * 0.3f;
                    var sr = go.AddComponent<SpriteRenderer>();
                    sr.sprite = WhiteSprite();
                    sr.color = new Color(0.5f, 0.9f, 1f, 0.8f);
                    sr.sortingOrder = 3195;
                    go.transform.localScale = new Vector3(0.28f, 0.28f, 1f);
                    radarMarks.Add(go.transform);
                }
                Debug.Log($"HKTWEAKS radar: {radarMarks.Count} secrets marked in '{sc}'");
            }
            radarPulseT += Time.unscaledDeltaTime * 3.2f;
            float k2 = 0.28f + 0.10f * Mathf.Abs(Mathf.Sin(radarPulseT));
            for (int i = radarMarks.Count - 1; i >= 0; i--)
            {
                var t = radarMarks[i];
                if (t == null) { radarMarks.RemoveAt(i); continue; }
                t.localScale = new Vector3(k2, k2, 1f);
            }
        }
        catch { }
    }

    static readonly HashSet<GameObject> radarSeen = new HashSet<GameObject>();
    static void RadarOff()
    {
        for (int i = 0; i < radarMarks.Count; i++) if (radarMarks[i] != null) { try { UnityEngine.Object.Destroy(radarMarks[i].gameObject); } catch { } }
        radarMarks.Clear(); radarScene = null; radarSeen.Clear();
    }

    // ---- fast room transitions ------------------------------------------------------------------
    // Time.timeScale 2.5x ONLY while a scene transition is in flight (fades, load waits, the hero's
    // walk-in). Nothing gameplay-relevant runs then, and audio pitch is unaffected. HK's own
    // timeScale states (pause = 0, hit-freeze < 1) are never fought: we only raise a ~1.0 scale
    // and only restore a value we set ourselves.
    const float FAST_TS = 2.5f;
    static bool fastApplied;
    static void FastTransTick(GameManager gm)
    {
        try
        {
            if (S.fastTrans != 1) { FastTransOff(); return; }
            bool trans = false;
            try { trans = gm.IsInSceneTransition; } catch { }
            if (!trans) { try { var gs = gm.gameState; trans = gs == GlobalEnums.GameState.EXITING_LEVEL || gs == GlobalEnums.GameState.ENTERING_LEVEL; } catch { } }
            if (trans && !fastApplied && Mathf.Abs(Time.timeScale - 1f) < 0.01f) { Time.timeScale = FAST_TS; fastApplied = true; }
            else if (!trans && fastApplied) FastTransOff();
        }
        catch { }
    }
    static void FastTransOff()
    {
        if (fastApplied) { if (Mathf.Abs(Time.timeScale - FAST_TS) < 0.01f) Time.timeScale = 1f; fastApplied = false; }
    }

    // ---- snapshots ------------------------------------------------------------------------------
    static SlotSnap snapGet(PlayerData pd)
    {
        int slot = 0; try { slot = pd.profileID; } catch { }
        var s = S.snaps.Find(x => x.slot == slot);
        if (s == null) { s = new SlotSnap { slot = slot }; S.snaps.Add(s); }
        return s;
    }

    // ---- engines --------------------------------------------------------------------------------
    static void ApplyCharmCosts(PlayerData pd, bool debug)
    {
        if (appliedCosts == S.charmCosts && S.charmCosts == 0) return;   // vanilla steady state
        var sn = snapGet(pd);
        if (S.charmCosts != 0 && (sn.charmCosts == null || sn.charmCosts.Length < 40))   // JsonUtility round-trips a null array as int[0]
        {   // capture originals once per save (version-proof — no hardcoded vanilla table needed)
            sn.charmCosts = new int[40];
            for (int i = 1; i <= 40; i++) sn.charmCosts[i - 1] = pd.GetInt("charmCost_" + i);
            Save();
        }
        if (appliedCosts == S.charmCosts) return;
        if (S.charmCosts == 0)
        {
            if (sn.charmCosts != null && sn.charmCosts.Length >= 40) { for (int i = 1; i <= 40; i++) pd.SetInt("charmCost_" + i, sn.charmCosts[i - 1]); }
        }
        else
        {
            int v = S.charmCosts == 2 ? 0 : 1;
            for (int i = 1; i <= 40; i++) pd.SetInt("charmCost_" + i, v);
        }
        pd.CalculateNotchesUsed();
        appliedCosts = S.charmCosts;
        if (debug) Debug.Log($"HKTWEAKS charm costs -> mode {S.charmCosts}");
    }

    static void ApplyUnlimitedCharms(PlayerData pd)
    {
        var sn = snapGet(pd);
        if (S.unlimitedCharms == 1)
        {
            if (sn.charmSlots < 0) { sn.charmSlots = pd.charmSlots; Save(); }
            if (pd.charmSlots != 99) pd.charmSlots = 99;
            if (pd.overcharmed) pd.overcharmed = false;
        }
        else if (sn.charmSlots >= 0 && pd.charmSlots == 99)
        {
            pd.charmSlots = sn.charmSlots; sn.charmSlots = -1; Save();
            pd.CalculateNotchesUsed();   // over-equipped charms stay until the next bench (HK's own enforcement) — noted in the pane UI
        }
    }

    static void ApplyNail(PlayerData pd)
    {
        int vanilla = 5 + 4 * pd.nailSmithUpgrades;
        int want = S.nailMul <= 1 ? vanilla : vanilla * S.nailMul;
        if (pd.nailDamage != want)
        {
            pd.nailDamage = want;
            // The slash FSMs CACHE their damage — HK's nailsmith flow broadcasts this event after an
            // upgrade; without it a mid-session change (incl. the x1 revert) never reaches the nail.
            try { PlayMakerFSM.BroadcastEvent("UPDATE NAIL DAMAGE"); } catch { }
        }
    }

    static void ApplyRunSpeed()
    {
        HeroController hero = null; try { hero = HeroController.instance; } catch { }
        if (hero == null) return;
        if (!ReferenceEquals(heroFor, (UnityEngine.Object)hero) || heroRunOrig < 0f)
        { heroFor = hero; heroRunOrig = hero.RUN_SPEED; heroWalkOrig = hero.WALK_SPEED; appliedRun = -1; }
        if (appliedRun == S.runSpeed) return;
        float mul = S.runSpeed == 1 ? 1.25f : S.runSpeed == 2 ? 1.5f : 1f;
        hero.RUN_SPEED = heroRunOrig * mul;
        hero.WALK_SPEED = heroWalkOrig * mul;
        appliedRun = S.runSpeed;
    }

    static void ApplyAutoMap(GameManager gm, PlayerData pd)
    {
        if (S.autoMap != 1) return;
        var sn = snapGet(pd);
        if (sn.hasMap < 0) { sn.hasMap = pd.hasMap ? 1 : 0; sn.hasQuill = pd.hasQuill ? 1 : 0; Save(); }
        if (!pd.hasMap) pd.hasMap = true;
        if (!pd.hasQuill) pd.hasQuill = true;
        string sc = null; try { sc = gm.sceneName; } catch { }
        if (!string.IsNullOrEmpty(sc) && pd.scenesMapped != null && !pd.scenesMapped.Contains(sc)) pd.scenesMapped.Add(sc);
        // area map bool for the CURRENT zone (same zone->bool knowledge the companion map uses)
        string mb = HKDualScreen.MapBoolForCurrentZone();
        if (!string.IsNullOrEmpty(mb) && !pd.GetBool(mb)) pd.SetBool(mb, true);
    }

    // Innate charm effect (compass=2, geo magnet=1): force-equip the charm with its notch cost
    // zeroed, tracked so revert unequips only what WE equipped and restores the original cost.
    static void ApplyInnate(PlayerData pd, int charm, bool want, bool weDid,
                            Action<SlotSnap, int> setWe, Action<SlotSnap, int> setCost, Func<SlotSnap, int> getCost)
    {
        var sn = snapGet(pd);
        bool equipped = pd.equippedCharms != null && pd.equippedCharms.Contains(charm);
        if (want)
        {
            if (equipped && !weDid) return;              // player equipped it themselves — leave it alone
            if (getCost(sn) < 0) { setCost(sn, pd.GetInt("charmCost_" + charm)); Save(); }
            pd.SetInt("charmCost_" + charm, 0);
            if (!equipped)
            {
                pd.EquipCharm(charm);
                pd.SetBool("equippedCharm_" + charm, true);
                setWe(sn, 1); Save();
                pd.CalculateNotchesUsed();
                try { HeroController.instance.CharmUpdate(); } catch { }
            }
        }
        else if (weDid)
        {
            pd.UnequipCharm(charm);
            pd.SetBool("equippedCharm_" + charm, false);
            if (getCost(sn) >= 0 && S.charmCosts == 0) pd.SetInt("charmCost_" + charm, getCost(sn));   // cost tweak owns costs otherwise
            setWe(sn, 0); setCost(sn, -1); Save();
            pd.CalculateNotchesUsed();
            try { HeroController.instance.CharmUpdate(); } catch { }
        }
    }

    static void ApplyJournal(PlayerData pd)
    {
        if (S.journalOneKill != 1) return;
        if (killFields == null)
        {
            var fs = new List<FieldInfo>(); var ns = new List<string>();
            foreach (var f in typeof(PlayerData).GetFields(BindingFlags.Public | BindingFlags.Instance))
                if (f.FieldType == typeof(int) && f.Name.StartsWith("kills", StringComparison.Ordinal))
                { fs.Add(f); ns.Add("killed" + f.Name.Substring(5)); }
            killFields = fs.ToArray(); killNames = ns.ToArray();
            Debug.Log($"HKTWEAKS journal: tracking {killFields.Length} kill counters");
        }
        for (int i = 0; i < killFields.Length; i++)
        {
            int v = (int)killFields[i].GetValue(pd);
            if (v > 0 && pd.GetBool(killNames[i])) killFields[i].SetValue(pd, 0);   // first kill completes the entry
        }
    }

    // geoPool 0->N transition = death just stashed the player's geo into the shade. Give it back
    // immediately and empty the shade's pool (Keep-Me-Geo semantics: no loss, no double-collect).
    static void KeepGeoTick(PlayerData pd)
    {
        int pool = pd.geoPool;
        if (S.keepGeo == 1 && pool > 0 && lastGeoPool <= 0)
        {
            try { HeroController.instance.AddGeoQuietly(pool); } catch { pd.SetInt("geo", pd.GetInt("geo") + pool); }
            pd.geoPool = 0;
            Debug.Log($"HKTWEAKS keepGeo restored {pool} geo");
            pool = 0;
        }
        lastGeoPool = pool;
    }

    static void ApplyOneHit()
    {
        // prune destroyed enemies
        hpDead.Clear();
        foreach (var kv in hpSnap) if (kv.Key == null) hpDead.Add(kv.Key);
        for (int i = 0; i < hpDead.Count; i++) hpSnap.Remove(hpDead[i]);
        if (S.oneHitKills != 1)
        {
            if (hpSnap.Count > 0)   // toggled off: restore surviving enemies' real hp live
            {
                foreach (var kv in hpSnap) if (kv.Key != null && kv.Key.hp == 1) kv.Key.hp = kv.Value;
                hpSnap.Clear();
            }
            return;
        }
        var hms = UnityEngine.Object.FindObjectsOfType<HealthManager>();
        for (int i = 0; i < hms.Length; i++)
        {
            var hm = hms[i];
            if (hm == null || hpSnap.ContainsKey(hm)) continue;
            if (hm.hp <= 1 || hm.hp >= 200) continue;   // >=200 = boss-scale, excluded
            hpSnap[hm] = hm.hp;
            hm.hp = 1;
        }
    }

    // ---- full revert (master off / menu hidden / VANILLA) --------------------------------------
    public static void RevertAll()
    {
        anyApplied = false;
        var pd = PlayerData.instance;
        if (pd == null) { appliedCosts = appliedRun = -1; hpSnap.Clear(); return; }
        try
        {
            var sn = snapGet(pd);
            if (sn.charmCosts != null && sn.charmCosts.Length >= 40) { for (int i = 1; i <= 40; i++) pd.SetInt("charmCost_" + i, sn.charmCosts[i - 1]); }
            if (sn.charmSlots >= 0) { pd.charmSlots = sn.charmSlots; sn.charmSlots = -1; }
            pd.nailDamage = 5 + 4 * pd.nailSmithUpgrades;
            var hero = heroFor as HeroController;
            if (hero != null && heroRunOrig > 0f) { hero.RUN_SPEED = heroRunOrig; hero.WALK_SPEED = heroWalkOrig; }
            if (sn.hasMap == 0) pd.hasMap = false;
            if (sn.hasQuill == 0) pd.hasQuill = false;      // revealed rooms stay — progress is one-way by design
            if (sn.weEquipped2 == 1) ApplyInnate(pd, 2, false, true, (x, v) => x.weEquipped2 = v, (x, c) => x.cost2 = c, x => x.cost2);
            if (sn.weEquipped1 == 1) ApplyInnate(pd, 1, false, true, (x, v) => x.weEquipped1 = v, (x, c) => x.cost1 = c, x => x.cost1);
            foreach (var kv in hpSnap) if (kv.Key != null && kv.Key.hp == 1) kv.Key.hp = kv.Value;
            hpSnap.Clear();
            if (forcedBench) { pd.atBench = false; forcedBench = false; }
            if (forcedInvinc) { pd.isInvincible = false; forcedInvinc = false; }
            lastHealth = -1;
            PlayerData.HKTW_dmgCap = 0; PlayerData.HKTW_geoMul = 1;
            CombatOverlayOff(); RadarOff(); FastTransOff();
            pd.CalculateNotchesUsed();
            Save();
        }
        catch (Exception e) { Debug.Log($"HKTWEAKS revert err {e.Message}"); }
        appliedCosts = appliedRun = -1;
        Debug.Log("HKTWEAKS reverted to vanilla");
    }
}
