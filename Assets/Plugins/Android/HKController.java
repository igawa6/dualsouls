package com.radit.hkaux;

import android.app.Activity;
import android.content.Context;
import android.hardware.input.InputManager;
import android.os.Handler;
import android.os.Looper;
import android.util.Log;
import android.view.InputDevice;

// Controller TYPE detector. On Android the only reliable brand source is android.view.InputDevice's
// VID/PID — Unity's InputSystem and InControl do NOT resolve controller brand here (InControl's native
// VID/PID module is off + has no Android backend; Unity's HID brand-matching is desktop-only). So we read
// VID/PID ourselves, classify with an SDL-seeded table (+ name fallback + Odin/AYN special-case), watch
// hotplug, and expose the result to Unity (HKControllerService polls the static getters / getChangeSeq).
//
// Type ordinals (kept in sync with HKControllerService.cs): 0 NONE, 1 XBOX, 2 PS4, 3 PS5, 4 NINTENDO, 5 UNKNOWN.
public class HKController {
    public static final int NONE = 0, XBOX = 1, PS4 = 2, PS5 = 3, NINTENDO = 4, UNKNOWN = 5;

    static volatile int activeType = NONE;
    static volatile boolean hasGamepad = false;
    static volatile int vid = 0, pid = 0;
    static volatile String name = "";
    static volatile int changeSeq = 0;
    static InputManager im;

    public static int getActiveType() { return activeType; }
    public static boolean hasGamepad() { return hasGamepad; }
    public static int getVid() { return vid; }
    public static int getPid() { return pid; }
    public static String getName() { return name; }
    public static int getChangeSeq() { return changeSeq; }

    // (The old "P2 raw input feed" — decor-view key/motion listeners + button/axis getters — was removed
    // 2026-08-21: it shipped default-off, its C# consumer was deleted in a later refactor, and the dead
    // listeners still ran on every input event. The legacy-Input bridge in HKInputDebug is the input path.)

    public static boolean start(final Activity act) {
        try {
            im = (InputManager) act.getSystemService(Context.INPUT_SERVICE);
            rescan();
            act.runOnUiThread(new Runnable() {
                public void run() {
                    try {
                        im.registerInputDeviceListener(new InputManager.InputDeviceListener() {
                            public void onInputDeviceAdded(int id) { rescan(); }
                            public void onInputDeviceRemoved(int id) { rescan(); }
                            public void onInputDeviceChanged(int id) { rescan(); }
                        }, new Handler(Looper.getMainLooper()));
                    } catch (Throwable t) { Log.e("HKController", "listener attach failed", t); }
                }
            });
            Log.i("HKController", "started");
            return true;
        } catch (Throwable t) {
            Log.e("HKController", "start failed", t);
            return false;
        }
    }

    // Enumerate input devices, pick the best-typed gamepad, classify it. Runs on device add/remove/change.
    static synchronized void rescan() {
        try {
            boolean found = false;
            int bV = 0, bP = 0, bType = NONE;
            String bN = "";
            for (int id : InputDevice.getDeviceIds()) {
                InputDevice d = InputDevice.getDevice(id);
                if (d == null || d.getId() == -1 || isVirtual(d)) continue;   // skip virtual/aggregate
                int s = d.getSources();
                boolean isPad = (s & InputDevice.SOURCE_GAMEPAD) == InputDevice.SOURCE_GAMEPAD
                             || (s & InputDevice.SOURCE_JOYSTICK) == InputDevice.SOURCE_JOYSTICK;
                if (!isPad) continue;                                          // skip keyboard-only
                found = true;
                int v = d.getVendorId(), p = d.getProductId();
                int t = classify(v, p, d.getName());
                // prefer a definitely-typed pad over an UNKNOWN/NONE one
                if (bType == NONE || (bType == UNKNOWN && t != UNKNOWN)) {
                    bV = v; bP = p; bType = t; bN = d.getName();
                }
            }
            boolean changed = (found != hasGamepad) || (bType != activeType) || (bV != vid) || (bP != pid);
            hasGamepad = found;
            activeType = found ? bType : NONE;
            vid = bV; pid = bP; name = (bN == null) ? "" : bN;
            if (changed) {
                changeSeq++;
                Log.i("HKController", String.format("rescan vid=0x%04X pid=0x%04X name='%s' type=%d hasGamepad=%b",
                        vid, pid, name, activeType, hasGamepad));
            }
        } catch (Throwable t) {
            Log.e("HKController", "rescan failed", t);
        }
    }

    static boolean isVirtual(InputDevice d) {
        try { return d.isVirtual(); } catch (Throwable t) { return false; }   // API 29+; older -> not virtual
    }

    // VID/PID -> type, seeded from SDL GuessControllerType. Special-case FIRST: AYN Odin/Thor built-in pad
    // (VID 0x2020, name "Odin Controller") is Nintendo-positioned -> Nintendo family.
    static int classify(int v, int p, String nm) {
        String n = (nm == null) ? "" : nm.toLowerCase();
        if (v == 0x2020 || n.contains("odin") || n.contains("ayn")) return NINTENDO;
        switch (v) {
            case 0x045E: return XBOX;         // Microsoft
            case 0x057E: return NINTENDO;     // Nintendo
            case 0x28DE: return XBOX;         // Valve/Steam -> Xbox-style
            case 0x18D1: return XBOX;         // Google Stadia -> Xbox-style
            case 0x054C:                      // Sony: split PS4 vs PS5 by product id
                if (p == 0x0CE6 || p == 0x0DF2) return PS5;   // DualSense / DualSense Edge
                return PS4;                                    // DS4 (05C4/09CC), DS3 (0268), etc.
        }
        // name fallback (covers VID/PID==0 and 8BitDo/clones in various modes)
        if (n.contains("xbox")) return XBOX;
        if (n.contains("dualsense") || n.contains("ps5")) return PS5;
        if (n.contains("dualshock") || n.contains("playstation") || n.contains("wireless controller")) return PS4;
        if (n.contains("switch") || n.contains("joy-con") || n.contains("pro controller") || n.contains("nintendo")) return NINTENDO;
        return UNKNOWN;
    }
}
