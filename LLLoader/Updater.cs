using System;
using System.Collections.Generic;
using System.IO;
using System.Collections;
using System.Security.Cryptography;
using System.Text.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace LLLoader;

/// <summary>
/// Keeps the install current from the latest GitHub release:
///   releases/latest/download/manifest.json  (a plain download URL, not the rate-limited API)
/// lists every file with its sha256 and path relative to the game folder.
///  - files under LoveLocksMod/mods hot-reload (installed while no mod reports busy);
///  - loader files (Managed/LLLoader.dll, LoveLocksMod/0Harmony.dll) are in use, so they are only replaced
///    when the manifest's loaderVersion is newer: the running file is renamed to .old and the new one takes
///    its place on the next game start.
/// With LoveLocksMod/dev.txt present it only reports (a developer's local builds aren't overwritten).
/// </summary>
public static class Updater
{
    public const string Repo = "ZeldoKavira/LoveLocksCoop";
    private static string AssetBase = "https://github.com/" + Repo + "/releases/latest/download/";
    private static string ManifestUrl => AssetBase + "manifest.json";
    private const float CheckEverySeconds = 120f;

    /// <summary>Short status line for mods to show ("Downloading update...") or null.</summary>
    public static string Status { get; internal set; }

    /// <summary>Version of the latest release, once known.</summary>
    public static string LatestVersion { get; private set; }

    private static float nextCheck = 15f;
    private static IEnumerator running; // HttpClient doesn't work in Unity's CoreCLR player: UnityWebRequest, stepped per frame
    private static Plan result;
    private static Plan ready;
    private static float statusUntil;
    private static bool devMode;

    private sealed class Plan
    {
        public string Version;
        public readonly List<(string target, byte[] data)> ModFiles = new();
        public readonly List<(string target, byte[] data)> LoaderFiles = new();
        public string Error;
    }

    /// <summary>Ask for an update check now (for example after a version mismatch with a partner).</summary>
    public static void RequestCheck() => nextCheck = 0f;

    internal static void Init()
    {
        devMode = File.Exists(Path.Combine(Paths.Root, "dev.txt"));
        // testing aids: update-base.txt = other release location (e.g. file:///.../dist/v0.1.0/),
        // update-install.txt = install even in dev mode
        string baseFile = Path.Combine(Paths.Root, "update-base.txt");
        if (File.Exists(baseFile))
        {
            AssetBase = File.ReadAllText(baseFile).Trim();
            Log.Info("updates from " + AssetBase);
        }
        if (File.Exists(Path.Combine(Paths.Root, "update-install.txt"))) devMode = false;
        // tidy up files replaced by an earlier loader update
        foreach (string dir in new[] { Paths.Managed, Paths.Root })
        {
            try
            {
                foreach (string old in Directory.GetFiles(dir, "*.old*"))
                {
                    try { File.Delete(old); } catch { }
                }
            }
            catch { }
        }
    }

    internal static void Tick()
    {
        float now = Time.realtimeSinceStartup;
        if (Status != null && statusUntil > 0f && now > statusUntil)
        {
            Status = null;
            statusUntil = 0f;
        }

        if (running != null)
        {
            bool more;
            try { more = running.MoveNext(); }
            catch (Exception e) { more = false; result = new Plan { Error = e.Message }; }
            if (more) return;
            Plan plan = result ?? new Plan { Error = "no result" };
            running = null;
            result = null;
            if (plan.Error != null)
            {
                Log.Warn("update check failed: " + plan.Error);
            }
            else if (plan.ModFiles.Count + plan.LoaderFiles.Count > 0)
            {
                ready = plan;
            }
        }

        if (ready != null)
        {
            if (ModHost.Busy != null && SafeBusy()) return; // e.g. receiving the partner's world
            Install(ready);
            ready = null;
        }

        if (running == null && now >= nextCheck)
        {
            nextCheck = now + CheckEverySeconds;
            running = Check();
        }
    }

    private static bool SafeBusy()
    {
        try { return ModHost.Busy(); } catch { return false; }
    }

    private static UnityWebRequest Get(string url)
    {
        var req = UnityWebRequest.Get(url);
        req.timeout = 60;
        req.SetRequestHeader("User-Agent", "LoveLocksCoop-Updater/" + Entry.Version);
        req.SendWebRequest();
        return req;
    }

    private static IEnumerator Check()
    {
        var plan = new Plan();
        result = plan;
        string json;
        using (UnityWebRequest req = Get(ManifestUrl))
        {
            while (!req.isDone) yield return null;
            if (req.result != UnityWebRequest.Result.Success)
            {
                plan.Error = $"manifest: {req.error} ({req.responseCode})";
                yield break;
            }
            json = req.downloadHandler.text;
        }
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        plan.Version = root.GetProperty("version").GetString();
        LatestVersion = plan.Version;
        string loaderVersion = root.TryGetProperty("loaderVersion", out JsonElement lv) ? lv.GetString() : Entry.Version;
        bool loaderNewer = CompareVersions(loaderVersion, Entry.Version) > 0;
        foreach (JsonElement f in root.GetProperty("files").EnumerateArray())
        {
            string rel = f.GetProperty("path").GetString().Replace('/', Path.DirectorySeparatorChar);
            string sha = f.GetProperty("sha256").GetString();
            string asset = f.GetProperty("asset").GetString();
            bool isLoader = f.TryGetProperty("loader", out JsonElement l) && l.GetBoolean();
            if (rel.Contains("..")) continue;
            string target = Path.Combine(Paths.Game, rel);
            if (isLoader && !loaderNewer) continue;
            if (File.Exists(target) && string.Equals(Sha256(File.ReadAllBytes(target)), sha, StringComparison.OrdinalIgnoreCase)) continue;
            if (devMode)
            {
                Log.Info($"update available for {rel} (dev mode: not installing)");
                continue;
            }
            byte[] data;
            using (UnityWebRequest req = Get(AssetBase + Uri.EscapeDataString(asset)))
            {
                while (!req.isDone) yield return null;
                if (req.result != UnityWebRequest.Result.Success)
                {
                    plan.Error = $"{asset}: {req.error} ({req.responseCode})";
                    yield break;
                }
                data = req.downloadHandler.data;
            }
            if (!string.Equals(Sha256(data), sha, StringComparison.OrdinalIgnoreCase))
            {
                plan.Error = $"checksum mismatch for {asset}";
                yield break;
            }
            (isLoader ? plan.LoaderFiles : plan.ModFiles).Add((target, data));
        }
    }

    private static void Install(Plan plan)
    {
        try
        {
            foreach ((string target, byte[] data) in plan.ModFiles)
            {
                // pdb first so the dll's reload picks up matching symbols
                WriteAtomic(target, data);
                Log.Info($"updated {target}");
            }
            foreach ((string target, byte[] data) in plan.LoaderFiles)
            {
                if (File.Exists(target))
                {
                    string old = target + ".old";
                    for (int i = 1; File.Exists(old); i++) old = target + ".old" + i;
                    File.Move(target, old); // a loaded dll can be renamed but not overwritten
                }
                File.WriteAllBytes(target, data);
                Log.Info($"updated {target} (active after restart)");
            }
            ModHost.RequestScan();
            Show(plan.LoaderFiles.Count > 0
                ? $"Love Locks Co-op updated to {plan.Version} - restart the game to finish."
                : $"Love Locks Co-op updated to {plan.Version}.", plan.LoaderFiles.Count > 0 ? 0f : 8f);
        }
        catch (Exception e)
        {
            Log.Error("installing update", e);
            Show("Love Locks Co-op update failed - see LoveLocksMod/log.txt", 10f);
        }
    }

    private static void WriteAtomic(string target, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        string tmp = target + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, target, overwrite: true);
    }

    private static void Show(string text, float seconds)
    {
        Status = text;
        statusUntil = seconds > 0f ? Time.realtimeSinceStartup + seconds : 0f;
        Log.Info(text);
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>Compares dotted numeric versions ("1.2.10" &gt; "1.2.9").</summary>
    public static int CompareVersions(string a, string b)
    {
        string[] pa = (a ?? "0").Split('.');
        string[] pb = (b ?? "0").Split('.');
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            int x = i < pa.Length && int.TryParse(pa[i], out int xa) ? xa : 0;
            int y = i < pb.Length && int.TryParse(pb[i], out int yb) ? yb : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }
}
