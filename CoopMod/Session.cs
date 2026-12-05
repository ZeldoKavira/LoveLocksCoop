using System;
using System.Collections.Generic;
using System.IO;
using LLLoader;
using PurrNet;
using PurrNet.Transports;
using UnityEngine;

namespace LoveLocksCoop;

internal enum Role { None, Host, Client }

/// <summary>
/// Tracks the game's PurrNet session (every game is hosted, even solo) and moves CoopPackets.
/// Host = authority for the shared world; clients get its fence layout + progress and mirror unlocks.
/// </summary>
internal static class Session
{
    public static Role Role { get; private set; }
    public static NetworkManager Nm { get; private set; }

    // Client side
    public static bool HelloSent;
    public static bool HostHasMod;
    public static bool Fallback;          // host has no co-op mod: play the vanilla way
    public static string HostVersion;
    private static float connectedAt = -1f;

    // Host side: players that said Hello (have the mod) -> their mod version
    public static Dictionary<PlayerID, string> ModdedClients = new();
    private static readonly List<PlayerID> PendingHellos = new();

    private static NetworkManager subscribedTo;
    private static readonly PlayerBroadcastDelegate<CoopPacket> ServerHandler = OnServerPacket;
    private static readonly PlayerBroadcastDelegate<CoopPacket> ClientHandler = OnClientPacket;

    // ---------- surviving a mod hot reload ----------
    // Hooks.State only holds game/BCL types, so the next build of this mod can read it back.

    /// <summary>Called on mod load: continue the session the previous build of the mod was in.</summary>
    public static void Restore()
    {
        if (!Hooks.State.TryGetValue("coop.session", out object o) || o is not object[] st) return;
        Hooks.State.Remove("coop.session");
        var nm = st[0] as NetworkManager;
        if (!nm || nm != NetworkManager.main) return;
        Role = (Role)(int)st[1];
        Nm = nm;
        if (st[2] is Dictionary<PlayerID, string> clients) ModdedClients = clients;
        HelloSent = (bool)st[3];
        HostHasMod = (bool)st[4];
        Fallback = (bool)st[5];
        HostVersion = st[6] as string;
        connectedAt = (float)st[7];
        bool synced = (bool)st[8];
        Resumed = Role == Role.Client && HostHasMod && synced;
        Log.Info($"resumed session: role {Role}, partners {ModdedClients.Count}, hostHasMod {HostHasMod}, synced {synced}");
        if (Role == Role.Client && HostHasMod && !synced)
        {
            HelloSent = false; // we were mid-join: ask for the world again
            HostHasMod = false;
        }
    }

    /// <summary>Set after a reload as a synced client: tell the host we're still here (it may have reloaded too).</summary>
    public static bool Resumed;

    public static void Persist()
    {
        Hooks.State["coop.session"] = new object[]
        {
            Nm, (int)Role, ModdedClients, HelloSent, HostHasMod, Fallback, HostVersion, connectedAt, World.Synced,
        };
    }

    public static int PartnerCount => Role == Role.Host ? ModdedClients.Count : (Role == Role.Client && HostHasMod ? 1 : 0);

    public static void Tick()
    {
        NetworkManager nm = NetworkManager.main;
        if (nm != subscribedTo)
        {
            Unsubscribe();
            if (nm)
            {
                nm.Subscribe(ServerHandler, asServer: true);
                nm.Subscribe(ClientHandler, asServer: false);
                subscribedTo = nm;
            }
        }
        Nm = nm;

        Role role = !nm ? Role.None : nm.isServer ? Role.Host : nm.isClient ? Role.Client : Role.None;
        if (Resumed && role == Role.Client && Role == Role.Client)
        {
            Resumed = false;
            World.ResumeSynced();
            SendHello(resume: true);
        }
        if (role != Role)
        {
            Log.Info($"role {Role} -> {role}");
            Role = role;
            ResetConnectionState();
            World.OnRoleChanged(role);
        }

        if (Role == Role.Client)
        {
            if (nm.clientState == ConnectionState.Connected)
            {
                if (connectedAt < 0f) connectedAt = Time.realtimeSinceStartup;
                if (!HelloSent) SendHello(resume: false);
                if (!HostHasMod && !Fallback && Time.realtimeSinceStartup - connectedAt > 20f)
                {
                    Fallback = true;
                    Overlay.Toast("The host doesn't have the Love Locks co-op mod - playing without shared progress.", 10f);
                    Log.Warn("no Welcome from host within 20 s: vanilla fallback");
                }
            }
        }
        else if (Role == Role.Host)
        {
            // drop players that left
            if (ModdedClients.Count > 0)
            {
                var present = new HashSet<PlayerID>(nm.players);
                foreach (PlayerID p in new List<PlayerID>(ModdedClients.Keys))
                {
                    if (!present.Contains(p))
                    {
                        ModdedClients.Remove(p);
                        Overlay.Toast("Your partner left the game.", 6f);
                        Log.Info($"player {p} left");
                    }
                }
            }
            if (PendingHellos.Count > 0 && World.HostReady())
            {
                foreach (PlayerID p in PendingHellos) World.SendSnapshot(p);
                PendingHellos.Clear();
            }
        }
    }

    private static void SendHello(bool resume)
    {
        HelloSent = true;
        var m = Wire.Begin(Msg.Hello);
        m.w.Write(Wire.Proto);
        m.w.Write(Coop.Version);
        m.w.Write(PlayerName());
        m.w.Write(resume);
        ToHost(Wire.End(m));
        Log.Info(resume ? "sent Hello (resume) to host" : "sent Hello to host");
    }

    private static void ResetConnectionState()
    {
        HelloSent = false;
        HostHasMod = false;
        Fallback = false;
        HostVersion = null;
        connectedAt = -1f;
        ModdedClients.Clear();
        PendingHellos.Clear();
    }

    public static void Unsubscribe()
    {
        if (subscribedTo)
        {
            try
            {
                subscribedTo.Unsubscribe(ServerHandler, asServer: true);
                subscribedTo.Unsubscribe(ClientHandler, asServer: false);
            }
            catch (Exception e)
            {
                Log.Warn("unsubscribe: " + e.Message);
            }
        }
        subscribedTo = null;
    }

    public static string PlayerName()
    {
        try { return Steamworks.SteamFriends.GetPersonaName(); }
        catch { return "Partner"; }
    }

    // ---------- sending ----------

    public static void ToHost(byte[] data)
    {
        if (Role != Role.Client || !Nm) return;
        Nm.SendToServer(new CoopPacket(data));
    }

    public static void ToPlayer(PlayerID player, byte[] data)
    {
        if (Role != Role.Host || !Nm) return;
        Nm.Send(player, new CoopPacket(data));
    }

    /// <summary>Host: send to every modded client except one (the sender of a relayed message).</summary>
    public static void ToClients(byte[] data, PlayerID? except = null)
    {
        if (Role != Role.Host || !Nm || ModdedClients.Count == 0) return;
        var packet = new CoopPacket(data);
        foreach (PlayerID p in ModdedClients.Keys)
        {
            if (except.HasValue && p.Equals(except.Value)) continue;
            Nm.Send(p, packet);
        }
    }

    /// <summary>A local event everyone else should see: client -> host (which relays), host -> all clients.</summary>
    public static void Broadcast(byte[] data)
    {
        if (Role == Role.Host) ToClients(data);
        else if (Role == Role.Client && HostHasMod) ToHost(data);
    }

    // ---------- receiving ----------

    private static void OnServerPacket(PlayerID player, CoopPacket packet, bool asServer)
    {
        if (packet?.Data == null || packet.Data.Length == 0) return;
        try
        {
            using var r = new BinaryReader(new MemoryStream(packet.Data));
            var type = (Msg)r.ReadByte();
            switch (type)
            {
                case Msg.Hello:
                {
                    int proto = r.ReadInt32();
                    string version = r.ReadString();
                    string name = r.ReadString();
                    bool resume = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean();
                    Log.Info($"Hello from {player} '{name}' v{version} proto {proto}{(resume ? " (resume)" : "")}");
                    if (proto != Wire.Proto)
                    {
                        Overlay.Toast($"{name} has an incompatible co-op mod version ({version}, you have {Coop.Version}). Both of you need the latest version.", 12f);
                        LLLoader.Updater.RequestCheck();
                        return;
                    }
                    if (version != Coop.Version)
                    {
                        Overlay.Toast($"{name} has co-op mod {version}, you have {Coop.Version}. Checking for updates...", 8f);
                        LLLoader.Updater.RequestCheck();
                    }
                    bool known = ModdedClients.ContainsKey(player);
                    ModdedClients[player] = version;
                    if (resume)
                    {
                        // the client reloaded its mod but still has our world: no snapshot needed
                        var welcome = Wire.Begin(Msg.Welcome);
                        welcome.w.Write(Wire.Proto);
                        welcome.w.Write(Coop.Version);
                        welcome.w.Write(-1); // no snapshot follows
                        welcome.w.Write(0);
                        welcome.w.Write(0);
                        ToPlayer(player, Wire.End(welcome));
                        return;
                    }
                    if (!known) Overlay.Toast($"{name} joined - sharing your world.", 6f);
                    if (World.HostReady()) World.SendSnapshot(player);
                    else PendingHellos.Add(player);
                    break;
                }
                default:
                    if (!ModdedClients.ContainsKey(player)) return;
                    World.Handle(type, r, fromHost: false, sender: player);
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Error($"server packet from {player}", e);
        }
    }

    private static void OnClientPacket(PlayerID player, CoopPacket packet, bool asServer)
    {
        if (packet?.Data == null || packet.Data.Length == 0) return;
        if (Nm && Nm.isServer) return; // host's own local client
        try
        {
            using var r = new BinaryReader(new MemoryStream(packet.Data));
            var type = (Msg)r.ReadByte();
            if (type == Msg.Welcome)
            {
                int proto = r.ReadInt32();
                HostVersion = r.ReadString();
                HostHasMod = proto == Wire.Proto;
                Log.Info($"Welcome from host v{HostVersion} proto {proto}");
                if (!HostHasMod)
                {
                    Fallback = true;
                    Overlay.Toast($"The host has an incompatible co-op mod version ({HostVersion}). Both of you need the latest version.", 12f);
                    LLLoader.Updater.RequestCheck();
                    return;
                }
                Fallback = false; // a slow host: its snapshot replaces the fences we generated meanwhile
                if (HostVersion != Coop.Version)
                {
                    Overlay.Toast($"Host has co-op mod {HostVersion}, you have {Coop.Version}. Checking for updates...", 8f);
                    LLLoader.Updater.RequestCheck();
                }
                World.BeginSnapshot(r);
                return;
            }
            if (!HostHasMod) return;
            World.Handle(type, r, fromHost: true, sender: player);
        }
        catch (Exception e)
        {
            Log.Error("client packet", e);
        }
    }
}
