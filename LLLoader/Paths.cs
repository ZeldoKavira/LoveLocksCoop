using System.IO;
using UnityEngine;

namespace LLLoader;

public static class Paths
{
    /// <summary>Game install folder (holds "Love Locks.exe").</summary>
    public static string Game { get; private set; }
    /// <summary>&lt;game&gt;/LoveLocksMod: loader files, config, log.</summary>
    public static string Root { get; private set; }
    /// <summary>&lt;game&gt;/LoveLocksMod/mods: hot-reloaded mod dlls.</summary>
    public static string Mods { get; private set; }
    /// <summary>&lt;game&gt;/Managed.</summary>
    public static string Managed { get; private set; }
    /// <summary>"" normally; "2" etc. when started with -llinst 2 (second local test instance: own log/command files).</summary>
    public static string Instance { get; private set; } = "";

    internal static void Init()
    {
        Game = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        Root = Path.Combine(Game, "LoveLocksMod");
        Mods = Path.Combine(Root, "mods");
        Managed = Path.Combine(Game, "Managed");
        Directory.CreateDirectory(Mods);
        string[] args = System.Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "-llinst") Instance = args[i + 1];
        }
    }
}
