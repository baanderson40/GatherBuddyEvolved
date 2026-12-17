using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using Lumina.Text.ReadOnly;

namespace GatherBuddy.Gui;

/// <summary>Adds the items of a TeamCraft list, as text from the clipboard, to an auto-gather list. Used by every UI.</summary>
internal static class TeamCraftImport
{
    /// <summary>The number of items added. Throws if the text can't be read.</summary>
    internal static int Import(AutoGatherList list, string clipboardText)
    {
        var matches = Regex.Matches(clipboardText, @"\b(\d+)x\s(.+)\b");
        Dictionary<ReadOnlySeString, uint>? diademItems = null;
        Lumina.Excel.ExcelSheet<Lumina.Excel.Sheets.Item>? itemSheet = null;
        Dictionary<string, IGatherable> normalItems = [with(GatherBuddy.GameData.Gatherables.Count + GatherBuddy.GameData.Fishes.Count)];
        foreach (var gatherableItem in GatherBuddy.GameData.Gatherables.Values)
        {
            normalItems[gatherableItem.Name[GatherBuddy.Language]] = gatherableItem;
        }

        foreach (var fishItem in GatherBuddy.GameData.Fishes.Values)
        {
            normalItems[fishItem.Name[GatherBuddy.Language]] = fishItem;
        }

        var added = 0;
        foreach (Match match in matches)
        {
            var quantity = uint.Parse(match.Groups[1].Value);
            var itemName = match.Groups[2].Value;

            if (normalItems.TryGetValue(itemName, out var item))
            {
                if (item.Locations.Count == 0)
                {
                    continue;
                }
            }
            else
            {
                itemSheet ??= Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Item>(GatherBuddy.Language);
                if (diademItems == null)
                {
                    diademItems = new Dictionary<ReadOnlySeString, uint>(Diadem.ApprovedToRawItemIds.Count);
                    foreach (var (approvedId, rawItemId) in Diadem.ApprovedToRawItemIds)
                    {
                        diademItems[itemSheet.GetRow(approvedId).Name] = rawItemId;
                    }
                }

                if (!diademItems.TryGetValue(itemName, out var rawId))
                {
                    continue;
                }

                if (GatherBuddy.GameData.Gatherables.TryGetValue(rawId, out var gatherable))
                {
                    item = gatherable;
                }
                else if (GatherBuddy.GameData.Fishes.TryGetValue(rawId, out var fish))
                {
                    item = fish;
                }
                else
                {
                    continue;
                }
            }

            item = GatherableSources.Canonical(item);
            if (!list.Add(item, quantity))
            {
                list.SetQuantity(item, quantity + list.Quantities[item]);
            }

            ++added;
        }

        GatherBuddy.GatherListsManager?.Save();
        if (list.Enabled)
        {
            GatherBuddy.GatherListsManager?.SetActiveItems();
        }

        if (added > 0)
        {
            GatherBuddy.VulcanGatherPanel?.InvalidateCache();
        }

        return added;
    }
}
