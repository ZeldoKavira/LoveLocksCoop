using System;
using HarmonyLib;
using PurrNet;
using PurrNet.Packing;
using PurrNet.Utils;

namespace LLLoader;

/// <summary>
/// Opaque payload that mods send over the game's own PurrNet connection (Steam P2P or UDP).
/// The type lives in the loader so its PurrNet type id and serializer stay stable across mod hot reloads.
/// Subscribe with NetworkManager.Subscribe&lt;CoopPacket&gt;(cb, asServer); send with SendToServer / Send(player, ...).
/// </summary>
public sealed class CoopPacket
{
    public byte[] Data;

    public CoopPacket() { }
    public CoopPacket(byte[] data) { Data = data; }
}

public static class Net
{
    public static bool Ready { get; private set; }

    internal static void Init()
    {
        Register();
        // PurrNet wipes its type registry (Hasher.ClearState) the first time a NetworkManager computes hashes,
        // then re-registers only the types it found by codegen. Re-add ours right after, before any
        // pending subscription is renewed (an unregistered type makes StartHost throw).
        try
        {
            var harmony = new Harmony("llloader.net");
            harmony.Patch(AccessTools.Method(typeof(NetworkManager), "CalculateHashes"), postfix: new HarmonyMethod(typeof(Net), nameof(Register)));
        }
        catch (Exception e)
        {
            Log.Error("patching NetworkManager.CalculateHashes failed", e);
        }
    }

    /// <summary>Cheap check, also run every frame by the loader.</summary>
    internal static void EnsureRegistered()
    {
        if (!Hasher.IsRegistered(typeof(CoopPacket)) || !Packer<CoopPacket>.HasPacker()) Register();
    }

    private static void Register()
    {
        try
        {
            Hasher.PrepareType(typeof(CoopPacket));
            Packer<CoopPacket>.RegisterWriter(Write);
            Packer<CoopPacket>.RegisterReader(Read);
            if (!Ready) Log.Info($"CoopPacket registered (type id {Hasher.GetStableHashU32(typeof(CoopPacket)):X8})");
            Ready = true;
        }
        catch (Exception e)
        {
            Log.Error("CoopPacket registration failed", e);
        }
    }

    private static void Write(BitPacker packer, CoopPacket value)
    {
        byte[] data = value?.Data ?? Array.Empty<byte>();
        packer.WriteBits((ulong)(uint)data.Length, 32);
        packer.WriteBytes(data);
    }

    private static void Read(BitPacker packer, ref CoopPacket value)
    {
        int len = (int)(uint)packer.ReadBits(32);
        if (len < 0 || len > 64 * 1024 * 1024) throw new InvalidOperationException($"CoopPacket length {len} out of range");
        var data = new byte[len];
        packer.ReadBytes(data);
        value = new CoopPacket(data);
    }
}
