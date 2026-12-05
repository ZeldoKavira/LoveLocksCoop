using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using LLLoader;
using UnityEngine.LowLevel;

namespace LoveLocksCoop;

/// <summary>
/// Dev-only: inserts a timing probe before every engine step of Unity's player loop, so a long frame can be
/// pinned to the native step that stalled (release players expose almost no profiler markers).
/// </summary>
internal static class LoopProbe
{
    private static PlayerLoopSystem original;
    private static bool installed;
    private static string[] labels = Array.Empty<string>();
    private static double[] acc = Array.Empty<double>();
    private static int lastId = -1;
    private static long lastStamp, frameStart;
    private const string Outside = "(outside player loop: present / vsync / OS)";

    public static void Install()
    {
        if (installed) return;
        original = PlayerLoop.GetCurrentPlayerLoop();
        var names = new List<string>();
        PlayerLoopSystem root = original;
        var phases = new PlayerLoopSystem[root.subSystemList.Length];
        for (int i = 0; i < phases.Length; i++)
        {
            PlayerLoopSystem phase = root.subSystemList[i];
            string pn = phase.type?.Name ?? "phase" + i;
            var subs = new List<PlayerLoopSystem>();
            foreach (PlayerLoopSystem sub in phase.subSystemList ?? Array.Empty<PlayerLoopSystem>())
            {
                subs.Add(Probe(names.Count));
                names.Add(pn + "." + (sub.type?.Name ?? "?"));
                subs.Add(sub);
            }
            subs.Add(Probe(names.Count));
            names.Add(pn + " (end)");
            phase.subSystemList = subs.ToArray();
            phases[i] = phase;
        }
        root.subSystemList = phases;
        labels = names.ToArray();
        acc = new double[labels.Length + 1];
        PlayerLoop.SetPlayerLoop(root);
        installed = true;
        Log.Info($"loop probes installed: {labels.Length}");
    }

    public static void Uninstall()
    {
        if (!installed) return;
        PlayerLoop.SetPlayerLoop(original);
        installed = false;
    }

    private static PlayerLoopSystem Probe(int id) => new PlayerLoopSystem
    {
        type = typeof(LoopProbe),
        updateDelegate = () => Hit(id),
    };

    private static void Hit(int id)
    {
        long now = Stopwatch.GetTimestamp();
        if (id == 0)
        {
            if (lastId >= 0) acc[labels.Length] += Ms(now - lastStamp);
            if (frameStart != 0) EndFrame(Ms(now - frameStart));
            frameStart = now;
        }
        else if (lastId >= 0)
        {
            acc[lastId] += Ms(now - lastStamp);
        }
        lastId = id;
        lastStamp = now;
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static void EndFrame(double total)
    {
        if (total >= 15 && UnityEngine.Time.frameCount > 10)
        {
            var sb = new StringBuilder($"LOOP {total:F1} ms:");
            foreach (int i in Enumerable.Range(0, acc.Length).Where(i => acc[i] >= 1.5).OrderByDescending(i => acc[i]).Take(8))
                sb.Append($" | {(i == labels.Length ? Outside : labels[i])} {acc[i]:F1}");
            Log.Info(sb.ToString());
        }
        Array.Clear(acc);
    }
}
