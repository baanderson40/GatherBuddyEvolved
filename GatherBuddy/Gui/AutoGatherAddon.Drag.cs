using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;

namespace GatherBuddy.Gui;

// Dragging with the mouse: items to reorder or onto another list, lists to reorder or into a folder, folders into folders.
// A press on a row only starts a drag once the mouse has moved a little; until then a click is a click. The drop makes the
// same manager call as the matching menu action, after finding the source and the target again.
internal sealed partial class AutoGatherAddon
{
    private const float DragThreshold = 6;
    private const float AutoScrollEdge = 28;
    private const long FolderHoverOpenMs = 700;
    private static readonly Vector4 DropColor = new(1f, 0.82f, 0.35f, 1f);
    private static readonly Vector4 DropHighlight = new(1f, 0.82f, 0.35f, 0.18f);

    private DragSource? _dragSource;
    private Action? _dragClick;
    private Vector2 _dragStart;
    private long _dragBeganAt;
    private bool _dragActive;
    private DropTarget? _dropTarget;
    private FileSystem<AutoGatherList>.Folder? _hoverFolder;
    private long _hoverSince;
    private ColorImageNode? _dropLine;
    private ColorImageNode? _dropRow;
    private TextNode? _dragGhost;

    private sealed record DragSource(ListEntry? Entry, AutoGatherList? List, IGatherable? Item);

    private enum DropKind { ItemReorder, ItemToList, ListReorder, ToFolder }

    private sealed record DropTarget(DropKind Kind, Vector2 Position, Vector2 Size, bool After, ListEntry? ListEntry,
        IGatherable? Item);

    // Added last, so the indicators and the ghost draw over everything.
    private void BuildDragNodes()
    {
        _dropRow = new ColorImageNode { Color = DropHighlight, IsVisible = false };
        AddNode(_dropRow);
        _dropLine = new ColorImageNode { Color = DropColor, IsVisible = false };
        AddNode(_dropLine);
        _dragGhost = MakeText(string.Empty, Vector2.Zero, new Vector2(240, 20), 14, DropColor);
        _dragGhost.IsVisible = false;
        AddNode(_dragGhost);
    }

    private void ClearDragNodes()
    {
        _dropRow = _dropLine = null;
        _dragGhost = null;
        _dragSource = null;
        _dragClick = null;
        _dropTarget = null;
        _hoverFolder = null;
    }

    // A row was pressed. The drag starts once the mouse moves; if it never does, <paramref name="click"/> runs on release.
    private void BeginDrag(DragSource source, Action? click)
    {
        if (_dragSource != null)
        {
            return;
        }

        _dragBeganAt = Environment.TickCount64;

        _dragSource = source;
        _dragClick = click;
        ReadMouse(out _dragStart, out _);
        _dragActive = false;
        _dropTarget = null;
    }

    private void CancelDrag()
    {
        _dragSource = null;
        _dragClick = null;
        _dragActive = false;
        _dropTarget = null;
        _hoverFolder = null;
        HideDragNodes();
    }

    private void HideDragNodes()
    {
        if (_dropRow != null) _dropRow.IsVisible = false;
        if (_dropLine != null) _dropLine.IsVisible = false;
        if (_dragGhost != null) _dragGhost.IsVisible = false;
    }

    private unsafe void UpdateDrag(AtkUnitBase* addon)
    {
        if (_dragSource is not { } source)
        {
            return;
        }

        ReadMouse(out var mouse, out var leftDown);
        if (!leftDown)
        {
            // Released: a click, or the drop. Just after the press the game may not show it as held yet.
            if (_dragActive || Environment.TickCount64 - _dragBeganAt > 80)
            {
                FinishDrag(source);
            }

            return;
        }

        var unitManager = RaptureAtkUnitManager.Instance();
        var input = UIInputData.Instance();
        if (input != null && input->IsKeyPressed(SeVirtualKey.ESCAPE) || unitManager != null && unitManager->FocusedAddon != addon)
        {
            CancelDrag();
            return;
        }

        if (!_dragActive)
        {
            if (Vector2.Distance(mouse, _dragStart) < DragThreshold)
            {
                return;
            }

            _dragActive = true;
            ClosePopup();
        }

        var scale = addon->Scale;
        var addonPosition = new Vector2(addon->X, addon->Y);
        _dropTarget = FindTarget(source, mouse, scale);
        AutoScroll(mouse, scale);
        TrackFolderHover(_dropTarget);

        if (_dragGhost != null)
        {
            _dragGhost.String = DragLabel(source);
            _dragGhost.Position = (mouse - addonPosition) / scale + new Vector2(14, 8);
            _dragGhost.IsVisible = true;
        }

        if (_dropTarget is { } target && _dropRow != null && _dropLine != null)
        {
            var position = (target.Position - addonPosition) / scale;
            var size = target.Size / scale;
            var reorder = target.Kind is DropKind.ItemReorder or DropKind.ListReorder;
            _dropRow.IsVisible = !reorder;
            _dropRow.Position = position;
            _dropRow.Size = size;
            _dropLine.IsVisible = reorder;
            _dropLine.Size = new Vector2(size.X, 2);
            _dropLine.Position = new Vector2(position.X, position.Y + (target.After ? size.Y : 0) - 1);
        }
        else
        {
            if (_dropRow != null) _dropRow.IsVisible = false;
            if (_dropLine != null) _dropLine.IsVisible = false;
        }
    }

    // The game's own cursor, in the same pixels as the nodes' screen positions, so a drag does not depend on the overlay's input.
    private static unsafe void ReadMouse(out Vector2 position, out bool leftDown)
    {
        var input = UIInputData.Instance();
        if (input == null)
        {
            position = Vector2.Zero;
            leftDown = false;
            return;
        }

        var cursor = input->CursorInputs;
        position = new Vector2(cursor.PositionX, cursor.PositionY);
        leftDown = cursor.MouseButtonHeldFlags.HasFlag(MouseButtonFlags.LBUTTON);
    }

    private static string DragLabel(DragSource source)
        => source.Item != null ? source.Item.Name[GatherBuddy.Language].ToString()
            : source.Entry?.List is { } list ? DisplayName(list) : source.Entry?.Folder?.Name ?? string.Empty;

    private unsafe (Vector2 Position, Vector2 Size) RectOf(NodeBase node)
    {
        var scale = InternalAddon != null ? InternalAddon->Scale : 1f;
        return (node.ScreenPosition, node.Size * scale);
    }

    private static bool Inside(Vector2 point, Vector2 position, Vector2 size)
        => point.X >= position.X && point.X < position.X + size.X && point.Y >= position.Y && point.Y < position.Y + size.Y;

    private DropTarget? FindTarget(DragSource source, Vector2 mouse, float scale)
    {
        if (Manager == null)
        {
            return null;
        }

        if (_lists != null)
        {
            var (listPosition, listSize) = RectOf(_lists);
            if (Inside(mouse, listPosition, listSize))
            {
                foreach (var node in _lists.OptionNodes)
                {
                    if (!node.IsVisible || node.ItemData is not { } entry)
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (Inside(mouse, position, size))
                    {
                        return ListPaneTarget(source, entry, position, size, mouse.Y > position.Y + size.Y / 2);
                    }
                }

                return null;
            }
        }

        if (_items != null && source.Item != null)
        {
            var (itemsPosition, itemsSize) = RectOf(_items);
            if (Inside(mouse, itemsPosition, itemsSize))
            {
                foreach (var node in _items.OptionNodes)
                {
                    if (!node.IsVisible || node.ItemData?.Item is not { } item)
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (Inside(mouse, position, size) && !ReferenceEquals(item, source.Item) && CanReorderItems())
                    {
                        return new DropTarget(DropKind.ItemReorder, position, size, mouse.Y > position.Y + size.Y / 2, null, item);
                    }
                }
            }
        }

        return null;
    }

    // Saved order is only what the screen shows in the default view with no filter.
    private bool CanReorderItems()
        => ViewMode == AutoGatherConfig.AutoGatherListSortMode.Default && _itemSearch.Length == 0;

    private DropTarget? ListPaneTarget(DragSource source, ListEntry entry, Vector2 position, Vector2 size, bool after)
    {
        if (Manager == null)
        {
            return null;
        }

        if (source.Item != null)
        {
            // An item goes onto another list.
            return entry.List != null && !ReferenceEquals(entry.List, source.List) && !ReferenceEquals(entry.List, _selected)
                ? new DropTarget(DropKind.ItemToList, position, size, false, entry, null) : null;
        }

        if (source.Entry is not { } dragged)
        {
            return null;
        }

        if (entry.Folder is { } folder)
        {
            // A list or folder goes into a folder, but a folder not into itself or something inside it.
            if (dragged.Folder is { } movedFolder)
            {
                if (ReferenceEquals(movedFolder, folder) || movedFolder.Contains(folder) || ReferenceEquals(movedFolder.Parent, folder))
                {
                    return null;
                }
            }
            else if (dragged.List != null && Manager.FileSystem.TryGetValue(dragged.List, out var leaf) && ReferenceEquals(leaf.Parent, folder))
            {
                return null;
            }

            return new DropTarget(DropKind.ToFolder, position, size, false, entry, null);
        }

        // A list goes above or below a list in the same folder.
        if (dragged.List != null && entry.List != null && _listSearch.Length == 0 && !ReferenceEquals(entry.List, dragged.List)
            && Manager.FileSystem.TryGetValue(dragged.List, out var movedLeaf) && Manager.FileSystem.TryGetValue(entry.List, out var targetLeaf)
            && ReferenceEquals(movedLeaf.Parent, targetLeaf.Parent))
        {
            return new DropTarget(DropKind.ListReorder, position, size, after, entry, null);
        }

        return null;
    }

    private void AutoScroll(Vector2 mouse, float scale)
    {
        ScrollNear(_lists?.ScrollBarNode, _lists, mouse);
        if (_dragSource?.Item != null)
        {
            ScrollNear(_items?.ScrollBarNode, _items, mouse);
        }
    }

    private void ScrollNear(ScrollBarNode? bar, NodeBase? list, Vector2 mouse)
    {
        if (bar == null || list == null)
        {
            return;
        }

        var (position, size) = RectOf(list);
        if (!Inside(mouse, position, size))
        {
            return;
        }

        var step = mouse.Y < position.Y + AutoScrollEdge ? -6f : mouse.Y > position.Y + size.Y - AutoScrollEdge ? 6f : 0f;
        if (step != 0)
        {
            bar.ScrollPosition = Math.Clamp(bar.ScrollPosition + step, 0, bar.ScrollMaxPosition);
        }
    }

    // A closed folder opens when the drag rests on it.
    private void TrackFolderHover(DropTarget? target)
    {
        var folder = target is { Kind: DropKind.ToFolder } ? target.ListEntry?.Folder : null;
        if (!ReferenceEquals(folder, _hoverFolder))
        {
            _hoverFolder = folder;
            _hoverSince = Environment.TickCount64;
        }
        else if (folder != null && _collapsedFolders.Contains(folder) && Environment.TickCount64 - _hoverSince > FolderHoverOpenMs)
        {
            _collapsedFolders.Remove(folder);
            RebuildLists();
        }
    }

    private void FinishDrag(DragSource source)
    {
        var active = _dragActive;
        var target = _dropTarget;
        var click = _dragClick;
        CancelDrag();
        if (!active)
        {
            click?.Invoke();
            return;
        }

        if (target != null)
        {
            Drop(source, target);
        }
    }

    private void Drop(DragSource source, DropTarget target)
    {
        if (Manager is not { } manager)
        {
            return;
        }

        switch (target.Kind)
        {
            case DropKind.ItemReorder when source.List is { } list && source.Item is { } item && target.Item is { } over
                && manager.Lists.Contains(list) && ReferenceEquals(list, _selected) && CanReorderItems():
            {
                var items = list.Items.ToList();
                var from = items.IndexOf(item);
                var to = items.IndexOf(over);
                if (from < 0 || to < 0)
                {
                    return;
                }

                var destination = target.After ? to + 1 : to;
                if (from < destination)
                {
                    destination--;
                }

                if (destination != from)
                {
                    manager.MoveItem(list, from, destination);
                    OnItemsChanged();
                }

                break;
            }
            case DropKind.ItemToList when source.List is { } from && source.Item is { } moved && target.ListEntry?.List is { } to:
                MoveItemToList(from, moved, to);
                break;
            case DropKind.ListReorder when source.Entry?.List is { } list && target.ListEntry?.List is { } over:
                ReorderList(list, over, target.After);
                break;
            case DropKind.ToFolder when target.ListEntry?.Folder is { } folder && manager.FileSystem.Root.Contains(folder):
                if (source.Entry?.Folder is { } movedFolder)
                {
                    if (manager.FileSystem.Root.Contains(movedFolder) && !movedFolder.Contains(folder))
                    {
                        manager.MoveToFolder(movedFolder, folder);
                    }
                }
                else if (source.Entry?.List is { } movedList && manager.FileSystem.TryGetValue(movedList, out var leaf))
                {
                    manager.MoveToFolder(leaf, folder);
                }

                _collapsedFolders.Remove(folder);
                RebuildLists();
                break;
        }
    }

    // Moves a list next to a sibling a step at a time, with the manager's own up and down moves.
    private void ReorderList(AutoGatherList list, AutoGatherList over, bool after)
    {
        if (Manager is not { } manager || !manager.FileSystem.TryGetValue(list, out var leaf)
            || !manager.FileSystem.TryGetValue(over, out var overLeaf) || !ReferenceEquals(leaf.Parent, overLeaf.Parent))
        {
            return;
        }

        var siblings = leaf.Parent.GetChildren(AutoGatherListsManager.SortMode).OfType<FileSystem<AutoGatherList>.Leaf>().ToList();
        var from = siblings.IndexOf(leaf);
        var to = siblings.IndexOf(overLeaf);
        if (from < 0 || to < 0)
        {
            return;
        }

        var destination = after ? to + 1 : to;
        if (from < destination)
        {
            destination--;
        }

        for (var step = from; step > destination; step--)
        {
            manager.MoveListUp(leaf);
        }

        for (var step = from; step < destination; step++)
        {
            manager.MoveListDown(leaf);
        }

        RebuildLists();
    }
}
