using System;
using System.IO;
using UnityEngine;

namespace LLLoader;

/// <summary>Writes to LoveLocksMod/log.txt and the Unity Player.log.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter writer;

    internal static void Init()
    {
        try
        {
            string path = Path.Combine(Paths.Root, $"log{Paths.Instance}.txt");
            if (File.Exists(path))
            {
                File.Copy(path, Path.Combine(Paths.Root, $"log{Paths.Instance}.prev.txt"), true);
            }
            writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
        catch (Exception e)
        {
            Debug.LogError("[LoveLocksMod] log init failed: " + e);
        }
    }

    public static void Info(string msg) => Write("INFO", msg, false);
    public static void Warn(string msg) => Write("WARN", msg, false);
    public static void Error(string msg) => Write("ERROR", msg, true);
    public static void Error(Exception e) => Write("ERROR", e.ToString(), true);
    public static void Error(string context, Exception e) => Write("ERROR", context + ": " + e, true);

    private static void Write(string level, string msg, bool error)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {msg}";
        lock (Gate)
        {
            try { writer?.WriteLine(line); } catch { }
        }
        try
        {
            if (error) Debug.LogError("[LoveLocksMod] " + msg);
            else Debug.Log("[LoveLocksMod] " + msg);
        }
        catch { }
    }
}
