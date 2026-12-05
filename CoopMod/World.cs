using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using LLLoader;
using Mc.Shared.Utils;
using MC.Shared.Utils;
using PurrNet;
using Systems.Generator;
using Systems.Player;
using Systems.Progression;
using UnityEngine;

namespace LoveLocksCoop;

/// <summary>
/// The shared world: fence layout snapshot (host -> client), lock unlocks, key pickups and progress.
/// The game itself generates every fence randomly per player and keeps progress per player;
/// this makes the client build the host's fences and mirrors every unlock both ways.
/// </summary>
internal static class World
{
    // ---------- FenceGenerator private state ----------
    private static readonly AccessTools.FieldRef<FenceGenerator, int> MaxLocks = AccessTools.FieldRefAccess<FenceGenerator, int>("maxLocks");
    private static readonly AccessTools.FieldRef<FenceGenerator, bool> AutoGenerate = AccessTools.FieldRefAccess<FenceGenerator, bool>("autoGenerate");
    private static readonly AccessTools.FieldRef<FenceGenerator, Transform> LockParent = AccessTools.FieldRefAccess<FenceGenerator, Transform>("lockParent");
    private static readonly AccessTools.FieldRef<FenceGenerator, GameObject> CombinedObject = AccessTools.FieldRefAccess<FenceGenerator, GameObject>("combinedObject");
    private static readonly AccessTools.FieldRef<FenceGenerator, Transform> DistanceOrigin = AccessTools.FieldRefAccess<FenceGenerator, Transform>("distanceOrigin");
    private static readonly AccessTools.FieldRef<FenceGenerator, float> MaxRenderingDistance = AccessTools.FieldRefAccess<FenceGenerator, float>("maxRenderingDistance");
    private static readonly AccessTools.FieldRef<FenceGenerator, FenceGold> Gold = AccessTools.FieldRefAccess<FenceGenerator, FenceGold>("fenceGold");
    private static readonly AccessTools.FieldRef<FenceGenerator, bool> IsDirty = AccessTools.FieldRefAccess<FenceGenerator, bool>("isDirty");
    private static readonly AccessTools.FieldRef<FenceGenerator, List<List<MeshFilter>>> CombineBatches = AccessTools.FieldRefAccess<FenceGenerator, List<List<MeshFilter>>>("combineBatches");
    private static readonly AccessTools.FieldRef<FenceGenerator, Transform> PlayerTransform = AccessTools.FieldRefAccess<FenceGenerator, Transform>("playerTransform");

    internal static void MarkDirty(FenceGenerator g) => IsDirty(g) = true;
    internal static GameObject CombinedObjectOf(FenceGenerator g) => CombinedObject(g);
    internal static GameObject LockParentObject(FenceGenerator g) => LockParent(g).gameObject;
    internal static bool LockParentActive(FenceGenerator g) => LockParent(g).gameObject.activeSelf;
    internal static Vector3 FenceOrigin(FenceGenerator g) => DistanceOrigin(g).position;

    /// <summary>Set while applying a partner's event, so our patches don't echo it back.</summary>
    public static bool ApplyingRemote;

    /// <summary>
    /// Client: this Paris session shows the host's world (not our own save). Stays set after a disconnect
    /// until the scene goes away, so the host's world never gets saved over the client's own save.
    /// </summary>
    public static bool ForeignWorld;

    // ---------- snapshot data ----------
    private sealed class LockSnap
    {
        public ulong Id;
        public Vector3 Pos;
        public Vector3 Rot;
    }

    private sealed class FenceSnap
    {
        public int Id;
        public bool AutoGenerate;
        public int MaxLocks;
        public List<ulong> Unlocked = new();
        public HashSet<ulong> Held = new(); // keys someone holds (not in Variations)
        public List<LockSnap> Locks = new();
    }

    private sealed class Snapshot
    {
        public float Progress;
        public int LocksUnlocked;
        public float[] NextSpawn;
        public Dictionary<int, FenceSnap> Fences = new();
    }

    // client receive state
    private static int expectChunks;
    private static int expectBytes;
    private static int snapId;
    private static readonly Dictionary<int, byte[]> chunks = new();
    private static Snapshot snapshot;
    private static readonly HashSet<int> builtFences = new();
    private static bool progressApplied;
    public static float SnapshotProgress => expectChunks <= 0 ? 0f : chunks.Count / (float)expectChunks;
    public static bool Receiving => expectChunks > 0 && snapshot == null;
    public static bool Synced => snapshot != null && progressApplied;

    private static int nextSnapId = 1;
    private const int ChunkSize = 60 * 1024;

    public static void OnRoleChanged(Role role)
    {
        expectChunks = 0;
        chunks.Clear();
        if (role != Role.None)
        {
            // a fresh session; keep ForeignWorld until the scene is gone (see Coop.OnSceneUnloaded)
            snapshot = null;
            builtFences.Clear();
            progressApplied = false;
        }
        if (role == Role.Client) ForeignWorld = true;
    }

    public static void OnParisUnloaded()
    {
        ForeignWorld = Session.Role == Role.Client;
        snapshot = null;
        builtFences.Clear();
        progressApplied = false;
    }

    // ---------- host ----------

    private static FenceGenerator[] Generators()
    {
        try { return FenceGeneratorManager.Generators; }
        catch { return null; }
    }

    /// <summary>True once every fence has finished generating (Generate sets combineBatches at its end).</summary>
    public static bool HostReady()
    {
        FenceGenerator[] gens = Generators();
        if (gens == null || gens.Length == 0 || !PlayerController.Player) return false;
        foreach (FenceGenerator g in gens)
        {
            if (!g) continue;
            if (AutoGenerate(g) && CombineBatches(g) == null) return false;
        }
        return true;
    }

    public static void SendSnapshot(PlayerID player)
    {
        byte[] raw = BuildSnapshot(out int fences, out int locks);
        byte[] packed = Wire.Compress(raw);
        int count = (packed.Length + ChunkSize - 1) / ChunkSize;
        int id = nextSnapId++;
        var welcome = Wire.Begin(Msg.Welcome);
        welcome.w.Write(Wire.Proto);
        welcome.w.Write(Coop.Version);
        welcome.w.Write(id);
        welcome.w.Write(count);
        welcome.w.Write(packed.Length);
        Session.ToPlayer(player, Wire.End(welcome));
        for (int i = 0; i < count; i++)
        {
            int len = Math.Min(ChunkSize, packed.Length - i * ChunkSize);
            var m = Wire.Begin(Msg.SnapshotChunk);
            m.w.Write(id);
            m.w.Write(i);
            m.w.Write(len);
            m.w.Write(packed, i * ChunkSize, len);
            Session.ToPlayer(player, Wire.End(m));
        }
        Log.Info($"sent snapshot #{id} to {player}: {fences} fences, {locks} locks, {raw.Length / 1024} KB -> {packed.Length / 1024} KB in {count} chunks");
    }

    private static byte[] BuildSnapshot(out int fenceCount, out int lockCount)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Wire.Proto);
        w.Write((float)GameProgress.CurrentValue);
        w.Write((int)GameProgress.LocksUnlocked);
        float[] next = GameProgress.NextSpawnValues ?? Array.Empty<float>();
        w.Write(next.Length);
        foreach (float f in next) w.Write(f);
        FenceGenerator[] gens = Generators().Where(g => g).ToArray();
        w.Write(gens.Length);
        fenceCount = gens.Length;
        lockCount = 0;
        foreach (FenceGenerator g in gens)
        {
            w.Write(g.ID);
            w.Write(AutoGenerate(g));
            w.Write(MaxLocks(g));
            w.Write(g.UnlockedVariations.Count);
            foreach (ulong u in g.UnlockedVariations) w.Write(u);
            var variations = new HashSet<ulong>(g.Variations);
            var live = g.Locks.Where(l => l).ToList();
            var held = live.Where(l => !variations.Contains(l.ID)).Select(l => l.ID).ToList();
            w.Write(held.Count);
            foreach (ulong h in held) w.Write(h);
            w.Write(live.Count);
            foreach (Lock l in live)
            {
                Transform t = l.transform;
                Vector3 p = t.localPosition;
                Vector3 r = t.localEulerAngles;
                w.Write(l.ID);
                w.Write(p.x); w.Write(p.y); w.Write(p.z);
                w.Write(r.x); w.Write(r.y); w.Write(r.z);
            }
            lockCount += live.Count;
        }
        w.Flush();
        return ms.ToArray();
    }

    // ---------- client: receive + build ----------

    /// <summary>Client after a mod reload: the fences are the host's already (built by the previous build).</summary>
    public static void ResumeSynced()
    {
        snapshot = new Snapshot();
        builtFences.Clear();
        FenceGenerator[] gens = Generators();
        if (gens != null)
        {
            foreach (FenceGenerator g in gens)
            {
                if (g) builtFences.Add(g.ID);
            }
        }
        progressApplied = true;
        ForeignWorld = true;
        Log.Info($"resumed as synced client ({builtFences.Count} fences)");
    }

    /// <summary>Client is downloading or building the host's world (don't hot-reload now).</summary>
    public static bool Busy => Receiving || (Session.Role == Role.Client && snapshot != null && !progressApplied);

    public static void BeginSnapshot(BinaryReader r)
    {
        int id = r.ReadInt32();
        if (id < 0) return; // resume acknowledgement, nothing to download
        snapId = id;
        expectChunks = r.ReadInt32();
        expectBytes = r.ReadInt32();
        chunks.Clear();
        snapshot = null;
        Log.Info($"receiving snapshot #{snapId}: {expectChunks} chunks, {expectBytes / 1024} KB");
    }

    private static void OnChunk(BinaryReader r)
    {
        int id = r.ReadInt32();
        int index = r.ReadInt32();
        int len = r.ReadInt32();
        byte[] data = r.ReadBytes(len);
        if (id != snapId || expectChunks <= 0) return;
        chunks[index] = data;
        if (chunks.Count < expectChunks) return;
        var all = new byte[expectBytes];
        int off = 0;
        for (int i = 0; i < expectChunks; i++)
        {
            Buffer.BlockCopy(chunks[i], 0, all, off, chunks[i].Length);
            off += chunks[i].Length;
        }
        chunks.Clear();
        expectChunks = 0;
        snapshot = ParseSnapshot(Wire.Decompress(all));
        Log.Info($"snapshot #{snapId} complete: {snapshot.Fences.Count} fences, {snapshot.Fences.Values.Sum(f => f.Locks.Count)} locks, {snapshot.Progress} kg");
        if (builtFences.Count > 0 || AnyFenceGenerated())
        {
            // Fences already exist (our own vanilla ones after a slow host, an earlier snapshot, or a mod reload): rebuild all.
            RebuildAllFromSnapshot().Forget();
        }
    }

    private static bool AnyFenceGenerated()
    {
        FenceGenerator[] gens = Generators();
        return gens != null && gens.Any(g => g && CombineBatches(g) != null);
    }

    private static Snapshot ParseSnapshot(byte[] raw)
    {
        using var r = new BinaryReader(new MemoryStream(raw));
        if (r.ReadInt32() != Wire.Proto) throw new InvalidDataException("snapshot proto mismatch");
        var s = new Snapshot { Progress = r.ReadSingle(), LocksUnlocked = r.ReadInt32() };
        int n = r.ReadInt32();
        s.NextSpawn = new float[n];
        for (int i = 0; i < n; i++) s.NextSpawn[i] = r.ReadSingle();
        int fences = r.ReadInt32();
        for (int f = 0; f < fences; f++)
        {
            var fs = new FenceSnap { Id = r.ReadInt32(), AutoGenerate = r.ReadBoolean(), MaxLocks = r.ReadInt32() };
            int u = r.ReadInt32();
            for (int i = 0; i < u; i++) fs.Unlocked.Add(r.ReadUInt64());
            int h = r.ReadInt32();
            for (int i = 0; i < h; i++) fs.Held.Add(r.ReadUInt64());
            int locks = r.ReadInt32();
            fs.Locks.Capacity = locks;
            for (int i = 0; i < locks; i++)
            {
                fs.Locks.Add(new LockSnap
                {
                    Id = r.ReadUInt64(),
                    Pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                    Rot = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                });
            }
            s.Fences[fs.Id] = fs;
        }
        return s;
    }

    /// <summary>
    /// Whether FenceGenerator.Generate should be replaced by building from the host's snapshot:
    /// we joined someone else's game and haven't given up on them having the mod.
    /// </summary>
    public static bool ShouldBuildFromHost => Session.Role == Role.Client && !Session.Fallback;

    /// <summary>Replacement for FenceGenerator.Generate on a co-op client.</summary>
    public static async UniTask ClientGenerate(FenceGenerator g)
    {
        var token = g.destroyCancellationToken;
        while (snapshot == null)
        {
            if (!ShouldBuildFromHost)
            {
                Log.Info($"fence {g.ID}: no snapshot from host, generating our own");
                await g.Generate(); // patch lets it through now
                return;
            }
            await UniTask.Yield(token);
        }
        await BuildFence(g, token);
    }

    private static async UniTask BuildFence(FenceGenerator g, System.Threading.CancellationToken token)
    {
        if (!PlayerController.Player) return;
        Smooth.Finish(g);
        Transform player = PlayerController.Player.transform;
        PlayerTransform(g) = player;
        Vector3 a = player.position; a.y = 0f;
        Vector3 b = DistanceOrigin(g).position; b.y = 0f;
        bool near = Vector3.Distance(a, b) < MaxRenderingDistance(g);
        Transform parent = LockParent(g);
        parent.gameObject.SetActive(near);
        CombinedObject(g).SetActive(!near);
        if (!AutoGenerate(g)) return;
        if (!snapshot.Fences.TryGetValue(g.ID, out FenceSnap fs))
        {
            Log.Warn($"fence {g.ID} missing from snapshot");
            return;
        }

        // Undo anything already on this fence (when rebuilding after a second snapshot).
        foreach (Lock old in g.Locks)
        {
            if (old) UnityEngine.Object.Destroy(old.gameObject);
        }
        parent.DeleteAllChildren();
        g.Variations.Clear();
        g.Locks.Clear();
        g.UnlockedVariations.Clear();
        g.UnlockedVariations.AddRange(fs.Unlocked);
        MaxLocks(g) = fs.MaxLocks;
        Gold(g)?.Revert();

        GeneratorData data = g.Data;
        var filters = new List<MeshFilter>();
        int made = 0;
        foreach (LockSnap ls in fs.Locks.ToList())
        {
            Lock l;
            if (data.IsUniqueVariation(ls.Id, out UniqueVariation uv) && uv != null)
            {
                uv.SpawnedAmount++;
                l = g.CreateUniqueLockInstance(uv, ls.Pos, ls.Rot, parent);
            }
            else
            {
                FenceGeneratorManager.UsedVariations.TryAdd(ls.Id, ls.Id);
                l = g.CreateLockInstance(ls.Id, ls.Pos, ls.Rot, parent);
            }
            if (!fs.Held.Contains(ls.Id)) g.Variations.Add(ls.Id);
            g.Locks.Add(l);
            filters.AddRange(l.GetComponentsInChildren<MeshFilter>());
            FenceGeneratorManager.LocksRemaining--;
            if (++made % 150 == 0) await UniTask.Yield(token);
        }
        builtFences.Add(g.ID);
        if (g.Locks.Count == 0) Gold(g)?.SetGoldImmediately();
        IsDirty(g) = true;
        CombineBatches(g) = filters.Chunk(100);
        g.CombineLockMeshes().Forget();
        if (builtFences.Count == snapshot.Fences.Values.Count(f => f.AutoGenerate))
        {
            Log.Info($"built all {builtFences.Count} fences from the host's snapshot");
            Overlay.Toast("Joined your partner's world - every lock either of you opens counts for both.", 8f);
        }
        await UniTask.Yield(token);
    }

    private static async UniTaskVoid RebuildAllFromSnapshot()
    {
        builtFences.Clear();
        progressApplied = false;
        FenceGenerator[] gens = Generators();
        if (gens == null) return;
        foreach (FenceGenerator g in gens)
        {
            if (g) await BuildFence(g, g.destroyCancellationToken);
        }
        BlockView.RefreshNumbers();
    }

    // ---------- per-frame ----------

    private static float nextProgress;
    private static int sanitizeIndex;

    public static void Tick()
    {
        // client: adopt the host's progress once our own game has started (GameManager loads our save first)
        // (any built fence means GameManager.LoadAndStartGame already ran: it runs right after Generate starts)
        if (Session.Role == Role.Client && snapshot != null && !progressApplied && builtFences.Count > 0 && PlayerController.Player)
        {
            progressApplied = true;
            GameProgress.Load(snapshot.Progress, snapshot.LocksUnlocked, snapshot.NextSpawn.Length > 0 ? snapshot.NextSpawn : null);
            Log.Info($"adopted host progress {snapshot.Progress} kg / {snapshot.LocksUnlocked} locks");
        }

        if (Session.Role == Role.Host && Session.ModdedClients.Count > 0 && Time.realtimeSinceStartup >= nextProgress)
        {
            nextProgress = Time.realtimeSinceStartup + 5f;
            var m = Wire.Begin(Msg.Progress);
            m.w.Write((float)GameProgress.CurrentValue);
            m.w.Write((int)GameProgress.LocksUnlocked);
            Session.ToClients(Wire.End(m));
        }

        // Drop Variations entries whose lock is gone (a partner opened it while its key sat in our bin/pool).
        if (Session.PartnerCount > 0)
        {
            FenceGenerator[] gens = Generators();
            if (gens != null && gens.Length > 0)
            {
                FenceGenerator g = gens[sanitizeIndex++ % gens.Length];
                if (g && g.Variations.Count > 0 && CombineBatches(g) != null)
                {
                    var ids = new HashSet<ulong>(g.Locks.Where(l => l).Select(l => l.ID));
                    g.Variations.RemoveAll(v => !ids.Contains(v));
                }
            }
        }
    }

    // ---------- events ----------

    public static void Handle(Msg type, BinaryReader r, bool fromHost, PlayerID sender)
    {
        switch (type)
        {
            case Msg.SnapshotChunk:
                if (fromHost) OnChunk(r);
                break;
            case Msg.Unlock:
            {
                int fence = r.ReadInt32();
                ulong id = r.ReadUInt64();
                ApplyUnlock(fence, id);
                if (!fromHost) Relay(Msg.Unlock, fence, id, sender);
                break;
            }
            case Msg.KeyTaken:
            {
                int fence = r.ReadInt32();
                ulong id = r.ReadUInt64();
                ApplyKeyTaken(fence, id);
                if (!fromHost) Relay(Msg.KeyTaken, fence, id, sender);
                break;
            }
            case Msg.KeyReturned:
            {
                int fence = r.ReadInt32();
                ulong id = r.ReadUInt64();
                ApplyKeyReturned(fence, id);
                if (!fromHost) Relay(Msg.KeyReturned, fence, id, sender);
                break;
            }
            case Msg.Progress:
                if (fromHost) ApplyProgress(r.ReadSingle(), r.ReadInt32());
                break;
            case Msg.Toast:
            {
                string text = r.ReadString();
                Overlay.Toast(text, 5f);
                if (!fromHost)
                {
                    var m = Wire.Begin(Msg.Toast);
                    m.w.Write(text);
                    Session.ToClients(Wire.End(m), sender);
                }
                break;
            }
        }
    }

    private static void Relay(Msg type, int fence, ulong id, PlayerID sender)
    {
        Session.ToClients(Encode(type, fence, id), sender);
    }

    private static byte[] Encode(Msg type, int fence, ulong id)
    {
        var m = Wire.Begin(type);
        m.w.Write(fence);
        m.w.Write(id);
        return Wire.End(m);
    }

    private static FenceGenerator FindFence(int id)
    {
        FenceGenerator[] gens = Generators();
        if (gens == null) return null;
        foreach (FenceGenerator g in gens)
        {
            if (g && g.ID == id) return g;
        }
        return null;
    }

    // local -> partners (called from patches)

    public static void OnLocalUnlock(FenceGenerator g, Lock l)
    {
        if (ApplyingRemote || Session.PartnerCount == 0 || !g || !l) return;
        Session.Broadcast(Encode(Msg.Unlock, g.ID, l.ID));
        Stats.SentUnlocks++;
    }

    public static void OnLocalKeyTaken(FenceGenerator g, ulong id)
    {
        if (ApplyingRemote || Session.PartnerCount == 0 || !g) return;
        Session.Broadcast(Encode(Msg.KeyTaken, g.ID, id));
    }

    public static void OnLocalKeyReturned(FenceGenerator g, ulong id)
    {
        if (ApplyingRemote || Session.PartnerCount == 0 || !g) return;
        Session.Broadcast(Encode(Msg.KeyReturned, g.ID, id));
    }

    // partners -> local

    private static void ApplyUnlock(int fence, ulong id)
    {
        Stats.ReceivedUnlocks++;
        if (Session.Role == Role.Client && snapshot != null && !builtFences.Contains(fence))
        {
            // fence not built yet: just take the lock out of the snapshot
            if (snapshot.Fences.TryGetValue(fence, out FenceSnap fs))
            {
                fs.Locks.RemoveAll(x => x.Id == id);
                fs.Unlocked.Add(id);
            }
            return;
        }
        FenceGenerator g = FindFence(fence);
        if (!g) return;
        Lock l = g.Locks.Find(x => x && x.ID == id);
        if (!l || !l.CanInteract) return; // already gone or already opening (we opened it at the same time)
        bool prevCooldown = Lock.HasAudioCooldown;
        bool far = !PlayerController.Player || Vector3.Distance(PlayerController.Player.transform.position, l.transform.position) > 8f;
        ApplyingRemote = true;
        try
        {
            if (far) Lock.HasAudioCooldown = true; // don't play the unlock sound for locks far away
            l.ForceUnlock(showPopup: false);
        }
        finally
        {
            ApplyingRemote = false;
            if (far) Lock.HasAudioCooldown = prevCooldown;
        }
    }

    private static void ApplyKeyTaken(int fence, ulong id)
    {
        if (Session.Role == Role.Client && snapshot != null && !builtFences.Contains(fence))
        {
            if (snapshot.Fences.TryGetValue(fence, out FenceSnap fs)) fs.Held.Add(id);
            return;
        }
        FenceGenerator g = FindFence(fence);
        if (g) g.Variations.Remove(id);
    }

    private static void ApplyKeyReturned(int fence, ulong id)
    {
        if (Session.Role == Role.Client && snapshot != null && !builtFences.Contains(fence))
        {
            if (snapshot.Fences.TryGetValue(fence, out FenceSnap fs)) fs.Held.Remove(id);
            return;
        }
        FenceGenerator g = FindFence(fence);
        if (!g || g.Variations.Contains(id)) return;
        if (g.Locks.Exists(x => x && x.ID == id)) g.Variations.Add(id);
    }

    private static void ApplyProgress(float kg, int locks)
    {
        if (!progressApplied) return;
        float mine = GameProgress.CurrentValue;
        int myLocks = GameProgress.LocksUnlocked;
        if (Mathf.Abs(mine - kg) < 0.05f && myLocks == locks) return;
        // Unlocks in flight make small transient differences; only correct when it persists.
        if (Time.realtimeSinceStartup - lastProgressMismatch > 12f)
        {
            lastProgressMismatch = Time.realtimeSinceStartup;
            return;
        }
        Log.Info($"progress drift: mine {mine} kg/{myLocks}, host {kg} kg/{locks} -> adopting host");
        GameProgress.Load(kg, locks, GameProgress.NextSpawnValues);
        lastProgressMismatch = -100f;
    }

    private static float lastProgressMismatch = -100f;
}

internal static class Stats
{
    public static int SentUnlocks;
    public static int ReceivedUnlocks;
}
