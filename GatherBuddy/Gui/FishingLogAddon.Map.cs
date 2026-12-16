using System;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Classes;
using Maps = GatherBuddy.Utility.Maps;

namespace GatherBuddy.Gui;

// The map beside the log is the stock Fishing Log's own map pane. Choosing a fishing hole drives the stock Region list and
// Area tree to it (see StockFishingMap); the game keeps drawing, dragging and zooming the pane. Map opens the game's
// separate map on the exact spot.
internal sealed partial class FishingLogAddon
{
    private readonly StockFishingMap _stockMap = new();
    private bool _redockAfterShow;

    // The stock map is changed by sending the stock window events, and those take the focus from the Fish Search box. So
    // while that box has focus the map is left as it is, and the latest request is made when focus leaves it.
    private FishingSpot? _pendingMapSpot;
    // The search session lasts from the box getting focus (or the first letter) until Enter or until it loses focus, however
    // long the pause in between; nothing else ends it. A short grace after losing focus lets a focus that comes straight back
    // carry on.
    private bool _searchActive;
    private long _searchGraceUntil;
    private const long SearchGraceMs = 300;

    private void BeginSearch()
    {
        _searchActive = true;
    }

    private void EndSearch(long graceMs)
    {
        _searchActive = false;
        _searchGraceUntil = Environment.TickCount64 + graceMs;
    }

    private bool SearchEditing
        => _searchActive || Environment.TickCount64 < _searchGraceUntil;

    private void OpenSpotMap(FishingSpot spot)
    {
        if (SearchEditing)
        {
            _pendingMapSpot = spot;
            return;
        }

        _pendingMapSpot = null;
        _stockMap.Request(spot);
    }

    private void OpenPendingMap()
    {
        if (_pendingMapSpot is { } spot && !SearchEditing)
        {
            _pendingMapSpot = null;
            if (spot == _selectedSpot)
            {
                _stockMap.Request(spot);
            }
        }
    }

    // The game's map on a spot, left as the game draws it.
    private unsafe void OpenStandaloneMap(FishingSpot spot)
    {
        var (icon, _) = GatherBuddy.GameData.GatheringIcons[spot.GatheringType];
        Maps.OpenGatheringMap(AgentMap.Instance(), spot, icon, _selected?.Name ?? spot.Name);
    }

    // The stock log passes through other maps while it changes region or mode, and the pane is hidden for that. So the
    // map is not blank, a picture of the last verified map is held over the pane until the new one is verified and drawn.
    private const float SnapshotTop = HeaderTop + HeaderHeight;
    private const long SnapshotSettleMs = 300;
    private const long SnapshotHandOverMs = 120;
    private bool _snapshotReady;
    private bool _capturing;
    private int _snapshotRevision = -1;
    private long _stableAt;
    private long _shownAt;

    // Two parts of the stock map pane this log does not want: the area title block (node 18) and the pane's own close
    // button (node 16). Both are direct children of the pane (node 15). They are made transparent, not switched off:
    // switching them off took the whole map with it. The game can reset them when it refreshes, so this runs every
    // frame, and the original alpha is put back when the layout is detached.
    private const uint MapTitleNodeId = 18;
    private const uint MapCloseNodeId = 16;
    private readonly System.Collections.Generic.Dictionary<nint, byte> _fadedPaneNodes = [];

    // The pane itself is always left as the game draws it, so its gray frame and header stay put. Only the map component
    // (node 38) is made transparent while there is no verified map, with the snapshot drawn over it.
    private const uint MapContentNodeId = 38;
    private nint _mapContentNode;
    private byte _mapContentAlpha;

    private unsafe void FadeMapContent(AtkUnitBase* host, bool visible)
    {
        for (var pane = host->RootNode->ChildNode; pane != null; pane = pane->PrevSiblingNode)
        {
            if (pane->NodeId != StockMapPaneNodeId)
            {
                continue;
            }

            for (var child = pane->ChildNode; child != null; child = child->PrevSiblingNode)
            {
                if (child->NodeId != MapContentNodeId)
                {
                    continue;
                }

                if (!visible && child->Color.A != 0)
                {
                    _mapContentNode = (nint)child;
                    _mapContentAlpha = child->Color.A;
                    child->SetAlpha(0);
                }
                else if (visible && child->Color.A == 0 && _mapContentNode == (nint)child)
                {
                    child->SetAlpha(_mapContentAlpha);
                }

                return;
            }

            return;
        }
    }

    private unsafe void FadePaneChrome(AtkUnitBase* host)
    {
        for (var pane = host->RootNode->ChildNode; pane != null; pane = pane->PrevSiblingNode)
        {
            if (pane->NodeId != StockMapPaneNodeId)
            {
                continue;
            }

            for (var child = pane->ChildNode; child != null; child = child->PrevSiblingNode)
            {
                if (child->NodeId != MapTitleNodeId && child->NodeId != MapCloseNodeId)
                {
                    continue;
                }

                if (child->Color.A != 0)
                {
                    _fadedPaneNodes[(nint)child] = child->Color.A;
                    child->SetAlpha(0);
                }
            }

            return;
        }
    }

    private unsafe void RestorePaneChrome()
    {
        foreach (var (node, alpha) in _fadedPaneNodes)
        {
            ((AtkResNode*)node)->SetAlpha(alpha);
        }

        _fadedPaneNodes.Clear();
        if (_mapContentNode != 0)
        {
            ((AtkResNode*)_mapContentNode)->SetAlpha(_mapContentAlpha);
            _mapContentNode = 0;
        }
    }

    protected override unsafe void DrawLayout(AtkUnitBase* addon)
    {
        // A request under way is paused, not abandoned, while the search box is being used: its events take the focus.
        if (SearchEditing)
        {
            if (_stockMap.Busy)
            {
                _stockMap.Touch();
            }
        }
        else
        {
            _stockMap.Tick(addon);
        }

        FadePaneChrome(addon);
        FadeMapContent(addon, _stockMap.Showing);
        var now = Environment.TickCount64;
        var notice = _selectedSpot != null ? _stockMap.Notice : null;
        var showing = _stockMap.Showing;
        var stable = showing && !_stockMap.Busy;
        _stableAt = stable ? (_stableAt == 0 ? now : _stableAt) : 0;
        _shownAt = showing ? (_shownAt == 0 ? now : _shownAt) : 0;
        if (stable && now - _stableAt > SnapshotSettleMs && _snapshotRevision != _stockMap.Revision && !_capturing)
        {
            BeginSnapshot(addon);
        }

        var showSnapshot = _selectedSpot != null && _snapshotReady && notice == null
            && (!showing || now - _shownAt < SnapshotHandOverMs);
        if (_paneBackdrop != null)
        {
            // Under the pane only while it has nothing to show; with a snapshot held, the live frame and header stay.
            _paneBackdrop.IsVisible = !showing && !showSnapshot;
        }

        if (_snapshotNode != null)
        {
            // Over the pane while it is hidden, and for a moment after it is revealed so its artwork has drawn.
            _snapshotNode.IsVisible = showSnapshot;
        }

        if (_paneNotice != null)
        {
            _paneNotice.IsVisible = notice != null && !showing;
            if (notice != null && _paneNotice.String != notice)
            {
                _paneNotice.String = notice;
            }
        }
    }

    // Takes a picture of the pane (below the dropdown strip, which is drawn by this log and changes with the selection)
    // from the game's own render, before Dalamud's interface is drawn over it.
    private unsafe void BeginSnapshot(AtkUnitBase* host)
    {
        AtkResNode* pane = null;
        for (var node = host->RootNode->ChildNode; node != null; node = node->PrevSiblingNode)
        {
            if (node->NodeId == StockMapPaneNodeId)
            {
                pane = node;
                break;
            }
        }

        if (pane == null)
        {
            return;
        }

        // The map component (node 38) is what the snapshot copies, from the header's bottom edge down.
        AtkResNode* content = null;
        for (var child = pane->ChildNode; child != null; child = child->PrevSiblingNode)
        {
            if (child->NodeId == MapContentNodeId)
            {
                content = child;
                break;
            }
        }

        if (content == null)
        {
            return;
        }

        var scale = host->Scale;
        var contentTop = pane->ScreenY + content->Y * scale;
        var skip = MathF.Max(0, host->Y + SnapshotTop * scale - contentTop);
        var screenPosition = new Vector2(pane->ScreenX + content->X * scale, contentTop + skip);
        var size = new Vector2(content->Width * scale, content->Height * scale - skip);
        var revision = _stockMap.Revision;
        try
        {
            var viewport = ImGui.GetMainViewport();
            var uv0 = Vector2.Clamp(screenPosition / viewport.Size, Vector2.Zero, Vector2.One);
            var uv1 = Vector2.Clamp((screenPosition + size) / viewport.Size, Vector2.Zero, Vector2.One);
            var args = new ImGuiViewportTextureArgs { ViewportId = viewport.ID, TakeBeforeImGuiRender = true, Uv0 = uv0, Uv1 = uv1 };
            var position = new Vector2((screenPosition.X - host->X) / scale, (screenPosition.Y - host->Y) / scale);
            var localSize = size / scale;
            _capturing = true;
            Task.Run(async () =>
            {
                try
                {
                    var texture = await Dalamud.Textures.CreateFromImGuiViewportAsync(args, "FishingLogSnapshot");
                    await Dalamud.Framework.RunOnFrameworkThread(() =>
                    {
                        if (_snapshotNode != null && revision == _stockMap.Revision && !_stockMap.Busy && !ClosingForUnload)
                        {
                            _snapshotNode.Position = position;
                            _snapshotNode.Size = localSize;
                            _snapshotNode.LoadTexture(texture);
                            _snapshotNode.TextureSize = texture.Size;
                            _snapshotReady = true;
                            _snapshotRevision = revision;
                        }
                        else
                        {
                            texture.Dispose();
                        }

                        _capturing = false;
                    });
                }
                catch (Exception exception)
                {
                    GatherBuddy.Log.Warning($"[Fishing map] Could not take a snapshot of the map: {exception.Message}");
                    _snapshotRevision = revision;
                    _capturing = false;
                }
            });
        }
        catch (Exception exception)
        {
            GatherBuddy.Log.Warning($"[Fishing map] Could not take a snapshot of the map: {exception.Message}");
            _snapshotRevision = revision;
        }
    }

    // The log is hidden for a zoning or dialog: the map is shown again when it comes back.
    private void SuspendMap()
    {
        _pendingMapSpot = null;
        _searchActive = false;
        _searchGraceUntil = 0;
        _redockAfterShow = _selectedSpot != null;
        _stockMap.Cancel();
    }

    // The log is closing or unloading.
    private void ResetMap()
    {
        _pendingMapSpot = null;
        _redockAfterShow = false;
        _stockMap.Cancel();
    }

    private void RedockMapAfterShow()
    {
        if (_redockAfterShow && _selectedSpot != null)
        {
            _redockAfterShow = false;
            OpenSpotMap(_selectedSpot);
        }
    }
}
