using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using UnityEngine;

namespace LLLoader;

/// <summary>Loads mod dlls into collectible AssemblyLoadContexts and reloads them when the file changes.</summary>
public static class ModHost
{
    private sealed class ModAlc : AssemblyLoadContext
    {
        public ModAlc(string name) : base(name, isCollectible: true) { }

        // Returning null defers to the default context: game assemblies, LLLoader and 0Harmony stay shared.
        protected override Assembly Load(AssemblyName assemblyName) => null;
    }

    private sealed class LoadedMod
    {
        public string Path;
        public DateTime Stamp;
        public long Size;
        public ModAlc Alc;
        public Assembly Assembly;
        public readonly List<IMod> Instances = new();
    }

    private static readonly Dictionary<string, LoadedMod> Loaded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (DateTime stamp, long size, int seen)> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static float nextScan;
    private static int generation;

    /// <summary>Set by mods to postpone a reload (for example during a save transfer).</summary>
    public static Func<bool> Busy;

    /// <summary>Names and versions of the currently loaded mods.</summary>
    public static IEnumerable<Assembly> LoadedAssemblies => Loaded.Values.Select(m => m.Assembly);

    internal static void Tick()
    {
        if (Time.realtimeSinceStartup < nextScan) return;
        nextScan = Time.realtimeSinceStartup + 1f;
        try
        {
            Scan();
        }
        catch (Exception e)
        {
            Log.Error("mod scan", e);
        }
    }

    /// <summary>Forces a rescan on the next frame.</summary>
    public static void RequestScan() => nextScan = 0f;

    private static void Scan()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.GetFiles(Paths.Mods, "*.dll"))
        {
            present.Add(path);
            var info = new FileInfo(path);
            DateTime stamp = info.LastWriteTimeUtc;
            long size = info.Length;
            if (Loaded.TryGetValue(path, out LoadedMod mod) && mod.Stamp == stamp && mod.Size == size)
            {
                Pending.Remove(path);
                continue;
            }
            // Wait until the file has looked the same for two scans so a half-written dll is never loaded.
            if (Pending.TryGetValue(path, out var p) && p.stamp == stamp && p.size == size)
            {
                if (p.seen >= 1 && (Busy == null || !SafeBusy()))
                {
                    Pending.Remove(path);
                    Reload(path, stamp, size);
                }
                else
                {
                    Pending[path] = (stamp, size, p.seen + 1);
                }
            }
            else
            {
                Pending[path] = (stamp, size, 0);
            }
        }
        foreach (string path in Loaded.Keys.ToList())
        {
            if (!present.Contains(path))
            {
                Unload(Loaded[path]);
                Loaded.Remove(path);
            }
        }
    }

    private static bool SafeBusy()
    {
        try { return Busy(); } catch { return false; }
    }

    private static void Reload(string path, DateTime stamp, long size)
    {
        if (Loaded.TryGetValue(path, out LoadedMod old))
        {
            Unload(old);
            Loaded.Remove(path);
        }
        byte[] bytes;
        byte[] pdb = null;
        try
        {
            bytes = File.ReadAllBytes(path);
            string pdbPath = System.IO.Path.ChangeExtension(path, ".pdb");
            if (File.Exists(pdbPath)) pdb = File.ReadAllBytes(pdbPath);
        }
        catch (IOException e)
        {
            Log.Warn($"Could not read {path} yet: {e.Message}");
            return;
        }
        var mod = new LoadedMod { Path = path, Stamp = stamp, Size = size };
        Loaded[path] = mod; // remember the stamp even if loading fails, so a broken build isn't retried every second
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        try
        {
            mod.Alc = new ModAlc($"{name}#{++generation}");
            using var ms = new MemoryStream(bytes);
            using var pdbStream = pdb != null ? new MemoryStream(pdb) : null;
            mod.Assembly = mod.Alc.LoadFromStream(ms, pdbStream);
            Type[] types;
            try { types = mod.Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); Log.Error("type load", e.LoaderExceptions.FirstOrDefault() ?? e); }
            foreach (Type t in types.Where(t => typeof(IMod).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract))
            {
                var inst = (IMod)Activator.CreateInstance(t);
                mod.Instances.Add(inst);
                inst.Load();
            }
            Log.Info($"Loaded {name} {mod.Assembly.GetName().Version} ({mod.Instances.Count} entry point(s), gen {generation})");
        }
        catch (Exception e)
        {
            Log.Error($"Loading {name} failed", e);
        }
    }

    private static void Unload(LoadedMod mod)
    {
        foreach (IMod inst in mod.Instances)
        {
            try { inst.Unload(); }
            catch (Exception e) { Log.Error($"Unload of {inst.GetType().FullName} failed", e); }
        }
        mod.Instances.Clear();
        if (mod.Assembly != null) Hooks.RemoveAll(mod.Assembly);
        try { mod.Alc?.Unload(); } catch (Exception e) { Log.Warn("ALC unload: " + e.Message); }
        Log.Info($"Unloaded {System.IO.Path.GetFileName(mod.Path)}");
    }

    /// <summary>Loads every mod right away (at startup, so mods can patch the game before the first scene).</summary>
    internal static void LoadAllNow()
    {
        try
        {
            foreach (string path in Directory.GetFiles(Paths.Mods, "*.dll"))
            {
                var info = new FileInfo(path);
                Reload(path, info.LastWriteTimeUtc, info.Length);
            }
        }
        catch (Exception e)
        {
            Log.Error("initial mod load", e);
        }
    }

    internal static void UnloadAll()
    {
        foreach (LoadedMod mod in Loaded.Values) Unload(mod);
        Loaded.Clear();
    }
}
