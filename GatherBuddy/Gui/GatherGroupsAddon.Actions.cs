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
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using GatherBuddy.GatherGroup;
using GatherBuddy.GatherHelper;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.ContextMenu;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;
using NativeContextMenu = KamiToolKit.UI.ContextMenu.ContextMenu;

namespace GatherBuddy.Gui;

// The entry editor, the popups and menus, and dragging.
internal sealed partial class GatherGroupsAddon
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


    // ---- The selected entry ----

    private void BuildDetails(ResNode view, Vector2 position, Vector2 size, float right)
    {
        _details = new ResNode { Position = position, Size = size, IsVisible = false };
        var panel = _details;
        MakeText("Entry", new Vector2(0, 0), new Vector2(200, 22), 16, HeadingColor).AttachNode(panel);

        const float row1 = 24, row2 = 56, row3 = 88, row4 = 120;
        MakeText("Item", new Vector2(0, row1 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _itemButton = MakeButton(string.Empty, new Vector2(100, row1 + ButtonNudge), new Vector2(330, 28), OpenItemChoices);
        _itemButton.AttachNode(panel);

        MakeText("From (ET)", new Vector2(0, row2 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _fromInput = MakeInput(new Vector2(100, row2), new Vector2(80, 28));
        _fromInput.OnInputComplete = value => CommitTime(value.ExtractText(), start: true);
        _fromInput.AttachNode(panel);
        MakeText("To (ET)", new Vector2(204, row2 + 5), new Vector2(70, 20), 14, TextColor).AttachNode(panel);
        _toInput = MakeInput(new Vector2(278, row2), new Vector2(80, 28));
        _toInput.OnInputComplete = value => CommitTime(value.ExtractText(), start: false);
        _toInput.AttachNode(panel);
        _lengthText = MakeText(string.Empty, new Vector2(376, row2 + 5), new Vector2(Math.Max(0, right - 376), 20), 14, FaintColor);
        _lengthText.AttachNode(panel);

        MakeText("Location", new Vector2(0, row3 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _locationButton = MakeButton(string.Empty, new Vector2(100, row3 + ButtonNudge), new Vector2(330, 28), OpenLocationChoices);
        _locationButton.AttachNode(panel);

        MakeText("Annotation", new Vector2(0, row4 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _annotationInput = MakeInput(new Vector2(100, row4), new Vector2(right - 100, 28));
        _annotationInput.OnInputComplete = value => EditNode((group, index, _) =>
            GatherGroupManager.ChangeGroupNode(group, index, null, null, null, value.ExtractText().Trim(), false));
        _annotationInput.AttachNode(panel);
        panel.AttachNode(view);
    }

    // The selected entry, found again in its group at the time of the edit, so a removed or moved row gets nothing.
    private void EditNode(Func<TimedGroup, int, TimedGroupNode, bool> edit)
    {
        if (_selectedGroup is { } group && _selectedNode is { } node && Owns(group) && group.Nodes.IndexOf(node) is var index and >= 0)
        {
            if (edit(group, index, node))
            {
                _manager.Save();
            }

            RebuildEntries();
        }
    }

    // "HH:mm" in Eorzea time, 00:00 to 23:59. A value across midnight is a range from a later start to an earlier end.
    private void CommitTime(string text, bool start)
    {
        var parts = text.Trim().Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out var hour) && int.TryParse(parts[1], out var minute)
            && hour is >= 0 and < RealTime.HoursPerDay && minute is >= 0 and < RealTime.MinutesPerHour)
        {
            var value = hour * RealTime.MinutesPerHour + minute;
            EditNode((group, index, _) => GatherGroupManager.ChangeGroupNode(group, index, null, start ? value : null, start ? null : value, null, false));
            return;
        }

        Communicator.Print("Write the time as HH:mm, from 00:00 to 23:59.");
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        if (_details == null)
        {
            return;
        }

        var node = _selectedNode;
        _details.IsVisible = node != null && _selectedGroup != null;
        if (node == null)
        {
            return;
        }

        _itemButton!.String = node.Item.Name[GatherBuddy.Language].ToString();
        if (!_fromInput!.IsFocused)
        {
            _fromInput.SetValueSilent(Clock(node.EorzeaStartMinute));
        }

        if (!_toInput!.IsFocused)
        {
            _toInput.SetValueSilent(Clock(node.EorzeaEndMinute));
        }

        _lengthText!.String = node.EorzeaStartMinute == node.EorzeaEndMinute ? "All day (the same start and end)" : $"{node.Length()} minutes";
        _locationButton!.String = node.PreferLocation == null ? "Automatic location"
            : $"{node.PreferLocation.Name}  -  {node.PreferLocation.Territory.Name}";
        if (!_annotationInput!.IsFocused)
        {
            _annotationInput.SetValueSilent(node.Annotation);
        }
    }

    private Vector2 BelowButton(NodeBase button)
        => AnchorOf(button) + new Vector2(0, button.Height);

    // Everything that can be gathered or fished and has a place to be found, in name order.
    private static List<IGatherable>? _catalog;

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

    private void OpenItemChoices()
    {
        if (_selectedNode == null || _itemButton == null)
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        foreach (var item in Catalog())
        {
            var captured = item;
            AddUnique(choices, captured.Name[GatherBuddy.Language].ToString(), () =>
            {
                ClosePopup();
                EditNode((group, index, _) => GatherGroupManager.ChangeGroupNode(group, index, captured, null, null, null, false));
            });
        }

        OpenChoices(choices, BelowButton(_itemButton));
    }

    private void OpenLocationChoices()
    {
        if (_selectedNode is not { } selected || _locationButton == null)
        {
            return;
        }

        var choices = new Dictionary<string, Action> { ["Automatic location"] = () => SetLocation(null) };
        foreach (var location in selected.Item.Locations)
        {
            var captured = location;
            AddUnique(choices, $"{captured.Name}  -  {captured.Territory.Name}", () => SetLocation(captured));
        }

        OpenChoices(choices, BelowButton(_locationButton));
    }

    private void SetLocation(ILocation? location)
    {
        ClosePopup();
        EditNode((group, index, _) => GatherGroupManager.ChangeGroupNodeLocation(group, index, location));
    }

    // A timed item with a single node is added with every uptime it has, as ImGui does. Any other item is added all day,
    // for the times to be set in the editor.
    private void OpenAddEntryChoices()
    {
        if (_selectedGroup is not { } group)
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        foreach (var item in Catalog())
        {
            var captured = item;
            AddUnique(choices, captured.Name[GatherBuddy.Language].ToString(), () =>
            {
                ClosePopup();
                AddEntry(group, captured);
            });
        }

        OpenChoices(choices, new Vector2(_windowOrigin.X + LeftWidth + 16, _windowOrigin.Y + PaneOffset + 94));
    }

    private void AddEntry(TimedGroup group, IGatherable item)
    {
        if (!Owns(group))
        {
            return;
        }

        var changes = false;
        if (item.InternalLocationId > 0 && item.Locations is { Count: 1 } locations && locations[0] is GatheringNode node)
        {
            foreach (var (start, end) in node.Times.AllUptimes())
            {
                changes |= GatherGroupManager.ChangeGroupNode(group, group.Nodes.Count, item, (int)start * RealTime.MinutesPerHour,
                    (int)end * RealTime.MinutesPerHour, null, false);
            }
        }
        else
        {
            changes = GatherGroupManager.ChangeGroupNode(group, group.Nodes.Count, item, null, null, null, false);
            if (changes && item.InternalLocationId > 0)
            {
                Communicator.Print($"{item.Name[GatherBuddy.Language]} was added all day. Set its Eorzea times in the editor.");
            }
        }

        if (changes)
        {
            _manager.Save();
            _selectedNode = group.Nodes[^1];
            RebuildEntries();
            RebuildGroups();
        }
    }

    // ---- Groups ----

    private void PromptNewGroup()
        => ShowPrompt("New gather group", null, "New Group", "Create", name =>
        {
            var group = new TimedGroup(name);
            if (_manager.AddGroup(name, group))
            {
                _manager.Save();
                SelectNewGroup(group);
            }
            else
            {
                Communicator.Print($"There is already a group called {name}.");
            }
        });

    private void PromptImportGroup()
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

        if (!TimedGroup.Config.FromBase64(clipboard, out var config))
        {
            Communicator.Print("The clipboard does not hold a gather group.");
            return;
        }

        var valid = TimedGroup.FromConfig(config, out var group);
        ShowPrompt("Import from clipboard", valid ? null : "Some entries are not valid and are skipped.",
            string.IsNullOrWhiteSpace(config.Name) ? "Imported Group" : config.Name, "Import", name =>
            {
                group.Name = name;
                if (_manager.AddGroup(name, group))
                {
                    _manager.Save();
                    SelectNewGroup(group);
                }
                else
                {
                    Communicator.Print($"There is already a group called {name}. Import again with another name.");
                }
            });
    }

    private void PromptRestoreDefaults()
        => ShowPrompt("Restore default groups?",
            "Default groups that were deleted or changed are put back as they were. Your own groups stay.", null, "Restore", _ =>
            {
                if (!_manager.SetDefaults(true))
                {
                    return;
                }

                _manager.Save();
                // A restored group is a new object: keep the same one selected, by name.
                var name = _selectedGroup?.Name;
                _selectedGroup = name != null ? _manager[name] : null;
                _selectedNode = null;
                RebuildGroups();
                RefreshGroup();
                Communicator.Print("Restored the default gather groups.");
            });

    private void OpenGroupMenu(TimedGroup group, CircleButtonNode button)
    {
        if (!Owns(group))
        {
            return;
        }

        OpenContextMenu(button,
            MenuItem("Duplicate", () => ShowPrompt("Duplicate group", null, $"{group.Name} (Copy)", "Duplicate", name =>
            {
                var clone = group.Clone(name);
                if (_manager.AddGroup(name, clone))
                {
                    _manager.Save();
                    SelectNewGroup(clone);
                }
                else
                {
                    Communicator.Print($"There is already a group called {name}.");
                }
            })),
            MenuItem("Copy to clipboard", () =>
            {
                try
                {
                    ImGui.SetClipboardText(group.ToConfig().ToBase64());
                    Communicator.PrintClipboardMessage("Gather Group ", group.Name);
                }
                catch (Exception e)
                {
                    Communicator.PrintClipboardMessage("Gather Group ", group.Name, e);
                }
            }),
            MenuItem("Make auto-gather list", () =>
            {
                _autoGatherLists.AddList(new AutoGatherList(group));
                Communicator.Print("Created an auto-gather list.");
            }),
            MenuItem("Make window preset", () =>
            {
                _presets.AddPreset(new GatherWindowPreset(group));
                Communicator.Print("Created a gather window preset.");
            }),
            MenuItem("Make alarms", () =>
            {
                _alarmManager.AddGroup(new AlarmGroup(group));
                Communicator.Print("Created an alarm group.");
            }),
            MenuItem("Delete", () => ShowPrompt($"Delete {(string.IsNullOrWhiteSpace(group.Name) ? "this group" : group.Name)}?",
                "The group and its entries are removed.", null, "Delete", _ =>
                {
                    if (Owns(group) && _manager.RemoveGroup(group))
                    {
                        _manager.Save();
                        if (ReferenceEquals(_selectedGroup, group))
                        {
                            _selectedGroup = null;
                            _selectedNode = null;
                        }

                        RebuildGroups();
                        RefreshGroup();
                    }
                })));
    }

    private void OpenEntryMenu(EntryItem entry, CircleButtonNode button)
    {
        var group = entry.Group;
        if (!Owns(group))
        {
            return;
        }

        var index = group.Nodes.IndexOf(entry.Node);
        var anchor = AnchorOf(button) + new Vector2(-PopupWidth + button.Width, button.Height);
        OpenContextMenu(button,
            MenuItem("Move up", () => MoveEntry(group, entry.Node, -1), index > 0),
            MenuItem("Move down", () => MoveEntry(group, entry.Node, 1), index >= 0 && index < group.Nodes.Count - 1),
            MenuItem("Move to group...", () => OpenMoveToGroupChoices(group, entry.Node, anchor), _manager.Groups.Count > 1),
            MenuItem("Delete", () => DeleteEntry(entry)));
    }

    private void MoveEntry(TimedGroup group, TimedGroupNode node, int offset)
    {
        var index = group.Nodes.IndexOf(node);
        var destination = index + offset;
        if (Owns(group) && index >= 0 && destination >= 0 && destination < group.Nodes.Count)
        {
            _manager.MoveNode(group, index, destination);
            RebuildEntries();
        }
    }

    private void OpenMoveToGroupChoices(TimedGroup source, TimedGroupNode node, Vector2 position)
    {
        var choices = new Dictionary<string, Action>();
        foreach (var destination in _manager.Groups.Values.Where(other => !ReferenceEquals(other, source)))
        {
            var captured = destination;
            AddUnique(choices, string.IsNullOrWhiteSpace(captured.Name) ? "(unnamed)" : captured.Name, () =>
            {
                ClosePopup();
                MoveEntryToGroup(source, node, captured);
            });
        }

        OpenChoices(choices, position);
    }

    // Adds the entry to the other group with its item, times, location and annotation, then takes it out of this one.
    private void MoveEntryToGroup(TimedGroup source, TimedGroupNode node, TimedGroup destination)
    {
        var index = source.Nodes.IndexOf(node);
        if (index < 0 || !Owns(source) || !Owns(destination) || ReferenceEquals(source, destination))
        {
            Communicator.Print("That entry or group is gone; nothing was moved.");
            return;
        }

        if (!GatherGroupManager.ChangeGroupNode(destination, destination.Nodes.Count, node.Item, node.EorzeaStartMinute,
                node.EorzeaEndMinute, node.Annotation, false))
        {
            Communicator.Print($"Could not move the entry to {destination.Name}.");
            return;
        }

        destination.Nodes[^1].PreferLocation = node.PreferLocation;
        GatherGroupManager.ChangeGroupNode(source, index, null, null, null, null, true);
        _manager.Save();
        if (ReferenceEquals(_selectedNode, node))
        {
            _selectedNode = null;
        }

        RebuildEntries();
        RebuildGroups();
    }

    // ---- Dragging: entries to reorder, or into another group ----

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

    private sealed record DragSource(TimedGroup Group, TimedGroupNode Node);

    private enum DropKind { EntryReorder, EntryToGroup }

    private sealed record DropTarget(DropKind Kind, Vector2 Position, Vector2 Size, bool After, TimedGroup? Group, TimedGroupNode? Node);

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
            _dragGhost.String = source.Node.Item.Name[GatherBuddy.Language].ToString();
            _dragGhost.Position = (mouse - addonPosition) / scale + new Vector2(14, 8);
            _dragGhost.IsVisible = true;
        }

        if (_dropTarget is { } over && _dropRow != null && _dropLine != null)
        {
            var position = (over.Position - addonPosition) / scale;
            var size = over.Size / scale;
            var reorder = over.Kind == DropKind.EntryReorder;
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
        if (_groups != null)
        {
            var (listPosition, listSize) = RectOf(_groups);
            if (Inside(mouse, listPosition, listSize))
            {
                foreach (var node in _groups.OptionNodes)
                {
                    if (!node.IsVisible || node.ItemData is not { } group || ReferenceEquals(group, source.Group))
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (Inside(mouse, position, size))
                    {
                        return new DropTarget(DropKind.EntryToGroup, position, size, false, group, null);
                    }
                }

                return null;
            }
        }

        if (_entries != null && ReferenceEquals(source.Group, _selectedGroup))
        {
            var (entriesPosition, entriesSize) = RectOf(_entries);
            if (Inside(mouse, entriesPosition, entriesSize))
            {
                foreach (var node in _entries.OptionNodes)
                {
                    if (!node.IsVisible || node.ItemData is not { } entry || ReferenceEquals(entry.Node, source.Node))
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (Inside(mouse, position, size))
                    {
                        return new DropTarget(DropKind.EntryReorder, position, size, mouse.Y > position.Y + size.Y / 2, null, entry.Node);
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
            case DropKind.EntryToGroup when target.Group is { } destination:
                MoveEntryToGroup(source.Group, source.Node, destination);
                break;
            case DropKind.EntryReorder when target.Node is { } over && Owns(source.Group):
            {
                var from = source.Group.Nodes.IndexOf(source.Node);
                var to = source.Group.Nodes.IndexOf(over);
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
                    _manager.MoveNode(source.Group, from, destination);
                    RebuildEntries();
                }

                break;
            }
        }
    }
}
