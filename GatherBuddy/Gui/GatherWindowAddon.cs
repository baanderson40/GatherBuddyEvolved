using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Keys;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.Classes;
using GatherBuddy.Crafting;
using GatherBuddy.GatherHelper;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using GatherBuddy.Utility;
using Math = System.Math;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.ContextMenu;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using NativeContextMenu = KamiToolKit.UI.ContextMenu.ContextMenu;

namespace GatherBuddy.Gui;

/// <summary>
/// The Gather Window as a native window: the items of the enabled presets, of the alarms that are on and of what Auto-Gather
/// is gathering, each with its countdown and progress. It is independent of Navigation, so it stays up while other pages
/// open and close, and Auto-Gather keeps running either way. A click gathers an item; a right click opens a menu.
/// </summary>
internal sealed class GatherWindowAddon : NativeAddon
{
    private const float RowHeight = 28;
    private static readonly Vector4 TextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    private static readonly Vector4 FaintColor = new(0.62f, 0.6f, 0.54f, 1f);
    private static readonly Vector4 AvailableColor = new(0.55f, 0.9f, 0.45f, 1f);
    private static readonly Vector4 UpcomingColor = new(0.55f, 0.78f, 1f, 1f);
    private static readonly Vector4 Outline = new(0, 0, 0, 1);

    private readonly GatherWindowManager _presets;
    private readonly List<Entry> _data = [];
    private ListNode<Entry, Row>? _list;
    private TextNode? _status;
    private TextButtonNode? _toggle;
    private NativeContextMenu? _menu;
    private long _nextRefresh;
    private bool _closingForUnload;

    [SetsRequiredMembers]
    public GatherWindowAddon(GatherWindowManager presets)
    {
        _presets = presets;
        InternalName = "GBEGatherWindow";
        Title = "Gather Window";
        Subtitle = string.Empty;
        CreateWindowNode = static () =>
        {
            var window = new WindowNode { NodeId = 2 };
            window.TitleNode.AddTextFlags(TextFlags.Emboss);
            return window;
        };
        Size = new Vector2(340, 300);
        DisableClamping = false;
        RememberClosePosition = true;
    }

    internal unsafe bool HasNativeInstance => InternalAddon != null;

    internal void CloseForUnload()
    {
        _closingForUnload = true;
        if (HasNativeInstance)
        {
            Close();
        }
    }

    internal sealed record Entry(IGatherable Item, ILocation? Location, TimeInterval Uptime, uint Quantity, bool Satisfied, int Have);

    // ---- What the window shows ----

    // The items of the enabled presets and alarms, plus what Auto-Gather wants, once each, with the filters of the settings.
    // True if the window should be up: there is something to show, and the settings do not hide it now.
    internal bool Refresh()
    {
        _data.Clear();
        var quantities = new Dictionary<IGatherable, long>();
        if (GatherBuddy.GatherListsManager is { } lists)
        {
            foreach (var (item, quantity) in lists.ActiveItems)
            {
                quantities.TryGetValue(item, out var total);
                quantities[item] = total + quantity;
            }
        }

        foreach (var item in _presets.ActiveItems)
        {
            quantities.TryAdd(item, 0);
        }

        var config = GatherBuddy.Config;
        var now = GatherBuddy.Time.ServerTime;
        var visible = new List<Entry>();
        var anyAvailable = false;
        foreach (var (item, quantity) in quantities)
        {
            var (location, time) = GatherBuddy.UptimeManager.BestLocation(item);
            var progress = GatherBuddy.GatherListsManager?.GetInventoryDemandProgress(item);
            var have = progress?.PlayerInventory ?? item.GetTotalCount(true);
            var satisfied = progress?.IsSatisfied ?? (quantity > 0 && have >= quantity);
            _data.Add(new Entry(item, location, time, (uint)quantity, satisfied, have));
            anyAvailable |= time.Start <= now;
            if (config.ShowGatherWindowOnlyAvailable && time.Start > now || satisfied && config.HideGatherWindowCompletedItems)
            {
                continue;
            }

            visible.Add(new Entry(item, location, time, (uint)quantity, satisfied, have));
        }

        if (config.SortGatherWindowByUptime)
        {
            visible.StableSort(static (x, y) => x.Uptime.Compare(y.Uptime));
        }

        _data.Clear();
        _data.AddRange(visible);
        var holdKeyHides = config.OnlyShowGatherWindowHoldingKey && config.GatherWindowHoldKey != VirtualKey.NO_KEY
            && !Dalamud.Keys[config.GatherWindowHoldKey];
        var dutyHides = config.HideGatherWindowInDuty && Functions.BoundByDuty();
        var nothing = quantities.Count == 0 || config.ShowGatherWindowOnlyAvailable && !anyAvailable;
        return !holdKeyHides && !dutyHides && !nothing && Dalamud.ClientState.IsLoggedIn;
    }

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        var origin = ContentStartPosition;
        var content = ContentSize;

        _toggle = new TextButtonNode
        {
            TextFlags = TextFlags.Emboss, FontSize = 14, Position = new Vector2(origin.X, origin.Y), Size = new Vector2(112, 26),
            String = "Start Auto-Gather", OnClick = () => GatherBuddy.VulcanGatherPanel?.ToggleAutoGather(),
        };
        AddNode(_toggle);
        var options = new CircleButtonNode { Position = new Vector2(origin.X + content.X - 28, origin.Y), Size = new Vector2(26, 26), Icon = CircleButtonIcon.GearCog };
        options.TextTooltip = "Window options";
        options.OnClick = () => OpenOptionsMenu(options);
        AddNode(options);
        _status = new TextNode
        {
            Position = new Vector2(origin.X + 120, origin.Y), Size = new Vector2(Math.Max(0, content.X - 156), 26), FontType = FontType.Axis,
            FontSize = 14, AlignmentType = AlignmentType.Left, TextColor = TextColor, TextOutlineColor = Outline,
            TextFlags = TextFlags.Emboss | TextFlags.Ellipsis,
        };
        AddNode(_status);

        var listY = origin.Y + 32;
        _list = new ListNode<Entry, Row>
        {
            Position = new Vector2(origin.X, listY), Size = new Vector2(content.X, origin.Y + content.Y - listY),
            PlaceholderString = "Nothing to gather.", EnableSelection = false, AutoResetScroll = false, NodeReferenceData = this,
        };
        _list.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_list);
        RebuildRows();
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || _list == null)
        {
            return;
        }

        UpdateStatus();
        var now = Environment.TickCount64;
        if (now < _nextRefresh)
        {
            return;
        }

        _nextRefresh = now + 500;
        RebuildRows();
    }

    protected override unsafe void OnHide(AtkUnitBase* addon)
        => CloseMenu(addon);

    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        CloseMenu(addon);
        _menu?.Dispose();
        _menu = null;
        _list = null;
        _status = null;
        _toggle = null;
    }

    private void RebuildRows()
    {
        if (_list == null)
        {
            return;
        }

        var entries = new List<Entry>(_data);
        if (!_list.Options.SequenceEqual(entries))
        {
            _list.Options = entries;
        }
        else
        {
            _list.Update();
        }
    }

    private void UpdateStatus()
    {
        var auto = GatherBuddy.AutoGather;
        if (auto == null)
        {
            _status!.String = "Auto-Gather is not available.";
            _toggle!.IsEnabled = false;
            return;
        }

        var running = auto.Enabled;
        _toggle!.String = running ? "Pause" : "Start Auto-Gather";
        _toggle.IsEnabled = !CraftingGatherBridge.LocksGatherWindowActions;
        var current = auto.CurrentGatherItem;
        _status!.String = running && current != null ? $"{auto.AutoStatus} ({current.Name[GatherBuddy.Language]})" : auto.AutoStatus;
        _status.TextColor = running ? AvailableColor : FaintColor;
    }

    // ---- Clicks ----

    private static void GatherItem(IGatherable item)
    {
        var exec = GatherBuddy.PluginExecutor;
        if (exec == null || CraftingGatherBridge.LocksGatherWindowActions)
        {
            return;
        }

        if (exec.LastItem != item)
        {
            exec.GatherItem(item);
        }
        else if (item is Gatherable)
        {
            exec.GatherItemByName("next");
        }
        else
        {
            exec.GatherFishByName("next");
        }
    }

    // The enabled Auto-Gather list the item is in, found again each time.
    private static (AutoGather.Lists.AutoGatherList List, int Index)? FindList(IGatherable item)
    {
        if (GatherBuddy.GatherListsManager is not { } lists)
        {
            return null;
        }

        foreach (var list in lists.Lists.Where(list => list.Enabled))
        {
            var index = list.Items.ToList().IndexOf(item);
            if (index >= 0)
            {
                return (list, index);
            }
        }

        return null;
    }

    private void DisableInList(Entry entry)
    {
        if (CraftingGatherBridge.LocksGatherWindowActions || entry.Quantity == 0 || FindList(entry.Item) is not { } found)
        {
            return;
        }

        GatherBuddy.GatherListsManager?.ChangeEnabled(found.List, entry.Item, false);
    }

    // Takes the item out of the list it is gathered from, or else out of the enabled preset that shows it.
    private void RemoveEverywhere(Entry entry)
    {
        if (CraftingGatherBridge.LocksGatherWindowActions)
        {
            return;
        }

        if (entry.Quantity > 0)
        {
            if (FindList(entry.Item) is { } found)
            {
                GatherBuddy.GatherListsManager?.RemoveItem(found.List, found.Index);
            }

            return;
        }

        foreach (var preset in _presets.Presets.Where(preset => preset.Enabled))
        {
            var index = preset.Items.IndexOf(entry.Item);
            if (index >= 0)
            {
                _presets.RemoveItem(preset, index);
                return;
            }
        }
    }

    private void OnRowClick(Entry entry, bool right, CircleButtonNode? anchor)
    {
        if (CraftingGatherBridge.LocksGatherWindowActions)
        {
            return;
        }

        if (!right)
        {
            GatherItem(entry.Item);
        }
        else if (Dalamud.Keys[VirtualKey.MENU])
        {
            DisableInList(entry);
        }
        else if (Functions.CheckModifier(GatherBuddy.Config.GatherWindowDeleteModifier, false))
        {
            RemoveEverywhere(entry);
        }
        else if (anchor != null)
        {
            OpenRowMenu(entry, anchor);
        }
    }

    private unsafe void OpenContextMenu(NodeBase source, params ContextMenuItem[] items)
    {
        if (!IsOpen || _closingForUnload || AgentContext.Instance() == null || items.Length == 0)
        {
            return;
        }

        var menu = _menu ??= new NativeContextMenu();
        menu.Clear();
        menu.AddItem(items[0], items[1..]);
        menu.Open(source);
    }

    private static ContextMenuItem MenuItem(string name, Action action, bool enabled = true)
        => new() { Name = name, IsEnabled = enabled, OnClick = action };

    private unsafe void CloseMenu(AtkUnitBase* addon)
    {
        var agent = AgentContext.Instance();
        if (_menu != null && agent != null && agent->OwnerAddon == addon->Id)
        {
            agent->Hide();
            _menu.Close();
        }
    }

    private void OpenRowMenu(Entry entry, NodeBase source)
    {
        var locked = CraftingGatherBridge.LocksGatherWindowActions;
        var inList = entry.Quantity > 0 && FindList(entry.Item) != null;
        var inPreset = entry.Quantity == 0 && _presets.Presets.Any(preset => preset.Enabled && preset.Items.Contains(entry.Item));
        OpenContextMenu(source,
            MenuItem("Gather", () => GatherItem(entry.Item), !locked),
            MenuItem("Disable in its Auto-Gather list", () => DisableInList(entry), !locked && inList),
            MenuItem(inList ? "Remove from its Auto-Gather list" : "Remove from its preset", () => RemoveEverywhere(entry), !locked && (inList || inPreset)));
    }

    private void OpenOptionsMenu(NodeBase source)
    {
        var config = GatherBuddy.Config;

        void Toggle(Func<bool> get, Action<bool> set)
        {
            set(!get());
            config.Save();
            _nextRefresh = 0;
        }

        string State(string label, bool on) => $"{label}: {(on ? "on" : "off")}";
        OpenContextMenu(source,
            MenuItem(State("Only show available", config.ShowGatherWindowOnlyAvailable), () => Toggle(() => config.ShowGatherWindowOnlyAvailable, v => config.ShowGatherWindowOnlyAvailable = v)),
            MenuItem(State("Hide completed", config.HideGatherWindowCompletedItems), () => Toggle(() => config.HideGatherWindowCompletedItems, v => config.HideGatherWindowCompletedItems = v)),
            MenuItem(State("Sort by uptime", config.SortGatherWindowByUptime), () => Toggle(() => config.SortGatherWindowByUptime, v => config.SortGatherWindowByUptime = v)),
            MenuItem(State("Show timers", config.ShowGatherWindowTimers), () => Toggle(() => config.ShowGatherWindowTimers, v => config.ShowGatherWindowTimers = v)),
            MenuItem("Hide this window", () =>
            {
                config.ShowGatherWindow = false;
                config.Save();
            }));
    }

    // ---- Rows ----

    private sealed class Row : ListItemNode<Entry>, IListItemNode
    {
        public static float ItemHeight => RowHeight;
        private readonly IconImageNode _icon;
        private readonly TextNode _name;
        private readonly TextNode _timer;
        private readonly TextNode _progress;
        private readonly CircleButtonNode _anchor;

        public Row()
        {
            _icon = new IconImageNode { Position = new Vector2(4, 2), Size = new Vector2(24, 24) };
            _icon.AttachNode(this);
            _name = Text(new Vector2(34, 4), new Vector2(120, 20), AlignmentType.Left);
            _name.AttachNode(this);
            _progress = Text(new Vector2(0, 4), new Vector2(70, 20), AlignmentType.Right);
            _progress.AttachNode(this);
            _timer = Text(new Vector2(0, 4), new Vector2(70, 20), AlignmentType.Right);
            _timer.AttachNode(this);
            // The context menu opens from a node of this window; this one is hidden, only there to hang it from.
            _anchor = new CircleButtonNode { Size = new Vector2(4, 4), Icon = CircleButtonIcon.GearCog, IsVisible = false };
            _anchor.AttachNode(this);
            OnMouseDown(this, right =>
            {
                if (ItemData is { } entry && Window is { } window)
                {
                    window.OnRowClick(entry, right, _anchor);
                }
            });
        }

        // The window that holds the list, so a row can call back.
        private GatherWindowAddon? Window => ReferenceData as GatherWindowAddon;

        protected override void SetNodeData(Entry entry)
        {
            var now = GatherBuddy.Time.ServerTime;
            _icon.IconId = entry.Item.ItemData.Icon;
            var name = entry.Item.Name[GatherBuddy.Language].ToString();
            _name.String = name;
            _name.TextColor = entry.Satisfied ? FaintColor
                : entry.Uptime == TimeInterval.Always ? TextColor
                : entry.Uptime.Start > now ? UpcomingColor : AvailableColor;
            _progress.String = entry.Quantity > 0 ? $"{entry.Have}/{entry.Quantity}" : string.Empty;
            _progress.TextColor = entry.Satisfied ? AvailableColor : FaintColor;
            _timer.String = Countdown(entry.Uptime, now) ?? string.Empty;
            _timer.TextColor = _name.TextColor;
            TextTooltip = Tooltip(entry);
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _timer.Position = new Vector2(Math.Max(0, Width - 78), 4);
            _progress.Position = new Vector2(Math.Max(0, Width - 150), 4);
            _name.Size = new Vector2(Math.Max(0, Width - 190), 20);
        }

        private static string? Countdown(TimeInterval time, TimeStamp now)
        {
            if (!GatherBuddy.Config.ShowGatherWindowTimers || time == TimeInterval.Always)
            {
                return null;
            }

            var countdown = TimeInterval.DurationString(time.Start <= now ? time.End : time.Start, now, false);
            const string minuteSuffix = " Minutes";
            return countdown.EndsWith(minuteSuffix, StringComparison.Ordinal) ? countdown[..^minuteSuffix.Length] : countdown;
        }

        private static string Tooltip(Entry entry)
        {
            var location = entry.Location;
            var lines = new List<string>
            {
                entry.Item.Name[GatherBuddy.Language].ToString(),
                location == null ? "Unknown location" : $"{location.Name}\n{location.Territory.Name}\n{location.ClosestAetheryte?.Name ?? "No aetheryte"}",
            };
            if (entry.Uptime.Equals(TimeInterval.Always))
            {
                lines.Add("Always up");
            }
            else
            {
                var now = GatherBuddy.Time.ServerTime;
                lines.Add(TimeInterval.DurationString(entry.Uptime.Start > now ? entry.Uptime.Start : entry.Uptime.End, now, false));
            }

            return string.Join("\n", lines);
        }

        private static TextNode Text(Vector2 position, Vector2 size, AlignmentType alignment)
            => new()
            {
                Position = position, Size = size, FontType = FontType.Axis, FontSize = 14, AlignmentType = alignment,
                TextColor = TextColor, TextOutlineColor = Outline, TextFlags = TextFlags.Emboss | TextFlags.Ellipsis,
            };
    }

    // A mouse press on a row, told apart as a right click or not.
    private static unsafe void OnMouseDown(NodeBase node, Action<bool> onDown)
        => node.AddEvent(AtkEventType.MouseDown,
            (AtkEventListener* _, AtkEventType _, int _, AtkEvent* _, AtkEventData* data)
                => onDown(data != null && data->MouseData.ButtonId == 1));
}
