package com.radit.hkaux;

import android.app.Activity;
import android.app.Presentation;
import android.content.Context;
import android.hardware.display.DisplayManager;
import android.view.Display;
import android.view.MotionEvent;
import android.os.Build;
import android.view.Surface;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.View;
import android.view.Window;
import android.view.WindowManager;

// Bottom-screen host: Android Presentation + SurfaceView on the secondary display.
// GPU mode: hand the raw Surface to native (libhkgpu) which blits Unity's HUD
// RenderTexture straight onto a second EGL surface (no readback). Readback mode:
// (GPU-blit mode only: libhkgpu draws straight into this Surface; the old Bitmap readback path is gone.)
public class HKAux {
    static { try { System.loadLibrary("hkgpu"); } catch (Throwable t) {} }
    static native void nativeSetSurface(Surface s);
    static native void nativeClearSurface();

    static Presentation pres;
    static Activity activity;
    static SurfaceView surfaceView;
    static boolean gpu = true;
    // (the old readback-path `holder`/`ready` fields were write-only leftovers — removed)

    // ---- bottom-panel touch bridge ----
    // Latest touch on the Presentation's SurfaceView, normalized 0..1 with a TOP-LEFT origin.
    // Unity polls tapSeq (increments on each DOWN) to detect new taps. This is the one on-device
    // unknown: whether Android delivers the secondary display's touches to this window at all.
    static volatile float touchX = -1f, touchY = -1f;
    static volatile int tapSeq = 0;      // ++ on each ACTION_DOWN
    // Multi-pointer state for the map pinch-zoom (normalized, top-left origin) + a "clean tap" that fires on
    // ACTION_UP only for a short single-finger tap with little movement (never during/after a pinch or a drag).
    static volatile int touchCount = 0;
    static volatile float t0x = -1f, t0y = -1f, t1x = -1f, t1y = -1f;
    static volatile int cleanTapSeq = 0;
    static volatile float cleanTapX = -1f, cleanTapY = -1f;
    static long downTimeMs; static float downX, downY; static int gestureMaxPointers;
    public static float getTouchX() { return touchX; }
    public static float getTouchY() { return touchY; }
    public static int getTapSeq() { return tapSeq; }
    public static int getTouchCount() { return touchCount; }
    public static float getT0X() { return t0x; }
    public static float getT0Y() { return t0y; }
    public static float getT1X() { return t1x; }
    public static float getT1Y() { return t1y; }
    public static int getCleanTapSeq() { return cleanTapSeq; }
    public static float getCleanTapX() { return cleanTapX; }
    public static float getCleanTapY() { return cleanTapY; }

    // Hide the system bars — the status bar AND the gesture-navigation PILL — on a window, and keep them
    // hidden. API 30+: WindowInsetsController with BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE (an edge swipe
    // peeks the bars translucently, then they auto-hide — no polling needed). Legacy path + a visibility
    // listener cover older devices and Android's habit of restoring bars on focus/IME/dialog changes.
    // Applied to BOTH windows: the Unity activity (top screen) and the Presentation (bottom screen).
    static void hideBars(final Window w) {
        if (w == null) return;
        try {
            final View dv = w.getDecorView();
            if (Build.VERSION.SDK_INT >= 30) {
                try {
                    w.setDecorFitsSystemWindows(false);
                    android.view.WindowInsetsController c = w.getInsetsController();
                    if (c != null) {
                        c.hide(android.view.WindowInsets.Type.statusBars() | android.view.WindowInsets.Type.navigationBars());
                        c.setSystemBarsBehavior(android.view.WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                    }
                } catch (Throwable t) {}
            }
            final int flags = View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                            | View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                            | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_STABLE;
            dv.setSystemUiVisibility(flags);
            dv.setOnSystemUiVisibilityChangeListener(new View.OnSystemUiVisibilityChangeListener() {
                public void onSystemUiVisibilityChange(int vis) {
                    if ((vis & View.SYSTEM_UI_FLAG_HIDE_NAVIGATION) == 0) dv.setSystemUiVisibility(flags);   // bars came back -> re-hide
                }
            });
        } catch (Throwable t) {}
    }

    // Side-effect-free probe: does this device actually have a second screen to present on?
    // Same selection rule as start() — a PRESENTATION display first, then any non-default display
    // (a Thor's bottom panel reports the former, Cuttlefish's second built-in display the latter) —
    // but it creates nothing. The launcher uses this to switch the dual-screen setting off on a
    // single-screen device, so the port behaves like a normal Android game there.
    public static boolean hasSecondary(final Activity act) {
        try {
            DisplayManager dm = (DisplayManager) act.getSystemService(Context.DISPLAY_SERVICE);
            Display[] ds = dm.getDisplays(DisplayManager.DISPLAY_CATEGORY_PRESENTATION);
            if (ds != null && ds.length > 0) return true;
            Display[] all = dm.getDisplays();
            if (all != null) {
                for (Display d : all) {
                    if (d.getDisplayId() != Display.DEFAULT_DISPLAY) return true;
                }
            }
        } catch (Throwable t) {
            android.util.Log.i("HKAux", "hasSecondary failed: " + t);
        }
        return false;
    }

    public static boolean start(final Activity act, final boolean useGpu) {
        try {
            DisplayManager dm = (DisplayManager) act.getSystemService(Context.DISPLAY_SERVICE);
            Display[] ds = dm.getDisplays(DisplayManager.DISPLAY_CATEGORY_PRESENTATION);
            Display pick = (ds != null && ds.length > 0) ? ds[0] : null;
            if (pick == null) {
                // Fallback for devices whose secondary screen is a plain INTERNAL display without
                // FLAG_PRESENTATION (e.g. Cuttlefish's second built-in display): use the first
                // non-default display. Thor keeps using the presentation display above.
                Display[] all = dm.getDisplays();
                if (all != null) {
                    for (Display d : all) {
                        if (d.getDisplayId() != Display.DEFAULT_DISPLAY) { pick = d; break; }
                    }
                }
            }
            android.util.Log.i("HKAux", "start: presDisplays=" + (ds == null ? 0 : ds.length)
                + " target=" + (pick == null ? "null" : String.valueOf(pick.getDisplayId())));
            if (pick == null) return false;
            final Display target = pick;
            gpu = useGpu;
            activity = act;
            act.runOnUiThread(new Runnable() {
                public void run() {
                    try {
                        hideBars(act.getWindow());   // top screen: kill the gesture-nav pill over the game
                        pres = new Presentation(act, target);
                        pres.getWindow().addFlags(
                            WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE |
                            WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
                        hideBars(pres.getWindow());  // bottom screen: same treatment for the Presentation window
                        surfaceView = new SurfaceView(pres.getContext());
                        pres.setContentView(surfaceView);
                        // Touch bridge: capture taps on the bottom panel (normalized, top-left origin).
                        surfaceView.setOnTouchListener(new View.OnTouchListener() {
                            public boolean onTouch(View v, MotionEvent e) {
                                int w = v.getWidth(), h = v.getHeight();
                                if (w <= 0 || h <= 0) return true;
                                touchX = e.getX() / w; touchY = e.getY() / h;
                                int masked = e.getActionMasked();
                                // live multi-pointer state (skip the pointer that is lifting on POINTER_UP/UP)
                                int lifting = (masked == MotionEvent.ACTION_POINTER_UP || masked == MotionEvent.ACTION_UP) ? e.getActionIndex() : -1;
                                if (masked == MotionEvent.ACTION_CANCEL) { touchCount = 0; }
                                else {
                                    int n = 0, pc = e.getPointerCount();
                                    for (int i = 0; i < pc; i++) {
                                        if (i == lifting) continue;
                                        float px = e.getX(i) / w, py = e.getY(i) / h;
                                        if (n == 0) { t0x = px; t0y = py; } else if (n == 1) { t1x = px; t1y = py; }
                                        n++;
                                    }
                                    touchCount = n;
                                }
                                switch (masked) {
                                    case MotionEvent.ACTION_DOWN:
                                        tapSeq++;
                                        downTimeMs = e.getEventTime(); downX = touchX; downY = touchY; gestureMaxPointers = 1;
                                        break;
                                    case MotionEvent.ACTION_POINTER_DOWN:
                                        if (e.getPointerCount() > gestureMaxPointers) gestureMaxPointers = e.getPointerCount();
                                        break;
                                    case MotionEvent.ACTION_UP:
                                        // clean tap: one finger, short, barely moved -> map reset (Unity side decides)
                                        if (gestureMaxPointers == 1 && e.getEventTime() - downTimeMs < 350
                                            && Math.abs(touchX - downX) < 0.03f && Math.abs(touchY - downY) < 0.03f) {
                                            cleanTapX = touchX; cleanTapY = touchY; cleanTapSeq++;
                                        }
                                        break;
                                    case MotionEvent.ACTION_CANCEL: break;
                                }
                                return true;
                            }
                        });
                        surfaceView.getHolder().addCallback(new SurfaceHolder.Callback() {
                            public void surfaceCreated(SurfaceHolder h) {
                                if (gpu) { try { nativeSetSurface(h.getSurface()); } catch (Throwable t) {} }
                            }
                            public void surfaceChanged(SurfaceHolder h, int f, int w, int hh) {
                                if (gpu) { try { nativeSetSurface(h.getSurface()); } catch (Throwable t) {} }
                            }
                            public void surfaceDestroyed(SurfaceHolder h) {
                                if (gpu) { try { nativeClearSurface(); } catch (Throwable t) {} }
                            }
                        });
                        pres.show();
                    } catch (Throwable t) { }
                }
            });
            return true;
        } catch (Throwable t) { return false; }
    }


    // Show/hide the bottom Presentation with the app's foreground state. Without this the
    // secondary-display window stays up (frozen) when the game is minimized/backgrounded.
    // Called from HKDualScreen.OnApplicationPause on the Unity thread.
    public static void setShown(final boolean show) {
        final Activity a = activity;
        final Presentation p = pres;
        if (a == null || p == null) return;
        a.runOnUiThread(new Runnable() {
            public void run() {
                try {
                    if (show) {
                        if (!p.isShowing()) p.show();
                        hideBars(a.getWindow()); hideBars(p.getWindow());   // resume can restore the bars — re-hide both
                    }
                    else { if (p.isShowing()) p.hide(); }
                } catch (Throwable t) {}
            }
        });
    }
}
