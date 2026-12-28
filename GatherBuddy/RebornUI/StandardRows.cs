using Dalamud.Bindings.ImGui;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace GatherBuddy.RebornUI;

/// <summary>
/// Settings rows whose controls share one width (numbers, sliders, dropdowns, text), so the right-hand column lines up
/// across both windows. A control only grows past the standard width when its content needs it.
/// </summary>
internal static class StandardRows
{
    /// <summary>The shared control width, kept inside the row so narrow windows still fit it.</summary>
    public static float Width
        => MathF.Min(175f * M3.Scale, M3SettingRow.MaxControlWidth());

    private static (string Display, string Id) Split(string label)
    {
        var split = label.IndexOf("##", StringComparison.Ordinal);
        return split >= 0 ? (label[..split], label[split..]) : (label, "##" + label);
    }

    private static float Fit(float needed)
        => MathF.Min(MathF.Max(Width, needed), MathF.Max(Width, M3SettingRow.MaxControlWidth() * 0.6f));

    // --- numbers -------------------------------------------------------------------------------------------------

    public static bool RowNumber(string label, ref int value, int step = 1, int min = int.MinValue, int max = int.MaxValue,
        string? unit = null, string? supporting = null, bool enabled = true)
        => CompactNumberField.Row(label, ref value, step, min, max, unit, supporting, enabled);

    public static bool RowNumber(string label, ref float value, float step = 0f, float min = float.MinValue, float max = float.MaxValue,
        string format = "%.2f", string? unit = null, string? supporting = null, bool enabled = true)
        => CompactNumberField.Row(label, ref value, step, min, max, format, unit, supporting, enabled);

    // --- sliders -------------------------------------------------------------------------------------------------

    public static bool RowDragInt(string label, ref int value, int min, int max, string? supporting = null, bool logarithmic = false,
        bool enabled = true, int step = 0)
    {
        var (display, id) = Split(label);
        var (track, total) = SliderWidths(value.ToString(CultureInfo.InvariantCulture), min.ToString(CultureInfo.InvariantCulture),
            max.ToString(CultureInfo.InvariantCulture));
        var row = M3SettingRow.Begin(display, supporting, new Vector2(total, M3Widgets.ButtonHeight), disabled: !enabled);
        ImGui.SetCursorScreenPos(row.ControlPosition);
        var changed = M3Widgets.SliderInt(id + "_slider", ref value, min, max, value.ToString(CultureInfo.InvariantCulture), track, logarithmic, enabled, step);
        M3SettingRow.End(row);
        return changed;
    }

    public static bool RowDragFloat(string label, ref float value, float min, float max, string format, string? supporting = null,
        bool logarithmic = false, bool enabled = true, float step = 0f)
    {
        var (display, id) = Split(label);
        var (track, total) = SliderWidths(FormatValue(format, value), FormatValue(format, min), FormatValue(format, max));
        var row = M3SettingRow.Begin(display, supporting, new Vector2(total, M3Widgets.ButtonHeight), disabled: !enabled);
        ImGui.SetCursorScreenPos(row.ControlPosition);
        var changed = M3Widgets.Slider(id + "_slider", ref value, min, max, FormatValue(format, value), track, logarithmic, enabled, step);
        M3SettingRow.End(row);
        return changed;
    }

    // The standard width holds the track and the value readout together, so the readout stays inside the pane.
    private static (float Track, float Total) SliderWidths(params string[] samples)
    {
        var gutter = 0f;
        foreach (var sample in samples)
            gutter = MathF.Max(gutter, M3Widgets.SliderValueGutter(sample));

        var total = Width;
        var track = MathF.Max(40f * M3.Scale, total - gutter);
        return (track, track + gutter);
    }

    // printf-style "%.Nf" with optional trailing text and "%%".
    internal static string FormatValue(string format, float value)
    {
        var start = format.IndexOf('%');
        while (start >= 0 && start + 1 < format.Length && format[start + 1] == '%')
            start = format.IndexOf('%', start + 2);
        if (start < 0)
            return value.ToString(CultureInfo.InvariantCulture);

        var end = start + 1;
        while (end < format.Length && !char.IsLetter(format[end])) end++;
        var spec = format.Substring(start + 1, Math.Max(0, end - start - 1));
        var decimals = spec.StartsWith('.') && int.TryParse(spec.AsSpan(1), out var d) ? d : 2;
        var number = value.ToString("F" + decimals, CultureInfo.InvariantCulture);
        var suffix = end + 1 <= format.Length ? format[Math.Min(end + 1, format.Length)..] : string.Empty;
        return (format[..start] + number + suffix).Replace("%%", "%");
    }

    // --- dropdowns -----------------------------------------------------------------------------------------------

    private static float ComboNeeded(int count, Func<int, string> itemLabel)
    {
        var widest = 0f;
        var limit = Math.Min(count, 256);
        for (var i = 0; i < limit; i++)
            widest = MathF.Max(widest, M3Widgets.ComboWidthFor(itemLabel(i)));
        return widest;
    }

    public static bool RowCombo(string label, ref int index, int count, Func<int, string> itemLabel, string? supporting = null,
        bool search = false, bool enabled = true)
    {
        var (display, id) = Split(label);
        var width = Fit(ComboNeeded(count, itemLabel));
        var row = M3SettingRow.Begin(display, supporting, new Vector2(width, M3Widgets.ComboHeight), disabled: !enabled);
        ImGui.SetCursorScreenPos(row.ControlPosition);
        var changed = M3Widgets.Combo(id + "_combo", ref index, count, itemLabel, width, null, search, enabled);
        M3SettingRow.End(row);
        return changed;
    }

    /// <summary>
    /// Dropdown row with an error pill before the control while <paramref name="issue"/> is set (the selected item cannot be used);
    /// the dropdown stays usable so another item can be chosen. The pill's tooltip shows the issue.
    /// </summary>
    public static bool RowComboWithIssue(string label, ref int index, int count, Func<int, string> itemLabel, string? issue,
        string? supporting = null, string issueLabel = "Unavailable")
    {
        if (string.IsNullOrEmpty(issue))
            return RowCombo(label, ref index, count, itemLabel, supporting);

        var (display, id) = Split(label);
        var width = Fit(ComboNeeded(count, itemLabel));
        var pill = M3Widgets.PillSize(issueLabel, global::Dalamud.Interface.FontAwesomeIcon.ExclamationTriangle);
        var gap = M3.Space2;
        var height = MathF.Max(M3Widgets.ComboHeight, pill.Y);
        var row = M3SettingRow.Begin(display, supporting, new Vector2(pill.X + gap + width, height));
        var origin = row.ControlPosition;
        ImGui.SetCursorScreenPos(origin + new Vector2(0f, (height - pill.Y) * 0.5f));
        M3Widgets.Pill(id + "_issue", issueLabel, M3.Scheme.Error, global::Dalamud.Interface.FontAwesomeIcon.ExclamationTriangle, issue, false, true);
        ImGui.SetCursorScreenPos(origin + new Vector2(pill.X + gap, (height - M3Widgets.ComboHeight) * 0.5f));
        var changed = M3Widgets.Combo(id + "_combo", ref index, count, itemLabel, width, null, false, true);
        M3SettingRow.End(row);
        return changed;
    }

    public static bool RowCombo(string label, ref int index, IReadOnlyList<string> items, string? supporting = null, bool search = false,
        bool enabled = true)
    {
        var copy = items;
        return RowCombo(label, ref index, copy.Count, i => copy[i], supporting, search, enabled);
    }

    public static bool RowCombo<T>(string label, ref T value, string? supporting = null, Func<T, string>? itemLabel = null, bool search = false,
        bool enabled = true) where T : struct, Enum
    {
        var all = Enum.GetValues<T>();
        var index = Math.Max(0, Array.IndexOf(all, value));
        Func<int, string> labelOf = i => itemLabel != null ? itemLabel(all[i]) : M3Widgets.EnumLabel(all[i]);
        if (!RowCombo(label, ref index, all.Length, labelOf, supporting, search, enabled) || index < 0 || index >= all.Length)
            return false;

        value = all[index];
        return true;
    }

    // --- hotkeys -------------------------------------------------------------------------------------------------

    public static bool RowHotkey(string label, ref M3Hotkey hotkey, string? supporting = null, bool modifiers = true, bool enabled = true,
        bool modifierKeys = false)
    {
        var (display, id) = Split(label);
        var width = Width;
        var row = M3SettingRow.Begin(display, supporting, new Vector2(width, M3Widgets.HotkeyFieldHeight), disabled: !enabled);
        ImGui.SetCursorScreenPos(row.ControlPosition);
        var changed = M3Widgets.HotkeyField(id + "_hotkey", ref hotkey, width, modifiers, enabled, modifierKeys: modifierKeys);
        M3SettingRow.End(row);
        return changed;
    }

    // --- text ----------------------------------------------------------------------------------------------------

    public static bool RowText(string label, ref string text, string? hint = null, string? supporting = null, int maxLength = 256,
        bool enabled = true, bool password = false)
    {
        var (display, id) = Split(label);
        var width = Width;
        var row = M3SettingRow.Begin(display, supporting, new Vector2(width, M3TextField.Height), disabled: !enabled);
        ImGui.SetCursorScreenPos(row.ControlPosition);
        var changed = M3TextField.Draw(id + "_text", hint ?? string.Empty, ref text, width, maxLength, password, M3TextFieldStyle.Filled, enabled);
        M3SettingRow.End(row);
        return changed;
    }
}
