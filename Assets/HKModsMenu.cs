using System;
using UnityEngine;
using UnityEngine.EventSystems;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine.UI;

// [MODS MENU] Stage 1: a MODS entry on HK's Options screen that opens a screen of our own.
//
// How HK's option screens navigate, and the one trick this rests on:
//  * The Options buttons are MenuButtons carrying an EventTrigger whose persistent call invokes
//    UIManager.UIGoTo<X>Menu(). MenuButton itself only plays the flash and sound.
//  * Each UIGoTo<X>Menu runs HideCurrentMenu() -> ShowMenu(screen) -> SetMenuState(state).
//  * HideCurrentMenu() switches on `menuState` to decide WHICH screen to hide, and MainMenuState is a
//    game enum we cannot extend. A brand-new state is therefore impossible.
//
// So instead of inventing a state, we borrow one: while our screen is up, UIManager.gameOptionsMenuScreen
// temporarily POINTS AT OUR SCREEN and the state is GAME_OPTIONS_MENU. HK's own fade, Back and state
// handling then drive our screen exactly as they drive its own, and the field is restored the moment our
// screen closes. Everything here is public API — no reflection, no re-implemented navigation.
static class HKModsMenu
{
    static GameObject button; static Text buttonLabel; static Selectable btnSel, above, below;
    static MenuScreen screen, realGameOptions;
    static bool swapped, failed, registered, sawOurs;
    static bool dbg;   // mirrors cfg.debug so the helpers below can gate their diagnostics

    const string LABEL = "Mods";

    // The GENUINE Game options screen. While our screen is borrowed into UIManager.gameOptionsMenuScreen,
    // that property points at ours — so anything wanting the real one (HKGameOptions' Dual Screen row) must
    // ask here, or it ends up injecting rows into the Mods screen [user: "dual screen (wrong)"].
    public static MenuScreen RealGameOptions
    {
        get
        {
            if (realGameOptions != null) return realGameOptions;
            var uim = UIManager.instance;
            return uim != null ? uim.gameOptionsMenuScreen : null;
        }
    }

    public static void Tick(bool debug)
    {
        dbg = debug;
        if (failed) return;
        var uim = UIManager.instance;
        if (uim == null) return;
        try
        {
            // fix [user: "still game options after select mods"]: GoToGameOptionsMenu reads
            // gameOptionsMenuScreen only AFTER HideCurrentMenu() completes, which spans several frames. The
            // old condition — "our screen is not active, so it must have closed" — was therefore true during
            // the whole opening transition, and handed the field back BEFORE ShowMenu read it. The real Game
            // screen was shown every time. Restore only once our screen has actually appeared and then been
            // left, which the menu state tells us reliably.
            if (swapped)
            {
                bool showing = screen != null && screen.gameObject.activeInHierarchy;
                if (showing) sawOurs = true;
                else if (sawOurs && uim.menuState != GlobalEnums.MainMenuState.GAME_OPTIONS_MENU)
                {
                    if (realGameOptions != null) uim.gameOptionsMenuScreen = realGameOptions;
                    swapped = false; sawOurs = false;
                }
            }

            // fix [user: "mods still show game options"]: this used to bail out when the OPTIONS screen was
            // inactive — which is exactly the case once our screen is open — so the content tick never ran:
            // no caption re-assert, no value sync, and the Group selector did nothing. Worse, Destroy() is
            // deferred to end of frame, so the row localizers got one last pass and restored the Game wording.
            // Our screen's content is ticked on its own terms; the button work still needs the Options screen.
            TickContent();

            var opts = uim.optionsMenuScreen;
            if (opts == null || !opts.gameObject.activeInHierarchy) return;
            if (button == null) BuildButton(uim, opts, debug);
            if (button == null) return;
            if (buttonLabel != null && buttonLabel.text != LABEL) buttonLabel.text = LABEL;
            if (!registered) Splice();
        }
        catch (Exception e) { failed = true; Debug.Log("HKDS mods menu err " + e.Message); }
    }

    // ---- the entry on the Options screen -------------------------------------------------------------
    static void BuildButton(UIManager uim, MenuScreen opts, bool debug)
    {
        // fix [user: "its stacked with game options, i cannot clicked it, it should below keyboard option"]:
        // these buttons are absolutely positioned, not in a layout group, so a clone lands exactly on top of
        // its template. Collect the real entries top-to-bottom, take the LAST one (Keyboard) as the template,
        // and derive the row spacing from the gap between the existing entries.
        // Identify Back by what it DOES, not by its name: EventTrigger exposes its serialized calls at
        // runtime, so a button that navigates to the main/pause menu (or carries a cancel action) is the
        // Back entry. Matching on the name "back" missed it, and MODS ended up beneath it [user].
        var list = new System.Collections.Generic.List<MenuButton>();
        MenuButton back = null;
        foreach (var b in opts.GetComponentsInChildren<MenuButton>(true))
        {
            if (b == null || b.transform.parent == null) continue;
            // fix [user: "mods below back option ... if it click it go to game settings"]: HK nests the
            // option SUB-screens inside this hierarchy, so an include-inactive search reaches into them —
            // it picked 'ApplyButton' off the Game screen and parented our clone there. Only consider
            // buttons whose own nearest MenuScreen ancestor is this screen.
            if (!BelongsTo(b, opts)) continue;
            string calls = TriggerMethods(b);
            // Identify Back by what it CALLS. Not by cancelAction — MenuButtonList.SetupActive assigns one
            // to every button, so that test classified the whole list as Back and left nothing [log].
            bool isBack = calls.IndexOf("Leave", StringComparison.OrdinalIgnoreCase) >= 0
                       || calls.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0
                       || calls.IndexOf("PauseMenu", StringComparison.OrdinalIgnoreCase) >= 0;
            if (debug) Debug.Log($"HKDS mods: cand '{b.name}' rowY={Ay(RowOf(b)):F0} back={isBack} calls=[{calls}]");
            if (isBack) { back = b; continue; }
            list.Add(b);
        }
        if (debug) Debug.Log($"HKDS mods: options screen='{opts.name}' candidates={list.Count}");
        if (list.Count == 0) { return; }   // do NOT latch failed — the screen may not be built yet
        list.Sort((x, y) => Ay(RowOf(y)).CompareTo(Ay(RowOf(x))));   // top first, measured on the ROW
        MenuButton template = list[list.Count - 1];            // the bottom entry — Keyboard
        float spacing = list.Count >= 2 ? Mathf.Abs(Ay(RowOf(list[0])) - Ay(RowOf(list[1]))) : 60f;
        if (spacing < 1f) spacing = 60f;

        var templateRow = RowOf(template);
        var clone = UnityEngine.Object.Instantiate(templateRow.gameObject, templateRow.parent);
        clone.name = "HKDS_ModsButton";
        clone.transform.SetSiblingIndex(templateRow.GetSiblingIndex() + 1);
        clone.SetActive(true);

        var rt = clone.transform as RectTransform;
        var trt = templateRow as RectTransform;
        bool laidOut = templateRow.parent != null && templateRow.parent.GetComponent<LayoutGroup>() != null;
        if (laidOut) rt = null;   // a layout group owns the placement; sibling order is enough
        if (rt != null && trt != null)
        {
            rt.anchorMin = trt.anchorMin; rt.anchorMax = trt.anchorMax; rt.pivot = trt.pivot;
            rt.sizeDelta = trt.sizeDelta;
            rt.anchoredPosition = trt.anchoredPosition + new Vector2(0f, -spacing);
            // Back usually sits under the list; shift it clear rather than overlapping it.
            if (back != null && RowOf(back) is RectTransform brt
                && Mathf.Abs(brt.anchoredPosition.y - rt.anchoredPosition.y) < spacing * 0.75f)
                brt.anchoredPosition += new Vector2(0f, -spacing);
        }

        // The caption: destroy the localizer outright — disabling is not enough, HK calls
        // RefreshTextFromLocalization() directly in places and that ignores the enabled flag.
        foreach (var al in clone.GetComponentsInChildren<AutoLocalizeTextUI>(true)) UnityEngine.Object.Destroy(al);
        Text main = null;
        foreach (var t in clone.GetComponentsInChildren<Text>(true))
            if (main == null || t.fontSize > main.fontSize) main = t;
        buttonLabel = main;
        if (buttonLabel != null) buttonLabel.text = LABEL;

        // Repoint the EventTrigger at us. Clearing `triggers` drops the serialized call to
        // UIGoTo<X>Menu along with it, so the clone cannot open the screen it was copied from.
        var et = clone.GetComponentInChildren<EventTrigger>(true) ?? clone.AddComponent<EventTrigger>();
        if (et.triggers == null) et.triggers = new System.Collections.Generic.List<EventTrigger.Entry>();
        et.triggers.Clear();
        AddTrigger(et, EventTriggerType.Submit);
        AddTrigger(et, EventTriggerType.PointerClick);
        if (debug) Debug.Log($"HKDS mods: clone calls after clear=[{TriggerMethods(clone.transform)}] (want empty)");

        btnSel = clone.GetComponentInChildren<MenuButton>(true);
        above = template;
        var d = template.navigation.selectOnDown;
        if (d != null && d != btnSel) below = d;

        RegisterEntry(opts, template, btnSel as MenuButton, debug);
        button = clone;
        if (debug) Debug.Log($"HKDS mods: MODS added below '{template.name}' spacing={spacing:F0} y={(clone.transform as RectTransform)?.anchoredPosition.y:F0}");
    }

    // ---- screen content ------------------------------------------------------------------------------
    class ModRow
    {
        public string Label, Desc; public string[] Options;
        public Func<int> Get; public Action<int> Set;
        public MenuOptionHorizontal opt; public Text label; public GameObject row; public int last = -1;
    }

    class Group { public string Name; public ModRow[] Rows; }

    static Group[] groups;
    static readonly List<ModRow> slots = new List<ModRow>();   // the physical rows on screen
    static MenuOptionHorizontal groupOpt; static Text groupLabel; static int groupIdx, groupLast = -1;
    static MenuButton wayOutBtn, resetBtn, applyBtn; static Text backLabel; static MenuButtonList modsList; static Text resetLabel;

    static readonly int[] NAIL = { 1, 2, 3, 5 };
    static readonly int[] GEO  = { 1, 2, 5, 10 };

    // Some tweaks store a real multiplier rather than a row index, so map both ways.
    static int IdxOf(int[] table, int value)
    {
        for (int i = 0; i < table.Length; i++) if (table[i] == value) return i;
        return 0;
    }

    static int TW(Func<int> g) => g();
    // Every tweak is gated behind HKTweaks.EffectiveOn (menuVisible && master). With the master row gone,
    // changing anything here did nothing at all [user: "not change the mechanics"]. Touching a row in this
    // menu is an explicit request to use the mods, so it switches the engine on.
    static void TWSet(Action<int> set, int v)
    {
        set(v);
        HKTweaks.S.menuVisible = 1; HKTweaks.S.master = 1;
        HKTweaks.Save();
    }

    static void BuildGroups()
    {
        if (groups != null) return;
        var S = HKTweaks.S;
        groups = new[]
        {
            new Group { Name = "General", Rows = new[] {
                new ModRow { Label = "Skins", Desc = "Custom Knight skin packs imported from device storage.", Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.skinsOff == 1 ? 0 : 1, Set = v => TWSet(x => HKTweaks.S.skinsOff = x, v == 1 ? 0 : 1) },
                new ModRow { Label = "Black background", Desc = "Pure black on the bottom screen instead of the dimmed mirror.", Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.blackBg, Set = v => TWSet(x => HKTweaks.S.blackBg = x, v) },
            }},
            new Group { Name = "World", Rows = new[] {
                new ModRow { Label = "Run speed", Desc = "How fast the Knight walks and runs.", Options = new[]{"Normal","+25%","+50%"},
                             Get = () => HKTweaks.S.runSpeed, Set = v => TWSet(x => HKTweaks.S.runSpeed = x, v) },
                new ModRow { Label = "Fast transitions", Desc = "Speeds up room-to-room loading.", Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.fastTrans, Set = v => TWSet(x => HKTweaks.S.fastTrans = x, v) },
                new ModRow { Label = "Auto map", Desc = "Fills in rooms as you enter them, without the quill.", Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.autoMap, Set = v => TWSet(x => HKTweaks.S.autoMap = x, v) },
                new ModRow { Label = "Innate compass", Desc = "Shows your position on the map without the charm.", Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.innateCompass, Set = v => TWSet(x => HKTweaks.S.innateCompass = x, v) },
                new ModRow { Label = "Bench teleport", Desc = "Tap a bench pin on the map to travel there.", Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.benchTeleport, Set = v => TWSet(x => HKTweaks.S.benchTeleport = x, v) },
                new ModRow { Label = "Secret radar", Desc = "Marks breakable walls and hidden floors.", Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.secretRadar, Set = v => TWSet(x => HKTweaks.S.secretRadar = x, v) },
            }},
            new Group { Name = "Combat", Rows = new[] {
                new ModRow { Label = "Nail damage", Desc = "Multiplies the damage your nail deals.",
                             Options = new[]{"x1","x2","x3","x5"},
                             Get = () => IdxOf(NAIL, HKTweaks.S.nailMul), Set = v => TWSet(x => HKTweaks.S.nailMul = x, NAIL[Mathf.Clamp(v,0,NAIL.Length-1)]) },
                new ModRow { Label = "Damage taken", Desc = "Vanilla, keep your masks, or ignore damage entirely.",
                             Options = new[]{"Normal","No mask loss","Invincible"},
                             Get = () => HKTweaks.S.damageRecv, Set = v => TWSet(x => HKTweaks.S.damageRecv = x, v) },
                new ModRow { Label = "Damage cap", Desc = "Any single hit costs at most one mask.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.dmgCap, Set = v => TWSet(x => HKTweaks.S.dmgCap = x, v) },
                new ModRow { Label = "One-hit kills", Desc = "Enemies die to a single nail strike.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.oneHitKills, Set = v => TWSet(x => HKTweaks.S.oneHitKills = x, v) },
                new ModRow { Label = "Unlimited soul", Desc = "Keeps the soul gauge topped up.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.unlimitedSoul, Set = v => TWSet(x => HKTweaks.S.unlimitedSoul = x, v) },
            }},
            new Group { Name = "Encounters", Rows = new[] {
                new ModRow { Label = "Enemy health bars", Desc = "Shows a bar above each enemy on the main screen.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.hpBars, Set = v => TWSet(x => HKTweaks.S.hpBars = x, v) },
                new ModRow { Label = "Damage numbers", Desc = "Floats the damage dealt on every hit.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.dmgNumbers, Set = v => TWSet(x => HKTweaks.S.dmgNumbers = x, v) },
                new ModRow { Label = "Boss retry", Desc = "Snapshots at a boss arena and reloads it on death.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.bossRetry, Set = v => TWSet(x => HKTweaks.S.bossRetry = x, v) },
            }},
            new Group { Name = "Charms", Rows = new[] {
                new ModRow { Label = "Equip anywhere", Desc = "Change charms without resting at a bench.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.charmsAnywhere, Set = v => TWSet(x => HKTweaks.S.charmsAnywhere = x, v) },
                new ModRow { Label = "Charm costs", Desc = "Notch cost of every charm.",
                             Options = new[]{"Normal","All cost 1","Free"},
                             Get = () => HKTweaks.S.charmCosts, Set = v => TWSet(x => HKTweaks.S.charmCosts = x, v) },
                new ModRow { Label = "Unlimited notches", Desc = "Never run out of notches.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.unlimitedCharms, Set = v => TWSet(x => HKTweaks.S.unlimitedCharms = x, v) },
            }},
            new Group { Name = "Save states", Rows = new[] {
                new ModRow { Label = "Slot", Desc = "Which of the four quick-save slots to act on.",
                             Options = new[]{"1","2","3","4"},
                             Get = () => Mathf.Clamp(HKTweaks.S.stateSlot - 1, 0, 3), Set = v => TWSet(x => HKTweaks.S.stateSlot = x, v + 1) },
                new ModRow { Label = "Save to slot", Desc = "Writes the current game into the chosen slot.",
                             Options = new[]{"\u2014","Run"}, Get = () => 0, Set = v => { if (v == 1) DoState(0); } },
                new ModRow { Label = "Load from slot", Desc = "Restores the game saved in the chosen slot.",
                             Options = new[]{"\u2014","Run"}, Get = () => 0, Set = v => { if (v == 1) DoState(1); } },
                new ModRow { Label = "Delete slot", Desc = "Erases the state stored in the chosen slot.",
                             Options = new[]{"\u2014","Run"}, Get = () => 0, Set = v => { if (v == 1) DoState(2); } },
            }},
            new Group { Name = "Economy", Rows = new[] {
                new ModRow { Label = "Geo magnet", Desc = "Draws dropped geo towards you, like the charm.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.innateGeoMagnet, Set = v => TWSet(x => HKTweaks.S.innateGeoMagnet = x, v) },
                new ModRow { Label = "Keep geo on death", Desc = "Dying no longer drops your geo.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.keepGeo, Set = v => TWSet(x => HKTweaks.S.keepGeo = x, v) },
                new ModRow { Label = "Journal in one kill", Desc = "Completes a journal entry on the first kill.",
                             Options = new[]{"Off","On"},
                             Get = () => HKTweaks.S.journalOneKill, Set = v => TWSet(x => HKTweaks.S.journalOneKill = x, v) },
                new ModRow { Label = "Geo multiplier", Desc = "Multiplies the geo enemies drop.",
                             Options = new[]{"x1","x2","x5","x10"},
                             Get = () => IdxOf(GEO, HKTweaks.S.geoMul), Set = v => TWSet(x => HKTweaks.S.geoMul = x, GEO[Mathf.Clamp(v,0,GEO.Length-1)]) },
            }},
        };
    }

    // Repurpose the cloned screen's own rows: row 0 becomes the Group selector, the rest become value rows.
    // Extra rows are cloned from the last one and spaced by the gap the screen already uses.
    static void BuildRows(GameObject screenGo)
    {
        BuildGroups();
        var found = new List<MenuOptionHorizontal>();
        foreach (var mo in screenGo.GetComponentsInChildren<MenuOptionHorizontal>(true))
        {
            if (mo == null || mo.transform.parent == null) continue;
            // The language row is a MenuLanguageSetting: it repopulates its own option list, so our
            // "Group" entries were replaced by English/Espanol [user]. Hide it and never use it as a slot.
            if (mo is MenuLanguageSetting) { RowOf(mo).gameObject.SetActive(false); continue; }
            found.Add(mo);
        }
        if (dbg) Debug.Log($"HKDS mods: BuildRows found={found.Count}");
        if (found.Count == 0) return;
        found.Sort((a, b) => Ay(RowOf(b)).CompareTo(Ay(RowOf(a))));

        int need = 1; foreach (var g in groups) need = Mathf.Max(need, g.Rows.Length + 1);
        float gap = found.Count >= 2 ? Mathf.Abs(Ay(RowOf(found[0])) - Ay(RowOf(found[1]))) : 60f;
        if (gap < 1f) gap = 60f;

        while (found.Count < need)
        {
            var lastRow = RowOf(found[found.Count - 1]);
            var c = UnityEngine.Object.Instantiate(lastRow.gameObject, lastRow.parent);
            c.name = "HKDS_ModRow" + found.Count;
            c.transform.SetSiblingIndex(lastRow.GetSiblingIndex() + 1);
            var crt = c.transform as RectTransform; var lrt = lastRow as RectTransform;
            if (crt != null && lrt != null) crt.anchoredPosition = lrt.anchoredPosition + new Vector2(0f, -gap);
            var mo2 = c.GetComponentInChildren<MenuOptionHorizontal>(true);
            if (mo2 == null) { UnityEngine.Object.Destroy(c); break; }
            found.Add(mo2);
        }

        slots.Clear();
        for (int i = 0; i < found.Count; i++)
        {
            var mo = found[i];
            Prep(mo);
            if (i == 0) { groupOpt = mo; groupLabel = LabelOf(mo); }
            else slots.Add(new ModRow { opt = mo, label = LabelOf(mo), row = RowOf(mo).gameObject });
        }
        if (groupOpt != null)
        {
            var names = new string[groups.Length];
            for (int i = 0; i < groups.Length; i++) names[i] = groups[i].Name;
            groupOpt.optionList = names; groupOpt.SetOptionTo(0); groupLast = 0;
            if (groupLabel != null) groupLabel.text = "Group";
        }
        // [user] Reuse the screen's own "Reset to default" as the mods reset: it puts every tweak back to
        // vanilla, which is what a master switch was really for — so the Mods master row is gone.
        if (resetBtn != null)
        {
            RowOf(resetBtn).gameObject.SetActive(true);
            foreach (var al in RowOf(resetBtn).GetComponentsInChildren<AutoLocalizeTextUI>(true)) UnityEngine.Object.Destroy(al);
            // Search under the BUTTON, not its row: Defaults and Apply share a container, so a row-level
            // search returned the same Text for both and "Reset mods" was overwritten with "Back" [user].
            Text rl = null;
            foreach (var t in resetBtn.GetComponentsInChildren<Text>(true))
                if (rl == null || t.fontSize > rl.fontSize) rl = t;
            resetLabel = rl;
            if (resetLabel != null) resetLabel.text = RESET_LABEL;
            var ret = resetBtn.GetComponentInChildren<EventTrigger>(true) ?? resetBtn.gameObject.AddComponent<EventTrigger>();
            if (ret.triggers == null) ret.triggers = new List<EventTrigger.Entry>();
            ret.triggers.Clear();
            AddTriggerTo(ret, EventTriggerType.Submit, DoReset);
            AddTriggerTo(ret, EventTriggerType.PointerClick, DoReset);
        }
        if (wayOutBtn == null && applyBtn != null)
        {
            wayOutBtn = applyBtn;
            RowOf(applyBtn).gameObject.SetActive(true);
            foreach (var al in RowOf(applyBtn).GetComponentsInChildren<AutoLocalizeTextUI>(true)) UnityEngine.Object.Destroy(al);
            Text bl = null;
            foreach (var t in applyBtn.GetComponentsInChildren<Text>(true))
                if (bl == null || t.fontSize > bl.fontSize) bl = t;
            backLabel = bl;
            if (backLabel != null) backLabel.text = BACK_LABEL;
            var bet = applyBtn.GetComponentInChildren<EventTrigger>(true) ?? applyBtn.gameObject.AddComponent<EventTrigger>();
            if (bet.triggers == null) bet.triggers = new List<EventTrigger.Entry>();
            bet.triggers.Clear();
            AddTriggerTo(bet, EventTriggerType.Submit, GoBack);
            AddTriggerTo(bet, EventTriggerType.PointerClick, GoBack);
        }
        RebuildEntries(screenGo);
        if (dbg) Debug.Log($"HKDS mods: rows ready slots={slots.Count} groupOpt={(groupOpt != null)}");
        ApplyGroup();
    }

    // Replace the cloned screen's MenuButtonList entries with OUR rows. Deactivating the leftovers is not
    // enough: SetupActive() calls SetActive(true) on every entry it holds, which is why "Reset to default"
    // kept coming back [user]. Entries also drive the navigation ring and the selection memory, so with the
    // stale ones gone and ours in, the screen becomes selectable again [user: "cannot select anything"].
    static void RebuildEntries(GameObject screenGo)
    {
        try
        {
            var fi = typeof(MenuButtonList).GetField("entries", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi == null) return;
            var mbl = screenGo.GetComponentInChildren<MenuButtonList>(true);
            if (mbl == null) return;

            var arr = fi.GetValue(mbl) as Array;
            var entryType = arr != null && arr.Length > 0 ? arr.GetType().GetElementType() : null;
            if (entryType == null) return;
            var selFi = entryType.GetField("selectable", BindingFlags.Instance | BindingFlags.NonPublic);
            if (selFi == null) return;

            var wanted = new List<Selectable>();
            if (groupOpt != null) wanted.Add(groupOpt);
            foreach (var s2 in slots) if (s2.opt != null) wanted.Add(s2.opt);
            if (resetBtn != null) wanted.Add(resetBtn);
            if (wayOutBtn != null) wanted.Add(wayOutBtn);

            var narr = Array.CreateInstance(entryType, wanted.Count);
            for (int i = 0; i < wanted.Count; i++)
            {
                var e = Activator.CreateInstance(entryType, true);
                selFi.SetValue(e, wanted[i]);
                narr.SetValue(e, i);
            }
            fi.SetValue(mbl, narr);
            modsList = mbl;
            mbl.SetupActive();

            if (screen != null && groupOpt != null) screen.defaultHighlight = groupOpt;
            if (dbg) Debug.Log($"HKDS mods: entries rebuilt = {wanted.Count} (selector + {slots.Count} rows + way-out)");
        }
        catch (Exception e) { Debug.Log("HKDS mods: rebuild entries failed — " + e.Message); }
    }

    static void Prep(MenuOptionHorizontal mo)
    {
        mo.menuSetting = null; mo.applyButton = null; mo.refreshListOnChange = null;
        mo.localizeText = false;
        mo.applySettingOn = MenuOptionHorizontal.ApplyOnType.Scroll;
        foreach (var al in mo.transform.parent.GetComponentsInChildren<AutoLocalizeTextUI>(true)) UnityEngine.Object.Destroy(al);
    }

    static Text LabelOf(MenuOptionHorizontal mo)
    {
        Text main = null;
        foreach (var t in mo.transform.parent.GetComponentsInChildren<Text>(true))
        {
            if (t == null || t == mo.optionText) continue;
            if (main == null || t.fontSize > main.fontSize) main = t;
        }
        return main;
    }

    // Point the value rows at the selected group, hiding any spare rows.
    static void ApplyGroup()
    {
        if (groups == null) return;
        var g = groups[Mathf.Clamp(groupIdx, 0, groups.Length - 1)];
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            bool used = i < g.Rows.Length;
            if (s.row != null) s.row.SetActive(used);
            if (!used) { s.Label = null; s.Get = null; s.Set = null; continue; }
            var def = g.Rows[i];
            s.Label = def.Label; s.Desc = def.Desc; s.Options = def.Options; s.Get = def.Get; s.Set = def.Set;
            if (s.label != null) s.label.text = def.Label;
            SetDesc(s, def.Label == "Slot" ? SlotDesc() : def.Desc);
            s.opt.optionList = def.Options;
            s.opt.SetOptionTo(Mathf.Clamp(def.Get(), 0, def.Options.Length - 1));
            s.last = s.opt.selectedOptionIndex;
        }
        // fix [user: "can only tap below until auto map, after that it return back to group"]: SetupActive
        // SKIPS inactive entries, and the ring was built while the first group's spare rows were switched
        // off — so it froze at selector + 3. Rebuild it whenever the visible row count changes.
        if (modsList != null) modsList.SetupActive();
    }

    // The smaller caption under a row's title. It kept the wording of whatever Game-options row we
    // repurposed [user: "the submain text is all wrong too"], so set it explicitly — blank if we have none.
    static string SlotDesc()
    {
        int n = Mathf.Clamp(HKTweaks.S.stateSlot, 1, 4);
        return HKTweaks.HasStateSlot(n) ? $"Slot {n} holds a saved state." : $"Slot {n} is empty.";
    }

    static void SetDesc(ModRow s, string desc)
    {
        if (s.opt == null) return;
        foreach (var t in s.opt.transform.parent.GetComponentsInChildren<Text>(true))
            if (t != null && t != s.opt.optionText && t != s.label) t.text = desc ?? "";
    }

    // Per-frame while our screen is up: follow the group selector and commit row changes.
    static Text titleText;

    static void TickContent()
    {
        if (screen == null || !screen.gameObject.activeInHierarchy || groupOpt == null) return;
        if (titleText != null && titleText.text != LABEL) titleText.text = LABEL;
        if (groupLabel != null && groupLabel.text != "Group") groupLabel.text = "Group";
        if (resetLabel != null && resetLabel.text != RESET_LABEL) resetLabel.text = RESET_LABEL;
        if (backLabel != null && backLabel.text != BACK_LABEL) backLabel.text = BACK_LABEL;
        if (groupOpt.selectedOptionIndex != groupLast)
        {
            groupLast = groupOpt.selectedOptionIndex; groupIdx = groupLast; ApplyGroup();
            if (groupLabel != null) groupLabel.text = "Group";
            return;
        }
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (s.Get == null || s.opt == null || !s.opt.gameObject.activeInHierarchy) continue;
            if (s.label != null && s.Label != null && s.label.text != s.Label) s.label.text = s.Label;
            if (s.Desc != null) SetDesc(s, s.Desc);
            if (s.opt.selectedOptionIndex != s.last) { s.last = s.opt.selectedOptionIndex; s.Set(s.last); }
            else { int w = s.Get(); if (w != s.last) { s.opt.SetOptionTo(Mathf.Clamp(w, 0, s.Options.Length - 1)); s.last = s.opt.selectedOptionIndex; } }
        }
    }

    // Which MenuScreen does this object actually live on? (The sub-screens are nested, so a plain
    // GetComponentsInChildren walks straight into them.)
    // The row container: option buttons are centred at y=0 inside their own wrapper, and the wrapper is
    // what carries the vertical placement.
    static Transform RowOf(Component c) => c.transform.parent != null ? c.transform.parent : c.transform;

    static string OwnerName(Component c)
    {
        for (var t = c.transform; t != null; t = t.parent)
        {
            var ms = t.GetComponent<MenuScreen>();
            if (ms != null) return ms.name;
        }
        return "<none>";
    }

    // How many parents up from the screen this object sits (-1 = not under it at all).
    static int Depth(Component c, MenuScreen screen)
    {
        int d = 0;
        for (var t = c.transform; t != null; t = t.parent, d++)
            if (t == screen.transform) return d;
        return -1;
    }

    static bool BelongsTo(Component c, MenuScreen screen)
    {
        for (var t = c.transform; t != null; t = t.parent)
        {
            var ms = t.GetComponent<MenuScreen>();
            if (ms != null) return ms == screen;
        }
        return false;
    }

    // Every serialized method name on a button's EventTrigger, so we can tell what it actually does.
    static string TriggerMethods(Component c)
    {
        try
        {
            var et = c.GetComponentInChildren<EventTrigger>(true);
            if (et == null || et.triggers == null) return "";
            string s = "";
            foreach (var e in et.triggers)
            {
                if (e == null || e.callback == null) continue;
                int n = e.callback.GetPersistentEventCount();
                for (int i = 0; i < n; i++) s += e.callback.GetPersistentMethodName(i) + ";";
            }
            return s;
        }
        catch { return ""; }
    }

    static float Ay(Component c)
    {
        var r = c.transform as RectTransform;
        return r != null ? r.anchoredPosition.y : c.transform.localPosition.y;
    }

    const string RESET_LABEL = "Reset mods";
    const string BACK_LABEL  = "Back";

    static void GoBack()
    {
        try { var uim = UIManager.instance; if (uim != null) uim.UIGoToOptionsMenu(); }
        catch (Exception e) { Debug.Log("HKDS mods: back failed " + e.Message); }
    }

    // 0 save, 1 load, 2 delete — run against the slot chosen on the Slot row.
    static void DoState(int action)
    {
        int n = Mathf.Clamp(HKTweaks.S.stateSlot, 1, 4);
        try
        {
            switch (action)
            {
                case 0: { bool ok = HKTweaks.SaveState(n);        if (dbg) Debug.Log($"HKDS mods: save state {n} -> {ok}"); break; }
                case 1: { bool ok = HKTweaks.LoadState(n);        if (dbg) Debug.Log($"HKDS mods: load state {n} -> {ok}"); break; }
                default: { bool ok = HKTweaks.DeleteStateSlot(n); if (dbg) Debug.Log($"HKDS mods: delete state {n} -> {ok}"); break; }
            }
        }
        catch (Exception e) { Debug.Log("HKDS mods: state action failed " + e.Message); }
    }

    static void DoReset()
    {
        try
        {
            HKTweaks.ResetTweaks();
            // ResetTweaks deliberately keeps master/skins, but here Reset means "back to vanilla" — the job
            // the removed master row used to do [user] — so switch the engine off as well.
            HKTweaks.S.master = 0; HKTweaks.S.menuVisible = 0; HKTweaks.Save();
            ApplyGroup();               // pull every visible row back from the freshly cleared state
            if (dbg) Debug.Log("HKDS mods: tweaks reset to vanilla");
        }
        catch (Exception e) { Debug.Log("HKDS mods: reset failed " + e.Message); }
    }

    static void AddTriggerTo(EventTrigger et, EventTriggerType type, Action fn)
    {
        var e = new EventTrigger.Entry { eventID = type };
        e.callback.AddListener(_ => fn());
        et.triggers.Add(e);
    }

    static void AddTrigger(EventTrigger et, EventTriggerType type)
    {
        var e = new EventTrigger.Entry { eventID = type };
        e.callback.AddListener(_ => Open());
        et.triggers.Add(e);
    }

    // ---- opening our screen --------------------------------------------------------------------------
    static void Open()
    {
        var uim = UIManager.instance;
        if (uim == null) return;
        try
        {
            EnsureScreen(uim);
            if (screen == null) return;
            if (!swapped) { realGameOptions = uim.gameOptionsMenuScreen; swapped = true; }
            uim.gameOptionsMenuScreen = screen;                 // borrow the state, see the header note
            if (dbg) Debug.Log($"HKDS mods: opening ours='{screen.name}' field='{uim.gameOptionsMenuScreen?.name}' real='{realGameOptions?.name}'");
            uim.StartCoroutine(uim.GoToGameOptionsMenu());      // HK's own hide -> show -> set-state
        }
        catch (Exception e) { Debug.Log("HKDS mods open err " + e.Message); }
    }

    static void EnsureScreen(UIManager uim)
    {
        if (screen != null) return;
        var src = realGameOptions != null ? realGameOptions : uim.gameOptionsMenuScreen;
        if (src == null) return;

        var go = UnityEngine.Object.Instantiate(src.gameObject, src.transform.parent);
        go.name = "HKDS_ModsScreen";
        go.SetActive(false);
        screen = go.GetComponent<MenuScreen>();
        if (screen == null) { UnityEngine.Object.Destroy(go); return; }

        // Strip the borrowed content: the Game rows and the scripts that drive them. GameMenuOptions and
        // MenuButtonList both hold references to rows we are about to delete, and would throw on enable.
        // Keep the rows: they already carry the screen's layout, and leaving MenuButtonList's entries valid
        // means navigation and the last-selected memory keep working. Only the scripts that would drive them
        // against GameSettings are removed.
        foreach (var gmo in go.GetComponentsInChildren<GameMenuOptions>(true)) UnityEngine.Object.Destroy(gmo);
        foreach (var ms in go.GetComponentsInChildren<MenuSetting>(true)) UnityEngine.Object.Destroy(ms);
        // The clone also carries Game options' own Apply and "Reset to default" buttons, which crowded the
        // last row [user]. Hide anything that is not the way out.
        foreach (var b in go.GetComponentsInChildren<MenuButton>(true))
        {
            if (b == null) continue;
            string calls = TriggerMethods(b).ToLowerInvariant();
            string nm = b.name.ToLowerInvariant();
            bool wayOut = calls.Contains("leave") || calls.Contains("back")
                       || calls.Contains("mainmenu") || calls.Contains("pausemenu") || calls.Contains("optionsmenu");
            bool isReset = !wayOut && (nm.Contains("reset") || nm.Contains("default")
                                    || calls.Contains("reset") || calls.Contains("default"));
            if (dbg) Debug.Log($"HKDS mods: screenbtn '{b.name}' wayOut={wayOut} reset={isReset} calls=[{calls}]");
            if (wayOut) { wayOutBtn = b; continue; }
            if (isReset) { resetBtn = b; continue; }
            // The Game options screen ships only Defaults and Apply — there is no Back button, you leave
            // with Cancel [log]. Repurpose Apply as a real Back so the way out is selectable [user].
            if (applyBtn == null && (nm.Contains("apply") || calls.Contains("apply"))) { applyBtn = b; continue; }
            RowOf(b).gameObject.SetActive(false);
        }
        BuildRows(go);

        // Title: ours, and immune to re-localization.
        foreach (var al in go.GetComponentsInChildren<AutoLocalizeTextUI>(true)) UnityEngine.Object.Destroy(al);
        if (screen.title != null)
        {
            Text t = null;
            foreach (var x in screen.title.GetComponentsInChildren<Text>(true))
                if (t == null || x.fontSize > t.fontSize) t = x;
            if (t != null) { t.text = LABEL; titleText = t; }
        }
        if (dbg) Debug.Log($"HKDS mods: screen cloned '{go.name}' title={(screen.title != null)} rows={go.GetComponentsInChildren<MenuOptionHorizontal>(true).Length}");
    }

    // Register our row as a real MenuButtonList entry. That is what makes HK treat it as one of its own:
    // SetupActive() then includes it in the navigation ring AND subscribes OnSelected, which drives
    // `lastSelected` — the memory that puts the highlight back on the entry you came from. Without this the
    // highlight returned to Keyboard instead of MODS [user]. `entries` and its Entry type are private, so
    // this is the one place reflection is warranted; on failure we fall back to the manual splice.
    static void RegisterEntry(MenuScreen opts, MenuButton template, MenuButton ours, bool debug)
    {
        if (registered || ours == null) return;
        try
        {
            var fi = typeof(MenuButtonList).GetField("entries", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi == null) return;

            foreach (var mbl in opts.GetComponentsInChildren<MenuButtonList>(true))
            {
                var arr = fi.GetValue(mbl) as Array;
                if (arr == null || arr.Length == 0) continue;
                var entryType = arr.GetType().GetElementType();
                var selFi = entryType.GetField("selectable", BindingFlags.Instance | BindingFlags.NonPublic);
                if (selFi == null) continue;

                int at = -1;
                for (int i = 0; i < arr.Length; i++)
                    if (selFi.GetValue(arr.GetValue(i)) as Selectable == template) { at = i + 1; break; }
                if (at < 0) continue;          // not the list holding our template — keep looking

                var ne = Activator.CreateInstance(entryType, true);
                selFi.SetValue(ne, ours);

                var items = new List<object>();
                for (int i = 0; i < arr.Length; i++) items.Add(arr.GetValue(i));
                items.Insert(Mathf.Clamp(at, 0, items.Count), ne);

                var narr = Array.CreateInstance(entryType, items.Count);
                for (int i = 0; i < items.Count; i++) narr.SetValue(items[i], i);
                fi.SetValue(mbl, narr);
                mbl.SetupActive();             // rebuild the ring with us in it
                registered = true;
                if (debug) Debug.Log($"HKDS mods: registered as entry {at} of {items.Count} on '{mbl.name}'");
                return;
            }
        }
        catch (Exception e) { Debug.Log("HKDS mods: entry register failed, using manual splice — " + e.Message); }
    }

    // The Options screen rebuilds its navigation ring on every enable, so put ourselves back each tick.
    static void Splice()
    {
        if (btnSel == null || above == null) return;
        var n = btnSel.navigation; n.mode = Navigation.Mode.Explicit;
        n.selectOnUp = above; n.selectOnDown = below; btnSel.navigation = n;

        var a = above.navigation;
        if (a.mode == Navigation.Mode.Explicit && a.selectOnDown != btnSel) { a.selectOnDown = btnSel; above.navigation = a; }
        if (below != null)
        {
            var b = below.navigation;
            if (b.mode == Navigation.Mode.Explicit && b.selectOnUp != btnSel) { b.selectOnUp = btnSel; below.navigation = b; }
        }
    }
}
