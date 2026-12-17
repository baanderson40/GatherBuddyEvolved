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
using GatherBuddy.Time;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.ContextMenu;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;
using NativeContextMenu = KamiToolKit.UI.ContextMenu.ContextMenu;

namespace GatherBuddy.Gui;

// The alarm editor, the popups and menus, and dragging.
internal sealed partial class AlarmsAddon
{
    private CollisionNode? _popupDismiss;
    private ResNode? _choicePopup;
    private TextInputNode? _choiceSearch;
    private ListNode<string, ChoiceRow>? _choiceList;
    private Dictionary<string, Action> _choices = [];
    private DialogPanel? _promptPopup;
    private Action<string>? _promptAction;
    private NativeContextMenu? _menu;
    private TextButtonNode? _previewButton;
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
        _previewButton = null;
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

    // ---- The selected alarm ----

    private void BuildDetails(ResNode view, Vector2 position, Vector2 size, float right)
    {
        _details = new ResNode { Position = position, Size = size, IsVisible = false };
        var panel = _details;
        MakeText("Alarm", new Vector2(0, 0), new Vector2(200, 22), 16, HeadingColor).AttachNode(panel);

        // Four rows, 32 apart. A button's artwork sits a little higher than an input's, hence the nudge.
        const float row1 = 24, row2 = 56, row3 = 88, row4 = 120;
        MakeText("Name", new Vector2(0, row1 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _alarmName = MakeInput(new Vector2(100, row1), new Vector2(230, 28));
        _alarmName.OnInputComplete = value => EditAlarm((group, index, _) => _manager.ChangeAlarmName(group, index, value.ExtractText().Trim()));
        _alarmName.AttachNode(panel);
        MakeText("Seconds early", new Vector2(346, row1 + 5), new Vector2(110, 20), 14, TextColor).AttachNode(panel);
        _alarmOffset = MakeInput(new Vector2(460, row1), new Vector2(Math.Max(60, right - 460), 28));
        _alarmOffset.OnInputComplete = value =>
        {
            if (int.TryParse(value.ExtractText().Trim(), out var seconds))
            {
                EditAlarm((group, index, _) => _manager.ChangeAlarmOffset(group, index, Math.Clamp(seconds, 0, RealTime.SecondsPerDay)));
            }

            RefreshDetails();
        };
        _alarmOffset.AttachNode(panel);

        MakeText("Item", new Vector2(0, row2 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _itemButton = MakeButton(string.Empty, new Vector2(100, row2 + ButtonNudge), new Vector2(330, 28), () => OpenItemChoices());
        _itemButton.AttachNode(panel);
        MakeText("Location", new Vector2(0, row3 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _locationButton = MakeButton(string.Empty, new Vector2(100, row3 + ButtonNudge), new Vector2(330, 28), () => OpenLocationChoices());
        _locationButton.AttachNode(panel);

        MakeText("Sound", new Vector2(0, row4 + 5), new Vector2(96, 20), 14, TextColor).AttachNode(panel);
        _soundButton = MakeButton(string.Empty, new Vector2(100, row4 + ButtonNudge), new Vector2(150, 28), () => OpenSoundChoices());
        _soundButton.AttachNode(panel);
        _chatBox = new CheckboxNode { Position = new Vector2(258, row4 + 3), Size = new Vector2(24, 24), String = "Chat message" };
        _chatBox.TextColor = TextColor;
        _chatBox.FontSize = 14;
        _chatBox.TextFlags |= TextFlags.Emboss;
        _chatBox.OnChecked = value =>
        {
            EditAlarm((group, index, _) => _manager.ChangeAlarmMessage(group, index, value));
            RefreshDetails();
        };
        _chatBox.AttachNode(panel);
        _previewButton = MakeButton("Preview Alarm", new Vector2(258 + _chatBox.Width + 12, row4 + ButtonNudge), new Vector2(130, 28),
            () => EditAlarm((_, _, alarm) => AlarmManager.PreviewWholeAlarm(alarm)));
        _previewButton.AttachNode(panel);
        panel.AttachNode(view);
    }

    // The selected alarm, found again in its group at the time of the edit, so a removed or moved row gets nothing.
    private void EditAlarm(Action<AlarmGroup, int, Alarm> edit)
    {
        if (_selectedGroup is { } group && _selectedAlarm is { } alarm && IndexOf(group) >= 0
            && group.Alarms.IndexOf(alarm) is var index and >= 0)
        {
            edit(group, index, alarm);
        }
    }

    private void RefreshDetails()
    {
        if (_details == null)
        {
            return;
        }

        var alarm = _selectedAlarm;
        _details.IsVisible = alarm != null && _selectedGroup != null;
        if (alarm == null)
        {
            return;
        }

        if (!_alarmName!.IsFocused)
        {
            _alarmName.SetValueSilent(alarm.Name);
        }

        if (!_alarmOffset!.IsFocused)
        {
            _alarmOffset.SetValueSilent(alarm.SecondOffset.ToString());
        }

        _itemButton!.String = alarm.Item.Name[GatherBuddy.Language].ToString();
        _locationButton!.String = alarm.PreferLocation == null ? "Best location (automatic)"
            : $"{alarm.PreferLocation.Name}  -  {alarm.PreferLocation.Territory.Name}";
        _soundButton!.String = SoundName(alarm.SoundId);
        // Something to show: a sound to play, or a chat message to print.
        var hasSound = alarm.SoundId.ToIdx() is >= 1 and <= 16;
        _previewButton!.IsEnabled = hasSound || alarm.PrintMessage;
        _previewButton.TextTooltip = _previewButton.IsEnabled
            ? "Plays this alarm's sound and prints its chat message, as if it went off. It does not change the schedule."
            : "Pick a sound or turn on the chat message to preview.";
        _chatBox!.SetValueSilent(alarm.PrintMessage);
    }

    private static string SoundName(Sounds sound)
        => sound == Sounds.None ? "No Sound" : $"Sound {sound.ToIdx()}";

    private Vector2 BelowButton(NodeBase button)
        => AnchorOf(button) + new Vector2(0, button.Height);

    private void OpenItemChoices()
    {
        if (_selectedAlarm == null || _itemButton == null)
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        foreach (var item in GatherBuddy.UptimeManager.TimedGatherables.Where(item => item != null).OrderBy(item => item.Name[GatherBuddy.Language].ToString()))
        {
            var captured = item;
            AddUnique(choices, captured.Name[GatherBuddy.Language].ToString(), () =>
            {
                ClosePopup();
                EditAlarm((group, index, _) => _manager.ChangeAlarmItem(group, index, captured));
                RebuildAlarms();
            });
        }

        OpenChoices(choices, BelowButton(_itemButton));
    }

    private void OpenLocationChoices()
    {
        if (_selectedAlarm is not { } selected || _locationButton == null)
        {
            return;
        }

        var choices = new Dictionary<string, Action>
        {
            ["Best location (automatic)"] = () => SetLocation(null),
        };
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
        EditAlarm((group, index, _) => _manager.ChangeAlarmLocation(group, index, location));
        RebuildAlarms();
    }

    private void OpenSoundChoices()
    {
        if (_soundButton == null)
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        foreach (var sound in SoundIds)
        {
            var captured = sound;
            AddUnique(choices, SoundName(captured), () =>
            {
                EditAlarm((group, index, _) => _manager.ChangeAlarmSound(group, index, captured));
                AlarmManager.PreviewAlarm(captured);
                ClosePopup();
                RefreshDetails();
            });
        }

        OpenChoices(choices, BelowButton(_soundButton));
    }

    // Choosing the item is the confirmation: the new alarm is on, prints to chat, and is selected for editing.
    private void OpenAddAlarmChoices()
    {
        if (_selectedGroup is not { } group || _alarms == null)
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        foreach (var item in GatherBuddy.UptimeManager.TimedGatherables.Where(item => item != null).OrderBy(item => item.Name[GatherBuddy.Language].ToString()))
        {
            var captured = item;
            AddUnique(choices, captured.Name[GatherBuddy.Language].ToString(), () =>
            {
                ClosePopup();
                if (IndexOf(group) < 0)
                {
                    return;
                }

                var alarm = new Alarm(captured) { Enabled = true, PrintMessage = true };
                _manager.AddAlarm(group, alarm);
                _selectedAlarm = alarm;
                RebuildAlarms();
            });
        }

        OpenChoices(choices, new Vector2(_windowOrigin.X + LeftWidth + 16, _windowOrigin.Y + PaneOffset + 100));
    }

    // ---- Groups ----

    private void PromptNewGroup()
        => ShowPrompt("New alarm group", null, "New Group", "Create", name =>
        {
            _manager.AddGroup(name);
            SelectNewGroup(_manager.Alarms[^1]);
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

        if (!AlarmGroup.Config.FromBase64(clipboard, out var configGroup))
        {
            Communicator.Print("The clipboard does not hold an alarm group.");
            return;
        }

        var alarms = new List<Alarm>();
        var count = 0;
        foreach (var alarmConfig in configGroup.Alarms)
        {
            count++;
            if (Alarm.FromConfig(alarmConfig, out var alarm) && alarm != null)
            {
                alarms.Add(alarm);
            }
        }

        ShowPrompt("Import from clipboard", alarms.Count < count ? $"{count - alarms.Count} invalid alarms are skipped." : null,
            "Imported Group", "Import", name =>
            {
                // Imported off, like the ImGui page: nothing starts going off until it is turned on.
                var group = new AlarmGroup { Name = name, Description = configGroup.Description, Enabled = false, Alarms = alarms };
                _manager.AddGroup(group);
                SelectNewGroup(group);
            });
    }

    private void OpenGroupMenu(AlarmGroup group, CircleButtonNode button)
    {
        var index = IndexOf(group);
        if (index < 0)
        {
            return;
        }

        OpenContextMenu(button,
            MenuItem(group.Enabled ? "Disable group" : "Enable group", () => ToggleGroupEnabled(group)),
            MenuItem("Move up", () => MoveGroup(group, -1), index > 0),
            MenuItem("Move down", () => MoveGroup(group, 1), index < _manager.Alarms.Count - 1),
            MenuItem("Duplicate", () =>
            {
                var clone = group.Clone();
                clone.Name = $"{group.Name} (Copy)";
                _manager.AddGroup(clone);
                SelectNewGroup(clone);
            }),
            MenuItem("Copy to clipboard", () =>
            {
                try
                {
                    ImGui.SetClipboardText(new AlarmGroup.Config(group).ToBase64());
                    Communicator.PrintClipboardMessage("Alarm Group ", group.Name);
                }
                catch (Exception e)
                {
                    Communicator.PrintClipboardMessage("Alarm Group ", group.Name, e);
                }
            }),
            MenuItem("Make gather window preset", () =>
            {
                _presets.AddPreset(new GatherWindowPreset(group));
                Communicator.Print("Created a gather window preset.");
            }),
            MenuItem("Delete", () => ShowPrompt($"Delete {(string.IsNullOrWhiteSpace(group.Name) ? "this group" : group.Name)}?",
                "The group and its alarms are removed.", null, "Delete", _ =>
                {
                    if (IndexOf(group) is var at and >= 0)
                    {
                        _manager.DeleteGroup(at);
                        if (ReferenceEquals(_selectedGroup, group))
                        {
                            _selectedGroup = null;
                            _selectedAlarm = null;
                        }

                        RebuildGroups();
                        RefreshGroup();
                    }
                })));
    }

    // The group that was clicked, selected or not; the editor and the rows follow.
    private void ToggleGroupEnabled(AlarmGroup group)
    {
        if (IndexOf(group) is var index and >= 0)
        {
            _manager.ToggleGroup(index);
            RebuildGroups();
            if (ReferenceEquals(_selectedGroup, group))
            {
                RefreshGroup();
            }
        }
    }

    private void MoveGroup(AlarmGroup group, int offset)
    {
        var index = IndexOf(group);
        var destination = index + offset;
        if (index >= 0 && destination >= 0 && destination < _manager.Alarms.Count)
        {
            _manager.MoveGroup(index, destination);
            RebuildGroups();
        }
    }

    private void OpenAlarmMenu(AlarmEntry entry, CircleButtonNode button)
    {
        if (entry.Group is not { } group || IndexOf(group) < 0)
        {
            return;
        }

        var alarm = entry.Alarm;
        var index = group.Alarms.IndexOf(alarm);
        var anchor = AnchorOf(button) + new Vector2(-PopupWidth + button.Width, button.Height);
        OpenContextMenu(button,
            MenuItem("Move up", () => MoveAlarm(group, alarm, -1), index > 0),
            MenuItem("Move down", () => MoveAlarm(group, alarm, 1), index >= 0 && index < group.Alarms.Count - 1),
            MenuItem("Move to group...", () => OpenMoveToGroupChoices(group, alarm, anchor), _manager.Alarms.Count > 1),
            MenuItem("Delete", () => DeleteAlarm(entry)));
    }

    private void MoveAlarm(AlarmGroup group, Alarm alarm, int offset)
    {
        var index = group.Alarms.IndexOf(alarm);
        var destination = index + offset;
        if (IndexOf(group) >= 0 && index >= 0 && destination >= 0 && destination < group.Alarms.Count)
        {
            _manager.MoveAlarm(group, index, destination);
            RebuildAlarms();
        }
    }

    private void OpenMoveToGroupChoices(AlarmGroup source, Alarm alarm, Vector2 position)
    {
        var choices = new Dictionary<string, Action>();
        foreach (var destination in _manager.Alarms.Where(other => !ReferenceEquals(other, source)))
        {
            var captured = destination;
            AddUnique(choices, string.IsNullOrWhiteSpace(captured.Name) ? "(unnamed)" : captured.Name, () =>
            {
                ClosePopup();
                MoveAlarmToGroup(source, alarm, captured);
            });
        }

        OpenChoices(choices, position);
    }

    // Takes it out of one group and puts it in the other, so it is scheduled once, under the group it is in now.
    private void MoveAlarmToGroup(AlarmGroup source, Alarm alarm, AlarmGroup destination)
    {
        var index = source.Alarms.IndexOf(alarm);
        if (index < 0 || IndexOf(source) < 0 || IndexOf(destination) < 0 || ReferenceEquals(source, destination))
        {
            Communicator.Print("That alarm or group is gone; nothing was moved.");
            return;
        }

        _manager.DeleteAlarm(source, index);
        _manager.AddAlarm(destination, alarm);
        if (ReferenceEquals(_selectedAlarm, alarm))
        {
            _selectedAlarm = null;
        }

        RebuildAlarms();
        RebuildGroups();
    }

    // ---- Dragging: alarms to reorder or into another group, groups to reorder ----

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

    private sealed record DragSource(AlarmGroup Group, Alarm? Alarm);

    private enum DropKind { GroupReorder, AlarmToGroup, AlarmReorder }

    private sealed record DropTarget(DropKind Kind, Vector2 Position, Vector2 Size, bool After, AlarmGroup? Group, Alarm? Alarm);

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
            _dragGhost.String = source.Alarm != null ? source.Alarm.Item.Name[GatherBuddy.Language].ToString() : source.Group.Name;
            _dragGhost.Position = (mouse - addonPosition) / scale + new Vector2(14, 8);
            _dragGhost.IsVisible = true;
        }

        if (_dropTarget is { } over && _dropRow != null && _dropLine != null)
        {
            var position = (over.Position - addonPosition) / scale;
            var size = over.Size / scale;
            var reorder = over.Kind != DropKind.AlarmToGroup;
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
                    if (!node.IsVisible || node.ItemData is not { } group)
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (!Inside(mouse, position, size) || ReferenceEquals(group, source.Group))
                    {
                        continue;
                    }

                    if (source.Alarm != null)
                    {
                        return new DropTarget(DropKind.AlarmToGroup, position, size, false, group, null);
                    }

                    // Groups only reorder when the list shows them all.
                    return _groupSearch.Length == 0
                        ? new DropTarget(DropKind.GroupReorder, position, size, mouse.Y > position.Y + size.Y / 2, group, null) : null;
                }

                return null;
            }
        }

        if (_alarms != null && source.Alarm != null && !_showUpcoming && ReferenceEquals(source.Group, _selectedGroup))
        {
            var (alarmsPosition, alarmsSize) = RectOf(_alarms);
            if (Inside(mouse, alarmsPosition, alarmsSize))
            {
                foreach (var node in _alarms.OptionNodes)
                {
                    if (!node.IsVisible || node.ItemData is not { } entry || ReferenceEquals(entry.Alarm, source.Alarm))
                    {
                        continue;
                    }

                    var (position, size) = RectOf(node);
                    if (Inside(mouse, position, size))
                    {
                        return new DropTarget(DropKind.AlarmReorder, position, size, mouse.Y > position.Y + size.Y / 2, null, entry.Alarm);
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
            case DropKind.AlarmToGroup when source.Alarm is { } alarm && target.Group is { } destination:
                MoveAlarmToGroup(source.Group, alarm, destination);
                break;
            case DropKind.GroupReorder when target.Group is { } over && IndexOf(source.Group) is var from and >= 0 && IndexOf(over) is var to and >= 0:
            {
                var destination = target.After ? to + 1 : to;
                if (from < destination)
                {
                    destination--;
                }

                if (destination != from)
                {
                    _manager.MoveGroup(from, destination);
                    RebuildGroups();
                }

                break;
            }
            case DropKind.AlarmReorder when source.Alarm is { } moved && target.Alarm is { } over && IndexOf(source.Group) >= 0:
            {
                var from = source.Group.Alarms.IndexOf(moved);
                var to = source.Group.Alarms.IndexOf(over);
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
                    _manager.MoveAlarm(source.Group, from, destination);
                    RebuildAlarms();
                }

                break;
            }
        }
    }
}
