using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Alarms;
using GatherBuddy.GatherHelper;
using GatherBuddy.Interfaces;
using GatherBuddy.Time;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;

namespace GatherBuddy.Gui;

/// <summary>
/// Alarms Evolved: a native window, opened from Navigation, to turn alarms on and off, see which go off next, and edit the
/// alarm groups. It edits the same groups, through the same <see cref="AlarmManager"/>, as the ImGui Alarms page, and all
/// scheduling and notification stay in the manager: opening, closing or switching away from this window changes nothing.
/// </summary>
internal sealed partial class AlarmsAddon : NativeAddon, IDockedPage
{
    internal const string PageId = "alarms";

    private const float LeftWidth = 250;
    private const float RightInset = 14;
    private const float PaneOffset = 32;
    private const float ButtonNudge = 2;
    private const float RowHeight = 32;
    private const float GroupRowHeight = 26;
    private const float DetailsHeight = 152;
    private const float PopupWidth = 300;
    private const float PopupHeight = 252;
    private static readonly Vector2 PopupParked = new(-2000, -2000);
    private static readonly Vector4 TextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    private static readonly Vector4 HeadingColor = new(160 / 255f, 160 / 255f, 160 / 255f, 1f);
    private static readonly Vector4 FaintColor = new(0.62f, 0.6f, 0.54f, 1f);
    private static readonly Vector4 ActiveColor = new(0.55f, 0.9f, 0.45f, 1f);
    private static readonly Vector4 NowColor = new(1f, 0.82f, 0.35f, 1f);
    private static readonly Vector4 Outline = new(0, 0, 0, 1);
    private static readonly Sounds[] SoundIds = Array.FindAll(Enum.GetValues<Sounds>(), sound => sound != Sounds.Unknown);

    private readonly AlarmManager _manager;
    private readonly GatherWindowManager _presets;
    private readonly View _view = new();
    private ListNode<AlarmGroup, GroupRow>? _groups;
    private ListNode<AlarmEntry, AlarmRow>? _alarms;
    private ListNode<AlarmEntry, AlarmRow>? _upcoming;
    private TextButtonNode? _toggle;
    private TextButtonNode? _groupTab;
    private TextButtonNode? _upcomingTab;
    private TextNode? _status;
    private TextNode? _noGroup;
    private TextNode? _alarmCount;
    private TextNode? _upcomingEmpty;
    private ResNode? _groupView;
    private ResNode? _upcomingView;
    private ResNode? _details;
    private TextInputNode? _groupSearchInput;
    private TextInputNode? _nameInput;
    private TextInputNode? _descriptionInput;
    private TextInputNode? _alarmName;
    private TextInputNode? _alarmOffset;
    private TextButtonNode? _enableGroup;
    private TextButtonNode? _itemButton;
    private TextButtonNode? _locationButton;
    private TextButtonNode? _soundButton;
    private CheckboxNode? _chatBox;
    private Vector2 _windowOrigin;
    private Vector2 _windowContent;
    private AlarmGroup? _selectedGroup;
    private Alarm? _selectedAlarm;
    private string _groupSearch = string.Empty;
    private string _signature = string.Empty;
    private bool _showUpcoming;
    private long _nextRefresh;
    private bool _closingForUnload;

    [SetsRequiredMembers]
    public AlarmsAddon(AlarmManager manager, GatherWindowManager presets)
    {
        _manager = manager;
        _presets = presets;
        InternalName = "GBEAlarms";
        Title = "Alarms Evolved";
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
        _view.OpenGroupMenu = OpenGroupMenu;
        _view.OpenAlarmMenu = OpenAlarmMenu;
        _view.ToggleAlarm = ToggleAlarm;
        _view.DeleteAlarm = DeleteAlarm;
        _view.OpenUpcoming = ShowAlarmFromUpcoming;
        _view.BeginDrag = BeginDrag;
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

    private static TextButtonNode MakeButton(string label, Vector2 position, Vector2 size, Action onClick)
        => new() { TextFlags = TextFlags.Emboss, FontSize = 14, Position = position, Size = size, String = label, OnClick = onClick };

    private static TextInputNode MakeInput(Vector2 position, Vector2 size)
    {
        var input = new TextInputNode { Position = position, Size = size };
        input.CurrentTextNode.TextColor = Vector4.One;
        input.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        return input;
    }

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        var origin = _windowOrigin = ContentStartPosition;
        var content = _windowContent = ContentSize;

        // Run bar: the global switch, what goes off next, and the two views.
        _toggle = MakeButton("Alarms", origin, new Vector2(150, 30), ToggleAlarms);
        AddNode(_toggle);
        _upcomingTab = MakeButton("Upcoming", new Vector2(origin.X + content.X - 118, origin.Y), new Vector2(118, 30), () => ShowUpcoming(true));
        AddNode(_upcomingTab);
        _groupTab = MakeButton("Group", new Vector2(origin.X + content.X - 118 - 8 - 100, origin.Y), new Vector2(100, 30), () => ShowUpcoming(false));
        AddNode(_groupTab);
        _status = MakeText(string.Empty, new Vector2(origin.X + 162, origin.Y), new Vector2(content.X - 162 - 236, 30), 14, TextColor);
        AddNode(_status);

        // Left pane: search, new group and the groups.
        var paneTop = origin.Y + PaneOffset;
        AddNode(new SimpleNineGridNode
        {
            Position = new Vector2(origin.X - 4, paneTop), Size = new Vector2(LeftWidth, 56),
            TexturePath = "ui/uld/BgParts.tex", TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16), Offsets = new Vector4(7),
        });
        AddNode(MakeText("Group Search", new Vector2(origin.X, paneTop), new Vector2(LeftWidth - 12, 24), 20, HeadingColor, FontType.Jupiter));
        _groupSearchInput = MakeInput(new Vector2(origin.X, paneTop + 26), new Vector2(LeftWidth - 12, 28));
        _groupSearchInput.SetValueSilent(_groupSearch);
        _groupSearchInput.OnInputReceived = value =>
        {
            _groupSearch = value.ExtractText().Trim();
            _groups?.ResetScroll();
            RebuildGroups();
        };
        AddNode(_groupSearchInput);
        const float half = (LeftWidth - 12 - 8) / 2;
        AddNode(MakeButton("New Group", new Vector2(origin.X, paneTop + 62), new Vector2(half, 26), PromptNewGroup));
        var importButton = MakeButton("Import...", new Vector2(origin.X + half + 8, paneTop + 62), new Vector2(half, 26), () => { });
        importButton.OnClick = PromptImportGroup;
        AddNode(importButton);
        var listTop = paneTop + 94;
        _groups = new ListNode<AlarmGroup, GroupRow>
        {
            Position = new Vector2(origin.X, listTop), Size = new Vector2(LeftWidth - 4, origin.Y + content.Y - listTop),
            PlaceholderString = "No alarm groups.", OnOptionSelected = SelectGroup, AutoResetScroll = false, NodeReferenceData = _view,
        };
        _groups.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_groups);
        AddNode(new VerticalLineNode { Position = new Vector2(origin.X + LeftWidth + 2, paneTop), Width = 4, Height = content.Y - PaneOffset });

        var rightOrigin = new Vector2(origin.X + LeftWidth + 16, paneTop);
        var rightSize = new Vector2(content.X - LeftWidth - 16, content.Y - PaneOffset);
        BuildGroupView(rightOrigin, rightSize);
        BuildUpcomingView(rightOrigin, rightSize);
        BuildPopups();
        BuildDragNodes();
        _signature = string.Empty;
        RebuildGroups();
        ShowUpcoming(_showUpcoming);
        RefreshGroup();
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || _toggle == null)
        {
            return;
        }

        UpdateStatus();
        UpdateDrag(addon);
        // Not at once: a popup opened from the game's context menu starts while that menu still holds the focus.
        if (_popupDismiss is { IsVisible: true } && Environment.TickCount64 - _popupOpenedAt > 600)
        {
            var unitManager = RaptureAtkUnitManager.Instance();
            if (unitManager != null && unitManager->FocusedAddon != addon)
            {
                ClosePopup();
            }
        }

        // The other UI, the alarms firing and the clock change things too.
        var now = Environment.TickCount64;
        if (now < _nextRefresh)
        {
            return;
        }

        _nextRefresh = now + 500;
        if (_selectedGroup != null && !_manager.Alarms.Contains(_selectedGroup))
        {
            ClosePopup();
            _selectedGroup = null;
            _selectedAlarm = null;
            RefreshGroup();
        }

        if (_signature != Signature())
        {
            RebuildGroups();
            RebuildAlarms();
        }

        if (_showUpcoming)
        {
            RebuildUpcoming();
        }
        else
        {
            _alarms?.Update();
        }

        _groups?.Update();
    }

    protected override unsafe void OnHide(AtkUnitBase* addon)
    {
        CancelDrag();
        ClosePopup();
        CloseContextMenu(addon);
    }

    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        CloseContextMenu(addon);
        DisposePopups();
        ClearDragNodes();
        _groups = null;
        _alarms = _upcoming = null;
        _toggle = _groupTab = _upcomingTab = _enableGroup = _itemButton = _locationButton = _soundButton = null;
        _status = _noGroup = _alarmCount = _upcomingEmpty = null;
        _groupView = _upcomingView = _details = null;
        _groupSearchInput = _nameInput = _descriptionInput = _alarmName = _alarmOffset = null;
        _chatBox = null;
    }

    // ---- Run bar ----

    private void ToggleAlarms()
    {
        if (GatherBuddy.Config.AlarmsEnabled)
        {
            _manager.Disable();
        }
        else
        {
            _manager.Enable();
        }
    }

    // The next alarm is read from the manager's own schedule, with the lead time already taken off.
    private List<(Alarm Alarm, TimeStamp Trigger)> Scheduled()
        => [.. _manager.ActiveAlarms.OrderBy(entry => entry.Item2)];

    private void UpdateStatus()
    {
        var enabled = GatherBuddy.Config.AlarmsEnabled;
        _toggle!.String = enabled ? "Turn alarms off" : "Turn alarms on";
        var scheduled = Scheduled();
        if (!enabled)
        {
            _status!.String = "Alarms are off.";
            _status.TextColor = FaintColor;
        }
        else if (scheduled.Count == 0)
        {
            _status!.String = "No alarms scheduled. Turn on a group and its alarms.";
            _status.TextColor = FaintColor;
        }
        else
        {
            var (alarm, trigger) = scheduled[0];
            _status!.String = $"Next: {alarm.Item.Name[GatherBuddy.Language]} {CountdownText(trigger)}";
            _status.TextColor = ActiveColor;
        }
    }

    private static string CountdownText(TimeStamp trigger)
    {
        var now = GatherBuddy.Time.ServerTime;
        return trigger > now ? $"in {TimeInterval.DurationString(trigger, now, false)}" : "now";
    }

    private void ShowUpcoming(bool upcoming)
    {
        _showUpcoming = upcoming;
        if (_groupView != null) _groupView.IsVisible = !upcoming && _selectedGroup != null;
        if (_noGroup != null) _noGroup.IsVisible = !upcoming && _selectedGroup == null;
        if (_upcomingView != null) _upcomingView.IsVisible = upcoming;
        if (_groupTab != null) _groupTab.TextColor = upcoming ? TextColor : ActiveColor;
        if (_upcomingTab != null) _upcomingTab.TextColor = upcoming ? ActiveColor : TextColor;
        ClosePopup();
        if (upcoming)
        {
            RebuildUpcoming();
        }
    }

    // ---- Groups ----

    private string Signature()
        => string.Join('\n', _manager.Alarms.Select(group =>
            $"{group.Name}|{group.Enabled}|{string.Join(',', group.Alarms.Select(alarm => alarm.Enabled ? 1 : 0))}"));

    private void RebuildGroups()
    {
        if (_groups == null)
        {
            return;
        }

        _signature = Signature();
        var groups = _manager.Alarms
            .Where(group => _groupSearch.Length == 0 || group.Name.Contains(_groupSearch, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
        if (!_groups.Options.SequenceEqual(groups))
        {
            _groups.Options = groups;
        }

        RestoreGroupSelection();
    }

    private void RestoreGroupSelection()
    {
        if (_groups == null)
        {
            return;
        }

        _groups.SelectedOptions.Clear();
        if (_selectedGroup != null && _groups.Options.Contains(_selectedGroup))
        {
            _groups.SelectedOptions.Add(_selectedGroup);
        }

        _groups.Update();
    }

    private void SelectGroup(AlarmGroup group)
    {
        ClosePopup();
        _selectedGroup = group;
        _selectedAlarm = null;
        _alarms?.ResetScroll();
        RefreshGroup();
    }

    private void SelectNewGroup(AlarmGroup group)
    {
        _groupSearch = string.Empty;
        _groupSearchInput?.SetValueSilent(string.Empty);
        _showUpcoming = false;
        SelectGroup(group);
        RebuildGroups();
        ShowUpcoming(false);
    }

    private void BuildGroupView(Vector2 origin, Vector2 size)
    {
        _noGroup = MakeText("Pick an alarm group on the left, or create one.", origin + new Vector2(0, 8), new Vector2(size.X, 24), 16, HeadingColor);
        AddNode(_noGroup);

        _groupView = new ResNode { Position = origin, Size = size, IsVisible = false };
        var view = _groupView;
        var right = size.X - RightInset;
        MakeText("Name", new Vector2(0, 5), new Vector2(96, 20), 14, TextColor).AttachNode(view);
        _nameInput = MakeInput(new Vector2(100, 0), new Vector2(right - 146 - 100, 28));
        _nameInput.OnInputComplete = value =>
        {
            if (_selectedGroup != null && IndexOf(_selectedGroup) is var index and >= 0)
            {
                _manager.ChangeGroupName(index, value.ExtractText().Trim());
                RebuildGroups();
            }

            RefreshGroup();
        };
        _nameInput.AttachNode(view);
        MakeText("Description", new Vector2(0, 35), new Vector2(96, 20), 14, TextColor).AttachNode(view);
        _descriptionInput = MakeInput(new Vector2(100, 30), new Vector2(right - 100, 28));
        _descriptionInput.OnInputComplete = value =>
        {
            if (_selectedGroup != null && IndexOf(_selectedGroup) is var index and >= 0)
            {
                _manager.ChangeGroupDescription(index, value.ExtractText().Trim());
            }
        };
        _descriptionInput.AttachNode(view);
        _enableGroup = MakeButton("Enable Group", new Vector2(right - 138, ButtonNudge), new Vector2(138, 28), () =>
        {
            if (_selectedGroup != null && IndexOf(_selectedGroup) is var index and >= 0)
            {
                _manager.ToggleGroup(index);
                RefreshGroup();
                RebuildGroups();
            }
        });
        _enableGroup.AttachNode(view);

        const float rowY = 62;
        MakeButton("Add Alarm", new Vector2(0, rowY + ButtonNudge), new Vector2(118, 28), OpenAddAlarmChoices).AttachNode(view);
        MakeButton("Enable all", new Vector2(126, rowY + ButtonNudge), new Vector2(118, 28), () => SetAllEnabled(true)).AttachNode(view);
        MakeButton("Disable all", new Vector2(252, rowY + ButtonNudge), new Vector2(118, 28), () => SetAllEnabled(false)).AttachNode(view);
        _alarmCount = MakeText(string.Empty, new Vector2(382, rowY + 7), new Vector2(Math.Max(0, right - 382), 20), 14, FaintColor);
        _alarmCount.AttachNode(view);

        var listY = rowY + 32;
        // The divider and the editor are pinned to the bottom; the list runs right up to the divider.
        const float dividerHeight = 4;
        var dividerY = size.Y - DetailsHeight - dividerHeight;
        var listHeight = Math.Max(90, dividerY - listY);
        _alarms = new ListNode<AlarmEntry, AlarmRow>
        {
            Position = new Vector2(0, listY), Size = new Vector2(right + 8, listHeight),
            PlaceholderString = "No alarms in this group. Use Add Alarm.", OnOptionSelected = SelectAlarm,
            AutoResetScroll = false, NodeReferenceData = _view,
        };
        _alarms.ScrollBarNode.HideWhenDisabled = true;
        _alarms.AttachNode(view);

        new HorizontalLineNode { Position = new Vector2(0, dividerY), Width = right + 8, Height = dividerHeight }.AttachNode(view);
        BuildDetails(view, new Vector2(0, size.Y - DetailsHeight), new Vector2(size.X, DetailsHeight), right);
        AddNode(view);
    }

    private void BuildUpcomingView(Vector2 origin, Vector2 size)
    {
        _upcomingView = new ResNode { Position = origin, Size = size, IsVisible = false };
        MakeText("Alarms that go off next, across every enabled group. Click one to edit it.", new Vector2(0, 4), new Vector2(size.X, 20), 14, HeadingColor)
            .AttachNode(_upcomingView);
        _upcomingEmpty = MakeText(string.Empty, new Vector2(0, 40), new Vector2(size.X, 20), 14, FaintColor);
        _upcomingEmpty.AttachNode(_upcomingView);
        _upcoming = new ListNode<AlarmEntry, AlarmRow>
        {
            Position = new Vector2(0, 30), Size = new Vector2(size.X - RightInset + 8, size.Y - 30), EnableSelection = false,
            AutoResetScroll = false, NodeReferenceData = _view, PlaceholderString = string.Empty,
        };
        _upcoming.ScrollBarNode.HideWhenDisabled = true;
        _upcoming.AttachNode(_upcomingView);
        AddNode(_upcomingView);
    }

    // Shows the selected group's current values: its name, whether it is on, and its alarms.
    private void RefreshGroup()
    {
        if (_groupView == null || _noGroup == null)
        {
            return;
        }

        var group = _selectedGroup;
        _groupView.IsVisible = !_showUpcoming && group != null;
        _noGroup.IsVisible = !_showUpcoming && group == null;
        if (group == null)
        {
            RestoreGroupSelection();
            return;
        }

        if (!_nameInput!.IsFocused)
        {
            _nameInput.SetValueSilent(group.Name);
        }

        if (!_descriptionInput!.IsFocused)
        {
            _descriptionInput.SetValueSilent(group.Description);
        }

        _enableGroup!.String = group.Enabled ? "Disable Group" : "Enable Group";
        RebuildAlarms();
        RestoreGroupSelection();
    }

    private int IndexOf(AlarmGroup group)
        => _manager.Alarms.IndexOf(group);

    private void SetAllEnabled(bool enabled)
    {
        if (_selectedGroup is not { } group || IndexOf(group) < 0)
        {
            return;
        }

        for (var i = 0; i < group.Alarms.Count; i++)
        {
            if (group.Alarms[i].Enabled != enabled)
            {
                _manager.ToggleAlarm(group, i);
            }
        }

        RebuildAlarms();
    }

    // ---- Alarm rows ----

    private sealed record AlarmEntry(AlarmGroup? Group, Alarm Alarm, TimeStamp? Trigger = null);

    private void RebuildAlarms()
    {
        if (_alarms == null)
        {
            return;
        }

        var group = _selectedGroup;
        var entries = group == null ? [] : group.Alarms.Select(alarm => new AlarmEntry(group, alarm)).ToList();
        if (!_alarms.Options.SequenceEqual(entries))
        {
            _alarms.Options = entries;
        }
        else
        {
            _alarms.Update();
        }

        _alarmCount!.String = group == null ? string.Empty
            : $"{group.Alarms.Count} alarms, {group.Alarms.Count(alarm => alarm.Enabled)} on";
        _alarms.SelectedOptions.Clear();
        var selected = entries.Find(entry => ReferenceEquals(entry.Alarm, _selectedAlarm));
        if (selected != null)
        {
            _alarms.SelectedOptions.Add(selected);
        }
        else
        {
            _selectedAlarm = null;
        }

        _alarms.Update();
        RefreshDetails();
    }

    private void RebuildUpcoming()
    {
        if (_upcoming == null)
        {
            return;
        }

        var entries = Scheduled().Select(entry => new AlarmEntry(
            _manager.Alarms.Find(group => group.Alarms.Contains(entry.Alarm)), entry.Alarm, entry.Trigger)).ToList();
        if (!_upcoming.Options.SequenceEqual(entries))
        {
            _upcoming.Options = entries;
        }
        else
        {
            _upcoming.Update();
        }

        _upcomingEmpty!.String = entries.Count > 0 ? string.Empty
            : GatherBuddy.Config.AlarmsEnabled ? "Nothing is scheduled. Turn on a group and the alarms in it." : "Alarms are off.";
    }

    private void SelectAlarm(AlarmEntry entry)
    {
        _selectedAlarm = entry.Alarm;
        RefreshDetails();
    }

    private void ShowAlarmFromUpcoming(AlarmEntry entry)
    {
        if (entry.Group == null)
        {
            return;
        }

        _selectedGroup = entry.Group;
        _selectedAlarm = entry.Alarm;
        ShowUpcoming(false);
        RefreshGroup();
    }

    private void ToggleAlarm(AlarmEntry entry)
    {
        if (entry.Group is { } group && group.Alarms.IndexOf(entry.Alarm) is var index and >= 0 && IndexOf(group) >= 0)
        {
            _manager.ToggleAlarm(group, index);
            RebuildAlarms();
        }
    }

    private void DeleteAlarm(AlarmEntry entry)
    {
        if (entry.Group is { } group && group.Alarms.IndexOf(entry.Alarm) is var index and >= 0 && IndexOf(group) >= 0)
        {
            _manager.DeleteAlarm(group, index);
            if (ReferenceEquals(_selectedAlarm, entry.Alarm))
            {
                _selectedAlarm = null;
            }

            RebuildAlarms();
        }
    }

    private sealed class View
    {
        public Action<AlarmGroup, CircleButtonNode>? OpenGroupMenu;
        public Action<AlarmEntry, CircleButtonNode>? OpenAlarmMenu;
        public Action<AlarmEntry>? ToggleAlarm;
        public Action<AlarmEntry>? DeleteAlarm;
        public Action<AlarmEntry>? OpenUpcoming;
        public Action<DragSource, Action?>? BeginDrag;
    }

    private sealed class GroupRow : ListItemNode<AlarmGroup>, IListItemNode
    {
        public static float ItemHeight => GroupRowHeight;
        private readonly TextNode _label;
        private readonly CircleButtonNode _actions;

        public GroupRow()
        {
            _label = MakeText(string.Empty, new Vector2(8, 3), new Vector2(200, 20), 14, TextColor);
            _label.AttachNode(this);
            _actions = new CircleButtonNode { Size = new Vector2(24, 24), Icon = CircleButtonIcon.GearCog };
            _actions.TextTooltip = "Actions";
            _actions.OnClick = () =>
            {
                if (ItemData is { } group && ReferenceData is View view)
                {
                    view.OpenGroupMenu?.Invoke(group, _actions);
                }
            };
            _actions.AttachNode(this);
            OnMouseDown(this, right =>
            {
                if (ItemData is not { } group || ReferenceData is not View view)
                {
                    return;
                }

                if (right)
                {
                    view.OpenGroupMenu?.Invoke(group, _actions);
                }
                else
                {
                    view.BeginDrag?.Invoke(new DragSource(group, null), null);
                }
            });
        }

        protected override void SetNodeData(AlarmGroup group)
        {
            _label.String = $"{(string.IsNullOrWhiteSpace(group.Name) ? "(unnamed)" : group.Name)} ({group.Alarms.Count})";
            _label.TextColor = group.Enabled ? ActiveColor : FaintColor;
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Width = Math.Max(0, Width - 40);
            _actions.Position = new Vector2(Math.Max(0, Width - 28), 1);
        }
    }

    private sealed class AlarmRow : ListItemNode<AlarmEntry>, IListItemNode
    {
        public static float ItemHeight => RowHeight;
        private readonly CheckboxNode _enabled;
        private readonly IconImageNode _icon;
        private readonly TextNode _name;
        private readonly TextNode _detail;
        private readonly TextNode _next;
        private readonly CircleButtonNode _actions;
        private readonly CircleButtonNode _delete;

        public AlarmRow()
        {
            _enabled = new CheckboxNode { Position = new Vector2(4, 4), Size = new Vector2(24, 24) };
            _enabled.OnChecked = _ =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.ToggleAlarm?.Invoke(entry);
                }
            };
            _enabled.AttachNode(this);
            _icon = new IconImageNode { Position = new Vector2(32, 4), Size = new Vector2(24, 24) };
            _icon.AttachNode(this);
            _name = MakeText(string.Empty, new Vector2(64, 1), new Vector2(200, 16), 14, TextColor);
            _name.AttachNode(this);
            _detail = MakeText(string.Empty, new Vector2(64, 16), new Vector2(200, 16), 14, FaintColor);
            _detail.AttachNode(this);
            _next = MakeText(string.Empty, new Vector2(0, 6), new Vector2(120, 20), 14, FaintColor, alignment: AlignmentType.Right);
            _next.AttachNode(this);
            _actions = new CircleButtonNode { Size = new Vector2(24, 24), Icon = CircleButtonIcon.GearCog };
            _actions.TextTooltip = "Actions";
            _actions.OnClick = () =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.OpenAlarmMenu?.Invoke(entry, _actions);
                }
            };
            _actions.AttachNode(this);
            _delete = new CircleButtonNode { Size = new Vector2(28, 28), Icon = CircleButtonIcon.Cross };
            _delete.OnClick = () =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.DeleteAlarm?.Invoke(entry);
                }
            };
            _delete.AttachNode(this);
            OnMouseDown(this, right =>
            {
                if (ItemData is not { } entry || ReferenceData is not View view)
                {
                    return;
                }

                if (right && entry.Trigger == null)
                {
                    view.OpenAlarmMenu?.Invoke(entry, _actions);
                }
                else if (!right && entry.Trigger != null)
                {
                    view.OpenUpcoming?.Invoke(entry);
                }
                else if (!right && entry.Group != null)
                {
                    view.BeginDrag?.Invoke(new DragSource(entry.Group, entry.Alarm), null);
                }
            });
        }

        protected override void SetNodeData(AlarmEntry entry)
        {
            var upcoming = entry.Trigger != null;
            var alarm = entry.Alarm;
            var item = alarm.Item.Name[GatherBuddy.Language].ToString();
            _enabled.IsVisible = _actions.IsVisible = _delete.IsVisible = !upcoming;
            _enabled.SetValueSilent(alarm.Enabled);
            _icon.IconId = alarm.Item.ItemData.Icon;
            _name.String = string.IsNullOrWhiteSpace(alarm.Name) ? item : $"{alarm.Name} ({item})";
            _name.TextColor = upcoming || alarm.Enabled ? TextColor : FaintColor;
            var location = alarm.PreferLocation?.Name ?? "Best location";
            _detail.String = upcoming
                ? $"{(entry.Group == null ? string.Empty : $"{entry.Group.Name} - ")}{location}  -  {alarm.SecondOffset}s early"
                : $"{location}  -  {alarm.SecondOffset}s early";
            _next.String = upcoming ? CountdownText(entry.Trigger!.Value) : NextText(alarm);
            _next.TextColor = _next.String == "now" || _next.String == "Triggered now" ? NowColor : FaintColor;
        }

        // When the alarm next goes off, from the same uptime the manager schedules by, with its lead time.
        private static string NextText(Alarm alarm)
        {
            var (_, time) = AlarmManager.GetUptime(alarm);
            var now = GatherBuddy.Time.ServerTime.AddSeconds(alarm.SecondOffset);
            return time.Start > now ? $"in {TimeInterval.DurationString(time.Start, now, false)}" : "Triggered now";
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _delete.Position = new Vector2(Math.Max(0, Width - 36), 2);
            _actions.Position = new Vector2(Math.Max(0, Width - 68), 4);
            _next.Position = new Vector2(Math.Max(0, Width - 196), 6);
            _name.Size = new Vector2(Math.Max(0, Width - 270), 16);
            _detail.Size = new Vector2(Math.Max(0, Width - 270), 16);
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

    // A mouse press on a row, told apart as a right click or not. The row's own selection handler has already run.
    private static unsafe void OnMouseDown(NodeBase node, Action<bool> onDown)
        => node.AddEvent(AtkEventType.MouseDown,
            (AtkEventListener* _, AtkEventType _, int _, AtkEvent* _, AtkEventData* data)
                => onDown(data != null && data->MouseData.ButtonId == 1));
}
