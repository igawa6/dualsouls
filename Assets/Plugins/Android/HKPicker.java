package com.radit.hkaux;

import android.app.Activity;
import android.app.Fragment;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.content.ContentResolver;
import android.database.Cursor;
import android.os.ParcelFileDescriptor;
import android.provider.DocumentsContract;
import android.util.Log;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.FileWriter;
import java.io.InputStream;
import java.io.OutputStream;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

// Runtime GOG-folder picker with ZERO manifest/activity changes.
//
// SAF's ACTION_OPEN_DOCUMENT_TREE returns its result through onActivityResult, which a plain Unity
// activity doesn't forward to us. Rather than subclass the activity or merge a manifest <activity>
// (both build-risky in a Unity export), we attach a *headless framework Fragment* to the running
// activity at runtime: the Fragment can startActivityForResult and receives its own onActivityResult.
// Framework fragments are deprecated but present through modern API levels and need no androidx dep,
// so this compiles cleanly alongside HKAux with no gradle changes.
//
// On success we take a PERSISTABLE read grant (so the URI survives reboots) and write the picked tree
// URI + a best-effort filesystem path to <persistentDataPath>/hk_gog_folder.txt (line1=uri, line2=path),
// which the Unity side polls. Empty file body = user cancelled.
public class HKPicker extends Fragment {
    static final int REQ = 0xC0DE;
    static String outPath;
    static boolean pickFileMode;   // false = ACTION_OPEN_DOCUMENT_TREE (folder), true = ACTION_OPEN_DOCUMENT (single file)

    // Called from Unity: act = currentActivity, dir = Application.persistentDataPath.
    public static void pick(final Activity act, final String dir) { launch(act, dir, "hk_gog_folder.txt", false); }

    // Single-file variant, used for the .xdelta patch and for a pre-built .obb.
    public static void pickFile(final Activity act, final String dir) { launch(act, dir, "hk_pick_file.txt", true); }

    static void launch(final Activity act, final String dir, final String outName, final boolean fileMode) {
        outPath = new File(dir, outName).getAbsolutePath();
        pickFileMode = fileMode;
        try { new File(outPath).delete(); } catch (Throwable ignored) { }
        act.runOnUiThread(new Runnable() {
            public void run() {
                try {
                    HKPicker f = new HKPicker();
                    act.getFragmentManager().beginTransaction().add(f, "hkpicker").commitAllowingStateLoss();
                } catch (Throwable t) { Log.e("HKPicker", "attach failed", t); }
            }
        });
    }

    @Override public void onCreate(Bundle b) {
        super.onCreate(b);
        setRetainInstance(true);
        try {
            Intent i;
            if (pickFileMode) {
                i = new Intent(Intent.ACTION_OPEN_DOCUMENT);
                i.addCategory(Intent.CATEGORY_OPENABLE);
                i.setType("*/*");
            } else {
                i = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
            }
            i.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
            startActivityForResult(i, REQ);
        } catch (Throwable t) {
            Log.e("HKPicker", "launch failed", t);
            writeResult("", "");
            finishSelf();
        }
    }

    @Override public void onActivityResult(int req, int res, Intent data) {
        if (req != REQ) { super.onActivityResult(req, res, data); return; }
        String uri = "", path = "";
        try {
            if (res == Activity.RESULT_OK && data != null && data.getData() != null) {
                Uri tree = data.getData();
                uri = tree.toString();
                try {
                    getActivity().getContentResolver().takePersistableUriPermission(tree,
                            Intent.FLAG_GRANT_READ_URI_PERMISSION);
                } catch (Throwable ignored) { }
                // Best-effort human path from the tree docId (e.g. "primary:GOG/HollowKnight") — informational
                // only; the URI is the authoritative handle the loader uses via the ContentResolver.
                try {
                    String docId = pickFileMode ? DocumentsContract.getDocumentId(tree)
                                                : DocumentsContract.getTreeDocumentId(tree);
                    if (docId != null) path = docId;
                } catch (Throwable ignored) { }
                Log.i("HKPicker", "picked uri=" + uri + " docId=" + path);
            } else {
                Log.i("HKPicker", "cancelled res=" + res);
            }
        } catch (Throwable t) {
            Log.e("HKPicker", "result err", t);
        }
        writeResult(uri, path);
        finishSelf();
    }

    void writeResult(String uri, String path) {
        // Written atomically (tmp + rename): the C# side polls File.Exists every 200 ms and reads
        // immediately, so a plain FileWriter's just-created empty file could be read as "cancelled".
        File fin = new File(outPath), tmp = new File(outPath + ".wtmp");
        FileWriter w = null;
        try {
            w = new FileWriter(tmp);
            w.write(uri + "\n" + path + "\n");
            w.close(); w = null;
            if (!tmp.renameTo(fin)) Log.e("HKPicker", "result rename failed");
        } catch (Throwable t) {
            Log.e("HKPicker", "write failed", t);
        } finally {
            if (w != null) try { w.close(); } catch (Throwable ignored) { }
        }
    }

    void finishSelf() {
        try {
            getActivity().getFragmentManager().beginTransaction().remove(this).commitAllowingStateLoss();
        } catch (Throwable ignored) { }
    }

    // ==========================================================================================
    // Provisioning helpers. The game data (OBB) is rebuilt on-device from the user's own copy of
    // Hollow Knight, which lives outside our sandbox and is therefore only reachable through SAF:
    // java.io.File cannot touch a picked tree, so everything below goes via ContentResolver.
    // The destination is our OWN obb dir (Context.getObbDir()), which needs no permission at all.
    // ==========================================================================================

    // Recursively index a picked folder: returns "relPath\tsize\tdocId\n" per file.
    // SAF has no path lookup, so the tree is walked once and the result cached by the caller.
    // relPath is POSIX-style and relative to the picked folder, matching the patch manifest.
    public static String indexTree(final Activity act, final String treeUriStr) {
        StringBuilder sb = new StringBuilder(1 << 18);
        try {
            Uri tree = Uri.parse(treeUriStr);
            String rootId = DocumentsContract.getTreeDocumentId(tree);
            walk(act.getContentResolver(), tree, rootId, "", sb, 0);
        } catch (Throwable t) {
            Log.e("HKPicker", "indexTree failed", t);
            return "";
        }
        return sb.toString();
    }

    static void walk(ContentResolver cr, Uri tree, String docId, String prefix, StringBuilder sb, int depth) {
        if (depth > 12) return;   // the real layout is ~3 deep; this only guards against cycles
        Uri kids = DocumentsContract.buildChildDocumentsUriUsingTree(tree, docId);
        Cursor c = null;
        try {
            c = cr.query(kids, new String[] {
                    DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                    DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                    DocumentsContract.Document.COLUMN_MIME_TYPE,
                    DocumentsContract.Document.COLUMN_SIZE }, null, null, null);
            if (c == null) return;
            ArrayList<String[]> dirs = new ArrayList<String[]>();
            while (c.moveToNext()) {
                String id = c.getString(0), name = c.getString(1), mime = c.getString(2);
                long size = c.isNull(3) ? 0L : c.getLong(3);
                boolean isDir = DocumentsContract.Document.MIME_TYPE_DIR.equals(mime);
                String rel = prefix.isEmpty() ? name : (prefix + "/" + name);
                if (isDir) dirs.add(new String[] { id, rel });
                else sb.append(rel).append('\t').append(size).append('\t').append(id).append('\n');
            }
            c.close(); c = null;
            for (String[] d : dirs) walk(cr, tree, d[0], d[1], sb, depth + 1);
        } catch (Throwable t) {
            Log.e("HKPicker", "walk failed at " + prefix, t);
        } finally {
            if (c != null) try { c.close(); } catch (Throwable ignored) { }
        }
    }

    // Detached fd for a document inside a picked tree, for random-access pread() from native.
    // Caller owns it and must close it (closeFd below).
    public static int openDocFd(final Activity act, final String treeUriStr, final String docId) {
        try {
            Uri tree = Uri.parse(treeUriStr);
            Uri doc = DocumentsContract.buildDocumentUriUsingTree(tree, docId);
            ParcelFileDescriptor pfd = act.getContentResolver().openFileDescriptor(doc, "r");
            if (pfd == null) return -1;
            return pfd.detachFd();
        } catch (Throwable t) {
            Log.e("HKPicker", "openDocFd failed " + docId, t);
            return -1;
        }
    }

    public static void closeFd(int fd) {
        try { ParcelFileDescriptor.adoptFd(fd).close(); } catch (Throwable ignored) { }
    }

    // Detached fd for a standalone picked file (the .xdelta patch / a prebuilt .obb).
    public static int openUriFd(final Activity act, final String uriStr) {
        try {
            ParcelFileDescriptor pfd = act.getContentResolver().openFileDescriptor(Uri.parse(uriStr), "r");
            if (pfd == null) return -1;
            return pfd.detachFd();
        } catch (Throwable t) { Log.e("HKPicker", "openUriFd failed", t); return -1; }
    }

    public static long uriSize(final Activity act, final String uriStr) {
        Cursor c = null;
        try {
            c = act.getContentResolver().query(Uri.parse(uriStr), null, null, null, null);
            if (c != null && c.moveToFirst()) {
                int i = c.getColumnIndex(android.provider.OpenableColumns.SIZE);
                if (i >= 0 && !c.isNull(i)) return c.getLong(i);
            }
        } catch (Throwable ignored) {
        } finally { if (c != null) try { c.close(); } catch (Throwable ignored) { } }
        return -1L;
    }

    // ---- background copy (used for "I already have the finished .obb") ----------------------
    // Unity polls the counters; nothing here blocks the render thread.
    static volatile long copyDone, copyTotal;
    static volatile boolean copyFinished;
    static volatile String copyError = "";

    public static long getCopyDone()      { return copyDone; }
    public static long getCopyTotal()     { return copyTotal; }
    public static boolean isCopyFinished(){ return copyFinished; }
    public static String getCopyError()   { return copyError; }

    public static void installFile(final Activity act, final String uriStr, final String destPath) {
        copyDone = 0; copyTotal = 0; copyFinished = false; copyError = "";
        new Thread(new Runnable() {
            public void run() {
                InputStream in = null; OutputStream out = null;
                File tmp = new File(destPath + ".part");
                try {
                    copyTotal = uriSize(act, uriStr);
                    File parent = tmp.getParentFile();
                    if (parent != null && !parent.exists()) parent.mkdirs();
                    in = act.getContentResolver().openInputStream(Uri.parse(uriStr));
                    if (in == null) throw new Exception("cannot open the selected file");
                    out = new FileOutputStream(tmp);
                    byte[] buf = new byte[1 << 20];
                    int n;
                    while ((n = in.read(buf)) > 0) { out.write(buf, 0, n); copyDone += n; }
                    out.flush(); out.close(); out = null;
                    File dest = new File(destPath);
                    // Write to .part then rename, so an interrupted copy can never look like valid data.
                    // rename(2) atomically REPLACES an existing target, so never pre-delete dest: a failed
                    // rename after the delete would leave NOTHING (for a save-slot import that destroys the
                    // user's live save, whose .hkbak backup is only best-effort). Delete only as the retry.
                    if (!tmp.renameTo(dest)) {
                        dest.delete();
                        if (!tmp.renameTo(dest)) throw new Exception("could not move the file into place");
                    }
                } catch (Throwable t) {
                    copyError = String.valueOf(t.getMessage());
                    Log.e("HKPicker", "installFile failed", t);
                    try { tmp.delete(); } catch (Throwable ignored) { }
                } finally {
                    if (in != null)  try { in.close(); }  catch (Throwable ignored) { }
                    if (out != null) try { out.close(); } catch (Throwable ignored) { }
                    copyFinished = true;
                }
            }
        }, "hk-install").start();
    }

    // ---- APK <-> OBB pairing -----------------------------------------------------------------
    // Unity stamps the same random GUID into the APK and the OBB it was built with, and refuses the
    // pair if they disagree — it logs "Application OBB has mismatching GUID" and then carries on into
    // a game whose data it cannot read, i.e. a black screen. Sizes can coincide and our own stamp
    // only proves we wrote the file, so this is the check that actually establishes that the data
    // belongs to THIS build. Both reads are a few bytes.

    // The APK's copy lives at assets/unity_obb_guid, which is the AssetManager root.
    public static String apkObbGuid(final Activity act) {
        InputStream in = null;
        try {
            in = act.getAssets().open("unity_obb_guid");
            byte[] b = new byte[64];
            int n = in.read(b);
            return n > 0 ? new String(b, 0, n, "UTF-8").trim() : "";
        } catch (Throwable t) {
            Log.e("HKPicker", "apkObbGuid failed", t);
            return "";
        } finally { if (in != null) try { in.close(); } catch (Throwable ignored) { } }
    }

    // The OBB is a zip; its copy is the "unity_obb_guid" entry.
    public static String obbGuid(final String path) {
        ZipFile z = null;
        InputStream in = null;
        try {
            z = new ZipFile(path);
            ZipEntry e = z.getEntry("unity_obb_guid");
            if (e == null) e = z.getEntry("assets/unity_obb_guid");
            if (e == null) return "";
            in = z.getInputStream(e);
            byte[] b = new byte[64];
            int n = in.read(b);
            return n > 0 ? new String(b, 0, n, "UTF-8").trim() : "";
        } catch (Throwable t) {
            Log.e("HKPicker", "obbGuid failed", t);
            return "";
        } finally {
            if (in != null) try { in.close(); } catch (Throwable ignored) { }
            if (z != null)  try { z.close(); }  catch (Throwable ignored) { }
        }
    }

    // SHA-256 of a local file, hex. Used to verify the finished OBB before we trust it.
    public static String sha256(final String path) {
        FileInputStream in = null;
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            in = new FileInputStream(path);
            byte[] buf = new byte[1 << 20];
            int n;
            while ((n = in.read(buf)) > 0) md.update(buf, 0, n);
            byte[] d = md.digest();
            StringBuilder sb = new StringBuilder(64);
            for (byte b : d) sb.append(Character.forDigit((b >> 4) & 0xF, 16)).append(Character.forDigit(b & 0xF, 16));
            return sb.toString();
        } catch (Throwable t) {
            Log.e("HKPicker", "sha256 failed", t);
            return "";
        } finally { if (in != null) try { in.close(); } catch (Throwable ignored) { } }
    }

    // ---- patch applier (libhkxd) ------------------------------------------------------------
    // The OBB is rebuilt from the user's own game files plus a patch. The heavy lifting is native
    // (see hkxd.c); this side only opens the SAF descriptors and runs it off the UI thread.
    static boolean xdLoaded;
    static { try { System.loadLibrary("hkxd"); xdLoaded = true; } catch (Throwable t) { xdLoaded = false; } }
    public static boolean hasApplier() { return xdLoaded; }

    static native int     nativeApply(int[] fds, long[] sizes, int patchFd, String outPath, long expectedOut);
    static native int     nativeRaiseFdLimit(int need);
    static native long    nativeProgress();
    static native boolean nativeFinished();
    static native String  nativeError();

    static volatile boolean applyRunning;
    static volatile String  applyError = "";
    public static boolean isApplyRunning() { return applyRunning; }
    public static String  getApplyError() { return applyError; }
    public static long    getApplyProgress() { try { return nativeProgress(); } catch (Throwable t) { return 0L; } }

    // The source is the user's whole game folder (~1761 files), so the apply holds that many SAF
    // descriptors open at once. The AYN Thor allows 32768 (soft and hard), but a device with the
    // classic 1024 default would fail deep inside the apply — so the native side raises the soft
    // limit where it can, and this is the backstop that reports the real cause up front instead.
    static final int MAX_SOURCE_FILES = 8192;

    public static void applyPatch(final Activity act, final String treeUriStr, final String[] docIds,
                                  final long[] sizes, final String patchUriStr,
                                  final String outPath, final long expectedOut) {
        applyError = ""; applyRunning = true;
        new Thread(new Runnable() {
            public void run() {
                int[] fds = null; int patchFd = -1;
                try {
                    if (!xdLoaded) throw new Exception("this build has no patch applier");
                    if (docIds.length > MAX_SOURCE_FILES)
                        throw new Exception("patch manifest lists " + docIds.length + " source files (max " + MAX_SOURCE_FILES + ")");
                    int limit = -1;
                    try { limit = nativeRaiseFdLimit(docIds.length); } catch (Throwable ignored) { }
                    Log.i("HKPicker", "opening " + docIds.length + " source files, fd limit " + limit);
                    if (limit > 0 && limit < docIds.length + 16)
                        throw new Exception("this device only allows " + limit + " open files, but the patch needs "
                                            + docIds.length + " — cannot rebuild the game data here");
                    fds = new int[docIds.length];
                    java.util.Arrays.fill(fds, -1);   // a zero-initialized slot would make the finally-close storm close fd 0 (stdin / whatever the kernel reassigned) once per unopened file on any mid-loop failure
                    for (int i = 0; i < docIds.length; i++) {
                        fds[i] = openDocFd(act, treeUriStr, docIds[i]);
                        if (fds[i] < 0) throw new Exception("cannot read '" + docIds[i] + "' from your game folder");
                    }
                    patchFd = openUriFd(act, patchUriStr);
                    if (patchFd < 0) throw new Exception("cannot read the patch file");
                    File tmp = new File(outPath + ".part");
                    int rc = nativeApply(fds, sizes, patchFd, tmp.getAbsolutePath(), expectedOut);
                    if (rc != 0) {
                        String e = "";
                        try { e = nativeError(); } catch (Throwable ignored) { }
                        throw new Exception(e == null || e.isEmpty() ? "the patch could not be applied" : e);
                    }
                    File dest = new File(outPath);
                    // rename(2) replaces atomically; pre-deleting would risk losing the existing OBB on a failed rename
                    if (!tmp.renameTo(dest)) {
                        dest.delete();
                        if (!tmp.renameTo(dest)) throw new Exception("could not move the finished data into place");
                    }
                } catch (Throwable t) {
                    applyError = String.valueOf(t.getMessage());
                    Log.e("HKPicker", "applyPatch failed", t);
                    try { new File(outPath + ".part").delete(); } catch (Throwable ignored) { }
                } finally {
                    if (fds != null) for (int fd : fds) if (fd >= 0) closeFd(fd);
                    if (patchFd >= 0) closeFd(patchFd);
                    applyRunning = false;
                }
            }
        }, "hk-apply").start();
    }

    // Unity mounts the OBB during native startup, so freshly installed data only takes effect
    // after a real process restart — relaunch, then exit hard so no stale state survives.
    public static void restartApp(final Activity act) {
        try {
            Intent i = act.getPackageManager().getLaunchIntentForPackage(act.getPackageName());
            if (i != null) {
                i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK);
                act.startActivity(i);
            }
        } catch (Throwable t) { Log.e("HKPicker", "restart failed", t); }
        try { Thread.sleep(120); } catch (Throwable ignored) { }
        Runtime.getRuntime().exit(0);
    }
}
