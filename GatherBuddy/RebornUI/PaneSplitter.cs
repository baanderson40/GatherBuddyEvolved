using Dalamud.Bindings.ImGui;
using RebornMaterial;
using System;
using System.Numerics;

namespace GatherBuddy.RebornUI;

/// <summary>
/// A draggable divider between a list on the left and its details on the right. The split is saved per page as a
/// fraction of the available width, so both panes keep their proportions when the window is resized.
/// </summary>
internal static class PaneSplitter
{
    public static float Width
        // ImGui widens child windows' hit areas by a few pixels, so a thin strip between two panels never gets hovered.
        => 16f * M3.Scale;

    private static float? Saved(string key)
        => GatherBuddy.Config.PaneSplitRatios.TryGetValue(key, out var ratio) ? ratio : null;

    /// <summary>Width for the left pane given the space for both panes and the divider.</summary>
    public static float LeftWidth(string key, float availableWidth, float defaultWidth, float minLeft, float minRight)
    {
        var usable = MathF.Max(1f, availableWidth - Width);
        var width = Saved(key) is { } ratio ? ratio * usable : defaultWidth;
        return Clamp(width, usable, minLeft, minRight);
    }

    private static float Clamp(float width, float usable, float minLeft, float minRight)
    {
        var lo = MathF.Min(minLeft, usable * 0.5f);
        var hi = MathF.Max(lo, usable - MathF.Min(minRight, usable * 0.5f));
        return Math.Clamp(width, lo, hi);
    }

    /// <summary>Draws the divider handle; returns whether it is being dragged and whether it was double-clicked.</summary>
    public static bool Handle(string id, float height, out bool doubleClicked)
    {
        var scale = M3.Scale;
        ImGui.InvisibleButton(id, new Vector2(Width, MathF.Max(height, 16f * scale)));
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var active = ImGui.IsItemActive();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var x = MathF.Round((min.X + max.X) * 0.5f);
        var s = M3.Scheme;
        var drawList = ImGui.GetWindowDrawList();
        var lit = active || hovered;

        // A faint track so the handle is findable, a line, and a small grip in the middle.
        drawList.AddRectFilled(new Vector2(x - 1.5f * scale, min.Y), new Vector2(x + 1.5f * scale, max.Y), M3.U32(s.OutlineVariant, lit ? 0.35f : 0.18f));
        drawList.AddLine(new Vector2(x, min.Y + 2f * scale), new Vector2(x, max.Y - 2f * scale),
            M3.U32(lit ? s.Primary : s.Outline, lit ? 1f : 0.7f), (lit ? 2f : 1f) * scale);
        var centerY = (min.Y + max.Y) * 0.5f;
        var gripColor = M3.U32(lit ? s.Primary : s.OnSurfaceVariant, lit ? 1f : 0.75f);
        foreach (var dx in new[] { -2.5f, 2.5f })
            drawList.AddLine(new Vector2(x + dx * scale, centerY - 9f * scale), new Vector2(x + dx * scale, centerY + 9f * scale), gripColor, 1.5f * scale);

        if (hovered || active)
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);

        doubleClicked = hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
        return active;
    }

    /// <summary>Draws the divider after the left pane; dragging saves the new split, double-click restores the default.</summary>
    public static void Draw(string key, string id, float availableWidth, float height, float defaultWidth, float minLeft, float minRight)
    {
        var active = Handle(id, height, out var reset);
        if (reset)
        {
            if (GatherBuddy.Config.PaneSplitRatios.Remove(key))
                GatherBuddy.Config.Save();
            return;
        }

        if (!active)
            return;

        var usable = MathF.Max(1f, availableWidth - Width);
        var current = LeftWidth(key, availableWidth, defaultWidth, minLeft, minRight);
        var width = Clamp(current + ImGui.GetIO().MouseDelta.X, usable, minLeft, minRight);
        GatherBuddy.Config.PaneSplitRatios[key] = width / usable;
        GatherBuddy.Config.Save();
    }
}
