using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

// [UPDATE] Release check for the launcher hub, modelled on Dusklight's: a background request to the
// GitHub releases API once per session, comparing the tag against the version compiled into this build.
// Like Dusklight, finding an update does NOT install anything — it offers the release page. Android will
// not let an app replace itself silently, and quietly downloading ~900 MB on someone's data would be
// worse behaviour than asking.
static class HKUpdate
{
    public const string Owner = "igawa6", Repo = "dualsouls";

    public enum State { Idle, Checking, UpToDate, Available, Failed }
    public static State Status { get; private set; } = State.Idle;
    public static string LatestTag { get; private set; } = "";
    public static string ReleaseUrl { get; private set; } = "";
    public static string Message { get; private set; } = "";

    static bool started;

    [Serializable] class Release { public string tag_name; public string html_url; public bool prerelease; public bool draft; }

    // Fire once per session (the hub calls this when it opens). Safe to call repeatedly.
    public static void Begin(MonoBehaviour host, bool force = false)
    {
        if (host == null) return;
        if (started && !force) return;
        started = true;
        Status = State.Checking; Message = "Checking for updates…";
        host.StartCoroutine(Run());
    }

    static IEnumerator Run()
    {
        string url = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";
        using (var req = UnityWebRequest.Get(url))
        {
            // GitHub rejects requests without a User-Agent, and the Accept header pins the response shape.
            req.SetRequestHeader("User-Agent", $"{Repo}-updater");
            req.SetRequestHeader("Accept", "application/vnd.github+json");
            req.timeout = 12;
            yield return req.SendWebRequest();

            if (req.result != UnityWebRequest.Result.Success)
            {
                Status = State.Failed;
                Message = "Could not reach GitHub — check your connection.";
                yield break;
            }

            Release rel = null;
            try { rel = JsonUtility.FromJson<Release>(req.downloadHandler.text); } catch { }
            if (rel == null || string.IsNullOrEmpty(rel.tag_name))
            {
                Status = State.Failed; Message = "No release information available."; yield break;
            }

            LatestTag = rel.tag_name;
            ReleaseUrl = string.IsNullOrEmpty(rel.html_url) ? $"https://github.com/{Owner}/{Repo}/releases/latest" : rel.html_url;

            int cmp = Compare(LatestTag, Application.version);
            if (cmp > 0) { Status = State.Available; Message = $"Update available: {Trim(LatestTag)}"; }
            else         { Status = State.UpToDate;  Message = $"Up to date ({Application.version})"; }
        }
    }

    public static void OpenReleasePage()
    {
        var u = string.IsNullOrEmpty(ReleaseUrl) ? $"https://github.com/{Owner}/{Repo}/releases/latest" : ReleaseUrl;
        try { Application.OpenURL(u); } catch { }
    }

    static string Trim(string v) => string.IsNullOrEmpty(v) ? "" : (v[0] == 'v' || v[0] == 'V' ? v.Substring(1) : v);

    // major.minor.patch, tolerating a leading 'v' and any -suffix. Returns >0 when a is newer than b.
    public static int Compare(string a, string b)
    {
        int[] pa = Parts(a), pb = Parts(b);
        for (int i = 0; i < 3; i++) { if (pa[i] != pb[i]) return pa[i] > pb[i] ? 1 : -1; }
        return 0;
    }

    static int[] Parts(string v)
    {
        var outp = new int[3];
        if (string.IsNullOrEmpty(v)) return outp;
        v = Trim(v);
        int dash = v.IndexOf('-'); if (dash > 0) v = v.Substring(0, dash);   // ignore -rc1 / -astc4 style suffixes
        var bits = v.Split('.');
        for (int i = 0; i < 3 && i < bits.Length; i++) int.TryParse(bits[i], out outp[i]);
        return outp;
    }
}
