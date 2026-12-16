using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Classes;
using GatherBuddy.CustomInfo;
using GatherBuddy.Enums;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Structs;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;

namespace GatherBuddy.Gui;

/// <summary>
/// Locations Evolved: a native window, opened from Navigation, to browse every gathering node and fishing spot and edit
/// the custom aetheryte, coordinates, radius and waymarks stored for it. It edits the same locations, through the same
/// <see cref="LocationManager"/>, as the ImGui Locations page, so both always agree.
/// </summary>
internal sealed class LocationsAddon : NativeAddon, IDockedPage
{
    internal const string PageId = "locations";

    private const float LeftWidth = 300;
    private const float RowHeight = 36;
    private const float PopupWidth = 240;
    private const float PopupHeight = 252;
    private const string NoAetheryte = "None";
    private static readonly Vector2 PopupParked = new(-2000, -2000);
    private static readonly Vector4 TextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    private static readonly Vector4 HeadingColor = new(160 / 255f, 160 / 255f, 160 / 255f, 1f);
    private static readonly Vector4 ChangedColor = new(1f, 0.82f, 0.35f, 1f);
    private static readonly Vector4 Outline = new(0, 0, 0, 1);
    private static readonly string[] TypeOptions =
        ["All types", "Mining", "Quarrying", "Logging", "Harvesting", "Spearfishing", "Fishing"];
    private static readonly string[] MarkerOptions = ["Any markers", "With markers", "Without markers"];

    private readonly LocationManager _manager;
    private readonly List<ILocation> _locations;
    private readonly Dictionary<ILocation, string> _searchText = [];
    private readonly Dictionary<string, Aetheryte> _aetherytes;
    private ListNode<ILocation, LocationRow>? _list;
    private ListNode<string, ChoiceRow>? _items;
    private ResNode? _editor;
    private TextNode? _noSelection;
    private TextNode? _title;
    private TextNode? _subtitle;
    private TextNode? _aetheryteLabel;
    private TextNode? _xLabel;
    private TextNode? _yLabel;
    private TextNode? _radiusLabel;
    private TextNode? _markerLabel;
    private TextNode? _itemsHeading;
    private StringDropDownNode? _aetheryteButton;
    private TextInputNode? _xInput;
    private TextInputNode? _yInput;
    private TextInputNode? _radiusInput;
    private TextButtonNode? _aetheryteReset;
    private TextButtonNode? _xReset;
    private TextButtonNode? _yReset;
    private TextButtonNode? _radiusReset;
    private TextButtonNode? _storeMarkers;
    private TextButtonNode? _removeMarkers;
    private CollisionNode? _popupDismiss;
    private ResNode? _popup;
    private TextInputNode? _popupSearch;
    private ListNode<string, ChoiceRow>? _popupList;
    private string[] _aetheryteChoices = [];
    private ILocation? _selected;
    private string _search = string.Empty;
    private int _type;
    private int _markers;
    private int _lastWaymarkState = -1;
    private bool _closingForUnload;

    [SetsRequiredMembers]
    public LocationsAddon(LocationManager manager)
    {
        _manager = manager;
        _locations = [.. manager.AllLocations.OrderBy(location => location.Territory.Name).ThenBy(location => location.Name)];
        _aetherytes = [];
        foreach (var aetheryte in GatherBuddy.GameData.Aetherytes.Values.OrderBy(aetheryte => aetheryte.Name))
        {
            _aetherytes.TryAdd(aetheryte.Name, aetheryte);
        }

        InternalName = "GBELocations";
        Title = "Locations Evolved";
        Subtitle = string.Empty;
        CreateWindowNode = static () =>
        {
            var window = new WindowNode { NodeId = 2 };
            window.TitleNode.AddTextFlags(TextFlags.Emboss);
            return window;
        };
        Size = new Vector2(868, 600);
        DisableClamping = false;
        RememberClosePosition = true;
    }

    string IDockedPage.NavigationPageId => PageId;

    internal unsafe bool HasNativeInstance => InternalAddon != null;

    public unsafe bool TryGetBounds(out Vector2 position, out Vector2 size)
    {
        if (!IsOpen || InternalAddon == null)
        {
            position = size = default;
            return false;
        }

        position = new Vector2(InternalAddon->X, InternalAddon->Y);
        size = new Vector2(InternalAddon->GetScaledWidth(true), InternalAddon->GetScaledHeight(true));
        return true;
    }

    public void MoveTo(Vector2 position)
        => SetWindowPosition(position);

    internal void CloseForUnload()
    {
        _closingForUnload = true;
        if (HasNativeInstance)
        {
            Close();
        }
    }

    private static TextNode MakeText(string text, Vector2 position, Vector2 size, uint fontSize, Vector4 color,
        FontType font = FontType.Axis, AlignmentType alignment = AlignmentType.Left)
        => new()
        {
            Position = position, Size = size, String = text, FontType = font, FontSize = fontSize,
            AlignmentType = alignment, TextColor = color, TextOutlineColor = Outline,
            TextFlags = TextFlags.Emboss | TextFlags.Ellipsis,
        };

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        var origin = ContentStartPosition;
        var content = ContentSize;

        // Left pane: search, filters and the list.
        AddNode(new SimpleNineGridNode
        {
            Position = origin + new Vector2(-4, 0), Size = new Vector2(LeftWidth, 56),
            TexturePath = "ui/uld/BgParts.tex", TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16), Offsets = new Vector4(7),
        });
        AddNode(MakeText("Location Search", origin, new Vector2(LeftWidth - 12, 24), 20, HeadingColor, FontType.Jupiter));
        var search = new TextInputNode { Position = origin + new Vector2(0, 26), Size = new Vector2(LeftWidth - 12, 28) };
        search.CurrentTextNode.TextColor = Vector4.One;
        search.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        search.OnInputReceived = value =>
        {
            _search = value.ExtractText().Trim();
            ApplyFilter();
        };
        AddNode(search);

        var filterY = origin.Y + 62;
        AddNode(MakeFilter(TypeOptions, () => _type, index => _type = index, origin.X, filterY));
        AddNode(MakeFilter(MarkerOptions, () => _markers, index => _markers = index, origin.X, filterY + 30));

        var listY = filterY + 64;
        _list = new ListNode<ILocation, LocationRow>
        {
            Position = new Vector2(origin.X, listY),
            Size = new Vector2(LeftWidth - 4, origin.Y + content.Y - listY),
            PlaceholderString = "No matching locations.",
            OnOptionSelected = Select,
        };
        _list.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_list);
        AddNode(new VerticalLineNode { Position = new Vector2(origin.X + LeftWidth + 2, origin.Y), Width = 4, Height = content.Y });

        BuildEditor(origin + new Vector2(LeftWidth + 16, 0), new Vector2(content.X - LeftWidth - 16, content.Y));
        BuildPopup(origin, content);

        foreach (var location in _locations)
        {
            _searchText[location] = string.Join('\n',
                [location.Name, location.Territory.Name,
                    .. location.Gatherables.Select(gatherable => gatherable.Name[GatherBuddy.Language])]);
        }

        _aetheryteChoices = [NoAetheryte, .. _aetherytes.Keys];
        ApplyFilter();
        if (_selected != null)
        {
            _list.SelectedOptions.Add(_selected);
            ShowSelected();
        }
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || _selected == null)
        {
            return;
        }

        // The waymark buttons depend on where the player is and which markers are placed.
        var markers = GatherBuddy.WaymarkManager.GetWaymarks();
        var state = markers.CountSet * 2 + (Dalamud.ClientState.TerritoryType == _selected.Territory.Id ? 1 : 0)
            + _selected.Markers.CountSet * 1000;
        if (state != _lastWaymarkState)
        {
            _lastWaymarkState = state;
            UpdateMarkers();
        }
    }

    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        _list = null;
        _items = null;
        _editor = null;
        _noSelection = _title = _subtitle = _aetheryteLabel = _xLabel = _yLabel = _radiusLabel = _markerLabel = null;
        _itemsHeading = null;
        _aetheryteButton = null;
        _xInput = _yInput = _radiusInput = _popupSearch = null;
        _aetheryteReset = _xReset = _yReset = _radiusReset = _storeMarkers = _removeMarkers = null;
        _popupDismiss = null;
        _popup = null;
        _popupList = null;
        _searchText.Clear();
        _lastWaymarkState = -1;
    }

    private StringDropDownNode MakeFilter(string[] options, Func<int> get, Action<int> set, float x, float y)
    {
        var dropdown = new StringDropDownNode
        {
            Position = new Vector2(x, y), Size = new Vector2(LeftWidth - 12, 26),
            Options = [.. options], SelectedOption = options[get()],
        };
        dropdown.LabelNode.String = options[get()];
        dropdown.OnOptionSelected = value =>
        {
            var index = Array.IndexOf(options, value);
            if (index >= 0)
            {
                set(index);
                dropdown.LabelNode.String = value;
                ApplyFilter();
            }
        };
        return dropdown;
    }

    private void BuildEditor(Vector2 origin, Vector2 size)
    {
        _noSelection = MakeText("Select a location to edit it.", origin + new Vector2(0, 8), new Vector2(size.X, 24), 16,
            HeadingColor);
        AddNode(_noSelection);

        _editor = new ResNode { Position = origin, Size = size, IsVisible = false };
        _title = MakeText(string.Empty, new Vector2(0, 0), new Vector2(size.X, 26), 20, TextColor, FontType.Jupiter);
        _title.AttachNode(_editor);
        _subtitle = MakeText(string.Empty, new Vector2(0, 28), new Vector2(size.X, 20), 14, HeadingColor);
        _subtitle.AttachNode(_editor);

        const float labelWidth = 110;
        const float resetWidth = 64;
        var fieldX = labelWidth + 6;
        var y = 62f;
        _aetheryteLabel = Row("Aetheryte", y);
        _aetheryteButton = new StringDropDownNode { Position = new Vector2(fieldX, y), Size = new Vector2(260, 26) };
        _aetheryteButton.OnCollapseToggled = collapsed =>
        {
            if (!collapsed)
            {
                _aetheryteButton.Collapse(false);
                OpenPopup(_editor.Position + _aetheryteButton.Position + new Vector2(0, 28));
            }
        };
        _aetheryteButton.AttachNode(_editor);
        _aetheryteReset = ResetButton(new Vector2(fieldX + 268, y),
            () => _manager.SetAetheryte(_selected!, _selected!.DefaultAetheryte));

        y += 38;
        _xLabel = Row("X-Coord", y);
        _xInput = CoordInput(new Vector2(fieldX, y), value => _manager.SetXCoord(_selected!, value));
        _xReset = ResetButton(new Vector2(fieldX + 108, y), () => _manager.SetXCoord(_selected!, _selected!.DefaultXCoord));

        y += 38;
        _yLabel = Row("Y-Coord", y);
        _yInput = CoordInput(new Vector2(fieldX, y), value => _manager.SetYCoord(_selected!, value));
        _yReset = ResetButton(new Vector2(fieldX + 108, y), () => _manager.SetYCoord(_selected!, _selected!.DefaultYCoord));

        y += 38;
        _radiusLabel = Row("Radius", y);
        _radiusInput = new TextInputNode { Position = new Vector2(fieldX, y), Size = new Vector2(100, 28) };
        _radiusInput.CurrentTextNode.TextColor = Vector4.One;
        _radiusInput.OnInputComplete = value =>
        {
            if (_selected != null && int.TryParse(value.ExtractText().Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var radius) && radius is > 0 and <= IMarkable.RadiusMax)
            {
                _manager.SetRadius(_selected, (ushort)radius);
            }

            ShowSelected();
        };
        _radiusInput.AttachNode(_editor);
        _radiusReset = ResetButton(new Vector2(fieldX + 108, y), () => _manager.SetRadius(_selected!, _selected!.DefaultRadius));

        y += 38;
        _markerLabel = Row("Waymarks", y);
        _storeMarkers = new TextButtonNode
        {
            Position = new Vector2(fieldX, y), Size = new Vector2(190, 28), String = "Store Current Waymarks",
            OnClick = () =>
            {
                if (_selected != null)
                {
                    _manager.SetMarkers(_selected, GatherBuddy.WaymarkManager.GetWaymarks());
                    ShowSelected();
                }
            },
        };
        _storeMarkers.AttachNode(_editor);
        _removeMarkers = new TextButtonNode
        {
            Position = new Vector2(fieldX + 198, y), Size = new Vector2(150, 28), String = "Remove Stored",
            OnClick = () =>
            {
                if (_selected != null)
                {
                    _manager.SetMarkers(_selected, WaymarkSet.None);
                    ShowSelected();
                }
            },
        };
        _removeMarkers.AttachNode(_editor);

        y += 48;
        _itemsHeading = MakeText("Found here", new Vector2(0, y), new Vector2(size.X, 24), 20, HeadingColor, FontType.Jupiter);
        _itemsHeading.AttachNode(_editor);
        _items = new ListNode<string, ChoiceRow>
        {
            Position = new Vector2(0, y + 30), Size = new Vector2(size.X, size.Y - y - 30),
            PlaceholderString = "Nothing recorded here.", EnableSelection = false,
        };
        _items.ScrollBarNode.HideWhenDisabled = true;
        _items.AttachNode(_editor);
        AddNode(_editor);

        TextNode Row(string text, float rowY)
        {
            var label = MakeText(text, new Vector2(0, rowY + 4), new Vector2(labelWidth, 20), 14, TextColor);
            label.AttachNode(_editor);
            return label;
        }

        TextButtonNode ResetButton(Vector2 position, Action action)
        {
            var button = new TextButtonNode { Position = position, Size = new Vector2(resetWidth, 28), String = "Reset" };
            button.OnClick = () =>
            {
                if (_selected != null)
                {
                    action();
                    ShowSelected();
                }
            };
            button.AttachNode(_editor);
            return button;
        }

        TextInputNode CoordInput(Vector2 position, Action<int> commit)
        {
            var input = new TextInputNode { Position = position, Size = new Vector2(100, 28) };
            input.CurrentTextNode.TextColor = Vector4.One;
            input.OnInputComplete = value =>
            {
                // Coordinates are stored in hundredths. A value out of range or not a number is dropped.
                if (_selected != null && double.TryParse(value.ExtractText().Trim().Replace(',', '.'),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    commit((int)Math.Round(number * 100));
                }

                ShowSelected();
            };
            input.AttachNode(_editor);
            return input;
        }
    }

    private void BuildPopup(Vector2 origin, Vector2 content)
    {
        // A hidden collision node still takes the mouse, so it has no size and sits off-screen until the popup opens.
        _popupDismiss = new CollisionNode { Size = Vector2.Zero, IsVisible = false };
        _popupDismiss.AddEvent(AtkEventType.MouseClick, ClosePopup);
        _popupDismiss.AddEvent(AtkEventType.MouseDown, ClosePopup);
        AddNode(_popupDismiss);

        _popup = new ResNode { Position = PopupParked, Size = new Vector2(PopupWidth, PopupHeight), IsVisible = false };
        new SimpleNineGridNode
        {
            Size = new Vector2(PopupWidth, PopupHeight), TexturePath = "ui/uld/ListB.tex",
            TextureCoordinates = Vector2.Zero, TextureSize = new Vector2(32, 32),
            TopOffset = 10, BottomOffset = 12, LeftOffset = 10, RightOffset = 10,
        }.AttachNode(_popup);
        _popupSearch = new TextInputNode { Position = new Vector2(8, 8), Size = new Vector2(PopupWidth - 16, 28) };
        _popupSearch.CurrentTextNode.TextColor = Vector4.One;
        _popupSearch.OnInputReceived = value => RefreshPopup(value.ExtractText().Trim());
        _popupSearch.AttachNode(_popup);
        _popupList = new ListNode<string, ChoiceRow>
        {
            Position = new Vector2(8, 40), Size = new Vector2(PopupWidth - 16, 200),
            PlaceholderString = "No matches.", SelectOnNavigation = false, OnOptionSelected = ApplyAetheryte,
        };
        _popupList.ScrollBarNode.HideWhenDisabled = true;
        _popupList.AttachNode(_popup);
        AddNode(_popup);
        _popupOrigin = (origin, content);
    }

    private (Vector2 Origin, Vector2 Content) _popupOrigin;

    private void OpenPopup(Vector2 windowPosition)
    {
        if (_popup == null || _popupDismiss == null || _popupSearch == null || _selected == null)
        {
            return;
        }

        var (origin, content) = _popupOrigin;
        _popupSearch.SetValueSilent(string.Empty);
        RefreshPopup(string.Empty);
        var position = origin + windowPosition;
        _popup.Position = new Vector2(position.X, Math.Min(position.Y, origin.Y + content.Y - PopupHeight));
        // Covers the whole window, so a click anywhere else closes the popup.
        _popupDismiss.Position = origin;
        _popupDismiss.Size = content;
        _popup.IsVisible = _popupDismiss.IsVisible = true;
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
    }

    private void RefreshPopup(string text)
    {
        if (_popupList == null || _selected == null)
        {
            return;
        }

        _popupList.ClearSelection();
        _popupList.Options = _aetheryteChoices
            .Where(choice => choice == NoAetheryte || choice.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        var current = _selected.ClosestAetheryte?.Name ?? NoAetheryte;
        if (_popupList.Options.Contains(current))
        {
            _popupList.SelectedOptions.Add(current);
            _popupList.Update();
        }

        _popupList.ResetScroll();
    }

    private void ApplyAetheryte(string choice)
    {
        if (_selected != null)
        {
            _manager.SetAetheryte(_selected, choice != NoAetheryte && _aetherytes.TryGetValue(choice, out var aetheryte)
                ? aetheryte : null);
        }

        ClosePopup();
        ShowSelected();
    }

    private bool Matches(ILocation location)
    {
        if (_search.Length > 0 && !_searchText[location].Contains(_search, StringComparison.CurrentCultureIgnoreCase))
        {
            return false;
        }

        var typeMatches = _type switch
        {
            1 => location.GatheringType == GatheringType.Mining,
            2 => location.GatheringType == GatheringType.Quarrying,
            3 => location.GatheringType == GatheringType.Logging,
            4 => location.GatheringType == GatheringType.Harvesting,
            5 => location.GatheringType == GatheringType.Spearfishing,
            6 => location.GatheringType == GatheringType.Fisher,
            _ => true,
        };
        return typeMatches && _markers switch
        {
            1 => location.Markers.CountSet > 0,
            2 => location.Markers.CountSet == 0,
            _ => true,
        };
    }

    private void ApplyFilter()
    {
        if (_list == null)
        {
            return;
        }

        _list.Options = [.. _locations.Where(Matches)];
        if (_selected != null && _list.Options.Contains(_selected))
        {
            _list.SelectedOptions.Clear();
            _list.SelectedOptions.Add(_selected);
            _list.Update();
        }
    }

    private void Select(ILocation location)
    {
        ClosePopup();
        _selected = location;
        _lastWaymarkState = -1;
        ShowSelected();
    }

    // Shows the selected location's current values, such as after an edit: the inputs reflect what was stored.
    private void ShowSelected()
    {
        if (_editor == null || _noSelection == null)
        {
            return;
        }

        var location = _selected;
        _editor.IsVisible = location != null;
        _noSelection.IsVisible = location == null;
        if (location == null)
        {
            return;
        }

        _title!.String = location.Name;
        var level = location is GatheringNode node ? $"  -  Level {node.Level}" : string.Empty;
        _subtitle!.String = $"{location.Territory.Name}  -  {TypeName(location.GatheringType)}{level}";

        var aetheryteChanged = location.DefaultAetheryte != location.ClosestAetheryte;
        _aetheryteButton!.LabelNode.String = location.ClosestAetheryte?.Name ?? NoAetheryte;
        Mark(_aetheryteLabel!, _aetheryteReset!, aetheryteChanged);
        _xInput!.SetValueSilent((location.IntegralXCoord / 100f).ToString("0.00", CultureInfo.InvariantCulture));
        Mark(_xLabel!, _xReset!, location.DefaultXCoord != location.IntegralXCoord);
        _yInput!.SetValueSilent((location.IntegralYCoord / 100f).ToString("0.00", CultureInfo.InvariantCulture));
        Mark(_yLabel!, _yReset!, location.DefaultYCoord != location.IntegralYCoord);
        _radiusInput!.SetValueSilent(location.Radius.ToString(CultureInfo.InvariantCulture));
        Mark(_radiusLabel!, _radiusReset!, location.DefaultRadius != location.Radius);

        _items!.Options = [.. location.Gatherables.Select(gatherable => gatherable.Name[GatherBuddy.Language])
            .Distinct().OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)];
        UpdateMarkers();
        _list?.Update();
    }

    private static void Mark(TextNode label, TextButtonNode reset, bool changed)
    {
        label.TextColor = changed ? ChangedColor : TextColor;
        reset.IsEnabled = changed;
    }

    private void UpdateMarkers()
    {
        if (_selected == null || _markerLabel == null)
        {
            return;
        }

        var stored = _selected.Markers.CountSet;
        var placed = GatherBuddy.WaymarkManager.GetWaymarks().CountSet;
        var inZone = Dalamud.ClientState.TerritoryType == _selected.Territory.Id;
        _markerLabel.String = stored == 0 ? "Waymarks" : $"Waymarks ({stored})";
        _markerLabel.TextColor = stored > 0 ? ChangedColor : TextColor;
        _storeMarkers!.IsEnabled = inZone && placed > 0;
        _removeMarkers!.IsEnabled = stored > 0;
    }

    private static string TypeName(GatheringType type)
        => type == GatheringType.Fisher ? "Fishing" : type.ToString();

    private sealed class LocationRow : ListItemNode<ILocation>, IListItemNode
    {
        public static float ItemHeight => RowHeight;
        private readonly TextNode _name;
        private readonly TextNode _detail;

        public LocationRow()
        {
            _name = MakeText(string.Empty, new Vector2(8, 2), new Vector2(250, 18), 14, TextColor);
            _name.AttachNode(this);
            _detail = MakeText(string.Empty, new Vector2(8, 19), new Vector2(250, 16), 12, HeadingColor);
            _detail.AttachNode(this);
        }

        protected override void SetNodeData(ILocation location)
        {
            _name.String = location.Name;
            _detail.String = $"{location.Territory.Name}  -  {TypeName(location.GatheringType)}";
            // A location with anything customised is marked in gold in the list.
            var changed = location.DefaultAetheryte != location.ClosestAetheryte
             || location.DefaultXCoord != location.IntegralXCoord || location.DefaultYCoord != location.IntegralYCoord
             || location.DefaultRadius != location.Radius || location.Markers.AnySet;
            _name.TextColor = changed ? ChangedColor : TextColor;
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _name.Size = new Vector2(Math.Max(0, Width - 12), 18);
            _detail.Size = new Vector2(Math.Max(0, Width - 12), 16);
        }
    }

    private sealed class ChoiceRow : ListItemNode<string>, IListItemNode
    {
        public static float ItemHeight => 22;
        private readonly TextNode _label;

        public ChoiceRow()
        {
            _label = MakeText(string.Empty, new Vector2(8, 1), new Vector2(200, 20), 14, TextColor);
            _label.AttachNode(this);
        }

        protected override void SetNodeData(string choice)
            => _label.String = choice;

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Size = new Vector2(Math.Max(0, Width - 12), 20);
        }
    }
}
