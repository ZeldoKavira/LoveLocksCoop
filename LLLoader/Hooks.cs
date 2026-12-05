using System;
using System.Collections.Generic;

namespace LLLoader;

/// <summary>
/// Per-frame callbacks for hot-reloaded mods (they cannot register their own MonoBehaviours).
/// Each handler is isolated: an exception in one doesn't stop the others.
/// </summary>
public static class Hooks
{
    public static event Action Update;
    public static event Action LateUpdate;
    public static event Action FixedUpdate;
    public static event Action OnGUI;
    public static event Action Quit;

    /// <summary>State that survives a mod hot reload (store only loader/game/BCL types here).</summary>
    public static readonly Dictionary<string, object> State = new();

    internal static void RunUpdate() => Run(Update, nameof(Update));
    internal static void RunLateUpdate() => Run(LateUpdate, nameof(LateUpdate));
    internal static void RunFixedUpdate() => Run(FixedUpdate, nameof(FixedUpdate));
    internal static void RunOnGUI() => Run(OnGUI, nameof(OnGUI));
    internal static void RunQuit() => Run(Quit, nameof(Quit));

    private static readonly Dictionary<Delegate, int> ErrorCounts = new();

    private static void Run(Action action, string name)
    {
        if (action == null) return;
        foreach (Delegate d in action.GetInvocationList())
        {
            try
            {
                ((Action)d)();
            }
            catch (Exception e)
            {
                ErrorCounts.TryGetValue(d, out int n);
                ErrorCounts[d] = ++n;
                if (n <= 5 || n % 500 == 0)
                {
                    Log.Error($"{name} handler {d.Method.DeclaringType?.FullName}.{d.Method.Name} (x{n})", e);
                }
            }
        }
    }

    /// <summary>Removes every handler whose method lives in the given assembly (used on mod unload).</summary>
    internal static void RemoveAll(System.Reflection.Assembly asm)
    {
        Update = Strip(Update, asm);
        LateUpdate = Strip(LateUpdate, asm);
        FixedUpdate = Strip(FixedUpdate, asm);
        OnGUI = Strip(OnGUI, asm);
        Quit = Strip(Quit, asm);
        foreach (Delegate d in new List<Delegate>(ErrorCounts.Keys))
        {
            if (d.Method.DeclaringType?.Assembly == asm) ErrorCounts.Remove(d);
        }
    }

    private static Action Strip(Action action, System.Reflection.Assembly asm)
    {
        if (action == null) return null;
        Action result = null;
        foreach (Delegate d in action.GetInvocationList())
        {
            if (d.Method.DeclaringType?.Assembly != asm) result += (Action)d;
        }
        return result;
    }
}
