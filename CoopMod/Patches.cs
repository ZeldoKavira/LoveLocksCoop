using System;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using LLLoader;
using Systems.Generator;
using Systems.Player;
using Systems.SaveSystem;

namespace LoveLocksCoop;

internal static class Patches
{
    public static void Apply(Harmony h)
    {
        Patch(h, AccessTools.Method(typeof(FenceGenerator), nameof(FenceGenerator.Generate)), prefix: nameof(GeneratePrefix));
        Patch(h, AccessTools.Method(typeof(FenceGenerator), nameof(FenceGenerator.RemoveLock)), postfix: nameof(RemoveLockPostfix));
        Patch(h, AccessTools.Method(typeof(PlayerInventory), nameof(PlayerInventory.Add)), postfix: nameof(InventoryAddPostfix));
        Patch(h, AccessTools.Method(typeof(PlayerInventory), nameof(PlayerInventory.Remove)), prefix: nameof(InventoryRemovePrefix));
        Patch(h, AccessTools.Method(typeof(GameSaveSystem), nameof(GameSaveSystem.Save)), prefix: nameof(SavePrefix));
        Patch(h, AccessTools.Method(typeof(GameSaveSystem), nameof(GameSaveSystem.SaveCloud)), prefix: nameof(SavePrefix));
        Patch(h, AccessTools.Method(typeof(GameSaveSystem), nameof(GameSaveSystem.RecordLockUnlocked)), prefix: nameof(RecordLockUnlockedPrefix));
        try { h.Patch(AccessTools.Method(typeof(FenceGenerator), nameof(FenceGenerator.Tick)), prefix: new HarmonyMethod(typeof(Smooth), nameof(Smooth.TickPrefix))); }
        catch (Exception e) { Log.Error("patch FenceGenerator.Tick", e); }
        try { h.Patch(AccessTools.Method(typeof(FenceGenerator), nameof(FenceGenerator.CombineLockMeshes)), prefix: new HarmonyMethod(typeof(FastCombine), nameof(FastCombine.CombinePrefix))); }
        catch (Exception e) { Log.Error("patch FenceGenerator.CombineLockMeshes", e); }
    }

    private static void Patch(Harmony h, System.Reflection.MethodBase target, string prefix = null, string postfix = null)
    {
        try
        {
            if (target == null) throw new MissingMethodException("target not found");
            h.Patch(target,
                prefix: prefix != null ? new HarmonyMethod(typeof(Patches), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(Patches), postfix) : null);
        }
        catch (Exception e)
        {
            Log.Error($"patch {target?.DeclaringType?.Name}.{target?.Name}", e);
        }
    }

    // A co-op client builds the host's fences instead of rolling its own random ones.
    private static bool GeneratePrefix(FenceGenerator __instance, ref UniTask __result)
    {
        Smooth.Finish(__instance);
        if (!World.ShouldBuildFromHost) return true;
        __result = World.ClientGenerate(__instance);
        return false;
    }

    // Every way a lock opens (key, tool, companion, drone swarm, partner) ends in RemoveLock.
    private static void RemoveLockPostfix(FenceGenerator __instance, Lock @lock)
    {
        try { World.OnLocalUnlock(__instance, @lock); }
        catch (Exception e) { Log.Error("RemoveLock postfix", e); }
    }

    private static void InventoryAddPostfix(PlayerInventory __instance, ulong item, Key key)
    {
        try
        {
            if (key && key.Generator && PlayerController.Player && __instance == PlayerController.Player.Inventory)
            {
                World.OnLocalKeyTaken(key.Generator, item);
            }
        }
        catch (Exception e) { Log.Error("Inventory.Add postfix", e); }
    }

    // KeyBin puts the id back into Variations just before removing the key: that's a key return.
    private static void InventoryRemovePrefix(PlayerInventory __instance, ulong item)
    {
        try
        {
            if (!PlayerController.Player || __instance != PlayerController.Player.Inventory) return;
            Key key = __instance.GetKeyInstance(item);
            if (key && key.Generator && key.Generator.Variations.Contains(item))
            {
                World.OnLocalKeyReturned(key.Generator, item);
            }
        }
        catch (Exception e) { Log.Error("Inventory.Remove prefix", e); }
    }

    // The client plays in the host's world: never write that over the client's own save.
    private static bool SavePrefix(ref UniTask __result)
    {
        if (!World.ForeignWorld) return true;
        __result = UniTask.CompletedTask;
        return false;
    }

    private static bool RecordLockUnlockedPrefix() => !World.ForeignWorld;
}
