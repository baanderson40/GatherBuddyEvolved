using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Time;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;

namespace GatherBuddy.Gui;

/// <summary>
/// Weather Forecast Evolved: a native window, opened from Navigation, with the forecast of every zone. A zone filter and the
/// zone names are on the left and stay put; the weather columns are to the right, and a horizontal scroll bar moves them
/// a column at a time. One vertical list holds both, so a zone and its weather can not drift apart.
/// </summary>
internal sealed class WeatherForecastAddon : NativeAddon, IDockedPage
{
    internal const string PageId = "weather";

    private const int Periods = 12;
    private const float RowHeight = 34;
    private const float ZoneWidth = 190;
    private const float ColumnWidth = 118;
    private const float IconSize = 28;
    private static readonly Vector4 TextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    private static readonly Vector4 HeadingColor = new(160 / 255f, 160 / 255f, 160 / 255f, 1f);
    private static readonly Vector4 PreviousTint = new(1f, 0.3f, 0.3f, 0.14f);
    private static readonly Vector4 CurrentTint = new(0.3f, 1f, 0.3f, 0.14f);
    private static readonly Vector4 PreviousHeader = new(0.5f, 0.1f, 0.1f, 0.9f);
    private static readonly Vector4 CurrentHeader = new(0.1f, 0.45f, 0.1f, 0.9f);

    private readonly View _view = new();
    private readonly List<ZoneEntry> _entries = [];
    private readonly List<TextNode> _headerTimes = [];
    private readonly List<ColorImageNode> _headerBackgrounds = [];
    private ListNode<ZoneEntry, ZoneRow>? _list;
    private ScrollBarNode? _columnScroll;
    private string _filter = string.Empty;
    private bool _dirty = true;
    private bool _closingForUnload;

    [SetsRequiredMembers]
    public WeatherForecastAddon()
    {
        InternalName = "GBEWeather";
        Title = "Weather Forecast Evolved";
        Subtitle = string.Empty;
        CreateWindowNode = static () =>
        {
            var window = new KamiToolKit.UI.Nodes.Components.WindowNode { NodeId = 2 };
            window.TitleNode.AddTextFlags(TextFlags.Emboss);
            return window;
        };
        Size = new Vector2(868, 600);
        DisableClamping = false;
        RememberClosePosition = true;
    }

    internal unsafe bool HasNativeInstance => InternalAddon != null;

    string IDockedPage.NavigationPageId => PageId;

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

    private void SetDirty()
        => _dirty = true;

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        GatherBuddy.Time.WeatherChanged += SetDirty;
        var origin = ContentStartPosition;
        var content = ContentSize;

        // The same background as the Gathering Log's Item Search, behind the heading and the input.
        AddNode(new SimpleNineGridNode
        {
            Position = origin + new Vector2(-4, 0), Size = new Vector2(ZoneWidth, 56),
            TexturePath = "ui/uld/BgParts.tex", TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16), Offsets = new Vector4(7),
        });
        var heading = new TextNode
        {
            Position = origin, Size = new Vector2(ZoneWidth, 24), String = "Zone Filter",
            FontType = FontType.Jupiter, FontSize = 20, AlignmentType = AlignmentType.Left,
            TextColor = HeadingColor, TextOutlineColor = new Vector4(0, 0, 0, 1), TextFlags = TextFlags.Emboss,
        };
        AddNode(heading);
        var search = new TextInputNode
        {
            Position = origin + new Vector2(0, 26), Size = new Vector2(ZoneWidth - 8, 28),
        };
        search.CurrentTextNode.TextColor = Vector4.One;
        search.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        search.OnInputReceived = value =>
        {
            _filter = value.ExtractText().Trim();
            ApplyFilter();
        };
        AddNode(search);

        // The times sit beside the filter, so the zone list can start right under it.
        var headerY = origin.Y + 32;

        // Whole columns fit; the rest are reached with the scroll bar.
        var weatherWidth = content.X - ZoneWidth - 14;
        _view.VisibleColumns = Math.Clamp((int)(weatherWidth / ColumnWidth), 1, Periods);
        _view.FirstColumn = 0;
        var weatherX = origin.X + ZoneWidth;
        for (var i = 0; i < _view.VisibleColumns; i++)
        {
            var x = weatherX + i * ColumnWidth;
            var background = new ColorImageNode { Position = new Vector2(x, headerY), Size = new Vector2(ColumnWidth - 2, 22), Color = Vector4.Zero };
            _headerBackgrounds.Add(background);
            AddNode(background);
            var time = new TextNode
            {
                Position = new Vector2(x, headerY), Size = new Vector2(ColumnWidth - 2, 22),
                FontType = FontType.Axis, FontSize = 14, AlignmentType = AlignmentType.Center,
                TextColor = TextColor, TextOutlineColor = new Vector4(0, 0, 0, 1), TextFlags = TextFlags.Emboss,
            };
            _headerTimes.Add(time);
            AddNode(time);
        }

        var listY = origin.Y + 58;
        // Fixed divider between the zone names and the forecast, like the Gathering Log's.
        AddNode(new VerticalLineNode { Position = new Vector2(origin.X + ZoneWidth - 4, origin.Y), Width = 4, Height = content.Y });
        var scrollHeight = 14f;
        _list = new ListNode<ZoneEntry, ZoneRow>
        {
            EnableSelection = false,
            AutoResetScroll = false,
            Position = new Vector2(origin.X, listY),
            Size = new Vector2(content.X, origin.Y + content.Y - listY - scrollHeight - 6),
            PlaceholderString = "No matching zones.",
            NodeReferenceData = _view,
        };
        _list.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_list);

        _columnScroll = new ScrollBarNode
        {
            IsHorizontal = true,
            Position = new Vector2(weatherX, origin.Y + content.Y - scrollHeight),
            Size = new Vector2(_view.VisibleColumns * ColumnWidth, scrollHeight),
            ScrollSpeed = (int)ColumnWidth,
            HideWhenDisabled = true,
            OnScrollChanged = position =>
            {
                var first = Math.Clamp((int)Math.Round(position / ColumnWidth), 0, Periods - _view.VisibleColumns);
                if (first != _view.FirstColumn)
                {
                    _view.FirstColumn = first;
                    Redraw();
                }
            },
        };
        AddNode(_columnScroll);
        _columnScroll.UpdateScrollParams(_view.VisibleColumns * ColumnWidth, Periods * ColumnWidth);
        _dirty = true;
        Refresh();
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || _list == null)
        {
            return;
        }

        if (_dirty)
        {
            Refresh();
        }
    }

    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        GatherBuddy.Time.WeatherChanged -= SetDirty;
        _list = null;
        _columnScroll = null;
        _headerTimes.Clear();
        _headerBackgrounds.Clear();
        _entries.Clear();
    }

    // Reads the forecast again: at the start, and each time the weather changes.
    private void Refresh()
    {
        _dirty = false;
        _entries.Clear();
        foreach (var timeline in GatherBuddy.WeatherManager.UniqueZones)
        {
            timeline.Update(Periods);
            _entries.Add(new ZoneEntry(timeline.Territory.Name,
                [.. Enumerable.Range(0, Periods).Select(i => timeline.List[i].Weather)]));
        }

        ApplyFilter();
        UpdateHeader();
    }

    private void ApplyFilter()
    {
        if (_list == null)
        {
            return;
        }

        _list.Options = _filter.Length == 0
            ? [.. _entries]
            : [.. _entries.Where(entry => entry.Zone.Contains(_filter, StringComparison.CurrentCultureIgnoreCase))];
    }

    // The columns shown changed: the header times and every visible row follow.
    private void Redraw()
    {
        UpdateHeader();
        _list?.Update();
    }

    // Times are the start of each weather, in local time. The first two columns are the last and the current weather.
    private void UpdateHeader()
    {
        var sync = GatherBuddy.Time.ServerTime.SyncToEorzeaWeather();
        for (var i = 0; i < _headerTimes.Count; i++)
        {
            var period = _view.FirstColumn + i;
            // The last and the current weather are shaded, as in the ImGui table.
            _headerBackgrounds[i].Color = period == 0 ? PreviousHeader : period == 1 ? CurrentHeader : Vector4.Zero;
            _headerTimes[i].String = sync.AddEorzeaHours((period - 1) * 8).LocalTime.TimeOfDay.ToString(@"hh\:mm\:ss");
        }
    }

    private sealed class View
    {
        public int FirstColumn;
        public int VisibleColumns = 1;
    }

    private sealed class ZoneEntry(string zone, Structs.Weather[] weathers)
    {
        public string Zone { get; } = zone;
        public Structs.Weather[] Weathers { get; } = weathers;
    }

    private sealed class ZoneRow : ListItemNode<ZoneEntry>, IListItemNode
    {
        public static float ItemHeight => RowHeight;
        private readonly TextNode _zone;
        private readonly ColorImageNode _previous;
        private readonly ColorImageNode _current;
        private readonly IconImageNode[] _icons = new IconImageNode[Periods];
        private readonly TextNode[] _names = new TextNode[Periods];

        public ZoneRow()
        {
            _previous = new ColorImageNode { Color = PreviousTint, IsVisible = false };
            _previous.AttachNode(this);
            _current = new ColorImageNode { Color = CurrentTint, IsVisible = false };
            _current.AttachNode(this);
            _zone = new TextNode
            {
                Position = new Vector2(6, 7), Size = new Vector2(ZoneWidth - 10, 20),
                FontType = FontType.Axis, FontSize = 14, AlignmentType = AlignmentType.Left,
                TextColor = TextColor, TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            };
            _zone.AttachNode(this);
            for (var i = 0; i < Periods; i++)
            {
                _icons[i] = new IconImageNode { Size = new Vector2(IconSize, IconSize), IsVisible = false };
                _icons[i].AttachNode(this);
                _names[i] = new TextNode
                {
                    Size = new Vector2(ColumnWidth - IconSize - 8, 20),
                    FontType = FontType.Axis, FontSize = 14, AlignmentType = AlignmentType.Left,
                    TextColor = TextColor, TextOutlineColor = new Vector4(0, 0, 0, 1),
                    TextFlags = TextFlags.Ellipsis | TextFlags.Emboss, IsVisible = false,
                };
                _names[i].AttachNode(this);
            }
        }

        protected override void SetNodeData(ZoneEntry entry)
        {
            var view = ReferenceData as View ?? new View();
            _zone.String = entry.Zone;
            for (var i = 0; i < Periods; i++)
            {
                var shown = i >= view.FirstColumn && i < view.FirstColumn + view.VisibleColumns;
                _icons[i].IsVisible = _names[i].IsVisible = shown;
                if (!shown)
                {
                    continue;
                }

                var x = ZoneWidth + (i - view.FirstColumn) * ColumnWidth;
                _icons[i].Position = new Vector2(x + 2, 3);
                _icons[i].IconId = (uint)entry.Weathers[i].Icon;
                _names[i].Position = new Vector2(x + IconSize + 6, 7);
                _names[i].String = entry.Weathers[i].Name;
            }

            Tint(_previous, 0, view);
            Tint(_current, 1, view);
        }

        // The last and the current weather are shaded when their column is on screen.
        private static void Tint(ColorImageNode node, int period, View view)
        {
            var shown = period >= view.FirstColumn && period < view.FirstColumn + view.VisibleColumns;
            node.IsVisible = shown;
            if (shown)
            {
                node.Position = new Vector2(ZoneWidth + (period - view.FirstColumn) * ColumnWidth, 0);
                node.Size = new Vector2(ColumnWidth - 2, RowHeight - 1);
            }
        }
    }
}
