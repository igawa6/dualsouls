using System;
using System.Collections;
using System.IO;
using UnityEngine;

// [SAVES] Export/import of Hollow Knight's four save slots, driven from the hub's "Save Files" screen.
//
// HK keeps its saves next to everything else in persistentDataPath: userN.dat, plus a version-suffixed
// userN_<gameVersion>.dat, plus its own .bak1/.bak2 rotations and a global shared.dat. We only move the
// two files that ARE the slot — the rotations are HK's business and copying them back would just fight
// its own bookkeeping.
//
// Why this file exists at all: the app's data directory is wiped by "Clear storage" and disappears with
// the package, and there is no other copy of a save anywhere. Both directions go through the Storage
// Access Framework, so the user picks the location and no storage permission is needed.
//
// Export is written entirely against public Android APIs from C# (DocumentsContract + ContentResolver)
// rather than adding a Java helper — deliberately, because touching HKPicker.java would force a FULL
// Unity build, which regenerates the OBB with a new unity_obb_guid and would invalidate the released
// patch and every existing install's game data. Import reuses the existing threaded copy helper.
public static class HKSaves
{
    public const int SLOTS = 4;

    static string Dir { get { return Application.persistentDataPath; } }
    public static string SlotPath(int n)      { return Path.Combine(Dir, $"user{n}.dat"); }
    public static string SlotVersioned(int n) { return Path.Combine(Dir, $"user{n}_{HKManifest.GameVersion}.dat"); }

    public static bool Exists(int n)
    {
        try { return File.Exists(SlotPath(n)); } catch { return false; }
    }

    public static string Describe(int n)
    {
        try
        {
            if (!Exists(n)) return "empty";
            var fi = new FileInfo(SlotPath(n));
            return $"{fi.Length / 1024} KB   ·   {fi.LastWriteTime:d MMM HH:mm}";
        }
        catch { return "unreadable"; }
    }

    public static void Export(HKBoot ui, int n) { ui.StartCoroutine(ExportFlow(ui, n)); }
    public static void Import(HKBoot ui, int n) { ui.StartCoroutine(ImportFlow(ui, n)); }

    // ---- export ---------------------------------------------------------------------------------
    static IEnumerator ExportFlow(HKBoot ui, int n)
    {
        if (!HKProvision.Ready()) { ui.OnFailed("Android bridge unavailable."); yield break; }
        if (!Exists(n)) { ui.OnFailed($"Slot {n} is empty — there is nothing to export."); yield break; }

        string res = Path.Combine(Dir, HKProvision.PICK_FOLDER_RESULT);
        ui.OnPicking($"Choose a folder to export slot {n} into…");
        yield return null;
        try { HKProvision.Picker.CallStatic("pick", HKProvision.Activity, Dir); }
        catch (Exception e) { ui.OnFailed("Could not open the folder picker: " + e.Message); yield break; }

        string tree = null;
        yield return HKProvision.WaitForPick(res, r => tree = r);
        if (tree == null) { ui.OnFailed("The folder picker timed out."); yield break; }
        if (tree.Length == 0) { ui.OnCancelled(); yield break; }

        ui.OnProgress($"Exporting slot {n}…", 0f);
        yield return null;

        // ONE file per slot. HK keeps a version-suffixed twin next to userN.dat, but Import writes that
        // twin itself from whatever is picked, so exporting both would just hand the user two identical
        // files and an invitation to pick the wrong one.
        string err = null, where = null;
        if (!WriteIntoTree(tree, Path.GetFileName(SlotPath(n)), SlotPath(n), out err, out where))
        { ui.OnFailed($"Could not write the export:\n{err}"); yield break; }
        Debug.Log($"HKSaves: exported slot {n} -> {where}");
        // Name the destination: an export that only says "done" cannot be checked, and SAF puts the
        // file wherever the picker was pointed, which is not always where the user thought it was.
        ui.OnDone($"Slot {n} exported as user{n}.dat\n\nin  {where}");
    }

    // Create a document inside a picked SAF tree and stream a local file into it.
    static bool WriteIntoTree(string treeUriStr, string displayName, string srcPath, out string err, out string where)
    {
        err = null; where = null;
        try
        {
            // Java's byte is SIGNED, so a Java byte[] parameter is sbyte[] on this side. Passing byte[]
            // makes Unity convert it and log "converting Byte array is obsolete" on every call; the
            // reinterpret below is the type the JNI call actually wants.
            byte[] raw = File.ReadAllBytes(srcPath);            // saves are ~64 KB; one read is fine
            var bytes = new sbyte[raw.Length];
            Buffer.BlockCopy(raw, 0, bytes, 0, raw.Length);
            using (var uriCls = new AndroidJavaClass("android.net.Uri"))
            using (var dc = new AndroidJavaClass("android.provider.DocumentsContract"))
            using (var resolver = HKProvision.Activity.Call<AndroidJavaObject>("getContentResolver"))
            using (var treeUri = uriCls.CallStatic<AndroidJavaObject>("parse", treeUriStr))
            {
                string treeDocId = dc.CallStatic<string>("getTreeDocumentId", treeUri);
                where = treeDocId;                              // e.g. "primary:Download/HK saves"
                using (var parent = dc.CallStatic<AndroidJavaObject>("buildDocumentUriUsingTree", treeUri, treeDocId))
                using (var doc = dc.CallStatic<AndroidJavaObject>("createDocument", resolver, parent,
                                                                 "application/octet-stream", displayName))
                {
                    if (doc == null) { err = $"the folder would not accept a new file named '{displayName}'"; return false; }
                    where = $"{treeDocId}  ({doc.Call<string>("toString")})";
                    using (var os = resolver.Call<AndroidJavaObject>("openOutputStream", doc))
                    {
                        if (os == null) { err = "could not open the destination for writing"; return false; }
                        os.Call("write", bytes);
                        os.Call("flush");
                        os.Call("close");
                    }
                }
            }
            return true;
        }
        catch (Exception e) { err = e.Message; return false; }
    }

    // ---- import ---------------------------------------------------------------------------------
    static IEnumerator ImportFlow(HKBoot ui, int n)
    {
        if (!HKProvision.Ready()) { ui.OnFailed("Android bridge unavailable."); yield break; }

        string res = Path.Combine(Dir, HKProvision.PICK_FILE_RESULT);
        ui.OnPicking($"Choose a save file to load into slot {n}…");
        yield return null;
        try { HKProvision.Picker.CallStatic("pickFile", HKProvision.Activity, Dir); }
        catch (Exception e) { ui.OnFailed("Could not open the file picker: " + e.Message); yield break; }

        string uri = null;
        yield return HKProvision.WaitForPick(res, r => uri = r);
        if (uri == null) { ui.OnFailed("The file picker timed out."); yield break; }
        if (uri.Length == 0) { ui.OnCancelled(); yield break; }

        // Size sanity: a slot is tens of KB. Catching "you picked the 667 MB patch" here is much kinder
        // than overwriting a save with it and finding out when the game refuses to load.
        long sz = -1;
        try { sz = HKProvision.Picker.CallStatic<long>("uriSize", HKProvision.Activity, uri); } catch { }
        if (sz == 0) { ui.OnFailed("That file is empty."); yield break; }
        if (sz > 8L * 1024 * 1024)
        { ui.OnFailed($"That file is {sz / 1048576} MB. A Hollow Knight save is a few dozen KB — that is not a save file."); yield break; }

        // Keep whatever is being replaced. An import is destructive and the thing it destroys may be
        // the only copy, so the undo has to exist before the write, not after.
        try
        {
            if (File.Exists(SlotPath(n))) File.Copy(SlotPath(n), SlotPath(n) + ".hkbak", true);
        }
        catch (Exception e) { Debug.Log($"HKSaves: could not back up slot {n} ({e.Message})"); }

        ui.OnProgress($"Importing into slot {n}…", 0f);
        try { HKProvision.Picker.CallStatic("installFile", HKProvision.Activity, uri, SlotPath(n)); }
        catch (Exception e) { ui.OnFailed("Could not start the copy: " + e.Message); yield break; }

        while (true)
        {
            bool done = false; long cd = 0, ct = 0;
            try
            {
                done = HKProvision.Picker.CallStatic<bool>("isCopyFinished");
                cd = HKProvision.Picker.CallStatic<long>("getCopyDone");
                ct = HKProvision.Picker.CallStatic<long>("getCopyTotal");
            }
            catch { }
            ui.OnProgress($"Importing into slot {n}…", ct > 0 ? (float)cd / ct : 0f);
            if (done) break;
            yield return new WaitForSecondsRealtime(0.15f);
        }

        string cerr = "";
        try { cerr = HKProvision.Picker.CallStatic<string>("getCopyError"); } catch { }
        if (!string.IsNullOrEmpty(cerr)) { ui.OnFailed("Import failed: " + cerr); yield break; }

        // HK looks for the version-suffixed twin on this build, so write both or the slot reads as the
        // OLD save (or as empty) even though userN.dat is sitting right there. A failed twin write is a
        // FAILED import (the game would load the old save while the UI claims success) — surface it.
        try { File.Copy(SlotPath(n), SlotVersioned(n), true); }
        catch (Exception e)
        {
            ui.OnFailed($"Import copied the file but could not activate it ({e.Message}).\n\nTry again; the previous save is kept as user{n}.dat.hkbak.");
            yield break;
        }

        Debug.Log($"HKSaves: imported slot {n} ({sz} bytes)");
        ui.OnDone($"Slot {n} imported. The previous contents are kept as user{n}.dat.hkbak.");
    }
}
