using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LLLoader;
using Unity.Profiling;
using UnityEngine;

namespace LoveLocksCoop;

/// <summary>
/// Dev-only frame-spike profiler. Times a set of suspect game methods with Harmony, samples Unity's own
/// profiler markers where the player exposes them, and logs every frame over the threshold with a breakdown.
/// </summary>
internal static class Perf
{
    public static bool Enabled;
    private const double SpikeMs = 15;

    private static readonly Dictionary<string, double> frameMs = new();
    private static readonly Dictionary<string, int> frameCalls = new();
    private static readonly List<(string name, ProfilerRecorder rec)> recorders = new();
    private static long lastFrame;
    private static TimeSpan lastGcPause;
    private static readonly int[] lastGc = new int[3];
    private static int frames, spikes;
    private static double worst, sum;
    private static float nextSummary;

    private static readonly string[] Markers =
    {
        "Main Thread", "PlayerLoop", "GC.Collect", "GC.Alloc",
        "Update.ScriptRunBehaviourUpdate", "PreLateUpdate.ScriptRunBehaviourLateUpdate", "FixedUpdate.PhysicsFixedUpdate",
        "PostLateUpdate.FinishFrameRendering", "Gfx.WaitForPresentOnGfxThread", "Gfx.WaitForRenderThread",
        "Shader.CreateGPUProgram", "CreateGPUProgram", "Shader.Parse", "D3D12.CreatePipelineState",
        "Loading.ReadObject", "Loading.UpdatePreloading", "Loading.AwakeFromLoad", "Mesh.UploadMeshData",
        "Mesh.CombineMeshes", "Camera.Render", "Culling", "UpdateRendererBoundingVolumes", "Physics.Simulate",
        "Physics.SyncColliderTransform", "Physics.UpdateBodies", "GameObject.Activate", "GameObject.Deactivate",
        "Destroy", "Object.Destroy", "Delayed Destruction", "Animators.Update", "Director.ProcessFrame",
        "UIEvents.CanvasManagerRenderOverlays", "Canvas.SendWillRenderCanvases",
        "CPU Main Thread Frame Time", "CPU Render Thread Frame Time", "GPU Frame Time", "CPU Total Frame Time",
        "Gfx.ProcessCommands", "Gfx.PresentFrame", "Render Thread", "SRPBatcher.Flush", "Shader.CreateGPUProgram",
        "RenderPipelineManager.DoRenderLoop_Internal()", "Inl_UniversalRenderPipeline.RenderSingleCameraInternal",
        "UniversalRenderPipeline.RenderSingleCamera", "Gfx.CreatePipelineState", "D3D12.CreateGraphicsPipelineState",
        "Physics.SyncTransforms", "Physics.ProcessReports", "TimeUpdate.WaitForLastPresentationAndUpdateTime",
        "EarlyUpdate.UpdatePreloading", "PreUpdate.SendMouseEvents", "Initialization.PlayerUpdateTime",
        "PostLateUpdate.UpdateAllRenderers", "PostLateUpdate.UpdateAllSkinnedMeshes", "PreLateUpdate.DirectorUpdateAnimationBegin",
        "Update.DirectorUpdate", "PostLateUpdate.PlayerUpdateCanvases", "PostLateUpdate.UpdateCustomRenderTextures",
        "PostLateUpdate.ProcessWebSendMessages", "FixedUpdate.ScriptRunBehaviourFixedUpdate", "PreLateUpdate.ParticleSystemBeginUpdateAll",
        "PostLateUpdate.ParticleSystemEndUpdateAll", "EarlyUpdate.ExecuteMainThreadJobs", "PreUpdate.PhysicsUpdate",
        "Update.ScriptRunDelayedTasks", "Update.ScriptRunDelayedDynamicFrameRate", "EarlyUpdate.UpdateStreamingManager",
        "PostLateUpdate.UpdateAudio", "PostLateUpdate.UpdateVideo", "EarlyUpdate.UpdateTextureStreamingManager",
    };
    private static readonly HashSet<string> active = new();
    private static float nextRescan;
    private static string pendingSpike;

    public static void Init(Harmony h)
    {
        Enabled = Dev.Enabled && System.IO.File.Exists(System.IO.Path.Combine(Paths.Root, "perf.txt"));
        if (!Enabled) return;
        Rescan();
        LoopProbe.Install();

        var pre = new HarmonyMethod(typeof(Perf), nameof(Pre)) { priority = Priority.First };
        var post = new HarmonyMethod(typeof(Perf), nameof(Post)) { priority = Priority.Last };
        foreach (MethodBase target in Targets())
        {
            try { h.Patch(target, pre, post); }
            catch (Exception e) { Log.Warn($"perf patch {target?.DeclaringType?.Name}.{target?.Name}: {e.Message}"); }
        }
        lastFrame = Stopwatch.GetTimestamp();
        lastGcPause = GC.GetTotalPauseDuration();
        for (int i = 0; i < 3; i++) lastGc[i] = GC.CollectionCount(i);
    }

    private static void Rescan()
    {
        var added = new List<string>();
        foreach (string m in Markers)
        {
            if (active.Contains(m)) continue;
            try
            {
                var r = ProfilerRecorder.StartNew(new ProfilerCategory("Any"), m, 1);
                if (!r.Valid) { r.Dispose(); r = ProfilerRecorder.StartNew(ProfilerCategory.Internal, m, 1); }
                if (r.Valid) { recorders.Add((m, r)); active.Add(m); added.Add(m); }
                else r.Dispose();
            }
            catch (Exception e) { Log.Warn($"perf recorder {m}: {e.Message}"); active.Add(m); }
        }
        if (added.Count > 0) Log.Info("perf recorders +: " + string.Join(", ", added));
    }

    private static string Recorders(double min)
    {
        var sb = new StringBuilder();
        foreach (var (name, rec) in recorders)
        {
            double v = rec.LastValue / 1e6;
            if (v >= min) sb.Append($" | {name} {v:F1}");
        }
        return sb.ToString();
    }

    public static void Shutdown()
    {
        LoopProbe.Uninstall();
        foreach (var (_, r) in recorders) r.Dispose();
        recorders.Clear();
        active.Clear();
        Enabled = false;
    }

    private static IEnumerable<MethodBase> Targets()
    {
        Assembly game = typeof(Systems.Generator.FenceGenerator).Assembly;
        MethodBase M(string type, string name)
        {
            Type t = game.GetType(type) ?? AccessTools.TypeByName(type);
            if (t == null) { Log.Warn("perf: no type " + type); return null; }
            MethodInfo mi = AccessTools.Method(t, name);
            if (mi == null) { Log.Warn($"perf: no method {type}.{name}"); return null; }
            return mi.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>() != null ? AccessTools.AsyncMoveNext(mi) : mi;
        }
        var list = new List<MethodBase>
        {
            M("Systems.Generator.FenceGenerator", "Tick"),
            M("Systems.Generator.FenceGenerator", "CombineLockMeshes"),
            M("Systems.Generator.FenceGenerator", "RemoveLock"),
            M("Systems.Generator.FenceGenerator", "Generate"),
            M("Systems.Generator.Lock", "HandleLockUnlock"),
            M("Systems.Generator.Lock", "Drop"),
            M("Systems.Generator.Lock", "Animate"),
            M("Systems.Generator.Lock", "ToggleHighlight"),
            M("Systems.SaveSystem.GameSaveSystem", "Save"),
            M("Systems.SaveSystem.GameSaveSystem", "SaveCloud"),
            M("Systems.SaveSystem.GameSaveSystem", "RecordLockUnlocked"),
            M("Systems.SaveSystem.AutoSave", "Update"),
            M("Systems.Progression.GameProgress", "Add"),
            M("Systems.UI.UIController", "AddProgress"),
            M("ProgressView", "SetTotal"),
            M("StagesView", "SetStage"),
            M("BlockView", "RefreshNumbers"),
            M("PopupView", "Show"),
            M("SteamAchievements", "RecordLocksUnlocked"),
            M("Systems.Player.PlayerAudio", "TryPlayFlashback"),
            M("Systems.Player.PlayerAudio", "Play"),
            M("QuoteView", "Show"),
            M("Systems.Generator.Lock", "PlayAudio"),
            M("Systems.Progression.GameProgress", "GetCurrentStageMaxValue"),
            M("Systems.Generator.FenceGenerator", "BuildSimplifiedMesh"),
            M("Systems.Generator.FenceGenerator", "ConfigureCombinedLODs"),
            M("Systems.Generator.FenceGenerator", "BakeCombinedMeshAppearance"),
            M("Systems.Generator.FenceGenerator", "AppendSimplifiedLock"),
            M("Systems.Generator.FenceGenerator", "CreateSimplifiedTemplates"),
            AccessTools.Method(typeof(Mesh), nameof(Mesh.RecalculateBounds), Type.EmptyTypes),
        };
        list.AddRange(typeof(Mesh).GetMethods().Where(m => m.Name == nameof(Mesh.CombineMeshes)));
        Type proxy = AccessTools.TypeByName("PurrNet.UnityProxy");
        if (proxy != null)
            foreach (MethodInfo m in proxy.GetMethods(BindingFlags.Static | BindingFlags.Public))
            {
                if (m.Name != "Destroy" && m.Name != "Instantiate" && m.Name != "InstantiateDirectly" && m.Name != "DestroyDirectly") continue;
                // never patch generic instantiations: their code is shared by every reference type
                if (!m.IsGenericMethodDefinition) list.Add(m);
            }
        foreach (Type t in game.GetTypes())
        {
            if (typeof(System.Runtime.CompilerServices.IAsyncStateMachine).IsAssignableFrom(t) && !t.IsGenericTypeDefinition)
            {
                MethodInfo mn = t.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (mn != null) list.Add(mn);
                continue;
            }
            if (!typeof(MonoBehaviour).IsAssignableFrom(t) || t.IsGenericTypeDefinition) continue;
            foreach (string n in new[] { "Update", "LateUpdate", "FixedUpdate" })
            {
                MethodInfo mi = t.GetMethod(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (mi != null && mi.GetMethodBody() != null) list.Add(mi);
            }
        }
        return list.Where(m => m != null).Distinct();
    }

    private static void Pre(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Post(long __state, MethodBase __originalMethod)
    {
        double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        string key = Name(__originalMethod);
        frameMs[key] = frameMs.GetValueOrDefault(key) + ms;
        frameCalls[key] = frameCalls.GetValueOrDefault(key) + 1;
    }

    private static readonly Dictionary<MethodBase, string> names = new();
    private static string Name(MethodBase m)
    {
        if (names.TryGetValue(m, out string n)) return n;
        Type t = m.DeclaringType;
        string owner = t.Name;
        if (t.IsNested && owner.StartsWith("<")) owner = t.DeclaringType.Name + "." + owner.Substring(1, owner.IndexOf('>') - 1) + "(async)";
        else owner += "." + m.Name;
        return names[m] = owner;
    }

    /// <summary>Called at the start of each frame (first Update hook).</summary>
    public static void Frame()
    {
        if (!Enabled) return;
        long now = Stopwatch.GetTimestamp();
        double ms = (now - lastFrame) * 1000.0 / Stopwatch.Frequency;
        lastFrame = now;
        frames++;
        sum += ms;
        worst = Math.Max(worst, ms);

        TimeSpan pause = GC.GetTotalPauseDuration();
        double gcMs = (pause - lastGcPause).TotalMilliseconds;
        lastGcPause = pause;
        var gcs = new int[3];
        for (int i = 0; i < 3; i++) { gcs[i] = GC.CollectionCount(i) - lastGc[i]; lastGc[i] += gcs[i]; }

        if (pendingSpike != null)
        {
            Log.Info(pendingSpike + " || next frame:" + Recorders(2));
            pendingSpike = null;
        }
        if (Time.realtimeSinceStartup >= nextRescan) { nextRescan = Time.realtimeSinceStartup + 5; Rescan(); }
        if (ms >= SpikeMs && frames > 5)
        {
            spikes++;
            var sb = new StringBuilder();
            sb.Append($"SPIKE {ms:F1} ms (frame {Time.frameCount})");
            if (gcMs > 0.5 || gcs.Any(c => c > 0)) sb.Append($" | GC pause {gcMs:F1} ms gen0/1/2 {gcs[0]}/{gcs[1]}/{gcs[2]}");
            sb.Append(Recorders(2));
            foreach (var kv in frameMs.Where(kv => kv.Value >= 0.2).OrderByDescending(kv => kv.Value).Take(16))
                sb.Append($" | {kv.Key} {kv.Value:F1}x{frameCalls[kv.Key]}");
            pendingSpike = sb.ToString();
        }
        frameMs.Clear();
        frameCalls.Clear();

        if (Time.realtimeSinceStartup >= nextSummary)
        {
            if (frames > 0 && nextSummary > 0) Log.Info($"perf: {frames} frames avg {sum / frames:F1} ms worst {worst:F1} ms spikes {spikes}");
            nextSummary = Time.realtimeSinceStartup + 10;
            frames = 0; spikes = 0; worst = 0; sum = 0;
        }
    }
}
