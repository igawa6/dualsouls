using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;
using Debug = UnityEngine.Debug;

// [BOOT] SAF plumbing for first-run provisioning: drives HKPicker.java (folder pick, file pick,
// tree indexing, background copy) and reports back to the HKBoot UI. Nothing here touches the
// game — it runs before any Hollow Knight code exists in the process.
public static class HKProvision
{
    // Files the picker writes its result into (line 1 = uri, line 2 = docId; empty = cancelled).
    const string FOLDER_RESULT = "hk_gog_folder.txt";
    const string FILE_RESULT   = "hk_pick_file.txt";

    // Files that must exist in a real Hollow Knight install. Checked before anything expensive,
    // so "you picked your Downloads folder" fails in a second with a useful message rather than
    // halfway through a multi-minute rebuild.
    static readonly string[] ANCHORS = {
        "globalgamemanagers", "resources.assets", "Managed/Assembly-CSharp.dll", "level0",
    };

    static AndroidJavaClass picker;
    static AndroidJavaObject activity;

    // Shared with HKSaves: the same bound picker/activity and the same result-file waiter, so save
    // export/import cannot drift from the provisioning flows that already work.
    public static AndroidJavaClass Picker   { get { return picker; } }
    public static AndroidJavaObject Activity { get { return activity; } }
    public static bool Ready() { return Bind(); }
    public const string PICK_FOLDER_RESULT = FOLDER_RESULT;
    public const string PICK_FILE_RESULT   = FILE_RESULT;

    static bool Bind()
    {
        try
        {
            if (picker == null) picker = new AndroidJavaClass("com.radit.hkaux.HKPicker");
            if (activity == null)
                using (var up = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                    activity = up.GetStatic<AndroidJavaObject>("currentActivity");
            return picker != null && activity != null;
        }
        catch (Exception e) { Debug.Log($"HKProv: bind failed {e.Message}"); return false; }
    }

    // ---- entry points called by the HKBoot hub ----------------------------------------------
    // Four independent actions, not a wizard: the user can pick the folder and the patch in either
    // order (or re-pick either one), and only then build. Each records its result so the hub's
    // checkmarks survive a relaunch.
    public static void PickGameFolder(HKBoot ui)  { ui.StartCoroutine(FolderFlow(ui)); }
    public static void PickPatch(HKBoot ui)       { ui.StartCoroutine(PatchPickFlow(ui)); }
    public static void BuildData(HKBoot ui)       { ui.StartCoroutine(BuildFlow(ui)); }
    public static void PickExistingObb(HKBoot ui) { ui.StartCoroutine(ObbFlow(ui)); }

    static string srcUri; static string[] srcDocIds;

    // ---- flows -------------------------------------------------------------------------------

    // Step 1: pick the user's Hollow Knight folder and prove it is the exact build this patch
    // was generated against, before anything expensive has happened.
    static IEnumerator FolderFlow(HKBoot ui)
    {
        if (!Bind()) { ui.OnFailed("Android bridge unavailable."); yield break; }
        string res = Path.Combine(Application.persistentDataPath, FOLDER_RESULT);
        ui.OnPicking("Choose the folder that holds your Hollow Knight copy…");
        yield return null;                      // paint once before the picker takes the screen
        try { picker.CallStatic("pick", activity, Application.persistentDataPath); }
        catch (Exception e) { ui.OnFailed("Could not open the folder picker: " + e.Message); yield break; }

        Debug.Log("HKProv: folder picker launched, waiting for result");
        string uri = null;
        yield return WaitForPick(res, r => uri = r);
        Debug.Log($"HKProv: folder pick returned '{(uri == null ? "<timeout>" : uri)}'");
        if (uri == null) { ui.OnFailed("The folder picker timed out."); yield break; }
        if (uri.Length == 0) { ui.OnCancelled(); yield break; }

        ui.OnProgress("Reading your Hollow Knight folder…", 0f);
        yield return null;                      // let the UI paint before the blocking tree walk

        string[] docIds; string prefix, info, err;
        if (!ResolveFolder(uri, out docIds, out prefix, out info, out err)) { ui.OnFailed(err); yield break; }
        srcUri = uri; srcDocIds = docIds;
        ui.OnFolderReady(uri, prefix, info);
    }

    // Walk a picked tree and map the manifest's file list onto SAF document ids. Blocking (a few
    // seconds for a full install), so callers show a status line first.
    //
    // Kept separate from the pick because it also runs at build time: document ids are process
    // state, while the hub's checkmark is persisted, so after a relaunch the tree must be re-walked
    // before the applier can open anything.
    static bool ResolveFolder(string uri, out string[] docIds, out string prefix, out string info, out string err)
    {
        docIds = null; prefix = null; info = null; err = null;
        string index;
        var sw = Stopwatch.StartNew();
        try { index = picker.CallStatic<string>("indexTree", activity, uri); }
        catch (Exception e) { err = "Could not read that folder: " + e.Message; return false; }
        sw.Stop();

        // The picked folder may be either "Hollow Knight" or "Hollow Knight_Data" — accept both by
        // detecting which prefix the anchors sit behind.
        int files = 0; long bytes = 0;
        foreach (var line in index.Split('\n'))
        {
            if (line.Length == 0) continue;
            var p = line.Split('\t');
            if (p.Length < 3) continue;
            files++;
            long sz; long.TryParse(p[1], out sz); bytes += sz;
            if (prefix == null)
            {
                if (p[0] == "globalgamemanagers") prefix = "";
                else if (p[0].EndsWith("/globalgamemanagers")) prefix = p[0].Substring(0, p[0].Length - "globalgamemanagers".Length);
            }
        }
        Debug.Log($"HKProv: indexed {files} files ({bytes / 1048576} MB) in {sw.ElapsedMilliseconds} ms, prefix='{prefix}'");

        if (files == 0) { err = "That folder appears to be empty, or could not be read."; return false; }
        if (prefix == null)
        {
            err = $"That doesn't look like a Hollow Knight folder ({files} files, no 'globalgamemanagers').\n\n"
                + "Pick the folder that contains 'Hollow Knight_Data'.";
            return false;
        }
        foreach (var a in ANCHORS)
            if (index.IndexOf(prefix + a + "\t", StringComparison.Ordinal) < 0)
            { err = $"Your Hollow Knight folder is missing '{a}'.\n\nIt may be an unsupported version or an incomplete copy."; return false; }

        // Resolve the exact files the patch is built from, in the frozen manifest order, and check
        // each one's size. A wrong size means a different build of the game, which is far better to
        // catch now — by name — than as a corrupt result after several minutes of work.
        var byPath = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var line in index.Split('\n'))
        {
            if (line.Length == 0) continue;
            var p = line.Split('\t');
            if (p.Length >= 3) byPath[p[0]] = p;
        }
        // Check the WHOLE install, not just the handful the patch is encoded from: every file a
        // genuine copy contains must be present at exactly the right size. Extra files (mods, save
        // backups, launcher junk) are ignored — they cannot affect the result.
        int missing = 0, wrongSize = 0; string firstBad = null, firstBadWhy = null;
        for (int i = 0; i < HKManifest.CheckPaths.Length; i++)
        {
            string[] row;
            if (!byPath.TryGetValue(prefix + HKManifest.CheckPaths[i], out row))
            {
                missing++;
                if (firstBad == null) { firstBad = HKManifest.CheckPaths[i]; firstBadWhy = "is missing"; }
                continue;
            }
            long sz; long.TryParse(row[1], out sz);
            if (sz != HKManifest.CheckSizes[i])
            {
                wrongSize++;
                if (firstBad == null)
                { firstBad = HKManifest.CheckPaths[i]; firstBadWhy = $"is {sz / 1024} KB, expected {HKManifest.CheckSizes[i] / 1024} KB"; }
            }
        }
        if (firstBad != null)
        {
            int bad = missing + wrongSize;
            err = $"That copy of Hollow Knight does not match this patch: {bad} of "
                + $"{HKManifest.CheckPaths.Length} files are wrong.\n\nFor example, '{firstBad}' {firstBadWhy}.\n\n"
                + $"This patch is for the {HKManifest.Variant.ToUpperInvariant()} version {HKManifest.GameVersion}, unmodified.";
            return false;
        }

        // Now resolve the SAF handles for the slice the applier actually reads.
        // fix(1.0.0): this used a bare indexer. When the source slice listed a file the user's copy
        // does not have, it threw KeyNotFoundException *after* the folder had already been reported
        // as verified — the build then died at 0% with nothing on screen. That is exactly what every
        // Steam user hit, because the slice wrongly included two GOG-only Galaxy DLLs. The slice is
        // now the cross-store common set, but never trust it again: report the offending file.
        var ids = new string[HKManifest.Paths.Length];
        for (int i = 0; i < HKManifest.Paths.Length; i++)
        {
            string[] row;
            if (!byPath.TryGetValue(prefix + HKManifest.Paths[i], out row))
            {
                err = $"Your copy is missing '{HKManifest.Paths[i]}', which this patch needs.\n\n"
                    + $"This patch is for the {HKManifest.Variant.ToUpperInvariant()} version "
                    + $"{HKManifest.GameVersion}, unmodified.";
                return false;
            }
            ids[i] = row[2];
        }

        docIds = ids;
        info = $"{HKManifest.CheckPaths.Length} files verified, {bytes / 1048576} MB";
        return true;
    }

    // Step 2: pick the patch. Validated on the spot so a green checkmark means "this really is the
    // patch for this build", not merely "a file was chosen".
    static IEnumerator PatchPickFlow(HKBoot ui)
    {
        if (!Bind()) { ui.OnFailed("Android bridge unavailable."); yield break; }
        if (!HasApplier()) { ui.OnFailed(NO_APPLIER); yield break; }

        string res = Path.Combine(Application.persistentDataPath, FILE_RESULT);
        ui.OnPicking($"Choose the patch file ({HKManifest.PatchName})…");
        yield return null;
        try { picker.CallStatic("pickFile", activity, Application.persistentDataPath); }
        catch (Exception e) { ui.OnFailed("Could not open the file picker: " + e.Message); yield break; }

        Debug.Log("HKProv: patch picker launched, waiting for result");
        string uri = null;
        yield return WaitForPick(res, r => uri = r);
        Debug.Log($"HKProv: patch pick returned '{(uri == null ? "<timeout>" : uri)}'");
        if (uri == null) { ui.OnFailed("The file picker timed out."); yield break; }
        if (uri.Length == 0) { ui.OnCancelled(); yield break; }

        long psz = -1;
        try { psz = picker.CallStatic<long>("uriSize", activity, uri); } catch { }
        if (psz > 0 && HKManifest.PatchSize > 0 && psz != HKManifest.PatchSize)
        { ui.OnFailed($"That file is {psz / 1048576} MB; the patch for this build is {HKManifest.PatchSize / 1048576} MB.\n\nDid you pick the right file?"); yield break; }

        ui.OnPatchReady(uri, psz > 0 ? $"{psz / 1048576} MB — verified" : "selected");
    }

    const string NO_APPLIER = "This build has no patch applier.\n\nUse \"Install a prebuilt .obb\" instead.";
    static bool HasApplier() { try { return picker.CallStatic<bool>("hasApplier"); } catch { return false; } }

    // Step 3: rebuild the game data from the two things the user already chose.
    static IEnumerator BuildFlow(HKBoot ui)
    {
        if (!Bind()) { ui.OnFailed("Android bridge unavailable."); yield break; }
        if (!ui.HasFolder || !ui.HasPatch) { ui.OnFailed("Choose your Hollow Knight folder and the patch file first."); yield break; }
        if (!HasApplier()) { ui.OnFailed(NO_APPLIER); yield break; }

        if (srcDocIds == null || srcUri != ui.SrcUri)
        {
            ui.OnProgress("Re-reading your Hollow Knight folder…", 0f);
            yield return null;
            string[] ids; string prefix, info, err;
            if (!ResolveFolder(ui.SrcUri, out ids, out prefix, out info, out err))
            { ui.ForgetFolder(); ui.OnFailed(err + "\n\nChoose your Hollow Knight folder again."); yield break; }
            srcUri = ui.SrcUri; srcDocIds = ids;
        }

        string patchUri = ui.PatchUri;
        long psz = -1;
        try { psz = picker.CallStatic<long>("uriSize", activity, patchUri); } catch { }
        if (psz <= 0)
        { ui.ForgetPatch(); ui.OnFailed("The patch file can no longer be opened — it may have been moved or deleted.\n\nChoose it again."); yield break; }

        // Space check before starting: the OBB is written in full before anything is replaced.
        try
        {
            var di = new DriveInfo(ui.ObbDir);   // statvfs of the ACTUAL storage volume — GetPathRoot collapsed to "/", whose free-space answer made the guard a no-op (or a false failure)
            if (di.AvailableFreeSpace > 0 && di.AvailableFreeSpace < HKManifest.TargetSize + (128L << 20))
            { ui.OnFailed($"Not enough free space: about {(HKManifest.TargetSize >> 20) + 128} MB needed, {di.AvailableFreeSpace / 1048576} MB free."); yield break; }
        }
        catch { }

        ui.OnProgress("Building game data from your copy…", 0f);
        Debug.Log($"HKProv: applyPatch starting -> {ui.ObbPath} (target {HKManifest.TargetSize} bytes)");
        try
        {
            picker.CallStatic("applyPatch", activity, srcUri, srcDocIds, HKManifest.Sizes,
                              patchUri, ui.ObbPath, HKManifest.TargetSize);
        }
        catch (Exception e) { ui.OnFailed("Could not start: " + e.Message); yield break; }

        while (true)
        {
            bool running = true; long done = 0;
            try
            {
                running = picker.CallStatic<bool>("isApplyRunning");
                done = picker.CallStatic<long>("getApplyProgress");
            }
            catch { }
            float frac = HKManifest.TargetSize > 0 ? (float)done / HKManifest.TargetSize : 0f;
            ui.OnProgress($"Building game data from your copy…  {done / 1048576} / {HKManifest.TargetSize / 1048576} MB", frac);
            if (!running) break;
            yield return new WaitForSecondsRealtime(0.3f);
        }

        string aerr = "";
        try { aerr = picker.CallStatic<string>("getApplyError"); } catch { }
        Debug.Log($"HKProv: applyPatch finished, error='{aerr}'");
        if (!string.IsNullOrEmpty(aerr) && aerr != "null") { ui.OnFailed("Could not build the game data:\n" + aerr); yield break; }
        if (!File.Exists(ui.ObbPath)) { ui.OnFailed("Finished, but no game data was produced."); yield break; }
        yield return VerifyAndFinish(ui);
    }

    // Install a finished OBB the user already has (built with xdelta3 on a PC or in Termux).
    static IEnumerator ObbFlow(HKBoot ui)
    {
        if (!Bind()) { ui.OnFailed("Android bridge unavailable."); yield break; }
        string res = Path.Combine(Application.persistentDataPath, FILE_RESULT);
        ui.OnPicking("Choose the finished .obb…");
        yield return null;
        try { picker.CallStatic("pickFile", activity, Application.persistentDataPath); }
        catch (Exception e) { ui.OnFailed("Could not open the file picker: " + e.Message); yield break; }

        string uri = null;
        yield return WaitForPick(res, r => uri = r);
        if (string.IsNullOrEmpty(uri)) { ui.OnCancelled(); yield break; }

        long total = -1;
        try { total = picker.CallStatic<long>("uriSize", activity, uri); } catch { }
        if (total > 0 && total < 64L * 1024 * 1024)
        { ui.OnFailed($"That file is only {total / 1048576} MB — the game data should be several hundred MB.\n\nDid you pick the patch instead of the .obb?"); yield break; }

        // Free-space guard: copying into a full filesystem otherwise fails deep into the copy.
        try
        {
            var di = new DriveInfo(ui.ObbDir);   // statvfs of the ACTUAL storage volume — GetPathRoot collapsed to "/", whose free-space answer made the guard a no-op (or a false failure)
            if (total > 0 && di.AvailableFreeSpace > 0 && di.AvailableFreeSpace < total + (64L << 20))
            { ui.OnFailed($"Not enough free space: {total / 1048576} MB needed, {di.AvailableFreeSpace / 1048576} MB free."); yield break; }
        }
        catch { }

        ui.OnProgress("Installing game data…", 0f);
        try { picker.CallStatic("installFile", activity, uri, ui.ObbPath); }
        catch (Exception e) { ui.OnFailed("Could not start the copy: " + e.Message); yield break; }

        while (true)
        {
            bool done = false; long cd = 0, ct = 0;
            try
            {
                done = picker.CallStatic<bool>("isCopyFinished");
                cd = picker.CallStatic<long>("getCopyDone");
                ct = picker.CallStatic<long>("getCopyTotal");
            }
            catch { }
            if (ct > 0) ui.OnProgress($"Installing game data…  {cd / 1048576} / {ct / 1048576} MB", (float)cd / ct);
            else ui.OnProgress($"Installing game data…  {cd / 1048576} MB", 0f);
            if (done) break;
            yield return new WaitForSecondsRealtime(0.25f);
        }

        string err = "";
        try { err = picker.CallStatic<string>("getCopyError"); } catch { }
        if (!string.IsNullOrEmpty(err)) { ui.OnFailed("Copy failed: " + err); yield break; }
        if (!File.Exists(ui.ObbPath)) { ui.OnFailed("The copy finished but the game data is missing."); yield break; }

        yield return VerifyAndFinish(ui);
    }

    // Hash the installed data once and remember the result, so later launches start instantly.
    static IEnumerator VerifyAndFinish(HKBoot ui)
    {
        long len = 0;
        try { len = new FileInfo(ui.ObbPath).Length; } catch { }
        if (HKBoot.EXPECTED_OBB_SIZE > 0 && len != HKBoot.EXPECTED_OBB_SIZE)
        {
            ui.OnFailed($"Installed data is {len / 1048576} MB but this build expects "
                      + $"{HKBoot.EXPECTED_OBB_SIZE / 1048576} MB.\n\nThe .obb does not match this APK.");
            yield break;
        }
        if (HKBoot.EXPECTED_OBB_SHA256.Length == 64)
        {
            ui.OnProgress("Verifying game data…", 0f);
            yield return null;
            string got = "";
            try { got = picker.CallStatic<string>("sha256", ui.ObbPath); } catch (Exception e) { Debug.Log("HKProv: sha err " + e.Message); }
            if (!string.Equals(got, HKBoot.EXPECTED_OBB_SHA256, StringComparison.OrdinalIgnoreCase))
            { ui.OnFailed("The installed game data is corrupt or belongs to a different build."); yield break; }
        }
        // Stamp it: this is what tells the next launch that THIS install placed the data. Clearing
        // app storage removes the stamp, which makes the app start over from scratch (see HKBoot).
        try { File.WriteAllText(HKBoot.StampPath, HKBoot.StampFor(len)); }
        catch (Exception e) { Debug.Log($"HKProv: could not write the data stamp ({e.Message})"); }
        Debug.Log($"HKProv: game data installed ({len} bytes) at {ui.ObbPath}");
        ui.OnInstalled();
    }

    // Poll for the picker's result file. Returns null on timeout, "" when the user cancelled.
    public static IEnumerator WaitForPick(string resultPath, Action<string> onResult)
    {
        float deadline = Time.realtimeSinceStartup + 300f;   // 5 min: the system picker owns the screen
        float nextBeat = Time.realtimeSinceStartup + 5f;
        while (Time.realtimeSinceStartup < deadline)
        {
            if (Time.realtimeSinceStartup >= nextBeat)
            { nextBeat = Time.realtimeSinceStartup + 5f; Debug.Log($"HKProv: still waiting for {Path.GetFileName(resultPath)} (timeScale={Time.timeScale})"); }
            if (File.Exists(resultPath))
            {
                string uri = "";
                try
                {
                    var lines = File.ReadAllLines(resultPath);
                    uri = lines.Length > 0 ? lines[0].Trim() : "";
                }
                catch { }
                try { File.Delete(resultPath); } catch { }
                onResult(uri);
                yield break;
            }
            yield return new WaitForSecondsRealtime(0.2f);
        }
        // Unity is PAUSED while the system picker owns the screen, so on a pick that took longer than the
        // deadline the loop condition is already false on the first resumed frame — check the file once more
        // before declaring a timeout, or a successful >5-minute pick is thrown away.
        if (File.Exists(resultPath))
        {
            string uri = "";
            try { var lines = File.ReadAllLines(resultPath); uri = lines.Length > 0 ? lines[0].Trim() : ""; } catch { }
            try { File.Delete(resultPath); } catch { }
            onResult(uri);
            yield break;
        }
        onResult(null);
    }
}
