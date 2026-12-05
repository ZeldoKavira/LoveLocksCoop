using System.Collections.Generic;
using UnityEngine;

namespace LoveLocksCoop;

/// <summary>Small IMGUI status line + toasts (top centre).</summary>
internal static class Overlay
{
    private struct Entry
    {
        public string Text;
        public float Until;
    }

    private static readonly List<Entry> Toasts = new();
    private static GUIStyle style;
    private static GUIStyle small;

    public static void Toast(string text, float seconds = 5f)
    {
        Toasts.Add(new Entry { Text = text, Until = Time.realtimeSinceStartup + seconds });
        if (Toasts.Count > 4) Toasts.RemoveAt(0);
        LLLoader.Log.Info("toast: " + text);
    }

    private static string Status()
    {
        switch (Session.Role)
        {
            case Role.Host when Session.ModdedClients.Count > 0:
                return Session.ModdedClients.Count == 1 ? "Co-op: hosting with 1 partner" : $"Co-op: hosting with {Session.ModdedClients.Count} partners";
            case Role.Client when Session.Fallback:
                return "Co-op: host has no co-op mod";
            case Role.Client when World.Receiving:
                return $"Co-op: receiving your partner's world {World.SnapshotProgress:P0}";
            case Role.Client when Session.HostHasMod && World.Synced:
                return "Co-op: in your partner's world";
            case Role.Client when Session.HostHasMod:
                return "Co-op: building your partner's world...";
            case Role.Client:
                return "Co-op: connecting...";
            default:
                return null;
        }
    }

    public static void Draw()
    {
        float now = Time.realtimeSinceStartup;
        Toasts.RemoveAll(t => t.Until < now);
        string status = Status();
        if (status == null && Toasts.Count == 0 && LLLoader.Updater.Status == null) return;

        float scale = Mathf.Max(1f, Screen.height / 1080f);
        if (style == null)
        {
            style = new GUIStyle(GUI.skin.box) { alignment = TextAnchor.MiddleCenter, wordWrap = true };
            small = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperCenter };
            small.normal.textColor = new Color(1f, 0.85f, 0.9f);
        }
        style.fontSize = Mathf.RoundToInt(15 * scale);
        small.fontSize = Mathf.RoundToInt(13 * scale);

        float width = 620f * scale;
        float x = (Screen.width - width) / 2f;
        float y = 44f * scale; // below the game's play timer
        if (status != null)
        {
            GUI.Label(new Rect(x, y, width, 22f * scale), status, small);
            y += 24f * scale;
        }
        if (LLLoader.Updater.Status != null)
        {
            GUI.Label(new Rect(x, y, width, 22f * scale), LLLoader.Updater.Status, small);
            y += 24f * scale;
        }
        foreach (Entry t in Toasts)
        {
            float h = style.CalcHeight(new GUIContent(t.Text), width);
            GUI.Box(new Rect(x, y, width, h + 8f * scale), t.Text, style);
            y += h + 12f * scale;
        }
    }
}
