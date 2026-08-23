using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

// [GAME OPTIONS] Puts the port's own settings into HK's OWN options screens, so they sit where a player
// looks for settings instead of only in the mod pane.
//
// How HK builds those screens, and why this works:
//  * Every row is a MenuOptionHorizontal (a MenuSelectable) inside a wrapper object. The widget exposes
//    optionList / selectedOptionIndex / optionText, and — the useful part — `localizeText`, which when
//    false draws raw strings, so we need no entry in the game's language sheets.
//  * A row's NAME label is a separate Text driven by AutoLocalizeTextUI, which rewrites it on Awake and
//    OnEnable. Disable that and the caption is ours. Rows carry a second, smaller description Text.
//  * Navigation is explicit and rebuilt wholesale by MenuButtonList.SetupActive() every time a screen is
//    enabled, so one-shot wiring is undone. Both `entries` and `activeSelectables` are private, so we
//    splice our row into the up/down chain and re-assert it each tick.
//
// What we deliberately do NOT do: bind to MenuSetting/GameSettings. HK's Apply and Reset write that whole
// block, and a row claiming a setting type the game does not know could clobber real settings. Our rows
// are inert to that flow and persist to their own file.
static class HKGameOptions
{
    // ---- persisted state (ours; never hkds_layout.json, which stays a hand-edited file) --------------
    [Serializable] class State { public int dualScreen = 1; public string touch = "auto"; }
    static State st = new State();
    static bool loaded, userSetDual;
    static bool dbgOpt;   // mirrors cfg.debug

    static string StatePath => Path.Combine(Application.persistentDataPath, "hkds_options.json");

    static void Load()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            if (!File.Exists(StatePath)) return;
            var s = JsonUtility.FromJson<State>(File.ReadAllText(StatePath));
            if (s != null) { st = s; userSetDual = true; }
        }
        catch { }
    }

    static void Save()
    {
        try { File.WriteAllText(StatePath, JsonUtility.ToJson(st)); userSetDual = true; } catch { }
    }

    // ---- hardware ------------------------------------------------------------------------------------
    // Is there actually a second screen to present on? Probed once, via the same rule HKAux uses to pick
    // its Presentation display (a PRESENTATION display first, then any non-default one), with Unity's own
    // display list as a fallback. On a single-screen phone the dual-screen path is pointless — worse, it
    // hides the HUD on a panel that does not exist — so the setting is forced off and its row greyed out.
    static bool? secondScreen;
    public static bool SecondScreenPresent
    {
        get
        {
            if (secondScreen.HasValue) return secondScreen.Value;
            bool found = false;
            try
            {
                using (var up = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var act = up.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var aux = new AndroidJavaClass("com.radit.hkaux.HKAux"))
                    found = aux.CallStatic<bool>("hasSecondary", act);
            }
            catch { try { found = Display.displays.Length > 1; } catch { } }
            secondScreen = found;
            if (dbgOpt) Debug.Log($"HKDS second screen detected: {found}");
            return found;
        }
    }

    // ---- public accessors (the launcher hub drives the same values these rows edit) -------------------
    public static int Value { get { Load(); return SecondScreenPresent ? st.dualScreen : 0; } }
    public static void SetValue(int v) { Load(); st.dualScreen = Mathf.Clamp(v, 0, 1); Save(); }

    static readonly string[] TOUCH_MODES = { "auto", "on", "off" };
    static int TouchIndex { get { Load(); int i = Array.IndexOf(TOUCH_MODES, (st.touch ?? "auto").ToLowerInvariant()); return i < 0 ? 0 : i; } }
    static void SetTouch(int i) { Load(); st.touch = TOUCH_MODES[Mathf.Clamp(i, 0, TOUCH_MODES.Length - 1)]; Save(); }

    // ---- row registry --------------------------------------------------------------------------------
    class Row
    {
        public string Label, Desc, UnavailableDesc;
        public string[] Options;
        public Func<int> Get; public Action<int> Set;
        public Func<bool> Available;
        public Func<MenuScreen> Screen;
        // runtime
        public GameObject go; public MenuOptionHorizontal opt; public Text label;
        public int last = -1; public Selectable above, below; public bool failed;
    }

    static List<Row> rows;

    static void BuildRegistry()
    {
        if (rows != null) return;
        rows = new List<Row>
        {
            new Row {
                Label = "Dual Screen",
                Desc  = "HUD, map and inventory on the bottom screen.",
                UnavailableDesc = "No second screen detected on this device.",
                Options = new[] { "Off", "On" },
                Get = () => Value, Set = v => SetValue(v),
                Available = () => SecondScreenPresent,
                Screen = () => HKModsMenu.RealGameOptions,
            },
            new Row {
                Label = "Touch Controls",
                Desc  = "On-screen pad. Auto shows it only when no controller is connected.",
                Options = new[] { "Auto", "On", "Off" },
                Get = () => TouchIndex, Set = SetTouch,
                Available = () => true,
                Screen = () => UIManager.instance != null ? UIManager.instance.gamepadMenuScreen : null,
            },
        };
    }

    // ---- per-frame -----------------------------------------------------------------------------------
    public static void Tick(HKLayout cfg, bool debug)
    {
        dbgOpt = debug;
        Load(); BuildRegistry();
        if (cfg != null)
        {
            if (!SecondScreenPresent) cfg.dualScreen = 0;
            else if (userSetDual) cfg.dualScreen = st.dualScreen;
            if (!string.IsNullOrEmpty(st.touch)) cfg.touchControls = st.touch;
        }
        try
        {
            if (UIManager.instance == null) return;
            for (int i = 0; i < rows.Count; i++) TickRow(rows[i], debug);
        }
        catch { }
    }

    static void TickRow(Row r, bool debug)
    {
        if (r.failed) return;
        var screen = r.Screen();
        if (screen == null || !screen.gameObject.activeInHierarchy) return;

        if (r.go == null) Build(screen, r, debug);
        if (r.opt == null) return;

        bool avail = r.Available();
        int want = r.Get();
        if (avail && r.opt.selectedOptionIndex == r.last && want != r.last)
        {   // changed elsewhere (the launcher row) — follow it rather than fight it
            r.opt.SetOptionTo(Mathf.Clamp(want, 0, r.Options.Length - 1)); r.last = r.opt.selectedOptionIndex;
        }
        else if (avail && r.opt.selectedOptionIndex != r.last)
        {
            r.last = r.opt.selectedOptionIndex;
            r.Set(r.last);
            if (debug) Debug.Log($"HKDS options: {r.Label} -> {r.Options[r.last]}");
        }
        ApplyCaptions(r, avail);
        Splice(r);
    }

    // Cheap per-tick re-assert: two string compares unless something actually overwrote our wording.
    static void ApplyCaptions(Row r, bool avail)
    {
        if (r.go == null) return;
        string want = avail ? r.Desc : (r.UnavailableDesc ?? r.Desc);
        if (r.label != null && r.label.text != r.Label) r.label.text = r.Label;
        foreach (var t in r.go.GetComponentsInChildren<Text>(true))
            if (t != null && t != r.opt.optionText && t != r.label && t.text != want) t.text = want;
    }

    // Pick a template row on this screen: a plain On/Off MenuOptionHorizontal. The language row is a
    // MenuLanguageSetting subclass with its own behaviour, so it is skipped.
    static MenuOptionHorizontal PickTemplate(MenuScreen screen)
    {
        MenuOptionHorizontal best = null;
        foreach (var m in screen.GetComponentsInChildren<MenuOptionHorizontal>(true))
        {
            if (m == null || m is MenuLanguageSetting) continue;
            if (m.transform.parent == null) continue;
            if (best == null) best = m;
            if (m.optionList != null && m.optionList.Length == 2) { best = m; break; }
        }
        return best;
    }

    static void Build(MenuScreen screen, Row r, bool debug)
    {
        var template = PickTemplate(screen);
        if (template == null) { r.failed = true; return; }

        var container = template.transform.parent;                 // the wrapper HK toggles as a unit
        var clone = UnityEngine.Object.Instantiate(container.gameObject, container.parent);
        clone.name = "HKDS_" + r.Label.Replace(' ', '_');
        clone.transform.SetSiblingIndex(container.GetSiblingIndex() + 1);
        clone.SetActive(true);

        r.opt = clone.GetComponentInChildren<MenuOptionHorizontal>(true);
        if (r.opt == null) { UnityEngine.Object.Destroy(clone); r.failed = true; return; }

        // Cut every tie to the game's own settings pipeline.
        r.opt.menuSetting = null;                 // never touch GameSettings
        r.opt.applyButton = null;                 // do not light up HK's Apply button
        r.opt.refreshListOnChange = null;
        r.opt.localizeText = false;               // raw strings, no language sheet needed
        r.opt.applySettingOn = MenuOptionHorizontal.ApplyOnType.Scroll;   // takes effect immediately
        foreach (var ms in clone.GetComponentsInChildren<MenuSetting>(true)) UnityEngine.Object.Destroy(ms);
        foreach (var c in clone.GetComponentsInChildren<MenuButtonListCondition>(true)) c.enabled = false;
        // fix [user: "after go back to controller, the main and submain text is change to vibration"]:
        // disabling AutoLocalizeTextUI is not enough — it re-subscribes to GameManager.RefreshLanguageText
        // on enable, and HK also calls RefreshTextFromLocalization() DIRECTLY in places, which ignores the
        // enabled flag. Destroy it outright, and re-assert our captions every tick (below) so nothing that
        // runs on screen re-entry can put the template's wording back.
        foreach (var al in clone.GetComponentsInChildren<AutoLocalizeTextUI>(true)) UnityEngine.Object.Destroy(al);

        // A row has TWO captions: the main label and a smaller description. Pick by font size — the
        // largest caption that is not the value field is the label, the rest are description lines.
        Text main = null;
        foreach (var t in clone.GetComponentsInChildren<Text>(true))
        {
            if (t == null || t == r.opt.optionText) continue;
            if (main == null || t.fontSize > main.fontSize) main = t;
        }
        r.label = main;
        bool avail = r.Available();
        if (r.label != null) r.label.text = r.Label;
        foreach (var t in clone.GetComponentsInChildren<Text>(true))
            if (t != null && t != r.opt.optionText && t != r.label)
                t.text = avail ? r.Desc : (r.UnavailableDesc ?? r.Desc);

        r.opt.optionList = r.Options;
        r.opt.SetOptionTo(avail ? Mathf.Clamp(r.Get(), 0, r.Options.Length - 1) : 0);
        r.opt.interactable = avail;
        r.last = r.opt.selectedOptionIndex;

        // Capture the real neighbours ONCE, before we splice — re-reading them afterwards would find our
        // own row and collapse the chain into a self-loop.
        r.above = template;
        var d = template.navigation.selectOnDown;
        if (d != null && d != r.opt) r.below = d;

        r.go = clone;
        if (debug) Debug.Log($"HKDS options: '{r.Label}' added below '{template.name}' on '{screen.name}'");
    }

    // MenuButtonList.SetupActive() rebuilds the whole ring on every enable, so put ourselves back.
    static void Splice(Row r)
    {
        if (r.opt == null || r.above == null) return;
        var n = r.opt.navigation; n.mode = Navigation.Mode.Explicit;
        n.selectOnUp = r.above; n.selectOnDown = r.below; r.opt.navigation = n;

        var a = r.above.navigation;
        if (a.mode == Navigation.Mode.Explicit && a.selectOnDown != r.opt) { a.selectOnDown = r.opt; r.above.navigation = a; }
        if (r.below != null)
        {
            var b = r.below.navigation;
            if (b.mode == Navigation.Mode.Explicit && b.selectOnUp != r.opt) { b.selectOnUp = r.opt; r.below.navigation = b; }
        }
    }
}
