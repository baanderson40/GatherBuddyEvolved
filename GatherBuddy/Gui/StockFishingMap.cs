using System;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Classes;

namespace GatherBuddy.Gui;

// Shows a fishing hole on the stock Fishing Log's own map pane by driving
// the stock Region list and Area tree, the way the three clicks do:
//   Region click  -> ListItemSelect on the Region list: the Area tree rebuilds and its first area opens.
//   Area header   -> tree event: that area's map opens.
//   Hole row      -> ListItemSelect on the tree: the hole is highlighted.
// Rows are found by data the stock tree itself stores, not by position: an Area header's second value is
// (place name id << 16 | map id), a hole's is (area place id << 16 | slot). Hole labels are read from the row's renderer,
// which exists only for rows on screen. Each stage is verified against the agent and the pane before the next one runs.
internal sealed unsafe class StockFishingMap
{
    private const uint RegionListNodeId = 10;
    private const uint AreaTreeNodeId = 13;
    private const long DeadlineMs = 5000;
    // Short on purpose: the stock log shows a map for every step (a region's first area, then the requested one), so
    // the fewer frames the steps take, the shorter the pane is hidden.
    private const long ActionIntervalMs = 80;

    private enum Stage { Idle, Mode, Region, Area, Hole }

    // The stock window's Fishing and Spearfishing buttons raise ButtonClick on parameter 100; it is a toggle, so it is
    // sent once, and only when the agent's mode is not the one the hole needs.
    private const int ModeButtonParam = 100;
    private const long ModeSettleMs = 80;

    private FishingSpot? _spot;
    private Stage _stage;
    private long _started;
    private long _lastAction;
    private int _attempts;

    public bool Busy => _stage != Stage.Idle;

    /// <summary>Increases each time a request finishes, so a snapshot can tell whether it is of the current map.</summary>
    public int Revision { get; private set; }

    /// <summary>True once the requested hole is verified on the pane. The pane stays hidden until then.</summary>
    public bool Showing { get; private set; }

    /// <summary>Why the pane has no map for the last request, for the layout to show. Null when there is nothing to say.</summary>
    public string? Notice { get; private set; }

    public void Request(FishingSpot spot)
    {
        _spot = spot;
        Notice = null;
        // The stock log passes through other maps on the way (the first area of the new region or mode). The pane is
        // hidden only for requests that change the mode, region or area; a hole in the area on show keeps it visible.
        var agent = AgentFishingNote.Instance();
        var area = (ushort)spot.Territory.Data.PlaceName.RowId;
        var needsChange = agent == null || agent->Mode != (spot.Spearfishing ? 1 : 0)
            || agent->SelectedRegionPlaceNameId != (ushort)spot.Territory.Data.PlaceNameRegion.RowId
            || agent->SelectedRegionIndex >= 19 || agent->Spots[agent->SelectedRegionIndex].PlaceNameId != area;
        Showing = Showing && !needsChange;
        _stage = Stage.Mode;
        _started = Environment.TickCount64;
        _lastAction = 0;
        _attempts = 0;
    }

    /// <summary>Restarts the request's deadline, for a request that is paused rather than slow.</summary>
    public void Touch()
        => _started = Environment.TickCount64;

    public void Cancel()
    {
        Showing = false;
        Finish();
    }

    // The request is over, and whatever is on the pane stays.
    private void Finish()
    {
        Revision++;
        _spot = null;
        _stage = Stage.Idle;
    }

    public void Tick(AtkUnitBase* addon)
    {
        if (_stage == Stage.Idle || _spot is not { } spot)
        {
            return;
        }

        var now = Environment.TickCount64;
        var agent = AgentFishingNote.Instance();
        if (agent == null || addon == null)
        {
            return;
        }

        if (now - _started > DeadlineMs)
        {
            if (_stage == Stage.Hole)
            {
                Finish();
            }
            else
            {
                Fail($"timed out in the {_stage} stage");
            }

            return;
        }

        var wantedMode = (byte)(spot.Spearfishing ? 1 : 0);

        var data = spot.Territory.Data;
        var region = (ushort)data.PlaceNameRegion.RowId;
        var area = (ushort)data.PlaceName.RowId;
        var act = now - _lastAction >= ActionIntervalMs;
        var tree = (AtkComponentTreeList*)addon->GetComponentByNodeId(AreaTreeNodeId);
        var regionList = (AtkComponentList*)addon->GetComponentByNodeId(RegionListNodeId);
        if (tree == null || regionList == null)
        {
            Fail("the Region list or Area tree was not found");
            return;
        }

        switch (_stage)
        {
            case Stage.Mode:
                if (agent->Mode == wantedMode)
                {
                    // Switching rebuilds the Region list and Area tree on the next update; give it a moment.
                    if (now - _lastAction >= ModeSettleMs)
                    {
                        _stage = Stage.Region;
                        _attempts = 0;
                        goto case Stage.Region;
                    }

                    break;
                }

                if (act)
                {
                    _lastAction = now;
                    const int param = ModeButtonParam;
                    var atkEvent = stackalloc AtkEvent[1];
                    *atkEvent = default;
                    atkEvent->Listener = (AtkEventListener*)addon;
                    atkEvent->Param = (uint)param;
                    ((AtkEventListener*)addon)->ReceiveEvent(AtkEventType.ButtonClick, param, atkEvent, null);
                }

                break;
            case Stage.Region:
                if (agent->SelectedRegionPlaceNameId == region)
                {
                    _stage = Stage.Area;
                    _attempts = 0;
                    goto case Stage.Area;
                }

                if (act)
                {
                    var index = -1;
                    for (var i = 0; i < agent->RegionCount && i < 19; i++)
                    {
                        if (agent->RegionPlaceNameIds[i] == region)
                        {
                            index = i;
                            break;
                        }
                    }

                    if (index < 0)
                    {
                        Fail($"region {region} is not in the stock Region list");
                        return;
                    }

                    _lastAction = now;
                    // A stock click raises ListItemClick, then ListItemSelect, on the list's event parameter 0. The row
                    // is the region's index. The first try sends those two events to the window; the second asks the
                    // list to dispatch its own.
                    if (_attempts++ % 2 == 0)
                    {
                        SendClick(addon, 0, index, null);
                    }
                    else
                    {
                        regionList->DispatchItemEvent(index, AtkEventType.ListItemClick);
                    }
                }

                break;
            case Stage.Area:
            {
                var header = FindHeader(tree, area);
                if (header < 0)
                {
                    // The tree is still being rebuilt for the new region.
                    break;
                }

                if (agent->Spots[agent->SelectedRegionIndex].PlaceNameId == area && PaneTitled(area))
                {
                    // The area's map is on the pane: show it. The hole is highlighted next if it can be found.
                    Showing = true;
                    _stage = Stage.Hole;
                    _attempts = 0;
                    goto case Stage.Hole;
                }

                if (act)
                {
                    _lastAction = now;
                    // Selecting the header may not raise the tree event a click does, so a second try dispatches it.
                    var item = tree->Items[header].Value;
                    if (_attempts++ % 2 == 0)
                    {
                        // The tree raises event 46 on parameter 1, with the header row as its data.
                        SendEvent(addon, (AtkEventType)46, 1, header, item);
                    }
                    else
                    {
                        tree->DispatchItemEvent(header, AtkEventType.ListItemClick);
                    }

                }

                break;
            }
            case Stage.Hole:
            {
                var header = FindHeader(tree, area);
                if (header < 0)
                {
                    break;
                }

                var row = FindHole(tree, header, spot.Name, out var slot, out var unlabeled);
                if (row < 0 && unlabeled < 0)
                {
                    // Every row has a label and none is the hole: it is undiscovered, so the area stays as it is.
                    Finish();
                    break;
                }

                if (row < 0)
                {
                    if (act && unlabeled >= 0)
                    {
                        // Rows off screen have no label yet: bring one into view and read again.
                        _lastAction = now;
                        tree->ScrollToItem((short)unlabeled);
                    }

                    break;
                }

                if (agent->SelectedSpotIndex == slot && PaneShows(spot.Name))
                {
                    Finish();
                    break;
                }

                if (act)
                {
                    _lastAction = now;
                    var holeItem = tree->Items[row].Value;
                    if (_attempts++ % 2 == 0)
                    {
                        SendClick(addon, 1, row, holeItem);
                    }
                    else
                    {
                        tree->SelectItem(row, true);
                    }

                }

                break;
            }
        }
    }

    // The click the stock list raises: ListItemClick then ListItemSelect, both with the row in the event data.
    private static void SendClick(AtkUnitBase* addon, int param, int row, AtkComponentTreeListItem* item)
    {
        SendEvent(addon, AtkEventType.ListItemClick, param, row, item);
        SendEvent(addon, AtkEventType.ListItemSelect, param, row, item);
    }

    private static void SendEvent(AtkUnitBase* addon, AtkEventType type, int param, int row, AtkComponentTreeListItem* item)
    {
        var atkEvent = stackalloc AtkEvent[1];
        var data = stackalloc AtkEventData[1];
        *atkEvent = default;
        *data = default;
        atkEvent->Listener = (AtkEventListener*)addon;
        atkEvent->Param = (uint)param;
        data->ListItemData.SelectedIndex = row;
        data->ListItemData.ListItem = item;
        ((AtkEventListener*)addon)->ReceiveEvent(type, param, atkEvent, data);
    }

    private void Fail(string reason, string? notice = null)
    {
        Notice = notice ?? "The map could not be shown for this location. Use Map to open the game map.";
        GatherBuddy.Log.Warning($"[Fishing stock map] {_spot?.Territory.Name} / {_spot?.Name}: {reason}");
        Cancel();
    }

    // The Area header for a place: depth 0 group whose second value carries the place name id in its high half.
    private static int FindHeader(AtkComponentTreeList* tree, ushort place)
    {
        for (var i = 0; i < tree->Items.Count; i++)
        {
            var item = tree->Items[i].Value;
            if (item != null && item->Depth == 0 && ((byte)item->Type & 2) != 0 && item->UIntValues.Count > 1
                && item->UIntValues[1] >> 16 == place)
            {
                return i;
            }
        }

        return -1;
    }

    // A hole row under the header, by its label. A row that is on screen has a renderer with the label; one that is not
    // is reported through <paramref name="unlabeled"/> so it can be scrolled into view.
    private static int FindHole(AtkComponentTreeList* tree, int header, string name, out int slot, out int unlabeled)
    {
        slot = -1;
        unlabeled = -1;
        for (var i = header + 1; i < tree->Items.Count; i++)
        {
            var item = tree->Items[i].Value;
            if (item == null || item->Depth == 0)
            {
                break;
            }

            if (item->IsHidden)
            {
                continue;
            }

            var label = LabelOf(item);
            if (label.Length == 0)
            {
                unlabeled = unlabeled < 0 ? i : unlabeled;
                continue;
            }

            var truncated = label.EndsWith("...", StringComparison.Ordinal);
            var matches = truncated
                ? name.StartsWith(label[..^3], StringComparison.OrdinalIgnoreCase)
                : string.Equals(label, name, StringComparison.OrdinalIgnoreCase);
            if (matches && item->UIntValues.Count > 1)
            {
                slot = (int)(item->UIntValues[1] & 0xFFFF);
                return i;
            }
        }

        return -1;
    }

    private static string LabelOf(AtkComponentTreeListItem* item)
    {
        if (item->Renderer == null)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        var images = 0;
        for (var node = item->Renderer->UldManager.RootNode; node != null; node = node->PrevSiblingNode)
        {
            WalkNode(node, text, ref images, 0);
        }

        var value = text.ToString();
        var end = value.IndexOf(" | ", StringComparison.Ordinal);
        return (end < 0 ? value : value[..end]).Trim();
    }

    // The pane's title is the area's place name; it follows the agent once the map has been rebuilt.
    private static bool PaneTitled(ushort area)
        => MapText().Contains("Locations Discovered", StringComparison.Ordinal);

    // The pane lists every hole of the area, so the selected hole is the one that follows the "Lv." line.
    private static bool PaneShows(string name)
        => MapText().Contains($"| {name} | Locations Discovered", StringComparison.OrdinalIgnoreCase);

    private const uint MapPaneNodeId = 15;

    // The visible text of the stock map pane: the area title, the selected hole and the discovered count.
    private static string MapText()
    {
        var addon = (AtkUnitBase*)Dalamud.GameGui.GetAddonByName("FishingNote").Address;
        if (addon == null || addon->RootNode == null)
        {
            return "no addon";
        }

        for (var pane = addon->RootNode->ChildNode; pane != null; pane = pane->PrevSiblingNode)
        {
            if (pane->NodeId == MapPaneNodeId)
            {
                var text = new StringBuilder();
                var markers = 0;
                Walk(pane, text, ref markers, 0);
                return $"pane visible={pane->IsVisible()} images={markers} text=[{text}]";
            }
        }

        return "no map pane";
    }

    private static void Walk(AtkResNode* node, StringBuilder text, ref int images, int depth)
    {
        if (depth > 4)
        {
            return;
        }

        for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
        {
            WalkNode(child, text, ref images, depth);
        }
    }

    private static void WalkNode(AtkResNode* node, StringBuilder text, ref int images, int depth)
    {
        if (!node->IsVisible())
        {
            return;
        }

        switch (node->Type)
        {
            case NodeType.Text:
                var value = ((AtkTextNode*)node)->NodeText.ToString();
                if (value.Length > 0)
                {
                    text.Append(value.Replace('\n', ' ')).Append(" | ");
                }

                break;
            case NodeType.Image:
                images++;
                break;
            default:
                if ((int)node->Type >= 1000 && ((AtkComponentNode*)node)->Component != null)
                {
                    var root = ((AtkComponentNode*)node)->Component->UldManager.RootNode;
                    if (root != null)
                    {
                        WalkNode(root, text, ref images, depth + 1);
                        for (var sibling = root->PrevSiblingNode; sibling != null; sibling = sibling->PrevSiblingNode)
                        {
                            WalkNode(sibling, text, ref images, depth + 1);
                        }
                    }
                }
                else
                {
                    Walk(node, text, ref images, depth + 1);
                }

                break;
        }
    }
}
