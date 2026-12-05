using System;
using System.IO;
using System.Linq;
using HarmonyLib;
using LLLoader;
using PurrNet;
using PurrNet.Transports;
using Systems.Generator;
using Systems.Player;
using Systems.Progression;
using Systems.Settings;
using UnityEngine;

namespace LoveLocksCoop;

/// <summary>
/// Developer helpers, only active when LoveLocksMod/dev.txt exists:
///  - a separate local save (LoveLocksMod/dev-save{inst}.json) and no achievements, so tests never touch
///    the real (cloud) save;
///  - commands read from LoveLocksMod/cmd{inst}.txt (one per line), results go to the log.
/// </summary>
internal static class Dev
{
    public static bool Enabled { get; private set; }
    private static float nextPoll;

    public static void Init()
    {
        Enabled = File.Exists(Path.Combine(Paths.Root, "dev.txt"));
        if (!Enabled) return;
        LoveLocksSettings s = LoveLocksSettings.Instance;
        s.IsLocalSave = true;
        s.DisableAchievements = true;
        s.Path = Path.Combine(Paths.Root, $"dev-save{Paths.Instance}.json");
        Log.Info($"DEV mode: local save {s.Path}, achievements off");
    }

    public static void Tick()
    {
        if (!Enabled || Time.realtimeSinceStartup < nextPoll) return;
        nextPoll = Time.realtimeSinceStartup + 0.5f;
        string file = Path.Combine(Paths.Root, $"cmd{Paths.Instance}.txt");
        if (!File.Exists(file)) return;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(file);
            File.Delete(file);
        }
        catch (IOException) { return; }
        foreach (string line in lines.Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            try { Run(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)); }
            catch (Exception e) { Log.Error("cmd " + line, e); }
        }
    }

    private static void Run(string[] a)
    {
        Log.Info("cmd> " + string.Join(" ", a));
        NetworkManager nm = NetworkManager.main;
        switch (a[0])
        {
            case "status":
                Log.Info($"role {Session.Role}, partners {Session.PartnerCount}, hostHasMod {Session.HostHasMod}, fallback {Session.Fallback}, foreign {World.ForeignWorld}, synced {World.Synced}, " +
                         $"net server {nm?.isServer} client {nm?.isClient} players {nm?.playerCount}, " +
                         $"progress {(PlayerController.Player ? $"{(float)GameProgress.CurrentValue} kg / {(int)GameProgress.LocksUnlocked}" : "-")}, " +
                         $"unlocks sent {Stats.SentUnlocks} recv {Stats.ReceivedUnlocks}");
                break;
            case "play":
                Scripts.Systems.Network.Network.StartHost();
                break;
            case "udpjoin":
            {
                string ip = a.Length > 1 ? a[1] : "127.0.0.1";
                var net = UnityEngine.Object.FindAnyObjectByType<Scripts.Systems.Network.Network>();
                var composite = (CompositeTransport)AccessTools.Field(typeof(Scripts.Systems.Network.Network), "compositeTransport").GetValue(net);
                var udp = (UDPTransport)AccessTools.Field(typeof(Scripts.Systems.Network.Network), "udpTransport").GetValue(net);
                AccessTools.Field(typeof(CompositeTransport), "_clientTransport").SetValue(composite, udp);
                udp.address = ip;
                if (a.Length > 2) udp.serverPort = ushort.Parse(a[2]);
                Log.Info($"connecting via UDP to {ip}:{udp.serverPort}");
                nm.StartClient();
                break;
            }
            case "udpport":
            {
                var net = UnityEngine.Object.FindAnyObjectByType<Scripts.Systems.Network.Network>();
                var udp = (UDPTransport)AccessTools.Field(typeof(Scripts.Systems.Network.Network), "udpTransport").GetValue(net);
                Log.Info($"udp port {udp.serverPort}, listener {udp.listenerState}");
                break;
            }
            case "unlock":
            {
                int n = a.Length > 1 ? int.Parse(a[1]) : 1;
                FenceGenerator g = Nearest();
                for (int i = 0; i < n && g.Locks.Count > 0; i++) g.Locks[UnityEngine.Random.Range(0, g.Locks.Count)].ForceUnlock(false);
                Log.Info($"unlocked {n} on fence {g.ID}, {g.Locks.Count} left");
                break;
            }
            case "fences":
            {
                FenceGenerator[] gens = FenceGeneratorManager.Generators;
                ulong total = 0;
                int locks = 0;
                foreach (FenceGenerator g in gens)
                {
                    ulong h = 1469598103934665603;
                    foreach (Lock l in g.Locks.Where(l => l).OrderBy(l => l.ID))
                    {
                        Vector3 p = l.transform.localPosition;
                        h = (h ^ l.ID ^ (ulong)Mathf.RoundToInt(p.y * 1000f) << 3 ^ (ulong)Mathf.RoundToInt(p.z * 1000f) << 17) * 1099511628211;
                    }
                    total = total * 31 + h;
                    locks += g.Locks.Count;
                }
                Log.Info($"fences {gens.Length}, locks {locks}, hash {total:X16}");
                break;
            }
            case "fence":
            {
                FenceGenerator g = Nearest();
                Log.Info($"nearest fence {g.ID}: locks {g.Locks.Count}, variations {g.Variations.Count}, unlocked {g.UnlockedVariations.Count}, remaining {g.GetRemainingLockCount()}");
                break;
            }
            case "pos":
                Log.Info($"player at {PlayerController.Player.transform.position}");
                break;
            case "tp":
                PlayerController.Player.Teleport(new Vector3(float.Parse(a[1]), float.Parse(a[2]), float.Parse(a[3])), PlayerController.Player.transform.rotation);
                break;
            case "toast":
            {
                string text = string.Join(" ", a.Skip(1));
                Overlay.Toast(text);
                var m = Wire.Begin(Msg.Toast);
                m.w.Write(text);
                Session.Broadcast(Wire.End(m));
                break;
            }
            case "stop":
                Scripts.Systems.Network.Network.Stop();
                break;
            case "quit":
                Application.Quit();
                break;
            default:
                Log.Warn("unknown command " + a[0]);
                break;
        }
    }

    private static FenceGenerator Nearest()
    {
        Vector3 p = PlayerController.Player.transform.position;
        return FenceGeneratorManager.Generators.Where(g => g).OrderBy(g => Vector3.Distance(g.transform.position, p)).First();
    }
}
