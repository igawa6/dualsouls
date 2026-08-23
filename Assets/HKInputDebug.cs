using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

// Bridges the AYN Thor's built-in pad (seen by Unity's legacy input as an "Odin Controller"
// joystick, but misclassified as a Keyboard by the Input System) into a virtual Input System
// Gamepad that HK's input mapper reads. Also maps the keyboard Enter key to South so menus can be
// driven over adb for headless testing (the Thor pad never emits Enter, so this is play-safe).
public class HKInputDebug : MonoBehaviour
{
    Gamepad virtualPad;
    bool framerateLogged;
    // Set by HKDualScreen to synthesize a B/East "cancel" for one frame (clean inventory close).
    // BUG-3a debounce: face-button carry-over across a gameplay->menu scene load fires a stale press.
    string dbLastScene; int dbGuard; int dbHeldMask;

    // 3a guard, now OFF by default: the "A quits right after gameplay->menu" bug was really the JapaneseStyle
    // accept/reject (jump/A = Cancel) that the Switch glyph type forced — HKControllerService.WesternAccept now
    // fixes that at the source (A = Submit), so the old fade-long face-button suppression (which felt like input
    // was "blocked by time") is no longer needed. A tiny per-scene guard + the held-until-released mask below
    // still catch a button physically HELD across the transition. Flip true only to re-enable the fade guard.
    float nextFpsCheck;   // periodic targetFrameRate/vSync re-force timer
    public static bool HKDualScreenDebug;   // mirrors HKDualScreen cfg.debug (gates the per-scene HKCTRL log)
    public static bool SwapFace = false;                // swap A<->B and X<->Y face buttons (manual override; the auto layout is handled by MapControllerButtons via HKControllerService)
    readonly System.Collections.Generic.HashSet<int> seenBtn = new System.Collections.Generic.HashSet<int>();  // one-shot button-code log
    // ---- Xbox-handle-mode capture probes (joystick re-enumeration diagnostics) ----
    bool dbgLastRT, dbgBindingsDumped; float dbgBindingsNext;   // dash-binding diagnostic state (debug only)
    string lastJoyNames = "?"; float nextJoyPoll;                    // legacy joystick name list, logged on change
    // ---- active-slot tracking (Xbox handle mode fix): the Thor's "Xbox style" re-enumerates the pad as
    // "Xbox Wireless Controller" (PID 0112) on joystick slot 2, leaving slot 1 EMPTY — a Joystick1-only read
    // = dead input. Follow the pad to whatever slot it occupies (poll piggybacks the 2s name poll, so even a
    // mid-game mode switch recovers), and note the Xbox naming: that firmware mode emits A<->B / X<->Y
    // SWAPPED vs Standard (it relabels the Nintendo-positioned buttons), so the face swap is XORed with it.
    static KeyCode joyBase = KeyCode.Joystick1Button0;   // active pad's Button0
    public static KeyCode JoyBtn(int n) { return joyBase + n; }   // slot-aware button code (used by HKDualScreen too)
    static bool joyIsXbox;                                // active pad names itself Xbox -> extra face swap
    int joySlot = 1; string[] joyAx = BuildSlotAxes(1);
    static string[] BuildSlotAxes(int slot) { var n = new string[10]; for (int a = 0; a < 10; a++) n[a] = $"joystick {slot} analog {a}"; return n; }
    string lastIsDevices = "?";                                      // InputSystem device list (excl. our virtual pad), logged on change
    readonly System.Collections.Generic.HashSet<string> seenAxis = new System.Collections.Generic.HashSet<string>();  // one-shot per (axis,sign)
    static readonly string[] AXIS_NAMES = BuildAxisNames();          // "joystick {1,2} analog {0..9}" precomputed (no per-frame alloc)
    static string[] BuildAxisNames()
    {
        var n = new string[20];
        for (int j = 0; j < 2; j++) for (int a = 0; a < 10; a++) n[j * 10 + a] = $"joystick {j + 1} analog {a}";
        return n;
    }

    // ---- On-screen virtual controller ("Touch Button" option) ----
    // HKDualScreen pushes these from hkds_layout.json. When on, we draw a translucent gamepad on the MAIN
    // screen and OR its pressed buttons into the SAME virtual-pad state HK reads — so touch == a controller.
    public static bool TouchEnabled;
    public static float TouchAlpha = 0.32f;
    int touchMask;                         // pressed virtual-button bitmask this frame
    GUIStyle tcStyle;
    const int T_S = 1, T_E = 2, T_W = 4, T_N = 8, T_LB = 16, T_RB = 32, T_LT = 64, T_RT = 128,
              T_START = 256, T_SELECT = 512, T_DU = 1024, T_DD = 2048, T_DL = 4096, T_DR = 8192;
    struct TBtn { public int bit; public Rect r; public string label; public TBtn(int b, Rect rc, string l) { bit = b; r = rc; label = l; } }
    readonly System.Collections.Generic.List<TBtn> tbtns = new System.Collections.Generic.List<TBtn>();

    // Button rects in GUI space (top-left origin), sized off the screen so it scales to any panel.
    void BuildTouchRects()
    {
        tbtns.Clear();
        float W = Screen.width, H = Screen.height, u = H / 9f, m = u * 0.6f;
        // Left d-pad cross (bottom-left)
        float dx = m + u * 1.5f, dy = H - m - u * 1.5f;
        tbtns.Add(new TBtn(T_DU, new Rect(dx - u * 0.5f, dy - u * 1.5f, u, u), "^"));
        tbtns.Add(new TBtn(T_DD, new Rect(dx - u * 0.5f, dy + u * 0.5f, u, u), "v"));
        tbtns.Add(new TBtn(T_DL, new Rect(dx - u * 1.5f, dy - u * 0.5f, u, u), "<"));
        tbtns.Add(new TBtn(T_DR, new Rect(dx + u * 0.5f, dy - u * 0.5f, u, u), ">"));
        // Right face diamond (bottom-right): A bottom, B right, X left, Y top
        float fx = W - m - u * 1.5f, fy = H - m - u * 1.5f;
        tbtns.Add(new TBtn(T_S, new Rect(fx - u * 0.5f, fy + u * 0.5f, u, u), "A"));
        tbtns.Add(new TBtn(T_E, new Rect(fx + u * 0.5f, fy - u * 0.5f, u, u), "B"));
        tbtns.Add(new TBtn(T_W, new Rect(fx - u * 1.5f, fy - u * 0.5f, u, u), "X"));
        tbtns.Add(new TBtn(T_N, new Rect(fx - u * 0.5f, fy - u * 1.5f, u, u), "Y"));
        // Shoulders + triggers (top corners)
        tbtns.Add(new TBtn(T_LT, new Rect(m, m, u * 1.5f, u * 0.72f), "LT"));
        tbtns.Add(new TBtn(T_LB, new Rect(m, m + u * 0.8f, u * 1.5f, u * 0.72f), "LB"));
        tbtns.Add(new TBtn(T_RT, new Rect(W - m - u * 1.5f, m, u * 1.5f, u * 0.72f), "RT"));
        tbtns.Add(new TBtn(T_RB, new Rect(W - m - u * 1.5f, m + u * 0.8f, u * 1.5f, u * 0.72f), "RB"));
        // Start / Select (center-bottom)
        tbtns.Add(new TBtn(T_SELECT, new Rect(W * 0.5f - u * 1.7f, H - m - u * 0.72f, u * 1.4f, u * 0.72f), "SEL"));
        tbtns.Add(new TBtn(T_START, new Rect(W * 0.5f + u * 0.3f, H - m - u * 0.72f, u * 1.4f, u * 0.72f), "STA"));
    }

    // Fold active touches (and a mouse fallback for adb/emulator testing) onto the button rects.
    void UpdateTouchMask()
    {
        touchMask = 0;
        if (!TouchEnabled || virtualPad == null) return;
        BuildTouchRects();
        int tc = Input.touchCount;
        for (int i = 0; i < tc; i++)
        {
            var t = Input.GetTouch(i);
            // Fully-qualified: this file also imports UnityEngine.InputSystem, which defines its own TouchPhase.
            if (t.phase == UnityEngine.TouchPhase.Ended || t.phase == UnityEngine.TouchPhase.Canceled) continue;
            Vector2 g = new Vector2(t.position.x, Screen.height - t.position.y);   // touch is y-up; GUI is y-down
            for (int k = 0; k < tbtns.Count; k++) if (tbtns[k].r.Contains(g)) touchMask |= tbtns[k].bit;
        }
        if (Input.GetMouseButton(0))
        {
            Vector2 g = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            for (int k = 0; k < tbtns.Count; k++) if (tbtns[k].r.Contains(g)) touchMask |= tbtns[k].bit;
        }
    }

    void OnGUI()
    {
        if (!TouchEnabled || virtualPad == null) return;
        if (tbtns.Count == 0) BuildTouchRects();
        if (tcStyle == null)
        {
            tcStyle = new GUIStyle(GUI.skin.box) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            tcStyle.fontSize = Mathf.Max(14, Mathf.RoundToInt(Screen.height / 22f));
        }
        var prev = GUI.color;
        for (int k = 0; k < tbtns.Count; k++)
        {
            bool on = (touchMask & tbtns[k].bit) != 0;
            GUI.color = new Color(1f, 1f, 1f, on ? Mathf.Clamp01(TouchAlpha * 2.3f) : TouchAlpha);
            GUI.Box(tbtns[k].r, tbtns[k].label, tcStyle);
        }
        GUI.color = prev;
    }

    // Rumble forwarding. HK routes vibration through VibrationManager -> the active platform's
    // GamepadVibrationMixer (its mixed CurrentValues.Small/Large), NOT the InputSystem Gamepad motors —
    // and InControl never touches the Thor's Android vibrator on this device. So HK's rumble reaches no
    // hardware. Fix: poll that mixer's output and drive the Android vibrator ourselves. Direct types
    // (these scripts compile into Assembly-CSharp), so this stays scripts-only-buildable.
    AndroidJavaObject vibrator; AndroidJavaClass vibEffect;
    bool amplitudeCtrl, vibSettingLogged;
    float lastAmp = -1f, nextVib; int vibPoll;
    float lastPadAmp = -2f;   // P5: last motor level sent to external InputSystem pads (rate-limits SetMotorSpeeds)

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Boot()
    {
        var go = new GameObject("HKInputBridge");
        DontDestroyOnLoad(go);
        go.AddComponent<HKInputDebug>();
    }

    void Start()
    {
        bool hasRealPad = false;
        foreach (var d in InputSystem.devices)
            if (d is Gamepad) { hasRealPad = true; break; }
        if (!hasRealPad)
        {
            virtualPad = InputSystem.AddDevice<Gamepad>("HKVirtualPad");
            Debug.Log("HKINPUT virtual gamepad created");
        }
        else Debug.Log("HKINPUT real gamepad present, bridge idle");
        SetupRumble();
    }

    void SetupRumble()
    {
        try
        {
            if (Application.platform == RuntimePlatform.Android)
            {
                using (var up = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var act = up.GetStatic<AndroidJavaObject>("currentActivity"))
                    vibrator = act.Call<AndroidJavaObject>("getSystemService", "vibrator");
                vibEffect = new AndroidJavaClass("android.os.VibrationEffect");
                try { amplitudeCtrl = vibrator.Call<bool>("hasAmplitudeControl"); } catch { }
                // Headless self-test: `adb shell touch .../files/rumbletest` then relaunch -> one buzz on
                // boot proves the VIBRATE permission + vibrator path end-to-end (normal launches skip it).
                // Handheld.Vibrate() here is also the reference that makes Unity add VIBRATE to the manifest.
                if (File.Exists(Path.Combine(Application.persistentDataPath, "rumbletest")))
                {
                    Handheld.Vibrate();
                    Buzz(220, 255);
                    Debug.Log("HKINPUT rumble self-test fired");
                }
            }
            Debug.Log($"HKINPUT rumble: vibrator={(vibrator != null)} ampCtrl={amplitudeCtrl}");
        }
        catch (System.Exception e) { Debug.Log($"HKINPUT rumble setup err {e.Message}"); }
    }

    // One-shot Android buzz. Amplitude-controlled where supported, else a plain timed vibrate.
    void Buzz(long ms, int amp)
    {
        if (vibrator == null) return;
        try
        {
            if (vibEffect != null && amplitudeCtrl)
                using (var eff = vibEffect.CallStatic<AndroidJavaObject>("createOneShot", ms, Mathf.Clamp(amp, 1, 255)))
                    vibrator.Call("vibrate", eff);
            else
                vibrator.Call("vibrate", ms);   // pre-O / no amplitude control
        }
        catch { }
    }

    // Poll HK's mixed vibration output and forward it to BOTH an external InputSystem pad's motors (Xbox/PS
    // controllers with real rumble) AND the Android system vibrator (the Thor's built-in pad has no
    // InputSystem motors — it's mis-sourced as a keyboard — so the vibrator covers the Thor body).
    void PollRumble()
    {
        if ((vibPoll++ % 3) != 0) return;   // ~20 Hz is plenty
        float small = 0f, large = 0f;
        try
        {
            var mixer = VibrationManager.GetMixer() as GamepadVibrationMixer;
            if (mixer != null) { var v = mixer.CurrentValues; small = Mathf.Clamp01(v.Small); large = Mathf.Clamp01(v.Large); }
            if (!vibSettingLogged) { vibSettingLogged = true; Debug.Log($"HKINPUT rumble poll live, setting={VibrationManager.VibrationSetting}"); }
        }
        catch { }
        float amp = Mathf.Max(small, large);

        // P5: drive external pads' motors via InputSystem. SetMotorSpeeds(lowFreq=large, highFreq=small);
        // skip our synthetic HKVirtualPad (no motors). Rate-limited (only on meaningful change or on release)
        // so we don't flood a BT/USB pad with ~20 commands/sec of the same value.
        if (Mathf.Abs(amp - lastPadAmp) > 0.03f || (amp <= 0.02f && lastPadAmp > 0.02f))
        {
            lastPadAmp = amp;
            try
            {
                foreach (var d in InputSystem.devices)
                {
                    var g = d as Gamepad;
                    if (g == null || g == virtualPad) continue;
                    if (amp <= 0.02f) g.SetMotorSpeeds(0f, 0f);
                    else g.SetMotorSpeeds(large, small);
                }
            }
            catch { }
        }

        // Android vibrator (Thor body) — runs even without an external pad.
        if (vibrator == null) return;
        if (amp <= 0.02f)
        {
            if (lastAmp > 0.02f) { try { vibrator.Call("cancel"); } catch { } lastAmp = 0f; }
            return;
        }
        // re-issue on change OR periodically so a sustained rumble (nail-art charge, etc.) stays continuous
        if (Mathf.Abs(amp - lastAmp) > 0.06f || Time.unscaledTime >= nextVib)
        {
            lastAmp = amp; nextVib = Time.unscaledTime + 0.14f;
            Buzz(180, Mathf.RoundToInt(amp * 255f));
        }
    }

    static float Ax(string name)
    {
        try { return Input.GetAxisRaw(name); } catch { return 0f; }
    }

    void Update()
    {
        // HK resets targetFrameRate / vSync on scene loads and on resume, so re-force it periodically
        // (every 3s) or the game silently drops to a capped/low frame rate. (A one-time force is not
        // enough — that regressed fps in the v0.79 cleanup.)
        if (Time.unscaledTime >= nextFpsCheck)
        {
            nextFpsCheck = Time.unscaledTime + 3f;
            if (Application.targetFrameRate != 120 || QualitySettings.vSyncCount != 0)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 120;
            }
            if (!framerateLogged) { framerateLogged = true; Debug.Log($"HKINPUT bridge up, targetFrameRate=120, gfx={SystemInfo.graphicsDeviceType}"); }
        }

        // (Hornhead "doubled sprite" fix: atlas0 material_181's _MainTex scale is now BAKED to (1,1) in the .mat, so the
        // former 2-second Resources.FindObjectsOfTypeAll<Material> runtime scan is gone.)
        if (virtualPad == null) return;

        float a0 = Ax(joyAx[0]), a1 = Ax(joyAx[1]);
        float a2 = Ax(joyAx[2]), a3 = Ax(joyAx[3]);
        float a4 = Ax(joyAx[4]), a5 = Ax(joyAx[5]);
        float a6 = Ax(joyAx[6]), a7 = Ax(joyAx[7]);

        // Position-based mapping (Xbox-style; confirmed correct in play). Slot-aware: joyBase follows the pad.
        bool bA = Input.GetKey(joyBase + 0);
        bool bB = Input.GetKey(joyBase + 1);
        bool bX = Input.GetKey(joyBase + 2);
        bool bY = Input.GetKey(joyBase + 3);
        // Nintendo-layout swap (config swapFaceButtons): the Thor's face buttons are physically Nintendo-
        // positioned, so swap A<->B and X<->Y so the right/top buttons act as the player expects. XORed with
        // the Xbox handle mode, whose firmware ALREADY emits the swapped codes (captured on-device 2026-08-17)
        // — so each physical button keeps the same in-game action in both handle styles.
        if (SwapFace ^ joyIsXbox) { bool t = bA; bA = bB; bB = t; t = bX; bX = bY; bY = t; }
        bool bLB = Input.GetKey(joyBase + 4);
        bool bRB = Input.GetKey(joyBase + 5);
        // adb-driven testing: keyboard Enter -> South (HK's menu "confirm"). Harmless in play.
        bool kEnter = Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter);
        bool bBack = Input.GetKey(joyBase + 11) || Input.GetKey(KeyCode.Escape);
        bool bStart = Input.GetKey(joyBase + 10) || Input.GetKey(KeyCode.Menu);
        bool bTL = Input.GetKey(joyBase + 8);
        bool bTR = Input.GetKey(joyBase + 9);
        // Android legacy: Button6 = L2, Button7 = R2 (digital trigger clicks).
        bool bLT = Input.GetKey(joyBase + 6);
        bool bRT = Input.GetKey(joyBase + 7);
        bool dU = Input.GetKey(KeyCode.UpArrow) || Input.GetKey(KeyCode.Keypad8) || Input.GetKey(joyBase + 12);
        bool dD = Input.GetKey(KeyCode.DownArrow) || Input.GetKey(KeyCode.Keypad2) || Input.GetKey(joyBase + 13);
        bool dL = Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.Keypad4) || Input.GetKey(joyBase + 14);
        bool dR = Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.Keypad6) || Input.GetKey(joyBase + 15);
        // dpad hat is on axes 4/5 (confirmed on Thor) — triggers live on 6-9.
        if (a4 < -0.5f) dL = true; else if (a4 > 0.5f) dR = true;
        if (a5 < -0.5f) dU = true; else if (a5 > 0.5f) dD = true;

        // BUG-3a debounce: a face button HELD across a gameplay->menu scene load fires a STALE press when
        // HK's IsFadingMenu gate opens (~1s later), which the remap can route to Cancel = "quit prompt"
        // (hence "press A immediately after quitting acts like B/quit; wait a moment and it's fine"). Swallow
        // face buttons for a few frames after ANY scene change, then suppress each button that was down at
        // the change until it is individually RELEASED — a fresh press works normally.
        string dbSc = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (dbSc != dbLastScene)
        {
            // Entering a scene: only a tiny guard now. The old ~1.75s menu blank (bug 3a) is gone — WesternAccept
            // makes A=Submit so there's no stale "Quit?" to guard against; the held-until-released mask below still
            // neutralizes a face button physically HELD across the transition without blocking a fresh press.
            bool toMenu = dbSc != null && dbSc.IndexOf("Menu", System.StringComparison.OrdinalIgnoreCase) >= 0;
            if (HKDualScreenDebug) Debug.Log($"HKCTRL scene '{dbLastScene}' -> '{dbSc}' toMenu={toMenu} fading={MenuFading()}");
            dbLastScene = dbSc;
            dbGuard = 8;
            dbHeldMask = (bA ? 1 : 0) | (bB ? 2 : 0) | (bX ? 4 : 0) | (bY ? 8 : 0);
        }
        // Suppress face buttons for the fixed guard AND for HK's entire menu fade after a scene change
        // (the ~1s IsFadingMenu window a fixed 8-frame guard can't cover — bug 3a). Scoped to just after a
        // scene change (sinceScene) so a stuck/legit fade elsewhere can't wedge input. After that, buttons
        // held across the transition stay suppressed until individually released; fresh presses work.
        bool suppressFace = dbGuard > 0;
        if (dbGuard > 0) dbGuard--;
        if (suppressFace) { bA = bB = bX = bY = false; }
        else if (dbHeldMask != 0)
        {
            if ((dbHeldMask & 1) != 0) { if (bA) bA = false; else dbHeldMask &= ~1; }
            if ((dbHeldMask & 2) != 0) { if (bB) bB = false; else dbHeldMask &= ~2; }
            if ((dbHeldMask & 4) != 0) { if (bX) bX = false; else dbHeldMask &= ~4; }
            if ((dbHeldMask & 8) != 0) { if (bY) bY = false; else dbHeldMask &= ~8; }
        }

        // On-screen virtual controller: OR touched buttons into the same state (after the debounce, so a
        // fresh touch is never swallowed). Runs only when the Touch Button option is on.
        UpdateTouchMask();
        if (touchMask != 0)
        {
            if ((touchMask & T_S) != 0) bA = true;   if ((touchMask & T_E) != 0) bB = true;
            if ((touchMask & T_W) != 0) bX = true;   if ((touchMask & T_N) != 0) bY = true;
            if ((touchMask & T_LB) != 0) bLB = true; if ((touchMask & T_RB) != 0) bRB = true;
            if ((touchMask & T_LT) != 0) bLT = true; if ((touchMask & T_RT) != 0) bRT = true;
            if ((touchMask & T_START) != 0) bStart = true; if ((touchMask & T_SELECT) != 0) bBack = true;
            if ((touchMask & T_DU) != 0) dU = true;  if ((touchMask & T_DD) != 0) dD = true;
            if ((touchMask & T_DL) != 0) dL = true;  if ((touchMask & T_DR) != 0) dR = true;
        }

        var state = new GamepadState
        {
            leftStick = new Vector2(a0, -a1),
            rightStick = new Vector2(a2, -a3),
            leftTrigger = bLT ? 1f : Mathf.Max(0, Mathf.Max(a6, Ax(joyAx[8]))),
            rightTrigger = bRT ? 1f : Mathf.Max(0, Mathf.Max(a7, Ax(joyAx[9]))),
        };
        // 1:1 face buttons -> HK's own in-game Controller settings do any remapping (and persist).
        state = state.WithButton(GamepadButton.South, bA || kEnter)
                     .WithButton(GamepadButton.East, bB)
                     .WithButton(GamepadButton.West, bX)
                     .WithButton(GamepadButton.North, bY)
                     .WithButton(GamepadButton.LeftShoulder, bLB)
                     .WithButton(GamepadButton.RightShoulder, bRB)
                     .WithButton(GamepadButton.Select, bBack)
                     .WithButton(GamepadButton.Start, bStart)
                     .WithButton(GamepadButton.LeftStick, bTL)
                     .WithButton(GamepadButton.RightStick, bTR)
                     .WithButton(GamepadButton.DpadUp, dU)
                     .WithButton(GamepadButton.DpadDown, dD)
                     .WithButton(GamepadButton.DpadLeft, dL)
                     .WithButton(GamepadButton.DpadRight, dR);
        InputSystem.QueueStateEvent(virtualPad, state);

        // One-shot diagnostic: log each raw joystick button the first time it's pressed (dedup = very
        // low noise). Used to identify buttons the pad emits that aren't mapped yet (e.g. inventory).
        for (int b = 0; b <= 19; b++)
            if (Input.GetKeyDown(KeyCode.Joystick1Button0 + b) && seenBtn.Add(b))
                Debug.Log($"HKINPUT first-press Joystick1Button{b}");

        // ---- Xbox-handle-mode capture probes (HKDualScreenDebug only; used to build the second mapping
        // profile — the Thor's Xbox style re-enumerates the pad, shifting slots/buttons/axes) ----
        if (HKDualScreenDebug)
        {
            // joystick slots 2-3 + the ANY-joystick codes: proves a slot drift instantly
            for (int b = 0; b <= 19; b++)
            {
                if (Input.GetKeyDown(KeyCode.Joystick2Button0 + b) && seenBtn.Add(100 + b)) Debug.Log($"HKINPUT first-press Joystick2Button{b}");
                if (Input.GetKeyDown(KeyCode.Joystick3Button0 + b) && seenBtn.Add(200 + b)) Debug.Log($"HKINPUT first-press Joystick3Button{b}");
                if (Input.GetKeyDown(KeyCode.JoystickButton0 + b) && seenBtn.Add(300 + b)) Debug.Log($"HKINPUT first-press AnyJoystickButton{b}");
            }
            // axes: one-shot per (axis, direction) past a 0.35 deflection — sticks, dpad hat, triggers
            for (int i = 0; i < AXIS_NAMES.Length; i++)
            {
                float v = Ax(AXIS_NAMES[i]);
                if (v > 0.35f && seenAxis.Add(AXIS_NAMES[i] + "+")) Debug.Log($"HKINPUT axisprobe {AXIS_NAMES[i]} = +{v:F2}");
                else if (v < -0.35f && seenAxis.Add(AXIS_NAMES[i] + "-")) Debug.Log($"HKINPUT axisprobe {AXIS_NAMES[i]} = {v:F2}");
            }
        }
        // legacy joystick names + InputSystem device list — cheap (2s poll, log on CHANGE only, always on:
        // catches the Xbox-style re-enumeration even at debug=0)
        if (Time.unscaledTime >= nextJoyPoll)
        {
            nextJoyPoll = Time.unscaledTime + 2f;
            try
            {
                var names = Input.GetJoystickNames();
                string jn = string.Join(" | ", names);
                if (jn != lastJoyNames) { lastJoyNames = jn; Debug.Log($"HKINPUT joysticks: [{jn}]"); }
                int slot = 1; bool xb = false;
                for (int i = 0; i < names.Length; i++)
                    if (!string.IsNullOrEmpty(names[i])) { slot = i + 1; xb = names[i].IndexOf("xbox", System.StringComparison.OrdinalIgnoreCase) >= 0; break; }
                if (slot != joySlot || xb != joyIsXbox)
                {
                    joySlot = slot; joyIsXbox = xb;
                    joyBase = KeyCode.Joystick1Button0 + (slot - 1) * 20;
                    joyAx = BuildSlotAxes(slot);
                    Debug.Log($"HKINPUT active pad -> joystick slot {slot} (xboxMode={xb})");
                }
                var sb = new System.Text.StringBuilder();
                foreach (var d in InputSystem.devices)
                    if (d is Gamepad && !ReferenceEquals(d, virtualPad)) sb.Append(d.name).Append('(').Append(d.layout).Append(") ");
                string ds = sb.ToString();
                if (ds != lastIsDevices) { lastIsDevices = ds; Debug.Log($"HKINPUT isdevices: [{ds}]"); }
            }
            catch { }
        }

        // ---- dash-binding diagnostic (debug only): dump HK's InControl action bindings once per session +
        // one-shot RT edge log, to separate "bridge didn't deliver" from "HK's dash is bound elsewhere". ----
        if (HKDualScreenDebug)
        {
            if (bRT && !dbgLastRT) Debug.Log("HKINPUT RT edge -> queued rightTrigger=1.0");
            dbgLastRT = bRT;
            if (!dbgBindingsDumped && Time.unscaledTime >= dbgBindingsNext)
            {
                dbgBindingsNext = Time.unscaledTime + 5f;   // retry every 5s until inputActions exists (created on save load)
                try
                {
                    var ih = InputHandler.Instance;
                    var ia = ih != null ? ih.inputActions : null;
                    if (ia != null)
                    {
                        dbgBindingsDumped = true;
                        var sb = new System.Text.StringBuilder("HKINPUT bindings:");
                        foreach (var fn in new[] { "dash", "attack", "jump", "cast", "superDash" })
                        {
                            var f = ia.GetType().GetField(fn) ?? ia.GetType().GetField(char.ToUpper(fn[0]) + fn.Substring(1));
                            var act = f != null ? f.GetValue(ia) : null;
                            if (act == null) { sb.Append(' ').Append(fn).Append("=?"); continue; }
                            sb.Append(' ').Append(fn).Append("=[");
                            var bprop = act.GetType().GetProperty("Bindings");
                            var list = bprop != null ? bprop.GetValue(act) as System.Collections.IEnumerable : null;
                            if (list != null) foreach (var b in list) sb.Append(b).Append(';');
                            sb.Append(']');
                        }
                        Debug.Log(sb.ToString());
                    }
                    // (inputActions still null -> retry next window)
                }
                catch (System.Exception e) { Debug.Log("HKINPUT bindings err " + e.Message); }
            }
        }

        PollRumble();
    }

    // 3a gate: HK suppresses menu input during a gameplay->menu fade; a face button held across it fires a
    // stale Cancel when the gate opens. We read IsFadingMenu DIRECTLY (public property) — no reflection. The
    // old CtrlTick glyph-forcing (DeviceStyle/ActiveGamepadAlias/RemapUIButtons) is deleted: HKControllerService
    // now owns the button family by writing InputHandler.activeGamepadType, event-driven, with no oscillation.
    bool MenuFading()
    {
        try { var uim = UIManager.instance; return uim != null && uim.IsFadingMenu; }
        catch { return false; }
    }
}
