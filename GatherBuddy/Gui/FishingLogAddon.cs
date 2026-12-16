using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Classes;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Parts;
using KamiToolKit.UI.Nodes.Simplified;
using FishRestrictions = GatherBuddy.Enums.FishRestrictions;
using Maps = GatherBuddy.Utility.Maps;

namespace GatherBuddy.Gui;

/// <summary>Fishing Log Evolved: region and filters on the left, fish and their locations on the right.</summary>
internal sealed partial class FishingLogAddon : StockWindowHost
{
    // Stock FishingNote geometry, in the stock root's coordinates (the window frame is 512 wide).
    private const float LeftX = 16;
    private const float LeftWidth = 172;
    private const float RightX = 198;
    private const float RightWidth = 296;
    private const float TopY = 48;
    private static readonly Vector4 HeadingColor = new(160 / 255f, 160 / 255f, 160 / 255f, 1f);
    private static readonly Vector4 LevelColor = new(157 / 255f, 131 / 255f, 91 / 255f, 1f);
    private static readonly Vector4 JournalTextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    // Filter choices; index 0 is always "All". Fish type is exclusive, as in the ImGui fish tab.
    private static readonly string[] FishTypes = ["All", "Regular", "Big", "Spearfishing", "Ocean"];
    private static readonly string[] LogStates = ["All", "Caught", "Uncaught", "Not in log"];
    private static readonly string[] Statuses = ["All", "Available", "Unavailable"];
    private static readonly string[] Conditions = ["All", "None", "Time only", "Weather only", "Time & weather"];
    private static readonly string[] Dependencies = ["All", "Other fish", "None"];
    private static readonly string[] Collectables = ["All", "Collectable", "Not collectable"];

    private List<Entry> _entries = [];
    private List<Entry> _results = [];
    private ListNode<Entry, EntryNode>? _fishList;
    private TextNode? _details;
    private TextButtonNode? _aetheryteButton;
    private TextButtonNode? _gameMapButton;
    private Entry? _selected;
    private const float MapButtonWidth = 52;
    // The details sit just above the buttons and grow upward as they wrap, taking room from the fish list.
    private const float ButtonRowY = 588;
    private const float DetailsBottomGap = 6;
    private const float DetailsTopGap = 4;
    private const float DividerHeight = 4;
    private HorizontalLineNode? _detailsDivider;
    private FishingSpot? _selectedSpot;
    private Aetheryte? _displayedAetheryte;
    private TextInputNode? _fishSearchInput;
    private bool _selectionDeferred;

    private readonly List<Action> _resetBasicFilters = [];
    private readonly List<StringDropDownNode> _basicDropdowns = [];
    private string _search = string.Empty;
    private int _fishType;
    private int _logState;
    private int _status;
    private int _condition;
    private int _dependency;
    private int _collectable;
    private string? _region;
    private int _sortKey;
    private bool _sortDescending;
    private ViewState? _hiddenView;
    private long _nextRefresh;

    public FishingLogAddon()
        : base("FishingNote", new Vector2(1012, 640), "Fishing Log Evolved")
    {
    }

    protected override void BuildLayout()
    {
        var view = _hiddenView;
        _hiddenView = null;

        _entries = Interface.ExtendedFishList
            .Select(fish => new Entry(fish))
            .Where(entry => entry.Name.Length != 0)
            .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        AddNode(MakeItemSearch());
        var regions = _entries.SelectMany(entry => entry.Regions).Distinct()
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase);
        var regionOptions = new[] { "All regions" }.Concat(regions).ToArray();
        var filterY = 112f;
        AddNode(MakeFilter(string.Empty, regionOptions, () => Math.Max(0, Array.IndexOf(regionOptions, _region)),
            index => _region = index == 0 ? null : regionOptions[index], ref filterY));
        AddNode(MakeFilter("Type", FishTypes, () => _fishType, index => _fishType = index, ref filterY));
        AddNode(MakeFilter("Log", LogStates, () => _logState, index => _logState = index, ref filterY));
        AddNode(MakeFilter("Now", Statuses, () => _status, index => _status = index, ref filterY));
        AddNode(MakeFilter("Needs", Conditions, () => _condition, index => _condition = index, ref filterY));
        AddNode(MakeFilter("Depends on", Dependencies, () => _dependency, index => _dependency = index, ref filterY));
        AddNode(MakeFilter("Collect", Collectables, () => _collectable, index => _collectable = index, ref filterY));
        foreach (var filter in SearchFilters)
        {
            AddNode(MakeSearchButton(filter, ref filterY));
        }

        AddNode(new TextButtonNode
        {
            Position = new Vector2(LeftX, ButtonRowY),
            Size = new Vector2(LeftWidth - 8, 26),
            String = "Reset Filters",
            OnClick = ResetFilters,
        });

        _fishList = new ListNode<Entry, EntryNode>
        {
            Position = new Vector2(RightX, TopY + 30),
            Size = new Vector2(RightWidth, 385),
            AutoResetScroll = false,
            PlaceholderString = "No matching fish.",
            SelectOnNavigation = false,
            OnOptionSelected = SelectFish,
        };
        _fishList.ScrollBarNode.HideWhenDisabled = true;
        AddNode(MakeSortControl());
        AddNode(_fishList);
        _detailsDivider = new HorizontalLineNode { Position = new Vector2(RightX - 4, 470), Size = new Vector2(RightWidth + 8, 4) };
        AddNode(_detailsDivider);
        _details = new TextNode
        {
            Position = new Vector2(RightX + 2, 480),
            Size = new Vector2(RightWidth - 4, 104),
            FontType = FontType.Axis,
            FontSize = 12,
            TextColor = JournalTextColor,
            TextOutlineColor = new Vector4(0, 0, 0, 1),
            TextFlags = TextFlags.Emboss | TextFlags.MultiLine | TextFlags.WordWrap,
        };
        AddNode(_details);
        AddLocationControls();
        _aetheryteButton = new TextButtonNode
        {
            Position = new Vector2(RightX, ButtonRowY),
            Size = new Vector2(RightWidth - MapButtonWidth - 4, 26),
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            OnClick = TeleportToDisplayedAetheryte,
        };
        AddNode(_aetheryteButton);
        _gameMapButton = new TextButtonNode
        {
            Position = new Vector2(RightX + RightWidth - MapButtonWidth, ButtonRowY),
            Size = new Vector2(MapButtonWidth, 26),
            String = "Map",
            TextTooltip = "Open the selected hole on the map beside the log.",
            OnClick = OpenGameMapForSelection,
        };
        AddNode(_gameMapButton);
        AddNode(new VerticalLineNode { Position = new Vector2(190, TopY - 4), Width = 4, Height = 570 });
        AddSearchPopup();

        Filter(view?.FishId);
        if (view != null)
        {
            RestoreScroll(_fishList.ScrollBarNode, view.FishScroll);
            if (_selected is { } selectedFish && selectedFish.Data.ItemId == view.FishId && view.SpotId is { } spotId
                && selectedFish.Data.FishingSpots.Find(spot => spot.Id == spotId) is { } spot)
            {
                RefreshHoles(spot);
                RefreshDetails();
            }
        }

        // Open the map on the first fish's default hole, so the pane is not empty.
        if (_selectedSpot != null)
        {
            OpenSpotMap(_selectedSpot);
        }
    }

    protected override unsafe void UpdateLayout(AtkUnitBase* addon)
    {
        if (ClosingForUnload || !IsOpen)
        {
            return;
        }

        if (_fishList == null)
        {
            return;
        }

        if (_selectionDeferred && !SearchEditing)
        {
            _selectionDeferred = false;
            RefreshResults(filtersChanged: true);
        }

        OpenPendingMap();
        if (Environment.TickCount64 >= _nextRefresh)
        {
            RefreshResults();
        }

        // Clicking outside the log, on another window or on nothing, takes the focus from it; every open menu goes with it.
        var unitManager = RaptureAtkUnitManager.Instance();
        if (unitManager != null && unitManager->FocusedAddon != addon)
        {
            ClosePopup();
            CollapseDropdowns(restoreFocus: false);
            foreach (var dropdown in _basicDropdowns)
            {
                CollapseDropdown(dropdown, restoreFocus: false);
            }
        }

        var collisionListDirty = false;
        foreach (var row in _fishList.OptionNodes)
        {
            collisionListDirty |= row.ConsumeCollisionChange();
        }

        if (collisionListDirty)
        {
            // Row tooltips are bound before the rows are shown. Rebuild hit targets after layout.
            RefreshCollisionNodes();
        }
    }

    protected override void HideLayout()
    {
        ClosePopup();
        CollapseDropdowns();
        SuspendMap();
        if (!ClosingForUnload && _fishList is { } fish)
        {
            _hiddenView = new ViewState(_selected?.Data.ItemId, _selectedSpot?.Id, fish.ScrollBarNode.ScrollPosition);
        }
    }

    protected override void ClearLayout()
    {
        ClearSearchPopup();
        ClearLocationControls();
        RestorePaneChrome();
        ResetMap();
        _fishSearchInput = null;
        _searchActive = false;
        _searchGraceUntil = 0;
        _resetBasicFilters.Clear();
        _basicDropdowns.Clear();
        _fishList = null;
        _details = null;
        _detailsDivider = null;
        _aetheryteButton = null;
        _gameMapButton = null;
        _selected = null;
        _selectedSpot = null;
        _displayedAetheryte = null;
        _entries.Clear();
        _results.Clear();
    }

    private sealed record ViewState(uint? FishId, uint? SpotId, float FishScroll);

    private static void RestoreScroll(ScrollBarNode scrollBar, float savedPosition)
    {
        var position = Math.Clamp((int)savedPosition, 0, scrollBar.ScrollMaxPosition);
        scrollBar.ScrollPosition = position;
        scrollBar.OnScrollChanged?.Invoke(position);
    }

    private ResNode MakeItemSearch()
    {
        var group = new ResNode { Position = new Vector2(LeftX, TopY), Size = new Vector2(LeftWidth, 56) };
        new SimpleNineGridNode
        {
            Position = new Vector2(-4, 0),
            Size = new Vector2(LeftWidth + 2, 56),
            TexturePath = "ui/uld/BgParts.tex",
            TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16),
            Offsets = new Vector4(7),
        }.AttachNode(group);
        MakeHeading("Fish Search", new Vector2(4, -2)).AttachNode(group);
        var search = new TextInputNode { Position = new Vector2(4, 24), Size = new Vector2(LeftWidth - 12, 28) };
        _fishSearchInput = search;
        search.CurrentTextNode.TextColor = Vector4.One;
        search.SetValueSilent(_search);
        // Enter finishes the search at once.
        search.OnInputComplete = _ => EndSearch(0);
        search.OnFocused = BeginSearch;
        // Only a short grace: a focus that comes back (FocusStart) starts the session again.
        search.OnUnfocused = () => EndSearch(SearchGraceMs);
        search.OnInputReceived = value =>
        {
            // Set before filtering: the box may not report focus yet when the first letter arrives.
            BeginSearch();
            _search = value.ExtractText().Trim();
            Filter();
        };
        search.AttachNode(group);
        return group;
    }

    private static TextNode MakeHeading(string label, Vector2 position)
        => new()
        {
            Position = position,
            Size = new Vector2(150, 30),
            String = label,
            FontType = FontType.Jupiter,
            FontSize = 20,
            AlignmentType = AlignmentType.Left,
            TextColor = HeadingColor,
            TextOutlineColor = new Vector4(0, 0, 0, 1),
            TextFlags = TextFlags.Emboss,
        };

    // A dropdown that shows its current choice after a short name, such as "Type: Big".
    private StringDropDownNode MakeFilter(string name, string[] options, Func<int> get, Action<int> set, ref float y)
    {
        string Label(string option) => name.Length == 0 ? option : $"{name}: {option}";
        var dropdown = new StringDropDownNode
        {
            Position = new Vector2(LeftX, y),
            Size = new Vector2(LeftWidth - 8, 26),
            Options = [.. options],
            SelectedOption = options[get()],
        };
        dropdown.LabelNode.String = Label(options[get()]);
        dropdown.OnOptionSelected = value =>
        {
            var index = Array.IndexOf(options, value);
            if (index < 0)
            {
                return;
            }

            set(index);
            dropdown.LabelNode.String = Label(value);
            Filter();
        };
        _basicDropdowns.Add(dropdown);
        _resetBasicFilters.Add(() =>
        {
            dropdown.Collapse(false);
            set(0);
            dropdown.SelectedOption = options[0];
            dropdown.LabelNode.String = Label(options[0]);
        });
        y += 30;
        return dropdown;
    }

    private void ResetFilters()
    {
        ClosePopup();
        _search = string.Empty;
        _fishSearchInput?.SetValueSilent(_search);
        foreach (var reset in _resetBasicFilters)
        {
            reset();
        }

        foreach (var filter in SearchFilters)
        {
            filter.Value = null;
            UpdateSearchButton(filter);
        }

        Filter();
    }

    // The sorts of the ImGui fish table, in its column order. Selecting the current sort again reverses it.
    private static readonly (string Label, Comparison<Entry> Compare)[] Sorts =
    [
        ("Name", (lhs, rhs) => string.Compare(lhs.Name, rhs.Name, StringComparison.CurrentCultureIgnoreCase)),
        ("Next window", (lhs, rhs) => CompareWindows(lhs.Interval, rhs.Interval, GatherBuddy.Time.ServerTime)),
        ("Caught", CompareCaught),
        ("Uptime %", (lhs, rhs) => lhs.Extended.UptimePercent.CompareTo(rhs.Extended.UptimePercent)),
        ("Bait", (lhs, rhs) => string.Compare(lhs.Extended.Bait[0].Name, rhs.Extended.Bait[0].Name, StringComparison.CurrentCultureIgnoreCase)),
        ("Aetheryte", (lhs, rhs) => string.Compare(lhs.BestSpot?.ClosestAetheryte?.Name ?? "None", rhs.BestSpot?.ClosestAetheryte?.Name ?? "None",
            StringComparison.CurrentCultureIgnoreCase)),
        ("Fish type", (lhs, rhs) => string.Compare(lhs.Extended.FishType, rhs.Extended.FishType, StringComparison.CurrentCultureIgnoreCase)),
        ("Collectable", (lhs, rhs) => lhs.Extended.Collectible.CompareTo(rhs.Extended.Collectible)),
        ("Patch", (lhs, rhs) => lhs.Data.Patch.CompareTo(rhs.Data.Patch)),
        ("Folklore", (lhs, rhs) => string.Compare(lhs.Data.Folklore, rhs.Data.Folklore, StringComparison.CurrentCultureIgnoreCase)),
        ("Best spot", (lhs, rhs) => string.Compare(lhs.BestSpot?.Name, rhs.BestSpot?.Name, StringComparison.CurrentCultureIgnoreCase)),
        ("Best zone", (lhs, rhs) => string.Compare(lhs.BestSpot?.Territory.Name, rhs.BestSpot?.Territory.Name, StringComparison.CurrentCultureIgnoreCase)),
        ("Item ID", (lhs, rhs) => lhs.Data.ItemId.CompareTo(rhs.Data.ItemId)),
        ("Fish ID", (lhs, rhs) => lhs.Data.FishId.CompareTo(rhs.Data.FishId)),
    ];

    private StringDropDownNode MakeSortControl()
    {
        var labels = Sorts.Select(sort => sort.Label).ToList();
        string Label() => $"Sort: {Sorts[_sortKey].Label} {(_sortDescending ? "↓" : "↑")}";
        var dropdown = new StringDropDownNode
        {
            Position = new Vector2(RightX + RightWidth - 168, TopY),
            Size = new Vector2(168, 26),
            Options = labels,
            SelectedOption = labels[_sortKey],
            TextTooltip = "Select the current sort again to reverse the order.",
        };
        dropdown.LabelNode.String = Label();
        _basicDropdowns.Add(dropdown);
        dropdown.OnOptionSelected = option =>
        {
            var key = labels.IndexOf(option);
            if (key < 0)
            {
                return;
            }

            _sortDescending = _sortKey == key && !_sortDescending;
            _sortKey = key;
            dropdown.LabelNode.String = Label();
            RefreshResults();
            _fishList!.ResetScroll();
        };
        return dropdown;
    }

    // Fish that are up now come first, the one closing soonest first; the rest follow in the order they open.
    private static int CompareWindows(TimeInterval lhs, TimeInterval rhs, TimeStamp now)
    {
        var lhsActive = lhs.InRange(now);
        var rhsActive = rhs.InRange(now);
        if (lhsActive != rhsActive)
        {
            return rhsActive.CompareTo(lhsActive);
        }

        var first = lhsActive ? lhs.End.CompareTo(rhs.End) : lhs.Start.CompareTo(rhs.Start);
        return first != 0 ? first : lhsActive ? lhs.Start.CompareTo(rhs.Start) : lhs.End.CompareTo(rhs.End);
    }

    // Uncaught fish first, then fish not in the log, and by next window within each group, as in the ImGui table.
    private static int CompareCaught(Entry lhs, Entry rhs)
    {
        var now = GatherBuddy.Time.ServerTime;
        if (!lhs.Data.InLog || !rhs.Data.InLog)
        {
            return !lhs.Data.InLog ? (rhs.Data.InLog ? 1 : CompareWindows(lhs.Interval, rhs.Interval, now)) : -1;
        }

        var lhsCaught = GatherBuddy.FishLog.IsUnlocked(lhs.Data);
        var rhsCaught = GatherBuddy.FishLog.IsUnlocked(rhs.Data);
        return lhsCaught != rhsCaught ? lhsCaught.CompareTo(rhsCaught) : CompareWindows(lhs.Interval, rhs.Interval, now);
    }

    private static string RegionOf(FishingSpot spot)
    {
        var name = spot.Territory.Data.PlaceNameRegion.ValueNullable?.Name.ExtractText();
        return string.IsNullOrWhiteSpace(name) ? "Other" : name;
    }

    private bool MatchesBasicFilters(Entry entry, SearchFilter? except)
    {
        var fish = entry.Data;
        var extended = entry.Extended;
        var type = fish.OceanFish ? 4 : fish.IsSpearFish ? 3 : fish.IsBigFish ? 2 : 1;
        var caught = fish.InLog && GatherBuddy.FishLog.IsUnlocked(fish);
        var restrictions = fish.FishRestrictions;
        return MatchesFishFilters(entry, except)
         && (_fishType == 0 || _fishType == type)
         && (_logState == 0 || _logState == (!fish.InLog ? 3 : caught ? 1 : 2))
         && (_condition == 0 || _condition == (restrictions switch
             {
                 FishRestrictions.None => 1,
                 FishRestrictions.Time => 2,
                 FishRestrictions.Weather => 3,
                 _ => 4,
             }))
         && (_dependency == 0 || _dependency == (extended.UptimeDependency ? 1 : 2))
          && (_collectable == 0 || _collectable == (extended.Collectible ? 1 : 2))
          && entry.Name.Contains(_search, StringComparison.CurrentCultureIgnoreCase);
    }

    private bool MatchesFilters(Entry entry, TimeStamp now, SearchFilter? except = null)
    {
        if (!MatchesBasicFilters(entry, except))
        {
            return false;
        }

        if (!HasLocationFilterExcept(except))
        {
            return _status == 0 || GatherBuddy.UptimeManager.BestLocation(entry.Data).Interval.InRange(now) == (_status == 1);
        }

        var spots = entry.Data.FishingSpots.Where(spot => SpotMatches(spot, except));
        return spots.Any() && (_status == 0 || IsAvailableAt(entry, spots, now) == (_status == 1));
    }

    private static bool IsAvailableAt(Entry entry, IEnumerable<FishingSpot> spots, TimeStamp now)
        => spots.Select(spot => spot.Territory).Distinct()
            .Any(territory => UptimeManager.NextUptime(entry.Data, territory, now).InRange(now));

    private List<Entry> BuildResults()
    {
        var now = GatherBuddy.Time.ServerTime;
        return _entries.Where(entry => MatchesFilters(entry, now)).ToList();
    }

    private void Filter(uint? preferredFishId = null)
    {
        _results = BuildResults();

        _fishList!.ResetScroll();
        RefreshResults(filtersChanged: true, preferredFishId: preferredFishId);
    }

    private void RefreshResults(bool filtersChanged = false, uint? preferredFishId = null)
    {
        _nextRefresh = Environment.TickCount64 + 1_000;
        var now = GatherBuddy.Time.ServerTime;
        if (_status != 0 && !filtersChanged)
        {
            // Availability changes as time passes, so the matching fish are refreshed with it.
            _results = BuildResults();
        }

        if (_selected != null && !_results.Contains(_selected))
        {
            _fishList!.ClearSelection();
            _selected = null;
            _selectedSpot = null;
            filtersChanged = true;
        }

        foreach (var entry in _results)
        {
            UpdateUptime(entry, now);
        }

        // OrderBy is stable, so ties keep the name order the results are built in.
        var ordered = _results.OrderBy(entry => entry, Comparer<Entry>.Create(Sorts[_sortKey].Compare)).ToList();
        if (_sortDescending)
        {
            ordered = Enumerable.Reverse(ordered).ToList();
        }

        if (!_fishList!.Options.SequenceEqual(ordered))
        {
            _fishList.Options = ordered;
        }
        else
        {
            _fishList.Update();
        }

        if (_selected == null && ordered.Count > 0 && SearchEditing)
        {
            // Typing in the search box: the list follows, but no fish is picked (and the map left alone) until it is done.
            _selectionDeferred = true;
            RefreshDetails();
            return;
        }

        if (_selected == null && ordered.Count > 0)
        {
            var entry = ordered.Find(entry => entry.Data.ItemId == preferredFishId) ?? ordered[0];
            _fishList.SelectedOptions.Add(entry);
            _fishList.Update();
            SelectFish(entry);
            return;
        }

        if (filtersChanged)
        {
            var previous = _selectedSpot;
            RefreshHoles(previous);
            if (_selectedSpot == null)
            {
                ResetMap();
            }
            else if (_selectedSpot != previous)
            {
                OpenSpotMap(_selectedSpot);
            }
        }

        RefreshDetails();
    }

    // The best window and spot for a fish, counting only the spots that match the region and location filters.
    private void UpdateUptime(Entry entry, TimeStamp now)
    {
        FishingSpot? spot;
        TimeInterval interval;
        if (!HasLocationFilter)
        {
            var (location, best) = GatherBuddy.UptimeManager.BestLocation(entry.Data);
            spot = location as FishingSpot;
            interval = best;
        }
        else
        {
            spot = null;
            interval = TimeInterval.Never;
            foreach (var zone in entry.Data.FishingSpots.Where(SpotMatches).GroupBy(spot => spot.Territory))
            {
                var candidate = UptimeManager.NextUptime(entry.Data, zone.Key, now);
                if (spot == null || CompareWindows(candidate, interval, now) < 0)
                {
                    interval = candidate;
                    spot = zone.First();
                }
            }
        }

        entry.BestSpot = spot;
        entry.Interval = interval;
        (entry.Availability, entry.SortTime) = DescribeUptime(interval, now);
    }

    private static (string Text, long SortTime) DescribeUptime(TimeInterval time, TimeStamp now)
    {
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

    private void SelectFish(Entry entry)
    {
        _selected = entry;
        _selectedSpot = null;
        RefreshHoles(null);
        RefreshDetails();
        // A map that is already open follows the selection.
        if (_selectedSpot != null)
        {
            OpenSpotMap(_selectedSpot);
        }
        else
        {
            ResetMap();
        }
    }

    private void SelectSpot(FishingSpot? spot)
    {
        if (ClosingForUnload || spot == null)
        {
            return;
        }

        _selectedSpot = spot;
        RefreshDetails();
        OpenSpotMap(spot);
    }

    private void OpenGameMapForSelection()
    {
        if (!ClosingForUnload && (_selectedSpot ?? _selected?.BestSpot) is { } spot)
        {
            OpenStandaloneMap(spot);
        }
    }

    private void RefreshDetails()
    {
        if (_selected is not { } entry)
        {
            LayoutDetails(string.Empty);
            _aetheryteButton!.IsVisible = false;
            _gameMapButton!.IsVisible = false;
            return;
        }

        var fish = entry.Data;
        var extended = entry.Extended;
        var text = new StringBuilder();
        text.AppendLine($"{entry.Availability}  ·  {extended.FishType}");
        text.AppendLine($"Bait: {string.Join(" → ", extended.Bait.Select(bait => bait.Name))}");
        text.AppendLine($"Time: {extended.Time}");
        text.Append($"Weather: {DescribeWeather(fish)}");
        if (_selectedSpot != null)
        {
            text.Append($"\n{_selectedSpot.Territory.Name} · {_selectedSpot.Name}");
        }

        LayoutDetails(text.ToString());
        _displayedAetheryte = (_selectedSpot ?? entry.BestSpot)?.ClosestAetheryte;
        _gameMapButton!.IsVisible = (_selectedSpot ?? entry.BestSpot) != null;
        _aetheryteButton!.IsVisible = true;
        _aetheryteButton.IsEnabled = _displayedAetheryte is { Id: not 0 };
        var label = _aetheryteButton.IsEnabled ? $"Teleport: {_displayedAetheryte!.Name}" : "No nearby aetheryte";
        _aetheryteButton.String = label;
        // The full destination is shown on hover only when the label does not fit the button.
        var clipped = _aetheryteButton.LabelNode.GetTextDrawSize(label, considerScale: false).X > _aetheryteButton.Width - 20;
        _aetheryteButton.TextTooltip = clipped && _aetheryteButton.IsEnabled ? $"Teleport to {_displayedAetheryte!.Name}" : string.Empty;
    }

    // Keep the buttons fixed and extend the fish list to the divider above the wrapped details.
    private void LayoutDetails(string text)
    {
        if (_details == null || _detailsDivider == null || _fishList == null)
        {
            return;
        }

        var bottom = ButtonRowY - DetailsBottomGap;
        var rowHeight = EntryNode.ItemHeight + _fishList.ItemSpacing;
        var minimumTop = _fishList.Y + rowHeight + DividerHeight + DetailsTopGap;
        var maxHeight = bottom - minimumTop;
        _details.Height = maxHeight;
        _details.String = text;
        var height = text.Length == 0 ? 0 : Math.Min(maxHeight, _details.GetTextDrawSize(considerScale: false).Y);
        var top = bottom - height;
        var dividerY = top - DetailsTopGap - DividerHeight;
        _fishList.Height = dividerY - _fishList.Y;
        _details.Position = new Vector2(_details.X, top);
        _details.Height = height;
        _detailsDivider.Position = new Vector2(_detailsDivider.X, dividerY);
    }

    private static string DescribeWeather(Fish fish)
    {
        if (!fish.FishRestrictions.HasFlag(FishRestrictions.Weather))
        {
            return "Any";
        }

        if (fish.CurrentWeather.Length == 0 && fish.PreviousWeather.Length == 0)
        {
            return "Unknown";
        }

        var current = string.Join(" or ", fish.CurrentWeather.Select(weather => weather.Name));
        return fish.PreviousWeather.Length == 0
            ? current
            : $"{string.Join(" or ", fish.PreviousWeather.Select(weather => weather.Name))} → {current}";
    }

    private void TeleportToDisplayedAetheryte()
    {
        if (!ClosingForUnload && _displayedAetheryte is { Id: not 0 } aetheryte)
        {
            Executor.TeleportToAetheryte(aetheryte);
        }
    }

    private sealed class Entry
    {
        public Entry(Interface.ExtendedFish fish)
        {
            Extended = fish;
            Name = fish.Data.Name[GatherBuddy.Language];
            Regions = fish.Data.FishingSpots.Select(RegionOf).Distinct().ToArray();
        }

        public Interface.ExtendedFish Extended { get; }
        public Fish Data => Extended.Data;
        public string Name { get; }
        public string[] Regions { get; }
        public FishingSpot? BestSpot { get; set; }
        public string Availability { get; set; } = string.Empty;
        public long SortTime { get; set; }
        public TimeInterval Interval { get; set; } = TimeInterval.Never;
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

    private sealed class EntryNode : ListItemNode<Entry>, IListItemNode
    {
        public static float ItemHeight => 35;
        private readonly IconImageNode _icon;
        private readonly TextNode _name;
        private readonly TextNode _availability;
        private readonly SimpleImageNode _caught;
        private bool _collisionChanged;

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
            _availability = new TextNode
            {
                Position = new Vector2(38, 19),
                FontType = FontType.Axis,
                FontSize = 12,
                AlignmentType = AlignmentType.Left,
                TextColor = LevelColor,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            };
            _availability.AttachNode(this);
            // The same check mark the Gathering Log shows for a gathered item.
            _caught = new SimpleImageNode("ui/uld/GatheringNoteBook.uld", partId: 2, partSet: 13)
            {
                Position = new Vector2(12, 13),
                Size = new Vector2(24, 22),
                IsVisible = false,
            };
            _caught.AttachNode(this);
        }

        protected override void SetNodeData(Entry entry)
        {
            _collisionChanged = true;
            if (_icon.IconId != entry.Data.ItemData.Icon)
            {
                _icon.IconId = entry.Data.ItemData.Icon;
            }

            ItemTooltip = entry.Data.ItemData.RowId;
            _name.String = entry.Name;
            _availability.String = entry.Availability;
            _caught.IsVisible = entry.Data.InLog && GatherBuddy.FishLog.IsUnlocked(entry.Data);
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _collisionChanged = true;
            var textWidth = Math.Clamp(Width - 38, 0, 260);
            _name.Size = new Vector2(textWidth, 16);
            _availability.Size = new Vector2(textWidth, 14);
            var highlightX = _name.X - 4;
            SetRowHighlightBounds(this, new Vector2(highlightX, 2),
                new Vector2(Math.Max(0, Width - highlightX), Math.Max(0, Height - 4)));
        }

        public bool ConsumeCollisionChange()
        {
            var changed = _collisionChanged;
            _collisionChanged = false;
            return changed;
        }
    }
}
