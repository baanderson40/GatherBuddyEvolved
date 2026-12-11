using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using RebornMaterial;
using ImRaii = Dalamud.Interface.Utility.Raii.ImRaii;

namespace GatherBuddy.Gui;

internal static class PriorityListUi
{
    internal static bool Draw<T>(string id, IList<T> priority, Func<T, string> labelFor, Func<T, bool>? isVisible = null)
    {
        var rows = Enumerable.Range(0, priority.Count)
            .Where(index => isVisible == null || isVisible(priority[index]))
            .Select(index => (Index: index, Label: labelFor(priority[index])))
            .ToArray();
        if (rows.Length == 0) return false;

        var diameter = ImGui.GetTextLineHeight() + 2f * M3.Scale;
        var gap = 2f * M3.Scale;
        var labelWidth = rows.Max(row => ImGui.CalcTextSize(row.Label).X) + 6f * M3.Scale;
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(0, M3.Scale));
        using var table = ImRaii.Table(id, 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoPadOuterX);
        if (!table) return false;

        ImGui.TableSetupColumn("##source", ImGuiTableColumnFlags.WidthFixed, labelWidth);
        ImGui.TableSetupColumn("##move", ImGuiTableColumnFlags.WidthFixed, 2 * diameter + gap);
        var moveFrom = -1;
        var moveTo = -1;
        for (var row = 0; row < rows.Length; row++)
        {
            var (index, label) = rows[row];
            using var rowId = ImRaii.PushId(index);
            ImGui.TableNextRow(ImGuiTableRowFlags.None, diameter);
            ImGui.TableSetColumnIndex(0);
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (diameter - ImGui.GetTextLineHeight()) * 0.5f);
            ImGui.TextUnformatted(label);

            ImGui.TableSetColumnIndex(1);
            if (M3Widgets.IconButton("##up", FontAwesomeIcon.ChevronUp, $"Move {label} up",
                    diameter: diameter, enabled: row > 0))
            {
                moveFrom = index;
                moveTo = rows[row - 1].Index;
            }
            ImGui.SameLine(0, gap);
            if (M3Widgets.IconButton("##down", FontAwesomeIcon.ChevronDown, $"Move {label} down",
                    diameter: diameter, enabled: row + 1 < rows.Length))
            {
                moveFrom = index;
                moveTo = rows[row + 1].Index;
            }
        }

        if (moveFrom < 0) return false;
        (priority[moveFrom], priority[moveTo]) = (priority[moveTo], priority[moveFrom]);
        return true;
    }
}
