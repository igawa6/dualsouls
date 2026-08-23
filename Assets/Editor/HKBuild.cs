using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

public static class HKBuild
{
    const string BOOT_SCENE = "Assets/HKBoot.unity";   // Assets/Scenes/ is HK's own scene folder — keep ours separate

    // -executeMethod HKBuild.MakeBootScene
    // Creates the empty boot scene. Authored by the editor rather than by hand so the serialized
    // settings objects are whatever this Unity version expects. Run once; it is then committed.
    public static void MakeBootScene()
    {
        var s = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
            UnityEditor.SceneManagement.NewSceneSetup.EmptyScene,
            UnityEditor.SceneManagement.NewSceneMode.Single);
        bool ok = UnityEditor.SceneManagement.EditorSceneManager.SaveScene(s, BOOT_SCENE);
        AssetDatabase.Refresh();
        Debug.Log($"HKBuild: boot scene {(ok ? "saved" : "FAILED")} -> {BOOT_SCENE}");
        EditorApplication.Exit(ok ? 0 : 1);
    }

    // -executeMethod HKBuild.Android
    // env: HK_BACKEND=mono|il2cpp (default il2cpp), HK_OUT=<apk path>
    public static void Android()
    {
        string backend = Environment.GetEnvironmentVariable("HK_BACKEND") ?? "il2cpp";
        string outPath = Environment.GetEnvironmentVariable("HK_OUT")
            ?? $"build/hollowknight-{backend}.apk";

        var target = NamedBuildTarget.Android;
        PlayerSettings.SetApplicationIdentifier(target, "igawa6.dualsouls");
        PlayerSettings.productName = "HK: Dual Souls";
        // Texture format: ASTC (default, mobile) or DXT/BC (env HK_TEX=dxt) — the BC path keeps the
        // PC/GOG texture family so an xdelta patch from GOG data stays small (Phase 7/8 experiment).
        string tex = (Environment.GetEnvironmentVariable("HK_TEX") ?? "astc").ToLowerInvariant();
        EditorUserBuildSettings.androidBuildSubtarget =
            tex == "dxt" ? MobileTextureSubtarget.DXT : MobileTextureSubtarget.ASTC;
        // Unity 6: the legacy androidBuildSubtarget above is INERT — the pipeline consults the
        // PlayerSettings texture-compression-formats list, and this project's was EMPTY
        // (m_BuildTargetDefaultTextureCompressionFormat: []), so every build's ASTC came from stale
        // Library import artifacts. A Library wipe (2026-08-21) exposed it: textures re-imported as
        // Unity's Android default ETC2/RGBA -> data.unity3d +170 MB packed, ~2 GB more at runtime.
        // Set the real control so a cold Library always imports ASTC.
        PlayerSettings.Android.textureCompressionFormats =
            tex == "dxt" ? new[] { UnityEditor.TextureCompressionFormat.DXTC }
                         : new[] { UnityEditor.TextureCompressionFormat.ASTC };
        // Split assets into a .obb (env HK_SPLIT=1) → small code APK + big reusable OBB. Debug iterations
        // then only rebuild+push the small APK and keep the on-device OBB (no 800 MB transfer each time).
        PlayerSettings.Android.useAPKExpansionFiles = Environment.GetEnvironmentVariable("HK_SPLIT") == "1";
        // GLES3 so the native second-screen plugin can share the EGL context for a direct blit
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { UnityEngine.Rendering.GraphicsDeviceType.OpenGLES3 });
        // PINNED AT 1, PERMANENTLY. Unity's player looks for exactly
        // Android/obb/<package>/main.<versionCode>.<package>.obb, so bumping this would rename the
        // file every existing install is looking for and orphan their game data. Use versionName
        // for human-visible versions; HKBoot also adopts a stray main.*.obb as a safety net.
        PlayerSettings.Android.bundleVersionCode = 1;
        PlayerSettings.bundleVersion = Environment.GetEnvironmentVariable("HK_VERSION") ?? PlayerSettings.bundleVersion;
        // The hub's release check needs INTERNET. Unity's "Auto" detection can miss it under IL2CPP
        // stripping, and a missing permission fails at runtime rather than at build time, so force it.
        PlayerSettings.Android.forceInternetPermission = true;
        PlayerSettings.Android.optimizedFramePacing = true;
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel26;
        // fix(1.0.0): PIN targetSdk to 32. On "Auto" Unity picks the newest installed API (36), and
        // from API 33 the system permanently IGNORES READ_EXTERNAL_STORAGE (`appops` reports
        // "Uid mode: READ_EXTERNAL_STORAGE: ignore") — it is neither requestable nor shown in the
        // permission UI. Unity's player gates OBB mounting on exactly that permission, so on a FRESH
        // install it logs "No permission to read external storage. Skipping OBB loading." forever and
        // the game can never start, even though our own code reads the file fine (it lives in the
        // app's own obb dir). The bug was invisible for months because a grant from an early install
        // survived every `install -r`; the first uninstall+reinstall exposed it.
        // At targetSdk 32 the permission is a normal runtime permission again: Unity asks for it at
        // startup and the user can grant it. This app is sideloaded, so Play's targetSdk floor
        // does not apply.
        PlayerSettings.Android.targetSdkVersion = AndroidSdkVersions.AndroidApiLevel32;
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
        PlayerSettings.SetManagedStrippingLevel(target, ManagedStrippingLevel.Minimal);
        // App icon (user order 2026-08-21): the launcher icon from the user's own GOG install
        // (goggame-*.ico, 256px frame -> Assets/HKAppIcon.png). Unity scales it to every Android
        // density. NOTE: this is Team Cherry / GOG art baked into the APK — delete the PNG for a
        // fully art-free build (SetIcons is skipped when the file is absent).
        var appIcon = AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/HKAppIcon.png");
        if (appIcon != null)
        {
            PlayerSettings.SetIcons(NamedBuildTarget.Unknown, new[] { appIcon }, IconKind.Any);
            Debug.Log("HKBuild: launcher icon set from Assets/HKAppIcon.png");
        }
        else Debug.Log("HKBuild: Assets/HKAppIcon.png absent -> default icon");

        if (backend == "mono")
        {
            PlayerSettings.SetScriptingBackend(target, ScriptingImplementation.Mono2x);
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARMv7;
        }
        else
        {
            PlayerSettings.SetScriptingBackend(target, ScriptingImplementation.IL2CPP);
            // env HK_ARCH: arm64 (default, Thor) | x86_64 (Android emulator — native, no ARM PAC crash) | both (fat)
            string arch = (Environment.GetEnvironmentVariable("HK_ARCH") ?? "arm64").ToLowerInvariant();
            if (arch == "x86_64" || arch == "x64")
                PlayerSettings.Android.targetArchitectures = AndroidArchitecture.X86_64;
            else if (arch == "both" || arch == "fat")
                PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64 | AndroidArchitecture.X86_64;
            else
                PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        }

        // Scene 0 is OUR boot/setup scene (HKBoot.cs) and contains no Hollow Knight content.
        // Two reasons it must be first: Unity's split build puts scene 0 + everything reachable at
        // startup into the APK's data.unity3d (so the APK stops carrying HK's first scene), and the
        // player then always reaches managed code even when no OBB is installed — which is what
        // turns "missing game data" from a silent black screen into a setup screen.
        var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        if (File.Exists(BOOT_SCENE))
            scenes = new[] { BOOT_SCENE }.Concat(scenes.Where(p => p != BOOT_SCENE)).ToArray();
        else
            Debug.LogWarning($"HKBuild: {BOOT_SCENE} missing — run -executeMethod HKBuild.MakeBootScene first");
        Debug.Log($"HKBuild: {scenes.Length} scenes, backend={backend}, tex={tex}, split={PlayerSettings.Android.useAPKExpansionFiles}, scriptsOnly={Environment.GetEnvironmentVariable("HK_SCRIPTS_ONLY") == "1"}, out={outPath}");

        Directory.CreateDirectory(Path.GetDirectoryName(outPath));
        var buildOpts = BuildOptions.CompressWithLz4HC;
        if (Environment.GetEnvironmentVariable("HK_SCRIPTS_ONLY") == "1")
            buildOpts |= BuildOptions.BuildScriptsOnly;
        var opts = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = outPath,
            target = BuildTarget.Android,
            options = buildOpts,
        };
        var report = BuildPipeline.BuildPlayer(opts);
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
        {
            Debug.LogError($"HKBuild FAILED: {report.summary.result}, errors={report.summary.totalErrors}");
            EditorApplication.Exit(1);
        }
        Debug.Log($"HKBuild OK: {outPath} ({report.summary.totalSize} bytes)");
        EditorApplication.Exit(0);
    }
}
