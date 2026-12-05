using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using LLLoader;
using Systems.Generator;
using Systems.Player;
using UnityEngine;

namespace LoveLocksCoop;

/// <summary>
/// Fixes the game's main-thread hitches (works solo and in co-op):
///  - Audio: nearly every sound is "decompress on load" without preloading, so each one decoded on the main
///    thread the first time it played - every new song froze the game for ~0.3 s. They're decoded behind the
///    bridge's loading screen instead (the game never unloads them, so it costs no extra memory over a session).
///  - Fence switching: walking along the bridge flips whole fences (~1,230 lock objects each) between the
///    combined far mesh and individual locks in a single frame. That work is now spread over a few frames.
///  - Mesh rebuilds: every unlock rebuilt the fence's combined far mesh, even while the player stood at it and
///    the far mesh was hidden. Rebuilds now wait until the far mesh is needed again, and are throttled for
///    distant fences (companion, drones, partner).
/// </summary>
internal static class Smooth
{
    private static readonly AccessTools.FieldRef<FenceGenerator, Transform> LockParent = AccessTools.FieldRefAccess<FenceGenerator, Transform>("lockParent");
    private static readonly AccessTools.FieldRef<FenceGenerator, GameObject> Combined = AccessTools.FieldRefAccess<FenceGenerator, GameObject>("combinedObject");
    private static readonly AccessTools.FieldRef<FenceGenerator, Transform> Origin = AccessTools.FieldRefAccess<FenceGenerator, Transform>("distanceOrigin");
    private static readonly AccessTools.FieldRef<FenceGenerator, float> MaxDistance = AccessTools.FieldRefAccess<FenceGenerator, float>("maxRenderingDistance");
    private static readonly AccessTools.FieldRef<FenceGenerator, bool> Dirty = AccessTools.FieldRefAccess<FenceGenerator, bool>("isDirty");
    private static readonly AccessTools.FieldRef<FenceGenerator, bool> Combining = AccessTools.FieldRefAccess<FenceGenerator, bool>("isCombiningMeshes");

    /// <summary>Main-thread time per frame for switching lock objects on/off.</summary>
    private const double BudgetMs = 1.0;
    private const int MinPerFrame = 64;
    /// <summary>Minimum seconds between far-mesh rebuilds of a fence the player isn't at.</summary>
    private const float FarRebuildInterval = 1.5f;

    private enum Step { Show, AwaitMesh, Hide }

    private sealed class Job
    {
        public Step Step;
        public List<GameObject> Items;
        public int Index;
        public float Since;
    }

    private static readonly Dictionary<FenceGenerator, Job> jobs = new();
    private static readonly Dictionary<FenceGenerator, float> lastRebuild = new();
    private static readonly List<FenceGenerator> done = new();
    private static bool broken;

    // ---- fences ----------------------------------------------------------------------------------------

    /// <summary>Replaces FenceGenerator.Tick, which FenceGeneratorManager calls for every fence every 0.25 s.</summary>
    internal static bool TickPrefix(FenceGenerator __instance, Transform playerTransform)
    {
        if (broken) return true;
        try
        {
            Tick(__instance, playerTransform);
            return false;
        }
        catch (Exception e)
        {
            Log.Error("fence smoothing failed, back to the game's own switching", e);
            broken = true;
            FinishAll();
            return true;
        }
    }

    private static void Tick(FenceGenerator g, Transform player)
    {
        GameObject parent = LockParent(g).gameObject;
        Vector3 a = player.position; a.y = 0f;
        Vector3 b = Origin(g).position; b.y = 0f;
        bool want = Vector3.Distance(a, b) < MaxDistance(g);
        bool showing = parent.activeSelf;
        jobs.TryGetValue(g, out Job job);

        if (job != null && job.Step == Step.AwaitMesh && want)
        {
            jobs.Remove(g); // walked back before the far mesh was needed
            job = null;
        }

        // Rebuild the far mesh only when it is (or is about to be) visible.
        if (Dirty(g) && !Combining(g))
        {
            bool neededNow = job != null && job.Step != Step.Show;
            if (neededNow || (!showing && Time.time - lastRebuild.GetValueOrDefault(g, -99f) >= FarRebuildInterval))
                Rebuild(g);
        }

        if (job != null) return;
        if (want && !showing) StartShow(g, parent);
        else if (!want && showing) jobs[g] = new Job { Step = Step.AwaitMesh, Since = Time.realtimeSinceStartup };
    }

    private static void Rebuild(FenceGenerator g)
    {
        lastRebuild[g] = Time.time;
        g.CombineLockMeshes().Forget();
    }

    private static void StartShow(FenceGenerator g, GameObject parent)
    {
        // Children switched off while the parent is still inactive cost almost nothing; the parent can then be
        // enabled for free, and the expensive per-lock activation is spread over the next frames.
        var items = Children(parent.transform);
        foreach (GameObject go in items) go.SetActive(false);
        parent.SetActive(true);
        jobs[g] = new Job { Step = Step.Show, Items = items };
    }

    private static List<GameObject> Children(Transform t)
    {
        var list = new List<GameObject>(t.childCount);
        for (int i = 0; i < t.childCount; i++) list.Add(t.GetChild(i).gameObject);
        return list;
    }

    /// <summary>Per frame: advances the switching jobs within the time budget.</summary>
    internal static void Update()
    {
        if (jobs.Count == 0 || broken) return;
        long start = Stopwatch.GetTimestamp();
        long budget = (long)(BudgetMs * Stopwatch.Frequency / 1000.0);
        int processed = 0;
        try
        {
            foreach (var (g, job) in jobs)
            {
                if (!g) { done.Add(g); continue; }
                GameObject parent = LockParent(g).gameObject, combined = Combined(g);
                switch (job.Step)
                {
                    case Step.AwaitMesh:
                        if (Dirty(g) && !Combining(g)) Rebuild(g);
                        // (a failed rebuild can leave the game's "combining" flag stuck; don't wait on it forever)
                        if ((Dirty(g) || Combining(g)) && Time.realtimeSinceStartup - job.Since < 3f) continue;
                        combined.SetActive(true);
                        job.Items = Children(parent.transform);
                        job.Step = Step.Hide;
                        break;
                }
                while (job.Index < job.Items.Count && (processed < MinPerFrame || Stopwatch.GetTimestamp() - start < budget))
                {
                    GameObject go = job.Items[job.Index++];
                    if (go) go.SetActive(job.Step == Step.Show);
                    processed++;
                }
                if (job.Index < job.Items.Count) break; // out of budget
                Complete(g, job, parent, combined);
                done.Add(g);
            }
        }
        finally
        {
            foreach (FenceGenerator g in done) jobs.Remove(g);
            done.Clear();
        }
    }

    private static void Complete(FenceGenerator g, Job job, GameObject parent, GameObject combined)
    {
        if (job.Step == Step.Show)
        {
            for (int i = job.Index; i < job.Items.Count; i++) if (job.Items[i]) job.Items[i].SetActive(true);
            combined.SetActive(false);
        }
        else if (job.Step == Step.Hide)
        {
            combined.SetActive(true);
            parent.SetActive(false);
            // Leave every lock "active" under the now inactive parent (free), as the game expects.
            foreach (GameObject go in job.Items) if (go) go.SetActive(true);
        }
    }

    /// <summary>Finishes a fence's switch at once (before the fence is regenerated or the mod unloads).</summary>
    internal static void Finish(FenceGenerator g)
    {
        if (!jobs.Remove(g, out Job job) || !g) return;
        if (job.Step == Step.AwaitMesh) return;
        Complete(g, job, LockParent(g).gameObject, Combined(g));
    }

    internal static void FinishAll()
    {
        foreach (FenceGenerator g in new List<FenceGenerator>(jobs.Keys)) Finish(g);
        jobs.Clear();
    }

    // ---- audio -----------------------------------------------------------------------------------------

    /// <summary>
    /// Called when the bridge scene loads: decodes every "decompress on load" sound behind the loading screen, so
    /// none of them stalls the game the first time it plays (songs ~0.3 s each, voice lines and effects less).
    /// </summary>
    internal static void PreloadAudio()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            int n = 0;
            float seconds = 0;
            foreach (AudioClip c in Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (!c || c.loadType != AudioClipLoadType.DecompressOnLoad || c.loadState != AudioDataLoadState.Unloaded) continue;
                if (c.LoadAudioData()) { n++; seconds += c.length; }
            }
            if (n > 0) Log.Info($"preloaded {n} sounds ({seconds:F0} s of audio) in {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception e) { Log.Error("audio preload", e); }
    }

    internal static void Reset()
    {
        FinishAll();
        lastRebuild.Clear();
        broken = false;
    }
}
