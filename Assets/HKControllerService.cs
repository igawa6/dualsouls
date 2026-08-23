using System.Collections;
using UnityEngine;
using GlobalEnums;   // GamepadType — direct reference into the game assembly (AssemblyXCSharp.dll)
// NB: do NOT `using UnityEngine.SceneManagement` — the game assembly has its own global `SceneManager`
// (and `Scene`) that shadow Unity's, so SceneManagement types are fully-qualified below.

// Plug-and-play controller service. Boots the Java VID/PID detector (HKController.java), and drives HK's
// glyph/mapping family by writing InputHandler.activeGamepadType DIRECTLY (no reflection) — the only lever
// that works on Android, where HK's own SetActiveGamepadType hardcodes XBOX_360. All references bind at
// compile time (proven by the v0.99999k probe).
public class HKControllerService : MonoBehaviour
{
    // Type ordinals must match HKController.java: 0 NONE, 1 XBOX, 2 PS4, 3 PS5, 4 NINTENDO, 5 UNKNOWN.
    public const int T_NONE = 0, T_XBOX = 1, T_PS4 = 2, T_PS5 = 3, T_NINTENDO = 4, T_UNKNOWN = 5;

    // Pushed from HKDualScreen config. "AUTO" = use the detector; else force a family for testing / preference.
    public static string ForceType = "AUTO";   // AUTO | NINTENDO | XBOX | XBOX_ONE | PS4 | PS5 | NONE
    public static string TouchMode = "auto";    // P4: auto (show only when no gamepad) | on | off
    // Nintendo GLYPHS but WESTERN menu accept/reject (A=Submit, B=Cancel). HK hard-couples Nintendo glyphs to
    // JapaneseStyle menu logic (jump=Cancel) — DesktopPlatform.GetAcceptRejectInputStyle returns Japanese for the
    // 4 Switch types, which are the exact 4 types that draw Nintendo glyphs. This forces IsControllerImplicit
    // (so HK uses the explicit menuSubmit/menuCancel bindings, not the Japanese jump/cast fallthrough) and rebinds
    // menuSubmit=A / menuCancel=B — so the map-zoom A/B glyph and the buttons finally agree, and A never "quits".
    public static bool WesternAccept = true;

    AndroidJavaClass ctrl;
    int lastSeq = int.MinValue;
    float nextPoll, nextReassert;
    GamepadType lastApplied = (GamepadType)(-1);
    int detType = T_NONE; bool detHas = false; int detVid, detPid; string detName = "";
    bool hookedDevice;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Boot()
    {
        var go = new GameObject("HKControllerService");
        DontDestroyOnLoad(go);
        go.AddComponent<HKControllerService>();
    }

    void OnEnable() { UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnScene; }
    void OnDisable() { UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnScene; }
    // HK re-runs SetActiveGamepadType on scene load → re-assert our family after.
    void OnScene(UnityEngine.SceneManagement.Scene s, UnityEngine.SceneManagement.LoadSceneMode m)
    {
        lastApplied = (GamepadType)(-1);
        // HK re-runs SetActiveGamepadType -> SetupGamepadUIInputActions (a coroutine) on scene load, which
        // resets the menu bindings to Japanese for the Switch glyph type. Re-assert Western a beat later.
        if (WesternAccept && isActiveAndEnabled) StartCoroutine(RebindMenuWesternSoon());
    }

    void Start()
    {
        try
        {
            if (Application.platform == RuntimePlatform.Android)
            {
                using (var up = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var act = up.GetStatic<AndroidJavaObject>("currentActivity"))
                {
                    ctrl = new AndroidJavaClass("com.radit.hkaux.HKController");
                    ctrl.CallStatic<bool>("start", act);
                }
                Debug.Log("HKController service started");
            }
        }
        catch (System.Exception e) { Debug.Log("HKController start err " + e.Message); }
    }

    // Called by HKController.java's hotplug listener (UnitySendMessage) for immediate response.
    public void OnControllerChanged(string _) { lastSeq = int.MinValue; }

    void Update()
    {
        // Keep HK's menu on the WESTERN path: force IsControllerImplicit true so GetMenuAction uses the explicit
        // menuSubmit/menuCancel bindings (Western, set below) instead of the JapaneseStyle jump=Cancel fallthrough
        // that the Switch glyph type would otherwise trigger. Cheap; no binding churn here.
        if (WesternAccept)
        {
            try { var ih0 = InputHandler.Instance; if (ih0 != null) ih0.lastActiveController = InControl.BindingSourceType.DeviceBindingSource; }
            catch { }
        }
        // Subscribe to InControl's active-device event once it's up (HK resets activeGamepadType there → we re-assert).
        if (!hookedDevice)
        {
            try { InControl.InputManager.OnActiveDeviceChanged += _ => { lastApplied = (GamepadType)(-1); }; hookedDevice = true; }
            catch { }
        }

        // Poll the detector ~1/s (getChangeSeq gates the JNI cost); also driven immediately by OnControllerChanged.
        if (ctrl != null && Time.unscaledTime >= nextPoll)
        {
            nextPoll = Time.unscaledTime + 1f;
            try
            {
                int seq = ctrl.CallStatic<int>("getChangeSeq");
                if (seq != lastSeq)
                {
                    lastSeq = seq;
                    detType = ctrl.CallStatic<int>("getActiveType");
                    detHas = ctrl.CallStatic<bool>("hasGamepad");
                    detVid = ctrl.CallStatic<int>("getVid");
                    detPid = ctrl.CallStatic<int>("getPid");
                    detName = ctrl.CallStatic<string>("getName");
                    Debug.Log($"HKController det type={detType} hasGamepad={detHas} vid=0x{detVid:X4} pid=0x{detPid:X4} name='{detName}'");
                    lastApplied = (GamepadType)(-1);   // force re-apply on detector change
                }
            }
            catch { }
        }

        // Re-assert the target family (idempotent — only writes when HK/scene changed it). ~4/s is plenty.
        if (Time.unscaledTime >= nextReassert)
        {
            nextReassert = Time.unscaledTime + 0.25f;
            Apply(TargetType());
        }

        // P4: touch controls — auto-show only when no gamepad is present (+ manual on/off). The existing
        // HKInputDebug OnGUI controller feeds the virtual pad; we just own when it's visible.
        bool touch;
        switch ((TouchMode ?? "auto").ToLowerInvariant())
        {
            case "on": touch = true; break;
            case "off": touch = false; break;
            default: touch = !detHas; break;   // auto: show when no gamepad
        }
        if (touch != HKInputDebug.TouchEnabled)
        {
            HKInputDebug.TouchEnabled = touch;
            Debug.Log($"HKController touch {(touch ? "ON" : "OFF")} (mode='{TouchMode}' hasGamepad={detHas})");
        }
    }

    // Resolve the target GamepadType from the ForceType override or the detector.
    GamepadType TargetType()
    {
        switch ((ForceType ?? "AUTO").ToUpperInvariant())
        {
            case "NINTENDO": case "SWITCH": return GamepadType.SWITCH_PRO_CONTROLLER;
            case "XBOX": case "XBOX_360": return GamepadType.XBOX_360;
            case "XBOX_ONE": return GamepadType.XBOX_ONE;
            case "PS4": return GamepadType.PS4;
            case "PS5": return GamepadType.PS5;
            case "NONE": return GamepadType.NONE;
        }
        // AUTO: map detector ordinal → GamepadType
        switch (detType)
        {
            case T_XBOX: return GamepadType.XBOX_360;
            case T_PS4: return GamepadType.PS4;
            case T_PS5: return GamepadType.PS5;
            case T_NINTENDO: return GamepadType.SWITCH_PRO_CONTROLLER;
            case T_UNKNOWN: return GamepadType.XBOX_360;   // safest generic (Xbox A/B)
            default: return GamepadType.XBOX_360;          // no pad → neutral glyphs (touch fallback is P4)
        }
    }

    // The one lever that works on Android: write activeGamepadType, rebind buttons, repaint prompts —
    // idempotent, so it converges (never the per-frame oscillation the old reflection caused).
    void Apply(GamepadType t)
    {
        try
        {
            var ih = InputHandler.Instance;
            if (ih == null) return;
            if (ih.activeGamepadType == t && lastApplied == t) return;
            ih.activeGamepadType = t;
            ih.MapControllerButtons(t);
            var uim = UIManager.instance;
            if (uim != null && uim.uiButtonSkins != null) uim.uiButtonSkins.RefreshButtonMappings();
            if (lastApplied != t) { lastApplied = t; Debug.Log($"HKController applied GamepadType={t} (force='{ForceType}')"); }
            if (WesternAccept && isActiveAndEnabled) StartCoroutine(RebindMenuWesternSoon());
        }
        catch { }
    }

    // Rebind the menu Accept/Cancel to the WESTERN pair (A=Submit, B=Cancel), overriding HK's per-type setup.
    // HK's SetActiveGamepadType starts SetupGamepadUIInputActions (a coroutine) which, for the Switch glyph type,
    // binds menuSubmit=B/menuCancel=A (Japanese). We wait past it, then force the Western pair. Runs only on
    // scene load + type change (not per-frame), so it never disturbs live button-press edge detection.
    IEnumerator RebindMenuWesternSoon()
    {
        yield return new WaitForSecondsRealtime(1.0f);   // past HK's coroutine (WaitForSeconds <= 0.5 + a frame)
        DoRebindMenuWestern();
        yield return new WaitForSecondsRealtime(0.7f);
        DoRebindMenuWestern();                            // second pass in case the first raced the coroutine
    }

    void DoRebindMenuWestern()
    {
        try
        {
            var ih = InputHandler.Instance;
            var ia = ih != null ? ih.inputActions : null;
            if (ia == null || ia.menuSubmit == null || ia.menuCancel == null) return;
            var a1 = InControl.InputControlType.Action1;   // A / South
            var a2 = InControl.InputControlType.Action2;   // B / East
            ia.menuSubmit.RemoveBinding(new InControl.DeviceBindingSource(a1));
            ia.menuSubmit.RemoveBinding(new InControl.DeviceBindingSource(a2));
            ia.menuCancel.RemoveBinding(new InControl.DeviceBindingSource(a1));
            ia.menuCancel.RemoveBinding(new InControl.DeviceBindingSource(a2));
            ia.menuSubmit.AddDefaultBinding(a1);   // A = Submit (Western / NonJapanese)
            ia.menuCancel.AddDefaultBinding(a2);   // B = Cancel
            var uim = UIManager.instance;
            if (uim != null && uim.uiButtonSkins != null) uim.uiButtonSkins.RefreshButtonMappings();   // keep glyphs synced to bindings
            Debug.Log("HKController menu accept/reject -> WESTERN (menuSubmit=A menuCancel=B)");
        }
        catch (System.Exception e) { Debug.Log("HKController western rebind err " + e.Message); }
    }
}
