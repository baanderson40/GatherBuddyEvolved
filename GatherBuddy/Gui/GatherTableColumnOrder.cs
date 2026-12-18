using Dalamud.Bindings.ImGui;
using System;
using System.Collections.Generic;

namespace GatherBuddy.Gui;

/// <summary>
/// Keeps one saved column order for every Gather table. ImGui only remembers the order per table id, and these tables
/// come and go with zones, so the order is applied and read back by column name.
/// </summary>
internal static unsafe class GatherTableColumnOrder
{
    private static readonly HashSet<string> Movable = ["Have", "Ret", "Need", "%", "Uptime", "Location"];
    private static readonly Dictionary<string, string[]> LastSeen = new(StringComparer.Ordinal);

    public static bool IsMovable(string name)
        => Movable.Contains(name);

    private static string[] CurrentOrder(ImGuiTablePtr table, List<string> names)
    {
        var order = new List<string>(names.Count);
        for (var slot = 0; slot < names.Count; slot++)
        {
            var name = names[table.DisplayOrderToIndex.Data[slot]];
            if (Movable.Contains(name))
                order.Add(name);
        }

        return [.. order];
    }

    private static bool Same(string[] a, string[] b)
        => a.AsSpan().SequenceEqual(b);

    private static string[] Wanted(List<string> names)
    {
        var saved = GatherBuddy.Config.GatherTableColumnOrder;
        var present = new List<string>();
        foreach (var name in names)
        {
            if (Movable.Contains(name))
                present.Add(name);
        }

        present.Sort((x, y) =>
        {
            var ix = saved.IndexOf(x);
            var iy = saved.IndexOf(y);
            return (ix < 0 ? int.MaxValue : ix).CompareTo(iy < 0 ? int.MaxValue : iy);
        });
        return [.. present];
    }

    /// <summary>Call after the columns are set up and before the header row.</summary>
    public static void Apply(string tableId, List<string> names)
    {
        var table = ImGuiP.GetCurrentTable();
        var wanted = Wanted(names);
        if (LastSeen.TryGetValue(tableId, out var last) && !Same(last, CurrentOrder(table, names)))
            return; // the user is moving a column in this table; Detect saves it after the header row

        if (LastSeen.TryGetValue(tableId, out last) && Same(last, wanted))
            return;

        var slots = new List<int>();
        for (var slot = 0; slot < names.Count; slot++)
        {
            if (Movable.Contains(names[table.DisplayOrderToIndex.Data[slot]]))
                slots.Add(slot);
        }

        for (var i = 0; i < slots.Count; i++)
        {
            var index = names.IndexOf(wanted[i]);
            table.Columns.Data[index].DisplayOrder = (sbyte)slots[i];
            table.DisplayOrderToIndex.Data[slots[i]] = (sbyte)index;
        }

        LastSeen[tableId] = wanted;
    }

    /// <summary>Call after the header row, once ImGui has applied any column drag.</summary>
    public static void Detect(string tableId, List<string> names)
    {
        var table = ImGuiP.GetCurrentTable();
        var current = CurrentOrder(table, names);
        if (LastSeen.TryGetValue(tableId, out var last) && Same(last, current))
            return;

        LastSeen[tableId] = current;
        Save(current);
    }

    private static void Save(string[] current)
    {
        var old = GatherBuddy.Config.GatherTableColumnOrder;
        var merged = new List<string>(old);
        foreach (var name in current)
        {
            if (!merged.Contains(name))
                merged.Add(name);
        }

        // Columns that are hidden right now keep their slot; the shown ones fill the rest in the new order.
        var next = 0;
        for (var i = 0; i < merged.Count; i++)
        {
            if (Array.IndexOf(current, merged[i]) >= 0)
                merged[i] = current[next++];
        }

        GatherBuddy.Config.GatherTableColumnOrder = merged;
        GatherBuddy.Config.Save();
    }
}
