using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEngine;

// [SAVE FIX] Replaces Hollow Knight's two File.Replace call sites on Android with rename/unlink
// commits so saving works on FUSE-backed emulated storage where link() fails with EINVAL.
//
// Why this exists:
//   Hollow Knight 1.5.12620 calls System.IO.File.Replace in exactly two places:
//     1. DesktopPlatform.WriteSaveSlot  (userN.dat after the first save; the first save uses Move)
//     2. JsonSharedData.WriteAllBytesSafe  (shared.dat; its fallback only catches
//        PlatformNotSupportedException, not IOException)
//   On some Android devices (e.g. Retroid Pocket Duo on Android 14/16 / GammaOS), Mono/IL2CPP's
//   File.Replace routes through LinkOrCopyFile -> POSIX link(), which FUSE denies with EINVAL
//   ("IOException: Invalid argument"). Sitting on a bench or quitting to menu then hangs forever
//   on the save icon with progress stuck in userN.dat.new (issues #18, #20, #23).
//
// How this works without touching Assembly-CSharp sources or forcing a full OBB rebuild:
//   DesktopPlatform delegates save-slot and roaming shared-data calls to its private
//   `onlineSubsystem` field whenever present, and stores shared data in `roamingSharedData`.
//   On Android, if no real online subsystem is active, we install a lightweight local
//   DesktopOnlineSubsystem and SafeJsonSharedData that keep all files in the exact same
//   persistentDataPath locations and formats while never calling File.Replace.
public static class HKSaveFix
{
    const string SHARED_DATA_FILE = "shared.dat";
    const int MAX_SLOT_BACKUPS = 3;

    static bool subscribed;
    static bool installed;

    static readonly BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Boot()
    {
        if (Application.platform != RuntimePlatform.Android) return;
        EnsureSubscribed();
        TryInstall();
    }

    // Safety net in case Platform.Current was initialized after BeforeSceneLoad order ran.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void BootAfterScene()
    {
        if (Application.platform != RuntimePlatform.Android) return;
        EnsureSubscribed();
        TryInstall();
    }

    static void EnsureSubscribed()
    {
        if (subscribed) return;
        subscribed = true;
        try { Platform.PlatformBecameCurrent += OnPlatformBecameCurrent; }
        catch (Exception e) { Debug.Log($"HKSaveFix: subscribe failed: {e.Message}"); }
    }

    static void OnPlatformBecameCurrent()
    {
        if (Application.platform != RuntimePlatform.Android) return;
        TryInstall();
    }

    // Idempotent installer. Returns true if our safe save handlers are installed on DesktopPlatform.
    public static bool TryInstall()
    {
        try
        {
            var dp = Platform.Current as DesktopPlatform;
            if (dp == null) return false;

            var dpType = typeof(DesktopPlatform);
            var onlineFi = dpType.GetField("onlineSubsystem", InstanceNonPublic);
            var roamingFi = dpType.GetField("roamingSharedData", InstanceNonPublic);
            var saveDirFi = dpType.GetField("saveDirPath", InstanceNonPublic);
            if (onlineFi == null || roamingFi == null)
            {
                Debug.LogWarning("HKSaveFix: DesktopPlatform fields missing; save fix not installed.");
                return false;
            }

            var existingOnline = onlineFi.GetValue(dp) as DesktopOnlineSubsystem;
            if (existingOnline is SafeSaveSubsystem)
            {
                installed = true;
                return true;
            }
            if (existingOnline != null)
            {
                Debug.Log($"HKSaveFix: leaving existing onlineSubsystem '{existingOnline.GetType().Name}' untouched.");
                return false;
            }

            string saveDir = saveDirFi != null ? saveDirFi.GetValue(dp) as string : null;
            if (string.IsNullOrEmpty(saveDir))
                saveDir = Application.persistentDataPath;

            var safeJson = new SafeJsonSharedData(saveDir, SHARED_DATA_FILE, true);
            MergeExistingSharedData(roamingFi.GetValue(dp), safeJson);

            var wrappedRoaming = DesktopPlatform.CreateUpgradedSharedData(safeJson, new PlayerPrefsSharedData(true));
            var subsystem = new SafeSaveSubsystem(dp, saveDir, wrappedRoaming);

            roamingFi.SetValue(dp, wrappedRoaming);
            onlineFi.SetValue(dp, subsystem);

            if (!installed)
            {
                installed = true;
                Debug.Log($"HKSaveFix: installed FUSE-safe save handlers for '{saveDir}'");
            }
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError($"HKSaveFix: install failed: {e}");
            return false;
        }
    }

    static void MergeExistingSharedData(object existingRoaming, SafeJsonSharedData target)
    {
        if (existingRoaming == null || target == null) return;
        try
        {
            object candidate = existingRoaming;
            if (candidate is UpgradedSharedData)
            {
                var newFi = typeof(UpgradedSharedData).GetField("newSharedData", InstanceNonPublic);
                if (newFi != null)
                    candidate = newFi.GetValue(candidate);
            }

            var custom = candidate as CustomSharedData;
            if (custom == null || ReferenceEquals(custom, target) || custom.SharedData == null)
                return;

            foreach (var kv in custom.SharedData)
            {
                if (kv.Key != null && kv.Value != null)
                    target.SharedData[kv.Key] = kv.Value;
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"HKSaveFix: could not merge existing shared data: {e.Message}");
        }
    }

    // Write bytes to a file and flush through to storage.
    internal static void WriteFileFlushed(string path, byte[] data)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(data, 0, data.Length);
            try { fs.Flush(true); }
            catch { fs.Flush(); }
        }
    }

    // Replace destPath with sourcePath using only rename/unlink operations (never POSIX link()).
    // If destPath exists, moves it aside to backupPath (replacing any previous file there) and
    // restores it if moving sourcePath into place fails.
    internal static void SafeReplace(string sourcePath, string destPath, string backupPath)
    {
        if (!File.Exists(destPath))
        {
            File.Move(sourcePath, destPath);
            return;
        }

        bool movedAside = false;
        if (!string.IsNullOrEmpty(backupPath))
        {
            if (File.Exists(backupPath))
                File.Delete(backupPath);
            File.Move(destPath, backupPath);
            movedAside = true;
        }
        else
        {
            File.Delete(destPath);
        }

        try
        {
            File.Move(sourcePath, destPath);
        }
        catch
        {
            if (movedAside)
            {
                try
                {
                    if (!File.Exists(destPath) && File.Exists(backupPath))
                        File.Move(backupPath, destPath);
                }
                catch (Exception restoreErr)
                {
                    Debug.LogError($"HKSaveFix: could not restore '{destPath}' after failed commit: {restoreErr}");
                }
            }
            throw;
        }
    }

    // Matches DesktopPlatform.GetBackupNumber rotation (up to 3 numeric .bakN files) while ignoring
    // non-numeric files such as userN.dat.bak or HKSaves' userN.dat.hkbak.
    internal static int NextBackupNumber(string backupPrefix)
    {
        int maxNum = 0;
        string dir = Path.GetDirectoryName(backupPrefix);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return 1;

        var numeric = new List<KeyValuePair<int, string>>();
        string[] files = Directory.GetFiles(dir);
        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i];
            if (!file.StartsWith(backupPrefix, StringComparison.Ordinal))
                continue;

            string suffix = file.Substring(backupPrefix.Length);
            if (suffix.Length == 0)
                continue;

            int num;
            if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out num))
            {
                numeric.Add(new KeyValuePair<int, string>(num, file));
                if (num > maxNum)
                    maxNum = num;
            }
            else
            {
                Debug.LogWarning($"HKSaveFix: ignoring non-numeric backup file '{file}'.");
            }
        }

        if (numeric.Count >= MAX_SLOT_BACKUPS)
        {
            numeric.Sort((a, b) => a.Key.CompareTo(b.Key));
            int toDelete = numeric.Count - MAX_SLOT_BACKUPS + 1;
            for (int i = 0; i < toDelete; i++)
            {
                try { File.Delete(numeric[i].Value); }
                catch (Exception e) { Debug.LogWarning($"HKSaveFix: could not delete old backup '{numeric[i].Value}': {e.Message}"); }
            }
        }

        return maxNum + 1;
    }

    // Local save subsystem routed through DesktopPlatform.onlineSubsystem.
    // Keeps vanilla behavior for achievements, save-slot reads, and existence checks while
    // writing save slots with SafeReplace instead of File.Replace.
    sealed class SafeSaveSubsystem : DesktopOnlineSubsystem
    {
        readonly DesktopPlatform platform;
        readonly string saveDir;
        readonly Platform.ISharedData roamingSharedData;

        public SafeSaveSubsystem(DesktopPlatform platform, string saveDir, Platform.ISharedData roamingSharedData)
        {
            this.platform = platform;
            this.saveDir = saveDir;
            this.roamingSharedData = roamingSharedData;
        }

        public override bool HandlesGameSaves { get { return true; } }
        public override bool HandlesRoamingSharedData { get { return true; } }
        public override Platform.ISharedData RoamingSharedData { get { return roamingSharedData; } }
        public override bool AreAchievementsFetched { get { return true; } }

        // Returning null lets DesktopPlatform.IsAchievementUnlocked fall through to RoamingSharedData.
        public override bool? IsAchievementUnlocked(string achievementId) { return null; }
        public override void PushAchievementUnlock(string achievementId) { }
        public override void ResetAchievements() { }

        public override void IsSaveSlotInUse(int slotIndex, Action<bool> callback)
        {
            platform.LocalIsSaveSlotInUse(slotIndex, callback);
        }

        public override void ReadSaveSlot(int slotIndex, Action<byte[]> callback)
        {
            platform.LocalReadSaveSlot(slotIndex, callback);
        }

        public override void ClearSaveSlot(int slotIndex, Action<bool> callback)
        {
            string saveSlotPath = GetSlotPath(slotIndex);
            bool successful;
            try
            {
                File.Delete(saveSlotPath);
                successful = true;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                successful = false;
            }
            CoreLoop.InvokeNext(delegate
            {
                if (callback != null)
                    callback(successful);
            });
        }

        public override void WriteSaveSlot(int slotIndex, byte[] bytes, Action<bool> callback)
        {
            string saveSlotPath = GetSlotPath(slotIndex);
            string backupPrefix = saveSlotPath + ".bak";
            string tmpPath = saveSlotPath + ".new";
            string versionedPath = GetVersionedSlotPath(slotIndex);

            bool successful;
            try
            {
                if (!Directory.Exists(saveDir))
                    Directory.CreateDirectory(saveDir);

                if (File.Exists(tmpPath))
                    Debug.LogWarning($"HKSaveFix: temp file '{tmpPath}' already existed and will be overwritten.");

                WriteFileFlushed(tmpPath, bytes);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                TryDelete(tmpPath);
                InvokeWriteCallback(callback, false);
                return;
            }

            // Mirror vanilla DesktopPlatform's version-suffixed twin write (non-fatal if it fails).
            try
            {
                WriteFileFlushed(versionedPath, bytes);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }

            try
            {
                if (File.Exists(saveSlotPath))
                {
                    int backupNum = NextBackupNumber(backupPrefix);
                    SafeReplace(tmpPath, saveSlotPath, backupPrefix + backupNum.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    File.Move(tmpPath, saveSlotPath);
                }
                successful = true;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                successful = false;
            }

            InvokeWriteCallback(callback, successful);
        }

        string GetSlotPath(int slotIndex)
        {
            string fileName = slotIndex == 0 ? "user.dat" : string.Format(CultureInfo.InvariantCulture, "user{0}.dat", slotIndex);
            return Path.Combine(saveDir, fileName);
        }

        string GetVersionedSlotPath(int slotIndex)
        {
            string stem = slotIndex == 0 ? "user_" : string.Format(CultureInfo.InvariantCulture, "user{0}_", slotIndex);
            return Path.Combine(saveDir, stem + HKManifest.GameVersion + ".dat");
        }

        static void InvokeWriteCallback(Action<bool> callback, bool successful)
        {
            CoreLoop.InvokeNext(delegate
            {
                if (callback != null)
                    callback(successful);
            });
        }

        static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }

    // Drop-in replacement for JsonSharedData that commits shared.dat with SafeReplace instead of
    // File.Replace. Reuses CustomSharedData's JSON/encryption helpers so no direct reference to
    // TeamCherry.SharedUtils or BinaryFormatter is needed.
    sealed class SafeJsonSharedData : CustomSharedData
    {
        readonly bool useEncryption;
        readonly string saveDir;
        readonly string dataPath;
        bool isLoading;

        public SafeJsonSharedData(string saveDir, string fileName, bool useEncryption)
        {
            this.saveDir = saveDir;
            this.dataPath = Path.Combine(saveDir, fileName);
            this.useEncryption = useEncryption;
            Load();
        }

        public override void Save()
        {
            if (isLoading) return;
            string tmpPath = dataPath + ".tmp";
            string backupPath = GetBackupPath(dataPath);
            try
            {
                string json = base.SaveToJSON();
                byte[] bytes = CustomSharedData.JsonToBytes(json, useEncryption);
                if (!Directory.Exists(saveDir))
                    Directory.CreateDirectory(saveDir);

                WriteFileFlushed(tmpPath, bytes);
                if (File.Exists(dataPath))
                    SafeReplace(tmpPath, dataPath, backupPath);
                else
                    File.Move(tmpPath, dataPath);
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch { }
                Debug.LogError($"HKSaveFix: failed to save shared data to '{dataPath}': {ex}");
            }
        }

        public void Load()
        {
            isLoading = true;
            try
            {
                string backupPath = GetBackupPath(dataPath);
                if (File.Exists(dataPath) || File.Exists(backupPath))
                {
                    if (!TryLoadFromPath(dataPath))
                    {
                        Debug.LogWarning($"HKSaveFix: primary shared data at '{dataPath}' invalid or corrupted. Trying backup.");
                        if (!TryLoadFromPath(backupPath))
                            Debug.LogError("HKSaveFix: backup shared data is also invalid/corrupted.");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(ex);
            }
            finally
            {
                isLoading = false;
            }
        }

        bool TryLoadFromPath(string path)
        {
            if (!File.Exists(path)) return false;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes == null || bytes.Length == 0) return false;
                string json = CustomSharedData.BytesToJson(bytes, useEncryption);
                if (string.IsNullOrEmpty(json)) return false;
                base.LoadFromJSON(json);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"HKSaveFix: could not read shared data from '{path}': {ex.Message}");
                return false;
            }
        }

        static string GetBackupPath(string path)
        {
            string dir = Path.GetDirectoryName(path);
            string fileName = Path.GetFileName(path);
            return Path.Combine(dir ?? "", fileName + ".bak");
        }
    }
}
