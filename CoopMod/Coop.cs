using System;
using HarmonyLib;
using LLLoader;
using UnityEngine.SceneManagement;

namespace LoveLocksCoop;

/// <summary>Love Locks co-op: both players share one world - the host's fences and progress.</summary>
public sealed class Coop : IMod
{
    public const string Version = "0.1.0";

    private Harmony harmony;

    public void Load()
    {
        Dev.Init();
        Session.Restore();
        harmony = new Harmony("lovelocks.coop");
        Patches.Apply(harmony);
        Hooks.Update += Tick;
        Hooks.OnGUI += Overlay.Draw;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
        ModHost.Busy = () => World.Busy;
        if (Hooks.State.TryGetValue("coop.foreign", out object f) && f is bool foreign) World.ForeignWorld = foreign;
        Log.Info($"Love Locks Co-op {Version} loaded");
    }

    public void Unload()
    {
        Session.Persist();
        Hooks.State["coop.foreign"] = World.ForeignWorld;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
        Session.Unsubscribe();
        ModHost.Busy = null;
        harmony?.UnpatchAll(harmony.Id);
    }

    private static void Tick()
    {
        Session.Tick();
        World.Tick();
        Dev.Tick();
    }

    private static void OnSceneUnloaded(Scene scene)
    {
        if (scene.name == "Paris")
        {
            Log.Info("Paris unloaded");
            World.OnParisUnloaded();
        }
    }
}
