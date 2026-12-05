namespace LLLoader;

/// <summary>
/// Entry point of a hot-reloadable mod. Every non-abstract class implementing this in a dll under
/// LoveLocksMod/mods is created and loaded; when the dll changes it is unloaded and the new build loaded.
/// Unload must undo everything Load did (Harmony patches, event subscriptions, spawned objects).
/// Hooks.* handlers from the mod assembly are removed automatically.
/// </summary>
public interface IMod
{
    void Load();
    void Unload();
}
