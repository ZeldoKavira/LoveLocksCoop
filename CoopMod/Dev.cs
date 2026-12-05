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

    private static float walkLeft, walkSpeed;

    public static void Tick()
    {
        if (Enabled && walkLeft != 0 && PlayerController.Player)
        {
            float step = Mathf.Min(Mathf.Abs(walkLeft), walkSpeed * Time.deltaTime) * Mathf.Sign(walkLeft);
            walkLeft -= step;
            if (Mathf.Abs(walkLeft) < 0.001f) { walkLeft = 0; Log.Info("walk done at " + PlayerController.Player.transform.position); }
            Transform t = PlayerController.Player.transform;
            PlayerController.Player.Teleport(t.position + new Vector3(0, 0, step), t.rotation);
        }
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
            case "fencelist":
                foreach (FenceGenerator g in FenceGeneratorManager.Generators.Where(g => g))
                    Log.Info($"fence {g.ID}: pos {g.transform.position} locks {g.Locks.Count} active {World.LockParentActive(g)}");
                break;
            case "tpfence":
            {
                FenceGenerator g = FenceGeneratorManager.Generators.First(f => f && f.ID == int.Parse(a[1]));
                Vector3 p = World.FenceOrigin(g);
                PlayerController.Player.Teleport(new Vector3(p.x, PlayerController.Player.transform.position.y, p.z), PlayerController.Player.transform.rotation);
                Log.Info($"teleported to fence {g.ID} at {p}");
                break;
            }
            case "walk":
                // walk dz [speed]: move along the bridge (z) at speed m/s
                walkLeft = float.Parse(a[1]);
                walkSpeed = a.Length > 2 ? float.Parse(a[2]) : 6f;
                break;
            case "music":
            {
                var mp = UnityEngine.Object.FindAnyObjectByType<Systems.Audio.MusicPlayer>();
                var clips = (AudioClip[])AccessTools.Field(typeof(Systems.Audio.MusicPlayer), "musicClips").GetValue(mp);
                foreach (AudioClip c in clips)
                    Log.Info($"clip {c.name}: {c.length:F0}s loadType {c.loadType} state {c.loadState} preload {c.preloadAudioData} bg {c.loadInBackground} ch {c.channels} hz {c.frequency}");
                break;
            }
            case "playclip":
            {
                var mp = UnityEngine.Object.FindAnyObjectByType<Systems.Audio.MusicPlayer>();
                var clips = (AudioClip[])AccessTools.Field(typeof(Systems.Audio.MusicPlayer), "musicClips").GetValue(mp);
                var src = (AudioSource)AccessTools.Field(typeof(Systems.Audio.MusicPlayer), "lastAudioSource").GetValue(mp);
                AudioClip c = clips[int.Parse(a[1])];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                src.clip = c;
                double setMs = sw.Elapsed.TotalMilliseconds;
                src.Play();
                Log.Info($"playclip {c.name}: set clip {setMs:F1} ms, Play {sw.Elapsed.TotalMilliseconds - setMs:F1} ms, state {c.loadState}");
                src.Stop();
                break;
            }
            case "lockinfo":
            {
                Lock l = Nearest().Locks.First(x => x);
                foreach (Component c in l.GetComponentsInChildren<Component>(true))
                    Log.Info($"  {c.gameObject.name}: {c.GetType().FullName}");
                Log.Info($"lock children total transforms {l.GetComponentsInChildren<Transform>(true).Length}");
                break;
            }
            case "toggletest":
            {
                FenceGenerator g = FenceGeneratorManager.Generators.First(f => f && f.ID == int.Parse(a[1]));
                GameObject lp = World.LockParentObject(g);
                bool was = lp.activeSelf;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                lp.SetActive(!was);
                double t1 = sw.Elapsed.TotalMilliseconds;
                lp.SetActive(was);
                double t2 = sw.Elapsed.TotalMilliseconds - t1;
                // per-child path: children off while parent inactive, then parent on, then children on
                Transform tr = lp.transform;
                double childOff = 0, parentOn = 0, childOn = 0, parentOff = 0;
                if (!was)
                {
                    sw.Restart();
                    for (int i = 0; i < tr.childCount; i++) tr.GetChild(i).gameObject.SetActive(false);
                    childOff = sw.Elapsed.TotalMilliseconds; sw.Restart();
                    lp.SetActive(true);
                    parentOn = sw.Elapsed.TotalMilliseconds; sw.Restart();
                    for (int i = 0; i < tr.childCount; i++) tr.GetChild(i).gameObject.SetActive(true);
                    childOn = sw.Elapsed.TotalMilliseconds; sw.Restart();
                    lp.SetActive(false);
                    parentOff = sw.Elapsed.TotalMilliseconds;
                }
                Log.Info($"toggletest fence {g.ID} ({tr.childCount} children, was {was}): flip {t1:F1} ms, back {t2:F1} ms | childOff {childOff:F1} parentOn {parentOn:F1} childOn {childOn:F1} parentOff {parentOff:F1}");
                break;
            }
            case "meshinfo":
            {
                FenceGenerator g = Nearest();
                GameObject co = World.CombinedObjectOf(g);
                Mesh m = co.GetComponent<MeshFilter>().sharedMesh;
                var mr = co.GetComponent<MeshRenderer>();
                Log.Info($"combined fence {g.ID}: verts {m?.vertexCount} subs {m?.subMeshCount} idx {(m ? m.GetIndexCount(0) : 0)} attrs {(m ? string.Join(",", m.GetVertexAttributes().Select(x => x.attribute + ":" + x.format + "x" + x.dimension)) : "")} shader {mr.sharedMaterial?.shader?.name} kw {string.Join(",", mr.sharedMaterial?.shaderKeywords ?? new string[0])}");
                var srcs = g.Locks.Where(x => x).SelectMany(x => x.MeshFilters).Select(f => f.sharedMesh).Distinct().ToList();
                foreach (Mesh sm in srcs.Take(12))
                    Log.Info($"  src {sm.name}: verts {sm.vertexCount} subs {sm.subMeshCount} readable {sm.isReadable} attrs {string.Join(",", sm.GetVertexAttributes().Select(x => x.attribute.ToString()))}");
                Log.Info($"  distinct source meshes {srcs.Count}");
                break;
            }
            case "rebuildall":
                foreach (FenceGenerator g in FenceGeneratorManager.Generators.Where(f => f))
                {
                    World.MarkDirty(g);
                    g.CombineLockMeshes().Forget();
                }
                Log.Info("rebuilding all fences");
                break;
            case "look":
            {
                // look yaw pitch
                Transform t = PlayerController.Player.transform;
                PlayerController.Player.Teleport(t.position, Quaternion.Euler(0, float.Parse(a[1]), 0));
                if (a.Length > 2 && Camera.main) Camera.main.transform.localRotation = Quaternion.Euler(float.Parse(a[2]), 0, 0);
                break;
            }
            case "audioclips":
            {
                var all = Resources.FindObjectsOfTypeAll<AudioClip>();
                foreach (var grp in all.GroupBy(c => (c.loadType, c.preloadAudioData, c.loadInBackground)))
                {
                    var unloaded = grp.Where(c => c.loadState == AudioDataLoadState.Unloaded).ToList();
                    Log.Info($"clips {grp.Key}: {grp.Count()} total, {grp.Sum(c => c.length):F0}s, {unloaded.Count} unloaded ({unloaded.Sum(c => c.length):F0}s); longest unloaded: {string.Join(", ", unloaded.OrderByDescending(c => c.length).Take(5).Select(c => $"{c.name} {c.length:F0}s"))}");
                }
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
