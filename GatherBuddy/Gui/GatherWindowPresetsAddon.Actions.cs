using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Alarms;
using GatherBuddy.GatherHelper;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.ContextMenu;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;
using NativeContextMenu = KamiToolKit.UI.ContextMenu.ContextMenu;

namespace GatherBuddy.Gui;

// The preset and item actions, the popups and menus, and dragging.
internal sealed partial class GatherWindowPresetsAddon
{
    private CollisionNode? _popupDismiss;
    private ResNode? _choicePopup;
    private TextInputNode? _choiceSearch;
    private ListNode<string, ChoiceRow>? _choiceList;
    private Dictionary<string, Action> _choices = [];
    private DialogPanel? _promptPopup;
    private Action<string>? _promptAction;
    private NativeContextMenu? _menu;
    private long _popupOpenedAt;

    // ---- Popups ----

    private static ResNode MakePanel(Vector2 size)
    {
        var panel = new ResNode { Position = PopupParked, Size = size, IsVisible = false };
        new SimpleNineGridNode
        {
            Size = size, TexturePath = "ui/uld/ListB.tex",
            TextureCoordinates = Vector2.Zero, TextureSize = new Vector2(32, 32),
            TopOffset = 10, BottomOffset = 12, LeftOffset = 10, RightOffset = 10,
        }.AttachNode(panel);
        return panel;
    }

    private void BuildPopups()
    {
        // A hidden collision node still takes the mouse, so it has no size and sits off-screen until a popup opens.
        _popupDismiss = new CollisionNode { Size = Vector2.Zero, IsVisible = false };
        _popupDismiss.AddEvent(AtkEventType.MouseClick, ClosePopup);
        _popupDismiss.AddEvent(AtkEventType.MouseDown, ClosePopup);
        AddNode(_popupDismiss);

        _choicePopup = MakePanel(new Vector2(PopupWidth, PopupHeight));
        _choiceSearch = MakeInput(new Vector2(8, 8), new Vector2(PopupWidth - 16, 28));
        _choiceSearch.OnInputReceived = value => RefreshChoices(value.ExtractText().Trim());
        _choiceSearch.AttachNode(_choicePopup);
        _choiceList = new ListNode<string, ChoiceRow>
        {
            Position = new Vector2(8, 40), Size = new Vector2(PopupWidth - 16, 200), PlaceholderString = "No matches.",
            SelectOnNavigation = false, EnableSelection = false,
            OnOptionSelected = choice =>
            {
                if (_choices.TryGetValue(choice, out var action))
                {
                    action();
                }
            },
        };
        _choiceList.ScrollBarNode.HideWhenDisabled = true;
        _choiceList.AttachNode(_choicePopup);
        AddNode(_choicePopup);

        _promptPopup = new DialogPanel(new Vector2(380, 150), withInput: true, PopupParked)
        {
            OnEnter = ConfirmPrompt,
            OnEscape = ClosePopup,
        };
        AddNode(_promptPopup);
    }

    private void DisposePopups()
    {
        _popupDismiss = null;
        _choicePopup = null;
        _promptPopup = null;
        _choiceSearch = null;
        _choiceList = null;
        _promptAction = null;
        _choices = [];
        _menu?.Dispose();
        _menu = null;
    }

    private void ShowPopup(ResNode popup, Vector2 position)
    {
        ClosePopup();
        var max = _windowOrigin + Vector2.Max(Vector2.Zero, _windowContent - popup.Size);
        popup.Position = Vector2.Clamp(position, _windowOrigin, max);
        _popupDismiss!.Position = _windowOrigin;
        _popupDismiss.Size = _windowContent;
        popup.IsVisible = _popupDismiss.IsVisible = true;
        _popupOpenedAt = Environment.TickCount64;
    }

    private static void HidePopup(ResNode? popup)
    {
        if (popup is { IsVisible: true })
        {
            popup.IsVisible = false;
            popup.Position = PopupParked;
        }
    }

    private void ClosePopup()
    {
        if (_popupDismiss is not { IsVisible: true })
        {
            return;
        }

        HidePopup(_choicePopup);
        HidePopup(_promptPopup);
        _popupDismiss.IsVisible = false;
        _popupDismiss.Size = Vector2.Zero;
    }

    private unsafe Vector2 AnchorOf(NodeBase node)
    {
        if (InternalAddon == null)
        {
            return _windowOrigin;
        }

        var addonPosition = new Vector2(InternalAddon->X, InternalAddon->Y);
        return (node.ScreenPosition - addonPosition) / InternalAddon->Scale;
    }

    private void OpenChoices(Dictionary<string, Action> choices, Vector2 position)
    {
        if (_choicePopup == null || _choiceSearch == null)
        {
            return;
        }

        _choices = choices;
        _choiceSearch.SetValueSilent(string.Empty);
        RefreshChoices(string.Empty);
        ShowPopup(_choicePopup, position);
        _choiceSearch.SetFocus();
    }

    private void RefreshChoices(string text)
    {
        if (_choiceList == null)
        {
            return;
        }

        _choiceList.ClearSelection();
        _choiceList.Options = [.. _choices.Keys.Where(name => name.Contains(text, StringComparison.CurrentCultureIgnoreCase))];
        _choiceList.ResetScroll();
    }

    private static void AddUnique(Dictionary<string, Action> choices, string label, Action action)
    {
        var unique = label;
        for (var n = 2; choices.ContainsKey(unique); n++)
        {
            unique = $"{label} ({n})";
        }

        choices[unique] = action;
    }

    // An initial text of null asks a question; any other text asks for a name, starting from it.
    private void ShowPrompt(string title, string? message, string? initialText, string confirmLabel, Action<string> onConfirm)
    {
        if (_promptPopup == null)
        {
            return;
        }

        _promptAction = onConfirm;
        _promptPopup.Setup(title, message, initialText);
        _promptPopup.SetButtons((confirmLabel, ConfirmPrompt), ("Cancel", ClosePopup));
        ShowPopup(_promptPopup, _windowOrigin + (_windowContent - _promptPopup.Size) / 2);
        if (initialText != null)
        {
            _promptPopup.Input?.SetFocus();
        }
    }

    private void ConfirmPrompt()
    {
        var action = _promptAction;
        var text = _promptPopup?.Value ?? string.Empty;
        var asksName = _promptPopup?.AsksName == true;
        if (action == null || asksName && text.Length == 0)
        {
            return;
        }

        _promptAction = null;
        ClosePopup();
        action(text);
    }

    // The game's own context menu, opened from a button of this window.
    private unsafe void OpenContextMenu(NodeBase source, params ContextMenuItem[] items)
    {
        if (!IsOpen || _closingForUnload || AgentContext.Instance() == null || items.Length == 0)
        {
            return;
        }

        ClosePopup();
        var menu = _menu ??= new NativeContextMenu();
        menu.Clear();
        menu.AddItem(items[0], items[1..]);
        menu.Open(source);
    }

    private static ContextMenuItem MenuItem(string name, Action action, bool enabled = true)
        => new() { Name = name, IsEnabled = enabled, OnClick = action };

    private unsafe void CloseContextMenu(AtkUnitBase* addon)
    {
        var agent = AgentContext.Instance();
        if (_menu != null && agent != null && agent->OwnerAddon == addon->Id)
        {
            agent->Hide();
            _menu.Close();
        }
    }


    // ---- Presets ----

    private void PromptNewPreset()
        => ShowPrompt("New gather window preset", null, "New Preset", "Create", name =>
        {
            var preset = new GatherWindowPreset { Name = name };
            _manager.AddPreset(preset);
            SelectNewPreset(preset);
        });

    private void PromptImportPreset()
    {
        string clipboard;
        try
        {
            clipboard = ImGui.GetClipboardText() ?? string.Empty;
        }
        catch
        {
            clipboard = string.Empty;
        }

        if (!GatherWindowPreset.Config.FromBase64(clipboard, out var config))
        {
            Communicator.Print("The clipboard does not hold a gather window preset.");
            return;
        }

        GatherWindowPreset.FromConfig(config, out var preset);

        ShowPrompt("Import from clipboard", null, string.IsNullOrWhiteSpace(config.Name) ? "Imported Preset" : config.Name, "Import", name =>
        {
            // Off, like the ImGui page: the Gather Window shows nothing new until it is turned on.
            preset.Name = name;
            preset.Enabled = false;
            _manager.AddPreset(preset);
            SelectNewPreset(preset);
        });
    }

    private void OpenPresetMenu(GatherWindowPreset preset, CircleButtonNode button)
    {
        var index = _manager.Presets.IndexOf(preset);
        if (index < 0)
        {
            return;
        }

        OpenContextMenu(button,
            MenuItem(preset.Enabled ? "Disable preset" : "Enable preset", () => TogglePreset(preset)),
            MenuItem("Move up", () => MovePreset(preset, -1), index > 0),
            MenuItem("Move down", () => MovePreset(preset, 1), index < _manager.Presets.Count - 1),
            MenuItem("Duplicate", () =>
            {
                var clone = preset.Clone();
                clone.Name = $"{preset.Name} (Copy)";
                _manager.AddPreset(clone);
                SelectNewPreset(clone);
            }),
            MenuItem("Copy to clipboard", () =>
            {
                try
                {
                    ImGui.SetClipboardText(new GatherWindowPreset.Config(preset).ToBase64());
                    Communicator.PrintClipboardMessage("Gather Window Preset ", preset.Name);
                }
                catch (Exception e)
                {
                    Communicator.PrintClipboardMessage("Gather Window Preset ", preset.Name, e);
                }
            }),
            MenuItem("Make alarms", () =>
            {
                _alarmManager.AddGroup(new AlarmGroup(preset));
                Communicator.Print("Created an alarm group.");
            }),
            MenuItem("Delete", () => ShowPrompt($"Delete {(string.IsNullOrWhiteSpace(preset.Name) ? "this preset" : preset.Name)}?",
                "The preset and its items are removed.", null, "Delete", _ =>
                {
                    if (_manager.Presets.IndexOf(preset) is var at and >= 0)
                    {
                        _manager.DeletePreset(at);
                        if (ReferenceEquals(_selected, preset))
                        {
                            _selected = null;
                        }

                        RebuildPresets();
                        RefreshPreset();
                    }
                })));
    }

    private void TogglePreset(GatherWindowPreset preset)
    {
        if (Owns(preset))
        {
            _manager.TogglePreset(preset);
            RebuildPresets();
            if (ReferenceEquals(_selected, preset))
            {
                RefreshPreset();
            }
        }
    }

    private void MovePreset(GatherWindowPreset preset, int offset)
    {
        var index = _manager.Presets.IndexOf(preset);
        var destination = index + offset;
        if (index >= 0 && destination >= 0 && destination < _manager.Presets.Count)
        {
            _manager.MovePreset(index, destination);
            RebuildPresets();
        }
    }

    // ---- Items ----

    private static List<IGatherable>? _catalog;

    // Everything that can be gathered or fished and has a place to be found, in name order.
    private static List<IGatherable> Catalog()
    {
        if (_catalog != null)
        {
            return _catalog;
        }

        var all = new List<IGatherable>();
        all.AddRange(GatherBuddy.GameData.Gatherables.Values.Where(item => item.Locations.Count != 0));
        all.AddRange(GatherBuddy.GameData.Fishes.Values.Where(item => item.Locations.Count != 0));
        return _catalog = [.. all.OrderBy(item => item.Name[GatherBuddy.Language].ToString(), StringComparer.CurrentCulture)];
    }

    private void OpenAddItemChoices()
    {
        if (_selected is not { } preset)
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        foreach (var item in Catalog())
        {
            var captured = item;
            var name = captured.Name[GatherBuddy.Language].ToString();
            if (preset.Items.Contains(captured))
            {
                AddUnique(choices, $"{name}  (already added)", () => { });
            }
            else
            {
                AddUnique(choices, name, () =>
                {
                    ClosePopup();
                    if (Owns(preset) && !preset.Items.Contains(captured))
                    {
                        _manager.AddItem(preset, captured);
                        RebuildItems();
                        RebuildPresets();
                    }
                });
            }
        }

        OpenChoices(choices, new Vector2(_windowOrigin.X + LeftWidth + 16, _windowOrigin.Y + PaneOffset + 94));
    }

    private void OpenItemMenu(ItemEntry entry, CircleButtonNode button)
    {
        var preset = entry.Preset;
        if (!Owns(preset))
        {
            return;
        }

        var index = preset.Items.IndexOf(entry.Item);
        var anchor = AnchorOf(button) + new Vector2(-PopupWidth + button.Width, button.Height);
        OpenContextMenu(button,
            MenuItem("Move up", () => MoveItem(preset, entry.Item, -1), index > 0),
            MenuItem("Move down", () => MoveItem(preset, entry.Item, 1), index >= 0 && index < preset.Items.Count - 1),
            MenuItem("Change item...", () => OpenChangeItemChoices(preset, entry.Item, anchor)),
            MenuItem("Move to preset...", () => OpenMoveToPresetChoices(preset, entry.Item, anchor), _manager.Presets.Count > 1),
            MenuItem("Remove", () => RemoveItem(entry)));
    }

    private void MoveItem(GatherWindowPreset preset, IGatherable item, int offset)
    {
        var index = preset.Items.IndexOf(item);
        var destination = index + offset;
        if (Owns(preset) && index >= 0 && destination >= 0 && destination < preset.Items.Count)
        {
            _manager.MoveItem(preset, index, destination);
            RebuildItems();
        }
    }

    private void OpenChangeItemChoices(GatherWindowPreset preset, IGatherable current, Vector2 position)
    {
        var choices = new Dictionary<string, Action>();
        foreach (var item in Catalog().Where(item => !preset.Items.Contains(item)))
        {
            var captured = item;
            AddUnique(choices, captured.Name[GatherBuddy.Language].ToString(), () =>
            {
                ClosePopup();
                if (Owns(preset) && preset.Items.IndexOf(current) is var index and >= 0 && !preset.Items.Contains(captured))
                {
                    _manager.ChangeItem(preset, captured, index);
                    RebuildItems();
                }
            });
        }

        OpenChoices(choices, position);
    }

    private void OpenMoveToPresetChoices(GatherWindowPreset source, IGatherable item, Vector2 position)
    {
        var choices = new Dictionary<string, Action>();
        foreach (var destination in _manager.Presets.Where(other => !ReferenceEquals(other, source)))
        {
            var captured = destination;
            AddUnique(choices, string.IsNullOrWhiteSpace(captured.Name) ? "(unnamed)" : captured.Name, () =>
            {
                ClosePopup();
                MoveItemToPreset(source, item, captured);
            });
        }

        OpenChoices(choices, position);
    }

    // Puts the item in the other preset first, and only takes it out of this one if that worked, so it is never lost.
    private void MoveItemToPreset(GatherWindowPreset source, IGatherable item, GatherWindowPreset destination)
    {
        var index = source.Items.IndexOf(item);
        if (index < 0 || !Owns(source) || !Owns(destination) || ReferenceEquals(source, destination))
        {
            Communicator.Print("That item or preset is gone; nothing was moved.");
            return;
        }

        if (destination.Items.Contains(item))
        {
            Communicator.Print($"{item.Name[GatherBuddy.Language]} is already in {destination.Name}; it was left where it is.");
            return;
        }

        _manager.AddItem(destination, item);
        _manager.RemoveItem(source, index);
        RebuildItems();
        RebuildPresets();
    }

    // ---- Dragging: items to reorder or into another preset, presets to reorder ----

    private const float DragThreshold = 6;
    private static readonly Vector4 DropColor = new(1f, 0.82f, 0.35f, 1f);
    private static readonly Vector4 DropHighlight = new(1f, 0.82f, 0.35f, 0.18f);

    private DragSource? _dragSource;
    private Vector2 _dragStart;
    private long _dragBeganAt;
    private bool _dragActive;
    private DropTarget? _dropTarget;
    private ColorImageNode? _dropLine;
    private ColorImageNode? _dropRow;
    private TextNode? _dragGhost;

    private sealed record DragSource(GatherWindowPreset Preset, IGatherable? Item);

    private enum DropKind { PresetReorder, ItemToPreset, ItemReorder }

    private sealed record DropTarget(DropKind Kind, Vector2 Position, Vector2 Size, bool After, GatherWindowPreset? Preset, IGatherable? Item);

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
        _dropTarget = null;
    }

    private void BeginDrag(DragSource source, Action? click)
    {
        if (_dragSource != null)
        {
            return;
        }

        _dragBeganAt = Environment.TickCount64;
        _dragSource = source;
        ReadMouse(out _dragStart, out _);
        _dragActive = false;
        _dropTarget = null;
    }

    private void CancelDrag()
    {
        _dragSource = null;
        _dragActive = false;
        _dropTarget = null;
        if (_dropRow != null) _dropRow.IsVisible = false;
        if (_dropLine != null) _dropLine.IsVisible = false;
        if (_dragGhost != null) _dragGhost.IsVisible = false;
    }

    // The game's own cursor, in the same pixels as the nodes' screen positions.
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

    private unsafe void UpdateDrag(AtkUnitBase* addon)
    {
        if (_dragSource is not { } source)
        {
            return;
        }

        ReadMouse(out var mouse, out var leftDown);
        if (!leftDown)
        {
            if (_dragActive || Environment.TickCount64 - _dragBeganAt > 80)
            {
                var target = _dragActive ? _dropTarget : null;
                CancelDrag();
                if (target != null)
                {
                    Drop(source, target);
                }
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
        _dropTarget = FindTarget(source, mouse);
        if (_dragGhost != null)
        {
            _dragGhost.String = source.Item != null ? source.Item.Name[GatherBuddy.Language].ToString() : source.Preset.Name;
            _dragGhost.Position = (mouse - addonPosition) / scale + new Vector2(14, 8);
            _dragGhost.IsVisible = true;
        }

        if (_dropTarget is { } over && _dropRow != null && _dropLine != null)
        {
            var position = (over.Position - addonPosition) / scale;
            var size = over.Size / scale;
            var reorder = over.Kind != DropKind.ItemToPreset;
            _dropRow.IsVisible = !reorder;
            _dropRow.Position = position;
            _dropRow.Size = size;
            _dropLine.IsVisible = reorder;
            _dropLine.Size = new Vector2(size.X, 2);
            _dropLine.Position = new Vector2(position.X, position.Y + (over.After ? size.Y : 0) - 1);
        }
        else
        {
            if (_dropRow != null) _dropRow.IsVisible = false;
            if (_dropLine != null) _dropLine.IsVisible = false;
        }
    }

    private unsafe (Vector2 Position, Vector2 Size) RectOf(NodeBase node)
    {
        var scale = InternalAddon != null ? InternalAddon->Scale : 1f;
        return (node.ScreenPosition, node.Size * scale);
    }

    private static bool Inside(Vector2 point, Vector2 position, Vector2 size)
        => point.X >= position.X && point.X < position.X + size.X && point.Y >= position.Y && point.Y < position.Y + size.Y;

    private DropTarget? FindTarget(DragSource source, Vector2 mouse)
    {
        if (_presets != null)
        {
            var (listPosition, listSize) = RectOf(_presets);
            if (Inside(mouse, listPosition, listSize))
            {
                foreach (var node in _presets.OptionNodes)
                {
                    if (!node.IsVisible || node.ItemData is not { } preset || ReferenceEquals(preset, source.Preset))
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (!Inside(mouse, position, size))
                    {
                        continue;
                    }

                    if (source.Item != null)
                    {
                        return new DropTarget(DropKind.ItemToPreset, position, size, false, preset, null);
                    }

                    // Presets only reorder when the list shows them all.
                    return _search.Length == 0
                        ? new DropTarget(DropKind.PresetReorder, position, size, mouse.Y > position.Y + size.Y / 2, preset, null) : null;
                }

                return null;
            }
        }

        if (_items != null && source.Item != null && ReferenceEquals(source.Preset, _selected))
        {
            var (itemsPosition, itemsSize) = RectOf(_items);
            if (Inside(mouse, itemsPosition, itemsSize))
            {
                foreach (var node in _items.OptionNodes)
                {
                    if (!node.IsVisible || node.ItemData is not { } entry || ReferenceEquals(entry.Item, source.Item))
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (Inside(mouse, position, size))
                    {
                        return new DropTarget(DropKind.ItemReorder, position, size, mouse.Y > position.Y + size.Y / 2, null, entry.Item);
                    }
                }
            }
        }

        return null;
    }

    // The source and the target are found again, since rows are reused and the manager may have changed since the press.
    private void Drop(DragSource source, DropTarget target)
    {
        switch (target.Kind)
        {
            case DropKind.ItemToPreset when source.Item is { } item && target.Preset is { } destination:
                MoveItemToPreset(source.Preset, item, destination);
                break;
            case DropKind.PresetReorder when target.Preset is { } over:
            {
                var from = _manager.Presets.IndexOf(source.Preset);
                var to = _manager.Presets.IndexOf(over);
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
                    _manager.MovePreset(from, destination);
                    RebuildPresets();
                }

                break;
            }
            case DropKind.ItemReorder when source.Item is { } moved && target.Item is { } overItem && Owns(source.Preset):
            {
                var from = source.Preset.Items.IndexOf(moved);
                var to = source.Preset.Items.IndexOf(overItem);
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
                    _manager.MoveItem(source.Preset, from, destination);
                    RebuildItems();
                }

                break;
            }
        }
    }
}
