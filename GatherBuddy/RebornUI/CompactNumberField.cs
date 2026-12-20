using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RebornMaterial;
using System;
using System.Numerics;

namespace GatherBuddy.RebornUI;

/// <summary>
/// An integer field with +/- steppers like <see cref="M3Widgets.NumberField(string, ref int, float, int, int, int, string?, bool)"/>,
/// but with smaller stepper glyphs. Width, height and click targets match the stock field, so
/// <see cref="M3Widgets.NumberFieldWidth(string, bool, string?)"/> still sizes it.
/// </summary>
internal static class CompactNumberField
{
    private const float GlyphScale = 0.7f;

    private static uint _editId;
    private static int _editValue;
    private static bool _editDirty;
    private static int _editFrame = -2;

    /// <summary>Width that fits four digits, growing when the sample text is longer.</summary>
    public static float WidthFor(string sampleText = "")
    {
        var scale = M3.Scale;
        var diameter = M3Widgets.NumberFieldHeight - 8f * scale;
        var text = sampleText.Length > 4 ? sampleText : "9999";
        return ImGui.CalcTextSize(text).X + ImGui.CalcTextSize("0").X + 22f * scale + diameter * 2f + 6f * scale;
    }

    /// <summary>Drop-in for <c>M3Widgets.NumberField</c>: same arguments, smaller stepper glyphs.</summary>
    public static bool Draw(string id, ref int value, float width, int step, int min, int max = int.MaxValue,
        string? unit = null, bool enabled = true)
    {
        using var disabled = ImRaii.Disabled(!enabled);
        return DrawCore(id, ref value, width, step, min, max, unit);
    }

    private static bool DrawCore(string id, ref int value, float width, int step, int min, int max, string? unit)
    {
        var frame = ImGui.GetFrameCount();
        if (_editDirty && _editFrame < frame - 1)
            _editDirty = false;

        using var idScope = ImRaii.PushId(id);
        var before = value;
        var fieldKey = ImGui.GetID("##value");
        var working = _editId == fieldKey && _editDirty ? _editValue : value;

        var scale = M3.Scale;
        var height = M3Widgets.NumberFieldHeight;
        var diameter = height - 8f * scale;
        var s = M3.Scheme;
        var topLeft = ImGui.GetCursorScreenPos();
        var bottomRight = topLeft + new Vector2(width, height);

        var textMinX = topLeft.X + 12f * scale;
        var textMaxX = bottomRight.X - 10f * scale - diameter * 2f;
        var unitWidth = string.IsNullOrEmpty(unit) ? 0f : ImGui.CalcTextSize(unit).X + 4f * scale;
        textMaxX -= unitWidth;
        ImGui.SetCursorScreenPos(new Vector2(textMinX, topLeft.Y + (height - ImGui.GetFrameHeight()) * 0.5f));
        ImGui.SetNextItemWidth(MathF.Max(1f, textMaxX - textMinX));

        bool typed;
        using (ImRaii.PushColor(ImGuiCol.FrameBg, 0u))
        using (ImRaii.PushColor(ImGuiCol.FrameBgHovered, 0u))
        using (ImRaii.PushColor(ImGuiCol.FrameBgActive, 0u))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 0f))
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, ImGui.GetStyle().FramePadding with { X = 0f }))
        {
            typed = ImGui.InputInt("##value", ref working, 0, 0);
        }

        var active = ImGui.IsItemActive();
        var committed = ImGui.IsItemDeactivatedAfterEdit();
        var deactivated = ImGui.IsItemDeactivated();
        if (typed)
        {
            _editId = fieldKey;
            _editValue = working;
            _editDirty = true;
            _editFrame = frame;
        }
        else if (active && _editId == fieldKey)
        {
            _editFrame = frame;
        }

        var changed = false;
        if (committed && _editId == fieldKey && _editDirty)
        {
            value = Math.Clamp(_editValue, Math.Min(min, max), Math.Max(min, max));
            changed = true;
            _editDirty = false;
        }
        else if (deactivated && _editId == fieldKey)
        {
            _editDirty = false;
        }

        var drawList = ImGui.GetWindowDrawList();
        var hovered = ImGui.IsMouseHoveringRect(topLeft, bottomRight);
        var outline = active ? s.Primary : hovered ? s.OnSurface : s.Outline;
        drawList.AddRect(topLeft, bottomRight, M3.U32(outline), M3.ShapeExtraSmall, ImDrawFlags.None, (active ? 2f : 1f) * scale);

        if (unitWidth > 0f)
            drawList.AddText(new Vector2(textMaxX + 2f * scale, topLeft.Y + (height - ImGui.GetTextLineHeight()) * 0.5f),
                M3.U32(s.OnSurface, 0.7f), unit!);

        var top = topLeft.Y + (height - diameter) * 0.5f;
        var right = bottomRight.X - 4f * scale;
        var direction = 0;
        ImGui.PushButtonRepeat(true);
        if (Stepper("##less", FontAwesomeIcon.Minus, new Vector2(right - diameter * 2f - 2f * scale, top), diameter))
            direction = -1;
        if (Stepper("##more", FontAwesomeIcon.Plus, new Vector2(right - diameter, top), diameter))
            direction = 1;
        ImGui.PopButtonRepeat();

        ImGui.SetCursorScreenPos(topLeft);
        ImGui.Dummy(new Vector2(width, height));

        if (direction == 0)
            return changed && value != before;

        var baseValue = _editId == fieldKey && _editDirty ? _editValue : value;
        _editDirty = false;
        var stepped = (int)Math.Clamp((long)baseValue + (long)direction * step, int.MinValue, int.MaxValue);
        value = Math.Clamp(stepped, Math.Min(min, max), Math.Max(min, max));
        return value != before;
    }

    /// <summary>
    /// Settings row with the compact field: label and supporting text on the left, the field on the right. Same arguments as
    /// <c>M3Widgets.RowNumber</c> for integers. A "##id" suffix on the label is kept as the id and not shown.
    /// </summary>
    public static bool Row(string label, ref int value, int step, int min = int.MinValue, int max = int.MaxValue,
        string? unit = null, string? supporting = null, bool enabled = true)
    {
        var scale = M3.Scale;
        var split = label.IndexOf("##", StringComparison.Ordinal);
        var shown = split >= 0 ? label[..split] : label;
        var id = split >= 0 ? label[split..] : "##" + label;
        var fieldHeight = M3Widgets.NumberFieldHeight;
        var fieldWidth = MathF.Max(WidthFor(value.ToString()), WidthFor(max is > 0 and < int.MaxValue ? max.ToString() : "")) +
                         (string.IsNullOrEmpty(unit) ? 0f : ImGui.CalcTextSize(unit).X + 4f * scale);
        var start = ImGui.GetCursorScreenPos();
        var avail = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var gap = M3.Space2;

        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + MathF.Max(40f * scale, avail - fieldWidth - gap));
        using (ImRaii.PushColor(ImGuiCol.Text, M3.TextU32(enabled ? M3.Scheme.OnSurface : M3.Scheme.OnSurfaceVariant)))
            ImGui.TextWrapped(shown);
        if (!string.IsNullOrWhiteSpace(supporting))
            M3Text.Draw(supporting, M3TextStyle.Muted, true);
        ImGui.PopTextWrapPos();

        var after = ImGui.GetCursorScreenPos();
        var textHeight = after.Y - start.Y;
        var rowHeight = MathF.Max(textHeight, fieldHeight);
        ImGui.SetCursorScreenPos(new Vector2(start.X + avail - fieldWidth, start.Y + (rowHeight - fieldHeight) * 0.5f));
        var changed = Draw(id, ref value, fieldWidth, step, min, max, unit, enabled);
        ImGui.SetCursorScreenPos(new Vector2(start.X, start.Y + rowHeight));
        ImGui.Dummy(new Vector2(avail, M3.Space1));
        return changed;
    }

    private static bool Stepper(string id, FontAwesomeIcon icon, Vector2 position, float diameter)
    {
        ImGui.SetCursorScreenPos(position);
        var clicked = ImGui.InvisibleButton(id, new Vector2(diameter, diameter));
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var s = M3.Scheme;
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        if (hovered || held)
            drawList.AddCircleFilled((min + max) * 0.5f, diameter * 0.5f, M3.U32(s.OnSurface, held ? M3.StatePressed : M3.StateHover), 32);

        M3Draw.IconCentered(drawList, icon, min, max, s.OnSurface, GlyphScale);
        return clicked;
    }
}
