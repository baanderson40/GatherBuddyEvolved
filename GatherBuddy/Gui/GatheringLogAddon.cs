using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Classes;
using GatherBuddy.Enums;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Primitives;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Parts;
using KamiToolKit.UI.Nodes.Simplified;
using Lumina.Text.ReadOnly;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maps = GatherBuddy.Utility.Maps;
using NodeType = GatherBuddy.Enums.NodeType;

namespace GatherBuddy.Gui;

internal sealed class GatheringLogAddon : NativeAddon
{
    private const uint LocationFontSize = 14;
    private const float SearchInputInset = 4;
    private const float SearchInputWidth = 152;
    private static readonly GatheringType[] Categories =
        [GatheringType.Mining, GatheringType.Quarrying, GatheringType.Logging, GatheringType.Harvesting];
    private static readonly NodeType?[] NodeTypes = [null, NodeType.Regular, NodeType.Unspoiled, NodeType.Ephemeral, NodeType.Legendary, NodeType.Clouded];
    private static readonly Vector4 HeadingColor = new(160 / 255f, 160 / 255f, 160 / 255f, 1f);
    private static readonly Vector4 LevelColor = new(157 / 255f, 131 / 255f, 91 / 255f, 1f);
    private static readonly Vector4 JournalTextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    // The pinned tree control has no public API for its collapsed regions or logical scroll row.
    private static readonly FieldInfo? CollapsedRegionsField = typeof(NestableTreeListNode<LocationRow, LocationNode>)
        .GetField("<CollapsedEntries>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LocationScrollRowField = typeof(NestableTreeListNode<LocationRow, LocationNode>)
        .GetField("scrollPosition", BindingFlags.Instance | BindingFlags.NonPublic);

    private List<Entry> _entries = [];
    private List<Entry> _results = [];
    private ListNode<LevelBand, LevelBandNode>? _levelList;
    private ListNode<Entry, EntryNode>? _itemList;
    private NestableTreeListNode<LocationRow, LocationNode>? _locationList;
    private TextNode? _itemDetails;
    private TextButtonNode? _aetheryteButton;
    private Entry? _selected;
    private GatheringNode? _selectedLocation;
    private Aetheryte? _displayedAetheryte;
    private string _search = string.Empty;
    private GatheringType? _category = GatheringType.Mining;
    private int _levelBand;
    private NodeType? _nodeType;
    private int _expansion = -1;
    private bool _sortByUptime;
    private bool _sortDescending;
    private bool _closingForUnload;
    private bool _reopeningAfterHide;
    private ViewState? _hiddenView;
    private Vector2? _pendingRestorePosition;
    private long _nextRefresh;

    [SetsRequiredMembers]
    public GatheringLogAddon()
    {
        InternalName = "GBEGatheringLog";
        Title = "Gathering Log Evolved";
        Subtitle = GatherBuddy.DisplayName;
        Size = new Vector2(868, 600);
        DisableClamping = false;
        CreateWindowNode = static () =>
        {
            var window = new WindowNode { NodeId = 2 };
            window.TitleNode.AddTextFlags(TextFlags.Emboss);
            return window;
        };
    }

    internal unsafe bool HasNativeInstance
        => InternalAddon != null;

    internal void ReopenAfterHide()
    {
        _reopeningAfterHide = true;
        Open();
    }

    internal void CloseForUnload()
    {
        _closingForUnload = true;
        if (HasNativeInstance)
        {
            Close();
        }
    }

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        var view = _reopeningAfterHide ? _hiddenView : null;
        _pendingRestorePosition = GatherBuddy.Config.NativeGatheringLogPosition;
        _reopeningAfterHide = false;
        _hiddenView = null;

        _entries = GatherBuddy.GameData.Gatherables.Values
            .Where(item => item.NodeList.Count > 0)
            .Select(item => new Entry(item))
            .OrderBy(entry => entry.Item.Level)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _itemList = new ListNode<Entry, EntryNode>
        {
            Height = 504,
            AutoResetScroll = false,
            PlaceholderString = "No matching items.",
            SelectOnNavigation = false,
            OnOptionSelected = SelectItem,
        };
        _itemList.ScrollBarNode.HideWhenDisabled = true;
        _itemDetails = new TextNode
        {
            Position = new Vector2(525, 500),
            Size = new Vector2(326, 56),
            FontSize = LocationFontSize,
            TextFlags = TextFlags.Emboss | TextFlags.MultiLine | TextFlags.WordWrap,
        };
        _aetheryteButton = new TextButtonNode
        {
            Position = new Vector2(525, 558),
            Size = new Vector2(326, 26),
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            TextTooltip = "Teleport to the displayed aetheryte.",
            OnClick = TeleportToDisplayedAetheryte,
        };
        _locationList = new NestableTreeListNode<LocationRow, LocationNode>
        {
            Height = 440,
            NoResultsString = "Select an item to see its gathering locations.",
            OnOptionSelected = row => SelectLocation(row?.Node),
        };
        _locationList.ScrollBarNode.HideWhenDisabled = true;
        _levelList = MakeLevelList();
        // Stock GatheringNote positions for the filters, item list, and locations.
        AddNode(new HorizontalListNode
        {
            Position = new Vector2(14, 38),
            Size = new Vector2(837, 544),
            ItemSpacing = 7,
            FitHeight = true,
            InitialNodes =
            [
                MakeColumn(162,
                    MakeItemSearch(),
                    MakeHeading("Category", 23, new Vector2(1, 6), new Vector2(134, 25)), MakeCategoryButtons(),
                    MakeHeading("Level", 20, new Vector2(0, 2), new Vector2(140, 28)),
                    MakeFilter(["All nodes", "Regular", "Unspoiled", "Ephemeral", "Legendary", "Clouded"],
                        Array.IndexOf(NodeTypes, _nodeType), i => _nodeType = NodeTypes[i]),
                    _levelList,
                    MakeFilter(["All expansions", "A Realm Reborn", "Heavensward", "Stormblood", "Shadowbringers", "Endwalker", "Dawntrail"],
                        _expansion + 1, i => _expansion = i - 1)),
                MakeColumn(324, new ResNode { Height = 8 }, MakeSortControl(), _itemList),
                new ResNode { Width = 4 },
                MakeColumn(326, new ResNode { Height = 8 }, _locationList),
            ],
        });
        AddNode(new VerticalLineNode { Position = new Vector2(176, 34), Width = 4, Height = 550 });
        const float locationDividerX = 513;
        const float infoDividerX = locationDividerX - 3;
        AddNode(new HorizontalLineNode
        {
            Position = new Vector2(infoDividerX, 492),
            Size = new Vector2(851 - infoDividerX, 4),
            // Omit the tapered left cap so the solid line meets the rotated divider.
            TextureCoordinates = new Vector2(12, 0),
            TextureSize = new Vector2(20, 4),
            LeftOffset = 0,
        });
        AddNode(new VerticalLineNode { Position = new Vector2(locationDividerX, 34), Width = 4, Height = 550 });
        AddNode(_itemDetails);
        AddNode(_aetheryteButton);
        if (view != null && CollapsedRegionsField?.GetValue(_locationList) is List<ReadOnlySeString> collapsed)
        {
            collapsed.AddRange(view.CollapsedRegions);
        }

        Filter(view?.ItemId);
        if (view != null)
        {
            RestoreScroll(_levelList.ScrollBarNode, view.LevelScroll);
            RestoreScroll(_itemList.ScrollBarNode, view.ItemScroll);
            if (_selected?.Item.ItemId == view.ItemId)
            {
                RestoreLocationView(_locationList, view);
            }
        }
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen)
        {
            return;
        }

        if (_itemList != null && Environment.TickCount64 >= _nextRefresh)
        {
            RefreshResults();
        }

        if (_locationList is { } locations)
        {
            var scrollBar = locations.ScrollBarNode;
            // KamiToolKit includes one extra entry-height of padding in the tree's scroll range.
            var canScroll = scrollBar.ScrollMaxPosition > LocationNode.ItemHeight + locations.ItemSpacing;
            if (!canScroll && LocationScrollRowField?.GetValue(locations) is int and > 0)
            {
                locations.ResetScroll();
            }

            if (scrollBar.IsVisible != canScroll)
            {
                scrollBar.IsVisible = canScroll;
            }

            if (scrollBar.IsEnabled != canScroll)
            {
                scrollBar.IsEnabled = canScroll;
            }

            var rows = locations.EntryNodes;
            var collisionListDirty = false;
            for (var i = 0; i < rows.Count; ++i)
            {
                collisionListDirty |= rows[i].ConsumeCollisionChange();
            }

            if (collisionListDirty)
            {
                // The tree binds row tooltips while rows are still hidden. Rebuild after layout.
                addon->UpdateCollisionNodeList(false);
            }
        }
    }

    protected override unsafe void OnDraw(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || !addon->IsReady)
        {
            return;
        }

        if (_pendingRestorePosition is { } position)
        {
            // Apply after the client has finished positioning the newly opened window.
            if (float.IsFinite(position.X) && float.IsFinite(position.Y))
            {
                var screen = AtkStage.Instance()->ScreenSize;
                var maxX = Math.Max(0, screen.Width - addon->GetScaledWidth(true));
                var maxY = Math.Max(0, screen.Height - addon->GetScaledHeight(true));
                SetWindowPosition(new Vector2(Math.Clamp(position.X, 0, maxX), Math.Clamp(position.Y, 0, maxY)));
            }

            _pendingRestorePosition = null;
        }

        var visiblePosition = new Vector2(addon->X, addon->Y);
        if (GatherBuddy.Config.NativeGatheringLogPosition != visiblePosition)
        {
            GatherBuddy.Config.NativeGatheringLogPosition = visiblePosition;
            GatherBuddy.Config.Save();
        }
    }

    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        if (!_closingForUnload && _levelList is { } levels && _itemList is { } items && _locationList is { } locations)
        {
            _hiddenView = new ViewState(_selected?.Item.ItemId, _selectedLocation,
                levels.ScrollBarNode.ScrollPosition, items.ScrollBarNode.ScrollPosition, locations.ScrollBarNode.ScrollPosition,
                LocationScrollRowField?.GetValue(locations) as int?,
                (CollapsedRegionsField?.GetValue(locations) as List<ReadOnlySeString>)?.ToArray() ?? []);
        }

        _levelList = null;
        _itemList = null;
        _locationList = null;
        _itemDetails = null;
        _aetheryteButton = null;
        _selected = null;
        _selectedLocation = null;
        _displayedAetheryte = null;
        _entries.Clear();
        _results.Clear();
    }

    private static void RestoreScroll(ScrollBarNode scrollBar, float savedPosition)
    {
        var position = Math.Clamp((int)savedPosition, 0, scrollBar.ScrollMaxPosition);
        scrollBar.ScrollPosition = position;
        scrollBar.OnScrollChanged?.Invoke(position);
    }

    private void RestoreLocationView(NestableTreeListNode<LocationRow, LocationNode> locations, ViewState view)
    {
        if (view.Location is { } location)
        {
            locations.SelectedItem = locations.Sections.SelectMany(section => section.Entries)
                .FirstOrDefault(row => row.Node == location);
            _selectedLocation = locations.SelectedItem?.Node;
            RefreshDetails();
        }

        if (view.LocationScrollRow is { } rowIndex && LocationScrollRowField is { } scrollRow)
        {
            scrollRow.SetValue(locations, rowIndex);
            locations.Update();
            locations.ScrollBarNode.ScrollPosition = Math.Clamp(view.LocationScroll, 0, locations.ScrollBarNode.ScrollMaxPosition);
        }
        else
        {
            locations.Update();
            RestoreScroll(locations.ScrollBarNode, view.LocationScroll);
        }
    }

    private sealed record ViewState(uint? ItemId, GatheringNode? Location, float LevelScroll, float ItemScroll,
        float LocationScroll, int? LocationScrollRow, ReadOnlySeString[] CollapsedRegions);

    private static VerticalListNode MakeColumn(float width, params NodeBase[] nodes)
        => new() { Width = width, StretchWidth = true, ItemSpacing = 2, InitialNodes = nodes };

    private ResNode MakeItemSearch()
    {
        var group = new ResNode { Size = new Vector2(162, 56) };
        new SimpleNineGridNode
        {
            Position = new Vector2(-4, 0),
            Size = new Vector2(166, 56),
            TexturePath = "ui/uld/BgParts.tex",
            TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16),
            Offsets = new Vector4(7),
        }.AttachNode(group);

        new TextNode
        {
            Position = new Vector2(4, -2),
            Size = new Vector2(134, 34),
            String = "Item Search",
            FontType = FontType.Jupiter,
            FontSize = 20,
            AlignmentType = AlignmentType.Left,
            TextColor = HeadingColor,
            TextOutlineColor = new Vector4(0, 0, 0, 1),
            TextFlags = TextFlags.Emboss,
        }.AttachNode(group);

        var search = new TextInputNode
        {
            Position = new Vector2(SearchInputInset, 24),
            Size = new Vector2(SearchInputWidth, 28),
        };
        search.CurrentTextNode.TextColor = Vector4.One;
        search.SetValueSilent(_search);
        search.OnInputReceived = value =>
        {
            _search = value.ExtractText().Trim();
            Filter();
        };
        search.AttachNode(group);
        return group;
    }

    private static ResNode MakeHeading(string label, uint fontSize, Vector2 position, Vector2 size)
    {
        var group = new ResNode { Height = position.Y + size.Y };
        new TextNode
        {
            Position = position,
            Size = size,
            String = label,
            FontType = FontType.Jupiter,
            FontSize = fontSize,
            AlignmentType = AlignmentType.Left,
            TextColor = HeadingColor,
            TextOutlineColor = new Vector4(0, 0, 0, 1),
            TextFlags = TextFlags.Emboss,
        }.AttachNode(group);
        return group;
    }

    private HorizontalListNode MakeCategoryButtons()
    {
        var buttons = new List<TabBarRadioButtonNode>(Categories.Length);
        foreach (var category in Categories)
        {
            var button = new TabBarRadioButtonNode
            {
                Width = 32,
                IsSelected = _category == category,
                IsChecked = _category == category,
                TextTooltip = $"{category}. Click the selected category again to show all.",
            };
            var (main, off) = GatherBuddy.GameData.GatheringIcons[category];
            new IconImageNode
            {
                Position = new Vector2(3, 3),
                Size = new Vector2(26, 26),
                IconId = category is GatheringType.Quarrying or GatheringType.Harvesting ? off : main,
            }.AttachNode(button);
            button.OnClick = () =>
            {
                _category = _category == category ? null : category;
                for (var i = 0; i < buttons.Count; ++i)
                {
                    var selected = _category == Categories[i];
                    buttons[i].IsSelected = selected;
                    buttons[i].IsChecked = selected;
                }

                Filter();
            };
            buttons.Add(button);
        }

        return new HorizontalListNode { Height = 32, ItemSpacing = 2, FitHeight = true, InitialNodes = [..buttons] };
    }

    private ListNode<LevelBand, LevelBandNode> MakeLevelList()
    {
        var list = new ListNode<LevelBand, LevelBandNode>
        {
            Size = new Vector2(162, 316),
            OnOptionSelected = band =>
            {
                _levelBand = band.Maximum;
                Filter();
            },
        };
        list.ScrollBarNode.HideWhenDisabled = true;
        var bands = _entries.Select(entry => (entry.Item.Level + 4) / 5 * 5)
            .Where(level => level > 0).Distinct().OrderByDescending(level => level)
            .Select(level => new LevelBand(level, $"{level - 4}-{level}"));
        list.Options = [new LevelBand(0, "All levels"), ..bands];
        list.SelectedOptions.Add(list.Options.First(band => band.Maximum == _levelBand));
        list.Update();
        return list;
    }

    private ResNode MakeFilter(List<string> options, int selected, Action<int> set)
    {
        var row = new ResNode { Height = 26 };
        new StringDropDownNode
        {
            Size = new Vector2(SearchInputInset + SearchInputWidth, row.Height),
            Options = options,
            SelectedOption = options[selected],
            OnOptionSelected = value =>
            {
                var index = options.IndexOf(value);
                if (index >= 0)
                {
                    set(index);
                    Filter();
                }
            },
        }.AttachNode(row);
        return row;
    }

    private HorizontalListNode MakeSortControl()
    {
        const string level = "Sort: Level";
        const string uptime = "Sort: Next window";
        var sort = new StringDropDownNode
        {
            Height = 26,
            Width = 168,
            Options = [level, uptime],
            SelectedOption = _sortByUptime ? uptime : level,
            TextTooltip = "Select the current sort again to reverse the order.",
        };
        sort.LabelNode.String = $"{sort.SelectedOption} {(_sortDescending ? "↓" : "↑")}";
        sort.OnOptionSelected = option =>
        {
            var sortByUptime = option == uptime;
            _sortDescending = _sortByUptime == sortByUptime && !_sortDescending;
            _sortByUptime = sortByUptime;
            sort.LabelNode.String = $"{option} {(_sortDescending ? "↓" : "↑")}";
            RefreshResults();
            _itemList!.ResetScroll();
        };
        return new HorizontalListNode
        {
            Height = 26,
            Alignment = HorizontalListAnchor.Right,
            InitialNodes = [sort],
        };
    }

    private bool MatchesNode(GatheringNode node)
        => (_category == null || node.GatheringType == _category)
         && (_nodeType == null || node.NodeType == _nodeType);

    private void Filter(uint? preferredItemId = null)
    {
        _results = _entries.Where(entry =>
                (_expansion < 0 || entry.Item.ExpansionIdx == (uint)_expansion)
             && (_levelBand == 0 || entry.Item.Level > _levelBand - 5 && entry.Item.Level <= _levelBand)
             && entry.Name.Contains(_search, StringComparison.CurrentCultureIgnoreCase)
             && entry.Item.NodeList.Any(MatchesNode))
            .ToList();
        foreach (var entry in _results)
        {
            entry.ExcludedLocations = _category == null && _nodeType == null
                ? null
                : entry.Item.NodeList.Where(node => !MatchesNode(node)).Cast<ILocation>().ToArray();
        }

        if (_selected != null && !_results.Contains(_selected))
        {
            _itemList!.ClearSelection();
            _selected = null;
        }

        if (_selected == null || _selectedLocation is { } location && !MatchesNode(location))
        {
            ResetSelectedLocation();
        }

        _itemList!.ResetScroll();
        RefreshResults();
        if (_selected == null && _itemList.Options.Count > 0)
        {
            var entry = _itemList.Options.Find(entry => entry.Item.ItemId == preferredItemId) ?? _itemList.Options[0];
            _itemList.SelectedOptions.Add(entry);
            _itemList.Update();
            SelectItem(entry);
        }
        else
        {
            RefreshLocations();
        }
    }

    private void RefreshResults()
    {
        _nextRefresh = Environment.TickCount64 + 1_000;
        var now = GatherBuddy.Time.ServerTime;
        if (_sortByUptime)
        {
            foreach (var entry in _results)
            {
                UpdateUptime(entry, now);
            }
        }

        var ordered = _sortByUptime ? _results.OrderBy(entry => entry.SortTime).ToList() : _results;
        if (_sortDescending)
        {
            ordered = Enumerable.Reverse(ordered).ToList();
        }

        if (!_itemList!.Options.SequenceEqual(ordered))
        {
            _itemList.Options = ordered;
        }
        else
        {
            _itemList.Update();
        }

        RefreshDetails();
    }

    private static void UpdateUptime(Entry entry, TimeStamp now)
    {
        var (location, interval) = entry.ExcludedLocations is { Length: > 0 } excluded
            ? GatherBuddy.UptimeManager.NextUptime(entry.Item, now, excluded)
            : GatherBuddy.UptimeManager.BestLocation(entry.Item);
        entry.BestNode = location as GatheringNode;
        (entry.Availability, entry.SortTime) = DescribeUptime(entry.BestNode, interval, now);
    }

    private static (string Text, long SortTime) DescribeUptime(GatheringNode? node, TimeInterval time, TimeStamp now)
    {
        if (node?.NodeType == NodeType.Clouded)
        {
            return ("Check weather", long.MaxValue);
        }

        if (time == TimeInterval.Always)
        {
            return ("Always", long.MaxValue - 1);
        }

        if (time == TimeInterval.Invalid || time == TimeInterval.Never || time.End <= now)
        {
            return ("Unknown", long.MaxValue);
        }

        return time.Start > now
            ? ($"In {TimeInterval.DurationString(now, time.Start, true)}", time.Start - now)
            : ($"Up · {TimeInterval.DurationString(now, time.End, true)}", 0);
    }

    private void SelectItem(Entry entry)
    {
        _selected = entry;
        ResetSelectedLocation();
        RefreshDetails();
        RefreshLocations();
    }

    private void ResetSelectedLocation()
    {
        _selectedLocation = null;
        _locationList!.SelectedItem = null;
    }

    private void SelectLocation(GatheringNode? location)
    {
        if (_closingForUnload || location == null)
        {
            return;
        }

        _selectedLocation = location;
        RefreshDetails();
        OpenLocationMap(location);
    }

    private unsafe void OpenLocationMap(GatheringNode? location)
    {
        if (!_closingForUnload && location != null)
        {
            var (icon, _) = GatherBuddy.GameData.GatheringIcons[location.GatheringType];
            Maps.OpenGatheringMap(AgentMap.Instance(), location, icon, _selected?.Name ?? location.Name);
        }
    }

    private void RefreshDetails()
    {
        var now = GatherBuddy.Time.ServerTime;
        if (_selectedLocation == null && _selected is { } selected)
        {
            UpdateUptime(selected, now);
        }

        var node = _selectedLocation ?? _selected?.BestNode;
        var availability = _selectedLocation is { } location
            ? DescribeUptime(location, location.Times.NextUptime(now), now).Text
            : _selected?.Availability;
        _itemDetails!.String = _selected switch
        {
            { } when node != null => $"{availability}  ·  {node.GatheringType} / {node.NodeType}\n"
                + $"{node.Territory.Name} · {node.Name}",
            { } => availability ?? string.Empty,
            _ => string.Empty,
        };
        _displayedAetheryte = node?.ClosestAetheryte;
        _aetheryteButton!.IsVisible = _selected != null;
        _aetheryteButton.IsEnabled = _displayedAetheryte is { Id: not 0 };
        _aetheryteButton.String = _aetheryteButton.IsEnabled
            ? $"Teleport to {_displayedAetheryte!.Name}"
            : "No nearby aetheryte";
    }

    private void TeleportToDisplayedAetheryte()
    {
        if (!_closingForUnload && _displayedAetheryte is { Id: not 0 } aetheryte)
        {
            Executor.TeleportToAetheryte(aetheryte);
        }
    }

    private void RefreshLocations()
    {
        _locationList!.Sections = _selected == null ? [] : _selected.Item.NodeList.Where(MatchesNode)
            .GroupBy(node => node.Territory.Data.PlaceNameRegion.ValueNullable?.Name.ExtractText())
            .Select(region => new TreeListSection<LocationRow>
            {
                Header = string.IsNullOrWhiteSpace(region.Key) ? "Other locations" : region.Key,
                Entries = region.GroupBy(node => node.Territory.Name)
                    .SelectMany(zone => zone
                        .GroupBy(node => (node.Name, node.Level))
                        .OrderBy(location => location.Key.Level)
                        .ThenBy(location => location.Key.Name, StringComparer.CurrentCultureIgnoreCase)
                        .Select(location => new LocationRow(location.Key.Name, location.Key.Level, string.Join("\n",
                                location.Where(Maps.HasGatheringMapLocation)
                                    .Select(node => $"X: {node.IntegralXCoord / 100f:0.0}, Y: {node.IntegralYCoord / 100f:0.0}").Distinct()),
                            location.FirstOrDefault(Maps.HasGatheringMapLocation) ?? location.First()))
                        .Prepend(new LocationRow(zone.Key)))
                    .ToList(),
            }).ToList();
    }

    private sealed class Entry(Gatherable item)
    {
        public Gatherable Item { get; } = item;
        public string Name { get; } = item.Name[GatherBuddy.Language];
        public ILocation[]? ExcludedLocations { get; set; }
        public GatheringNode? BestNode { get; set; }
        public string Availability { get; set; } = string.Empty;
        public long SortTime { get; set; }
    }

    private sealed record LevelBand(int Maximum, string Label);

    private sealed class LevelBandNode : ListItemNode<LevelBand>, IListItemNode
    {
        public static float ItemHeight => 20;
        private const float LabelInset = 14;
        private readonly TextNode _label;

        public LevelBandNode()
        {
            _label = new TextNode
            {
                Position = new Vector2(LabelInset, 0),
                FontType = FontType.Axis,
                FontSize = 12,
                AlignmentType = AlignmentType.Left,
                TextColor = JournalTextColor,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Emboss,
            };
            _label.AttachNode(this);
        }

        protected override void SetNodeData(LevelBand band)
            => _label.String = band.Label;

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Size = new Vector2(Math.Clamp(Width - LabelInset, 0, 140), Height);
        }
    }

    private sealed record LocationRow(string Label, int? Level = null, string? Coordinates = null, GatheringNode? Node = null)
    {
        public bool IsZoneDivider => Level == null;
    }

    // Resize the stock backgrounds independently of the full-row mouse target.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_HoveredBackgroundNode")]
    private static extern NineGridNode GetHoveredBackground(SelectableNode node);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_SelectedBackgroundNode")]
    private static extern NineGridNode GetSelectedBackground(SelectableNode node);

    private static void SetRowHighlightBounds(SelectableNode row, Vector2 position, Vector2 size)
    {
        var hover = GetHoveredBackground(row);
        var selected = GetSelectedBackground(row);
        hover.Position = selected.Position = position;
        hover.Size = selected.Size = size;
    }

    private sealed class LocationNode : TreeListItemNode<LocationRow>, IListItemNode
    {
        private const float LevelWidth = 62;
        private const float LocationNameX = 72;
        public static float ItemHeight => 24;
        private readonly SimpleNineGridNode _divider;
        private readonly TextNode _level;
        private readonly TextNode _label;
        private bool _collisionChanged;

        public LocationNode()
        {
            EnableSelection = false;
            EnableHighlight = false;
            _divider = new SimpleNineGridNode
            {
                TexturePath = "ui/uld/Journal_Separator.tex",
                TextureCoordinates = Vector2.Zero,
                TextureSize = new Vector2(424, 24),
                LeftOffset = 24,
                RightOffset = 10,
                IsVisible = false,
            };
            _divider.AttachNode(this);
            _level = MakeLocationText(4, LevelWidth);
            _level.AttachNode(this);
            _label = MakeLocationText(LocationNameX, 222);
            _label.AttachNode(this);
        }

        private static TextNode MakeLocationText(float x, float width)
            => new()
            {
                Position = new Vector2(x, 2),
                Size = new Vector2(width, 22),
                FontType = FontType.Axis,
                FontSize = LocationFontSize,
                AlignmentType = AlignmentType.Left,
                TextColor = JournalTextColor,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Ellipsis | TextFlags.Edge,
            };

        protected override void SetNodeData(LocationRow row)
        {
            _collisionChanged = true;
            _divider.IsVisible = row.IsZoneDivider;
            EnableSelection = row.Node != null;
            EnableHighlight = EnableSelection;
            _level.IsVisible = !row.IsZoneDivider;
            _level.String = row.Level is { } level ? $"Lv. {level}" : string.Empty;
            _label.Position = row.IsZoneDivider ? new Vector2(24, 0) : new Vector2(LocationNameX, 2);
            _label.TextColor = row.IsZoneDivider ? new Vector4(0.12f, 0.11f, 0.09f, 1f) : JournalTextColor;
            _label.TextFlags = row.IsZoneDivider ? TextFlags.Ellipsis : TextFlags.Ellipsis | TextFlags.Edge;
            _label.String = row.Label;
            TextTooltip = !string.IsNullOrEmpty(row.Coordinates) ? $"{row.Label}\n{row.Coordinates}" : row.Label;
            ResizeLabel();
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _collisionChanged = true;
            _divider.Size = Size;
            ResizeLabel();
        }

        public bool ConsumeCollisionChange()
        {
            var changed = _collisionChanged;
            _collisionChanged = false;
            return changed;
        }

        private void ResizeLabel()
        {
            _label.Size = _divider.IsVisible
                ? new Vector2(Math.Max(0, Width - 24), Height)
                : new Vector2(Math.Clamp(Width - LocationNameX, 0, 222), 22);
            if (!_divider.IsVisible && Height > 0)
            {
                SetRowHighlightBounds(this, new Vector2(-1, 2),
                    new Vector2(Math.Max(0, Width - 4), Math.Max(0, Height - 4)));
            }
        }
    }

    private sealed class EntryNode : ListItemNode<Entry>, IListItemNode
    {
        public static float ItemHeight => 35;
        private static bool _reportedGatheredStatusFailure;
        private readonly IconImageNode _icon;
        private readonly TextNode _name;
        private readonly TextNode _level;
        private readonly SimpleImageNode _gathered;

        public EntryNode()
        {
            _icon = new IconImageNode { Position = new Vector2(0, 2), Size = new Vector2(30, 30) };
            _icon.AttachNode(this);
            _name = new TextNode
            {
                Position = new Vector2(38, 3),
                FontType = FontType.Axis,
                FontSize = 14,
                AlignmentType = AlignmentType.Left,
                TextColor = JournalTextColor,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            };
            _name.AttachNode(this);
            _level = new TextNode
            {
                Position = new Vector2(38, 19),
                FontType = FontType.Axis,
                FontSize = 12,
                AlignmentType = AlignmentType.Left,
                TextColor = LevelColor,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            };
            _level.AttachNode(this);
            _gathered = new SimpleImageNode("ui/uld/GatheringNoteBook.uld", partId: 2, partSet: 13)
            {
                Position = new Vector2(12, 13),
                Size = new Vector2(24, 22),
                IsVisible = false,
            };
            _gathered.AttachNode(this);
        }

        protected override void SetNodeData(Entry entry)
        {
            if (_icon.IconId != entry.Item.ItemData.Icon)
            {
                _icon.IconId = entry.Item.ItemData.Icon;
            }

            ItemTooltip = entry.Item.ItemData.RowId;
            var itemName = new SeStringBuilder()
                .AddUiForeground(549)
                .AddUiGlow(550)
                .AddText(entry.Name);
            if (entry.Item.ItemData.IsCollectable)
            {
                itemName.AddText($" {(char)SeIconChar.Collectible}");
            }

            _name.String = new ReadOnlySeString(itemName
                .AddUiGlowOff()
                .AddUiForegroundOff()
                .Build()
                .Encode());
            _level.String = $"Lv. {entry.Item.LevelString()}";
            _gathered.IsVisible = IsGathered(entry.Item);
        }

        private static bool IsGathered(Gatherable item)
        {
            if (!Interface.ExtendedGatherable.IsTrackedByGatheringLog(item) || item.GatheringId is 0 or > ushort.MaxValue)
            {
                return false;
            }

            try
            {
                return QuestManager.IsGatheringItemGathered((ushort)item.GatheringId);
            }
            catch (Exception ex)
            {
                if (!_reportedGatheredStatusFailure)
                {
                    GatherBuddy.Log.Debug($"[Native Gathering Log] Unable to read gathered status: {ex.Message}");
                    _reportedGatheredStatusFailure = true;
                }

                return false;
            }
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            var textWidth = Math.Clamp(Width - 38, 0, 260);
            _name.Size = new Vector2(textWidth, 16);
            _level.Size = new Vector2(textWidth, 14);
            var highlightX = _name.X - 4;
            SetRowHighlightBounds(this, new Vector2(highlightX, 2),
                new Vector2(Math.Max(0, Width - highlightX), Math.Max(0, Height - 4)));
        }
    }
}
