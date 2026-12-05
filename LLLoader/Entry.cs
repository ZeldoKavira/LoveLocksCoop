using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using UnityEngine;
using UnityEngine.Internal;

namespace LLLoader;

/// <summary>
/// Called by Unity through Love Locks_Data/RuntimeInitializeOnLoads.json (BeforeSceneLoad).
/// The installer registers LLLoader.dll there and in ScriptingAssemblies.json.
/// </summary>
public static class Entry
{
    public const string Version = "1.0.0";
    private static bool initialized;

    public static void Init()
    {
        if (initialized) return;
        initialized = true;
        try
        {
            Paths.Init();
            Log.Init();
            Log.Info($"LLLoader {Version} starting (Unity {Application.unityVersion}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription})");
            AssemblyLoadContext.Default.Resolving += ResolveFromModFolder;
            RegisterUnityTypes();
            var go = new GameObject("LoveLocksMod");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<LoaderBehaviour>();
            Application.runInBackground = true; // keep ticking (and talking to the partner) while alt-tabbed
            Net.Init();
            Updater.Init();
            ModHost.LoadAllNow();
            Log.Info("LLLoader ready");
        }
        catch (Exception e)
        {
            Log.Error("LLLoader init failed", e);
        }
    }

    /// <summary>Dlls next to the loader (0Harmony.dll) resolve into the default context, shared by all mods.</summary>
    private static Assembly ResolveFromModFolder(AssemblyLoadContext ctx, AssemblyName name)
    {
        string path = Path.Combine(Paths.Root, name.Name + ".dll");
        if (!File.Exists(path)) return null;
        try { return ctx.LoadFromAssemblyPath(path); }
        catch (Exception e) { Log.Error($"resolve {name.Name}", e); return null; }
    }

    // Unity 7's CoreCLR player creates MonoBehaviours through factories registered with TypeManagerV2
    // (normally generated into <Assembly>__SFR). A hand-added assembly has none, so register ours here.
    private static unsafe void RegisterUnityTypes()
    {
        using (TypeManagerV2.BeginRegistration(typeof(Entry).TypeHandle))
        {
            TypeManagerV2.RegisterFactory(typeof(LoaderBehaviour).TypeHandle, "LLLoader____LLLoader_LoaderBehaviour", (IntPtr)(delegate*<object>)&CreateLoaderBehaviour);
        }
    }

    private static object CreateLoaderBehaviour() => new LoaderBehaviour();
}

public sealed class LoaderBehaviour : MonoBehaviour
{
    private void Update()
    {
        Net.EnsureRegistered();
        ModHost.Tick();
        Updater.Tick();
        Hooks.RunUpdate();
    }

    private void LateUpdate() => Hooks.RunLateUpdate();
    private void FixedUpdate() => Hooks.RunFixedUpdate();
    private void OnGUI() => Hooks.RunOnGUI();

    private void OnApplicationQuit()
    {
        Hooks.RunQuit();
        ModHost.UnloadAll();
    }
}
