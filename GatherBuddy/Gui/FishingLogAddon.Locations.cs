using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Classes;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Simplified;

namespace GatherBuddy.Gui;

// Zone and Fishing Hole dropdowns above the map. They list where the selected fish is caught (respecting the region
// and location filters); choosing a hole opens the game map on it.
internal sealed partial class FishingLogAddon
{
    // The map pane starts a few pixels right of the 512-wide window frame, as the stock one did, and spans the frame's
    // full height. The dropdowns sit in its header; the stock map shows beneath them.
    private const float PaneX = 514;
    private const float PaneWidth = 1012 - PaneX;
    private const float PaneHeight = 640;
    private const float PaneInset = 8;
    // Measured from the stock pane: its map component starts 10 px inside the pane on every side.
    private const float HeaderLeft = PaneX;
    private const float HeaderWidth = 488;
    private const float HeaderTop = 6;
    private const float HeaderHeight = 30;
    private const float DropdownTop = HeaderTop + (HeaderHeight - 26) / 2;
    private const float StripX = HeaderLeft + PaneInset;
    private const float StripWidth = HeaderWidth - 2 * PaneInset;

    private TextNode? _paneNotice;
    private SimpleNineGridNode? _paneBackdrop;
    private ImGuiImageNode? _snapshotNode;
    private StringDropDownNode? _zoneDropdown;
    private StringDropDownNode? _holeDropdown;
    private List<FishingSpot> _zoneSpots = [];
    private List<string> _holeNames = [];
    private string? _zone;

    private void AddLocationControls()
    {
        // Behind the stock map pane while it has no map to show: the panel texture the search box uses, dark with rounded
        // corners like the window frame. The pane is revealed over it once a location is verified.
        _paneBackdrop = new SimpleNineGridNode
        {
            Position = new Vector2(PaneX, 0),
            Size = new Vector2(PaneWidth, PaneHeight),
            TexturePath = "ui/uld/BgParts.tex",
            TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16),
            Offsets = new Vector4(7),
        };
        AddNode(_paneBackdrop);
        // The last verified map, held over the pane while the stock log changes maps underneath it.
        _snapshotNode = new ImGuiImageNode { IsVisible = false };
        AddNode(_snapshotNode);
        // A header bar over the stock one, tall enough for the dropdowns. Its bottom edge is where the map artwork (and
        // the snapshot held over it) starts, so the strip under the stock bar is never left empty.
        // A vertical gradient, lighter at the top, in strips.
        const int strips = 8;
        for (var i = 0; i < strips; i++)
        {
            var shade = 0.30f - 0.13f * i / (strips - 1);
            AddNode(new ColorImageNode
            {
                Position = new Vector2(HeaderLeft, HeaderTop + HeaderHeight * i / strips),
                Size = new Vector2(HeaderWidth, MathF.Ceiling(HeaderHeight / strips)),
                Color = new Vector4(shade, shade, shade, 1f),
            });
        }

        var dropdownWidth = StripWidth / 2 - 4;
        _zoneDropdown = new StringDropDownNode
        {
            Position = new Vector2(StripX, DropdownTop),
            Size = new Vector2(dropdownWidth, 26),
            OnOptionSelected = SelectZone,
        };
        _holeDropdown = new StringDropDownNode
        {
            Position = new Vector2(StripX + dropdownWidth + 8, DropdownTop),
            Size = new Vector2(dropdownWidth, 26),
            OnOptionSelected = SelectHole,
        };
        AddNode(_zoneDropdown);
        AddNode(_holeDropdown);
        {
            // Shown over the pane when the stock map cannot show the selected location.
            _paneNotice = new TextNode
            {
                Position = new Vector2(StripX + 12, 120),
                Size = new Vector2(StripWidth - 24, 80),
                FontType = FontType.Axis,
                FontSize = 14,
                TextColor = JournalTextColor,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Emboss | TextFlags.MultiLine | TextFlags.WordWrap,
                IsVisible = false,
            };
            AddNode(_paneNotice);
        }

    }

    private void ClearLocationControls()
    {
        _paneBackdrop = null;
        _snapshotNode = null;
        _snapshotReady = false;
        _snapshotRevision = -1;
        _paneNotice = null;
        _zoneDropdown = null;
        _holeDropdown = null;
        _zoneSpots.Clear();
        _holeNames.Clear();
        _zone = null;
    }

    private List<FishingSpot> MatchingSpots()
        => _selected?.Data.FishingSpots.Where(SpotMatches).ToList() ?? [];

    // Rebuilds both dropdowns for the selected fish, keeping the hole if it still applies.
    private void RefreshHoles(FishingSpot? prefer)
    {
        var spots = MatchingSpots();
        var best = _selected?.BestSpot;
        var spot = prefer != null && spots.Contains(prefer) ? prefer
            : best != null && spots.Contains(best) ? best
            : spots.FirstOrDefault();
        _zone = spot?.Territory.Name;
        _selectedSpot = spot;
        FillZones(spots);
        FillHoles(spots);
    }

    // A popup that is open when its options are replaced is rebuilt in place, and ends up in the window's corner instead
    // of under its button. Closing it first means the next click opens it where it belongs.
    private void CollapseDropdowns(bool restoreFocus = true)
    {
        CollapseDropdown(_zoneDropdown, restoreFocus);
        CollapseDropdown(_holeDropdown, restoreFocus);
    }

    // Collapsing takes the focus for the dropdown. When the log is closing its menus because it lost focus, that focus is
    // given straight back up, so closing a menu does not pull the focus back to the log.
    private static void CollapseDropdown(StringDropDownNode? dropdown, bool restoreFocus)
    {
        if (dropdown == null || dropdown.IsCollapsed)
        {
            return;
        }

        dropdown.Collapse(false);
        if (!restoreFocus)
        {
            dropdown.ClearFocus();
        }
    }

    private void FillZones(List<FishingSpot> spots)
    {
        if (_zoneDropdown == null)
        {
            return;
        }

        _zoneDropdown.Collapse(false);

        var zones = spots.Select(spot => spot.Territory.Name).Distinct()
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToList();
        _zoneDropdown.Options = zones;
        if (_zone != null)
        {
            _zoneDropdown.SelectedOption = _zone;
        }

        _zoneDropdown.LabelNode.String = $"Zone: {_zone ?? "-"}";
    }

    private void FillHoles(List<FishingSpot> spots)
    {
        if (_holeDropdown == null)
        {
            return;
        }

        _holeDropdown.Collapse(false);
        _zoneSpots = spots.Where(spot => spot.Territory.Name == _zone)
            .OrderBy(spot => spot.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        // Two holes can share a name; the number keeps the options distinct.
        _holeNames = _zoneSpots.Select((spot, index) => _zoneSpots.Count(other => other.Name == spot.Name) > 1
            ? $"{spot.Name} ({index + 1})" : spot.Name).ToList();
        _holeDropdown.Options = [.. _holeNames];
        var current = _selectedSpot == null ? -1 : _zoneSpots.IndexOf(_selectedSpot);
        if (current >= 0)
        {
            _holeDropdown.SelectedOption = _holeNames[current];
        }

        _holeDropdown.LabelNode.String = $"Hole: {(current >= 0 ? _holeNames[current] : "-")}";
    }

    private void SelectZone(string zone)
    {
        if (ClosingForUnload)
        {
            return;
        }

        _zone = zone;
        var spots = MatchingSpots();
        var inZone = spots.Where(spot => spot.Territory.Name == zone).ToList();
        var best = _selected?.BestSpot;
        _selectedSpot = best != null && inZone.Contains(best) ? best : inZone.FirstOrDefault();
        FillZones(spots);
        FillHoles(spots);
        if (_selectedSpot != null)
        {
            SelectSpot(_selectedSpot);
        }
    }

    private void SelectHole(string name)
    {
        var index = _holeNames.IndexOf(name);
        if (index < 0 || ClosingForUnload)
        {
            return;
        }

        _selectedSpot = _zoneSpots[index];
        if (_holeDropdown != null)
        {
            _holeDropdown.LabelNode.String = $"Hole: {name}";
        }

        SelectSpot(_selectedSpot);
    }
}
