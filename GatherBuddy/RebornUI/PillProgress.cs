using Dalamud.Bindings.ImGui;
using RebornMaterial;
using System;
using System.Numerics;

namespace GatherBuddy.RebornUI;

/// <summary>
/// Progress pill like <see cref="M3Table.Progress"/>, but the fill is the pill shape clipped at the percentage, so a
/// small value stays inside the rounded track instead of poking out of its left edge.
/// </summary>
internal static class PillProgress
{
    public static void Draw(float fraction, string? text, Vector4 tone, float height)
    {
        var s = M3.Scheme;
        height = height > 0f ? height : ImGui.GetTextLineHeight();
        ImGui.Dummy(new Vector2(MathF.Max(1f, ImGui.GetContentRegionAvail().X), height));
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var rounding = height * 0.5f;
        drawList.AddRectFilled(min, max, M3.U32(s.SurfaceContainerHighest), rounding);

        fraction = float.IsNaN(fraction) ? 0f : Math.Clamp(fraction, 0f, 1f);
        if (fraction > 0f)
        {
            drawList.PushClipRect(min, new Vector2(float.Lerp(min.X, max.X, fraction), max.Y), true);
            drawList.AddRectFilled(min, max, M3.U32(tone, 0.45f), rounding);
            drawList.PopClipRect();
        }

        if (string.IsNullOrEmpty(text))
            return;

        var textSize = ImGui.CalcTextSize(text);
        drawList.PushClipRect(min, max, true);
        drawList.AddText(min + (max - min - textSize) * 0.5f, M3.TextU32(s.OnSurface), text);
        drawList.PopClipRect();
    }
}
