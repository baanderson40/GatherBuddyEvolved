using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Classes;
using GatherBuddy.Enums;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;
using GatheringFont = FFXIVClientStructs.FFXIV.Component.GUI.FontType;

namespace GatherBuddy.Gui;

// Searchable filters: Patch, Bait and Folklore describe a fish; Zone, Hole and Aetheryte describe where it is caught.
// A native dropdown has no search box, so each filter is a button that opens one shared popup with a search field and
// a list of choices. When a region and location filters are all set, they must match the same spot.
internal sealed partial class FishingLogAddon
{
    private const string AllChoice = "All";
    private const string NoFolklore = "No folklore required";
    private const float PopupWidth = 180;
    private const float PopupHeight = 252;
    private static readonly Vector2 PopupParked = new(-2000, -2000);
    private static readonly Vector2 WindowSize = new(1012, 640);

    private readonly SearchFilter _patchFilter = new("Patch", entry: fish => PatchLabel(fish.Data.Patch));
    private readonly SearchFilter _baitFilter = new("Bait", entry: fish => fish.Extended.Bait[0].Name);
    private readonly SearchFilter _folkloreFilter = new("Folklore",
        entry: fish => fish.Data.Folklore.Length == 0 ? NoFolklore : fish.Data.Folklore);
    private readonly SearchFilter _aetheryteFilter = new("Aetheryte", spot: spot => spot.ClosestAetheryte?.Name);
    private readonly SearchFilter _holeFilter = new("Hole", spot: spot => spot.Name);
    private readonly SearchFilter _zoneFilter = new("Zone", spot: spot => spot.Territory.Name);

    private CollisionNode? _popupDismiss;
    private ResNode? _popup;
    private TextInputNode? _popupSearch;
    private ListNode<string, ChoiceNode>? _popupList;
    private SearchFilter? _activeFilter;

    private SearchFilter[] SearchFilters
        => [_patchFilter, _zoneFilter, _holeFilter, _aetheryteFilter, _folkloreFilter, _baitFilter];

    private bool HasLocationFilter
        => HasLocationFilterExcept(null);

    private bool HasLocationFilterExcept(SearchFilter? except)
        => _region != null
         || (_zoneFilter != except && _zoneFilter.Value != null)
         || (_holeFilter != except && _holeFilter.Value != null)
         || (_aetheryteFilter != except && _aetheryteFilter.Value != null);

    private bool SpotMatches(FishingSpot spot)
        => SpotMatches(spot, null);

    private bool SpotMatches(FishingSpot spot, SearchFilter? except)
        => (_region == null || RegionOf(spot) == _region)
         && (_zoneFilter == except || _zoneFilter.Matches(spot))
         && (_holeFilter == except || _holeFilter.Matches(spot))
         && (_aetheryteFilter == except || _aetheryteFilter.Matches(spot));

    private bool MatchesFishFilters(Entry entry, SearchFilter? except)
        => (_patchFilter == except || _patchFilter.Matches(entry))
         && (_baitFilter == except || _baitFilter.Matches(entry))
         && (_folkloreFilter == except || _folkloreFilter.Matches(entry));

    private static string PatchLabel(Patch patch)
        => $"{patch.ToVersionString()} - {patch.ToPatchName()}";

    private IEnumerable<string> SearchChoices(SearchFilter filter)
    {
        // Ignore this filter's old value so the popup can offer alternatives under the other active filters.
        var now = GatherBuddy.Time.ServerTime;
        if (filter == _patchFilter)
        {
            return _entries.Where(entry => MatchesFilters(entry, now, filter))
                .Select(entry => entry.Data.Patch).Distinct().OrderBy(patch => patch).Select(PatchLabel);
        }

        var values = filter.EntryValue is { } entryValue
            ? _entries.Where(entry => MatchesFilters(entry, now, filter)).Select(entryValue)
            : _entries.Where(entry => MatchesBasicFilters(entry, filter))
                .SelectMany(entry => entry.Data.FishingSpots.Where(spot => SpotMatches(spot, filter))
                    .GroupBy(filter.SpotValue!)
                    .Where(group => _status == 0 || IsAvailableAt(entry, group, now) == (_status == 1))
                    .Select(group => group.Key));
        return values.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!)
            .Distinct().OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase);
    }

    // Built as the same dropdown the basic filters use, so it looks and sizes the same. Opening it shows the shared search
    // popup instead of the dropdown's own list.
    private StringDropDownNode MakeSearchButton(SearchFilter filter, ref float y)
    {
        var dropdown = new StringDropDownNode
        {
            Position = new Vector2(LeftX, y),
            Size = new Vector2(LeftWidth - 8, 26),
        };
        dropdown.OnCollapseToggled = collapsed =>
        {
            if (!collapsed)
            {
                dropdown.Collapse(false);
                OpenPopup(filter);
            }
        };
        filter.Button = dropdown;
        UpdateSearchButton(filter);
        y += 30;
        return filter.Button;
    }

    private static void UpdateSearchButton(SearchFilter filter)
    {
        if (filter.Button == null)
        {
            return;
        }

        filter.Button.LabelNode.String = $"{filter.Name}: {filter.Value ?? AllChoice}";
        filter.Button.TextTooltip = filter.Value ?? string.Empty;
    }

    // Added last, so the popup and the layer that closes it are drawn over everything else.
    private void AddSearchPopup()
    {
        // A hidden collision node still takes the mouse, so it has no size and sits off-screen until the popup opens.
        _popupDismiss = new CollisionNode { Size = Vector2.Zero, IsVisible = false };
        _popupDismiss.AddEvent(AtkEventType.MouseClick, ClosePopup);
        _popupDismiss.AddEvent(AtkEventType.MouseDown, ClosePopup);
        AddNode(_popupDismiss);

        _popup = new ResNode { Position = PopupParked, Size = new Vector2(PopupWidth, PopupHeight), IsVisible = false };
        new SimpleNineGridNode
        {
            Size = new Vector2(PopupWidth, PopupHeight),
            TexturePath = "ui/uld/ListB.tex",
            TextureCoordinates = Vector2.Zero,
            TextureSize = new Vector2(32, 32),
            TopOffset = 10, BottomOffset = 12, LeftOffset = 10, RightOffset = 10,
        }.AttachNode(_popup);
        _popupSearch = new TextInputNode { Position = new Vector2(8, 8), Size = new Vector2(PopupWidth - 16, 28) };
        _popupSearch.CurrentTextNode.TextColor = Vector4.One;
        _popupSearch.OnInputReceived = value => RefreshPopupChoices(value.ExtractText().Trim());
        _popupSearch.AttachNode(_popup);
        _popupList = new ListNode<string, ChoiceNode>
        {
            Position = new Vector2(8, 40),
            Size = new Vector2(PopupWidth - 16, 200),
            PlaceholderString = "No matches.",
            SelectOnNavigation = false,
            OnOptionSelected = ApplyChoice,
        };
        _popupList.ScrollBarNode.HideWhenDisabled = true;
        _popupList.AttachNode(_popup);
        AddNode(_popup);
    }

    private void OpenPopup(SearchFilter filter)
    {
        if (_popup == null || _popupDismiss == null || _popupSearch == null)
        {
            return;
        }

        _activeFilter = filter;
        filter.Choices = [AllChoice, .. SearchChoices(filter)];
        _popupSearch.SetValueSilent(string.Empty);
        RefreshPopupChoices(string.Empty);
        var top = filter.Button!.Y + 28;
        _popup.Position = new Vector2(LeftX, Math.Min(top, 630 - PopupHeight));
        // Covers the window to the right of the filter column, so a click anywhere else closes the popup, while a click on
        // another filter reaches it directly and opens its popup in the same click.
        var dismissX = LeftX + LeftWidth;
        _popupDismiss.Position = new Vector2(dismissX, 0);
        _popupDismiss.Size = new Vector2(WindowSize.X - dismissX, WindowSize.Y);
        _popup.IsVisible = _popupDismiss.IsVisible = true;
        RefreshCollisionNodes();
    }

    private void ClosePopup()
    {
        if (_popup == null || _popupDismiss == null || !_popup.IsVisible)
        {
            return;
        }

        _popup.IsVisible = _popupDismiss.IsVisible = false;
        _popup.Position = PopupParked;
        _popupDismiss.Size = Vector2.Zero;
        _activeFilter = null;
        RefreshCollisionNodes();
    }

    private void RefreshPopupChoices(string text)
    {
        if (_activeFilter is not { } filter || _popupList == null)
        {
            return;
        }

        _popupList.ClearSelection();
        _popupList.Options = filter.Choices
            .Where(choice => choice == AllChoice || choice.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        var current = filter.Value ?? AllChoice;
        if (_popupList.Options.Contains(current))
        {
            _popupList.SelectedOptions.Add(current);
            _popupList.Update();
        }

        _popupList.ResetScroll();
        RefreshCollisionNodes();
    }

    private void ApplyChoice(string choice)
    {
        if (_activeFilter is not { } filter)
        {
            return;
        }

        filter.Value = choice == AllChoice ? null : choice;
        UpdateSearchButton(filter);
        ClosePopup();
        Filter();
    }

    private void ClearSearchPopup()
    {
        _popupDismiss = null;
        _popup = null;
        _popupSearch = null;
        _popupList = null;
        _activeFilter = null;
        foreach (var filter in SearchFilters)
        {
            filter.Button = null;
        }
    }

    private sealed class SearchFilter
    {
        public SearchFilter(string name, Func<Entry, string>? entry = null, Func<FishingSpot, string?>? spot = null)
        {
            Name = name;
            EntryValue = entry;
            SpotValue = spot;
        }

        public string Name { get; }
        public Func<Entry, string>? EntryValue { get; }
        public Func<FishingSpot, string?>? SpotValue { get; }
        public string[] Choices { get; set; } = [AllChoice];

        /// <summary>The chosen value, or null for All. Kept across reopening the window.</summary>
        public string? Value { get; set; }

        public StringDropDownNode? Button { get; set; }

        public bool Matches(Entry fish)
            => Value == null || EntryValue == null || EntryValue(fish) == Value;

        public bool Matches(FishingSpot spot)
            => Value == null || SpotValue == null || SpotValue(spot) == Value;
    }

    private sealed class ChoiceNode : ListItemNode<string>, IListItemNode
    {
        public static float ItemHeight => 20;
        private readonly TextNode _label;

        public ChoiceNode()
        {
            _label = new TextNode
            {
                Position = new Vector2(8, 0),
                FontType = GatheringFont.Axis,
                FontSize = 12,
                AlignmentType = AlignmentType.Left,
                TextColor = JournalTextColor,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            };
            _label.AttachNode(this);
        }

        protected override void SetNodeData(string choice)
            => _label.String = choice;

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Size = new Vector2(Math.Max(0, Width - 8), Height);
        }
    }
}
