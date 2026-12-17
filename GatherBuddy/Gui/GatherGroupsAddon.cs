using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Alarms;
using GatherBuddy.GatherGroup;
using GatherBuddy.GatherHelper;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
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
/// Gather Groups Evolved: a native window, opened from Navigation, to edit the gather groups: a schedule of items by Eorzea
/// time that <c>/gathergroup</c> uses. It edits the same groups, through the same <see cref="GatherGroupManager"/>, as the
/// ImGui Gather Groups page. The first entry that is up, from the top, is the one that gets gathered, so the order shown is
/// the saved priority order.
/// </summary>
internal sealed partial class GatherGroupsAddon : NativeAddon, IDockedPage
{
    internal const string PageId = "gather_groups";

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
    private static readonly Vector4 WarnColor = new(1f, 0.79f, 0.4f, 1f);
    private static readonly Vector4 Outline = new(0, 0, 0, 1);

    private readonly GatherGroupManager _manager;
    private readonly AlarmManager _alarmManager;
    private readonly GatherWindowManager _presets;
    private readonly AutoGatherListsManager _autoGatherLists;
    private readonly View _view = new();
    private ListNode<TimedGroup, GroupRow>? _groups;
    private ListNode<EntryItem, EntryRow>? _entries;
    private TextButtonNode? _restore;
    private TextNode? _status;
    private TextNode? _noGroup;
    private TextNode? _coverage;
    private ResNode? _groupView;
    private ResNode? _details;
    private TextInputNode? _groupSearchInput;
    private TextInputNode? _nameInput;
    private TextInputNode? _descriptionInput;
    private TextInputNode? _fromInput;
    private TextInputNode? _toInput;
    private TextInputNode? _annotationInput;
    private TextNode? _lengthText;
    private TextButtonNode? _itemButton;
    private TextButtonNode? _locationButton;
    private Vector2 _windowOrigin;
    private Vector2 _windowContent;
    private TimedGroup? _selectedGroup;
    private TimedGroupNode? _selectedNode;
    private string _groupSearch = string.Empty;
    private string _signature = string.Empty;
    private Dictionary<TimedGroupNode, int> _wins = [];
    private int _uncovered;
    private long _nextRefresh;
    private bool _closingForUnload;

    [SetsRequiredMembers]
    public GatherGroupsAddon(GatherGroupManager manager, AlarmManager alarms, GatherWindowManager presets, AutoGatherListsManager lists)
    {
        _manager = manager;
        _alarmManager = alarms;
        _presets = presets;
        _autoGatherLists = lists;
        InternalName = "GBEGatherGroups";
        Title = "Gather Groups Evolved";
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
        _view.OpenEntryMenu = OpenEntryMenu;
        _view.DeleteEntry = DeleteEntry;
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

    private static string Clock(int minute)
        => $"{minute / RealTime.MinutesPerHour:D2}:{minute % RealTime.MinutesPerHour:D2}";

    private static string Span(TimedGroupNode node)
        => node.EorzeaStartMinute == node.EorzeaEndMinute ? "All day"
            : $"{Clock(node.EorzeaStartMinute)} to {Clock(node.EorzeaEndMinute)} ET";

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        var origin = _windowOrigin = ContentStartPosition;
        var content = _windowContent = ContentSize;

        // Run bar: the Eorzea time the groups are read against, and the way back to the default groups.
        _status = MakeText(string.Empty, origin, new Vector2(content.X - 230, 30), 14, TextColor);
        AddNode(_status);
        _restore = MakeButton("Restore default groups", new Vector2(origin.X + content.X - 218, origin.Y), new Vector2(218, 30), PromptRestoreDefaults);
        AddNode(_restore);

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
        AddNode(MakeButton("Import...", new Vector2(origin.X + half + 8, paneTop + 62), new Vector2(half, 26), PromptImportGroup));
        var listTop = paneTop + 94;
        _groups = new ListNode<TimedGroup, GroupRow>
        {
            Position = new Vector2(origin.X, listTop), Size = new Vector2(LeftWidth - 4, origin.Y + content.Y - listTop),
            PlaceholderString = "No gather groups.", OnOptionSelected = SelectGroup, AutoResetScroll = false, NodeReferenceData = _view,
        };
        _groups.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_groups);
        AddNode(new VerticalLineNode { Position = new Vector2(origin.X + LeftWidth + 2, paneTop), Width = 4, Height = content.Y - PaneOffset });

        BuildGroupView(new Vector2(origin.X + LeftWidth + 16, paneTop), new Vector2(content.X - LeftWidth - 16, content.Y - PaneOffset));
        BuildPopups();
        BuildDragNodes();
        _signature = string.Empty;
        RebuildGroups();
        RefreshGroup();
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || _status == null)
        {
            return;
        }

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

        // The clock moves, and the other UI and /gathergroup change groups too.
        var now = Environment.TickCount64;
        if (now < _nextRefresh)
        {
            return;
        }

        _nextRefresh = now + 500;
        _status.String = $"Eorzea time {Clock((int)GatherBuddy.Time.EorzeaMinuteOfDay)}";
        if (_selectedGroup != null && !_manager.Groups.Values.Contains(_selectedGroup))
        {
            ClosePopup();
            _selectedGroup = null;
            _selectedNode = null;
            RefreshGroup();
        }

        if (_signature != Signature())
        {
            RebuildGroups();
            RebuildEntries();
        }
        else if (_selectedGroup != null)
        {
            // The entry that is up now moves on with the clock.
            RebuildEntries();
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
        _entries = null;
        _restore = _itemButton = _locationButton = null;
        _status = _noGroup = _coverage = _lengthText = null;
        _groupView = _details = null;
        _groupSearchInput = _nameInput = _descriptionInput = _fromInput = _toInput = _annotationInput = null;
    }

    // ---- Groups ----

    private string Signature()
        => string.Join('\n', _manager.Groups.Values.Select(group => $"{group.Name}|{group.Nodes.Count}"));

    private void RebuildGroups()
    {
        if (_groups == null)
        {
            return;
        }

        _signature = Signature();
        var groups = _manager.Groups.Values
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

    private void SelectGroup(TimedGroup group)
    {
        ClosePopup();
        _selectedGroup = group;
        _selectedNode = null;
        _entries?.ResetScroll();
        RefreshGroup();
    }

    private void SelectNewGroup(TimedGroup group)
    {
        _groupSearch = string.Empty;
        _groupSearchInput?.SetValueSilent(string.Empty);
        RebuildGroups();
        SelectGroup(group);
    }

    private void BuildGroupView(Vector2 origin, Vector2 size)
    {
        _noGroup = MakeText("Pick a gather group on the left, or create one.", origin + new Vector2(0, 8), new Vector2(size.X, 24), 16, HeadingColor);
        AddNode(_noGroup);

        _groupView = new ResNode { Position = origin, Size = size, IsVisible = false };
        var view = _groupView;
        var right = size.X - RightInset;
        MakeText("Name", new Vector2(0, 5), new Vector2(96, 20), 14, TextColor).AttachNode(view);
        _nameInput = MakeInput(new Vector2(100, 0), new Vector2(right - 100, 28));
        _nameInput.OnInputComplete = value => RenameSelected(value.ExtractText().Trim());
        _nameInput.AttachNode(view);
        MakeText("Description", new Vector2(0, 35), new Vector2(96, 20), 14, TextColor).AttachNode(view);
        _descriptionInput = MakeInput(new Vector2(100, 30), new Vector2(right - 100, 28));
        _descriptionInput.OnInputComplete = value =>
        {
            if (_selectedGroup is { } group && Owns(group) && GatherGroupManager.ChangeDescription(group, value.ExtractText().Trim()))
            {
                _manager.Save();
            }
        };
        _descriptionInput.AttachNode(view);

        const float rowY = 62;
        MakeButton("Add Entry", new Vector2(0, rowY + ButtonNudge), new Vector2(118, 28), OpenAddEntryChoices).AttachNode(view);
        _coverage = MakeText(string.Empty, new Vector2(130, rowY + 7), new Vector2(Math.Max(0, right - 130), 20), 14, FaintColor);
        _coverage.AttachNode(view);

        var listY = rowY + 32;
        const float dividerHeight = 4;
        var dividerY = size.Y - DetailsHeight - dividerHeight;
        _entries = new ListNode<EntryItem, EntryRow>
        {
            Position = new Vector2(0, listY), Size = new Vector2(right + 8, Math.Max(90, dividerY - listY)),
            PlaceholderString = "No entries in this group. Use Add Entry.", OnOptionSelected = SelectEntry,
            AutoResetScroll = false, NodeReferenceData = _view,
        };
        _entries.ScrollBarNode.HideWhenDisabled = true;
        _entries.AttachNode(view);

        new HorizontalLineNode { Position = new Vector2(0, dividerY), Width = right + 8, Height = dividerHeight }.AttachNode(view);
        BuildDetails(view, new Vector2(0, size.Y - DetailsHeight), new Vector2(size.X, DetailsHeight), right);
        AddNode(view);
    }

    // Shows the selected group's current values: its name and its entries.
    private void RefreshGroup()
    {
        if (_groupView == null || _noGroup == null)
        {
            return;
        }

        var group = _selectedGroup;
        _groupView.IsVisible = group != null;
        _noGroup.IsVisible = group == null;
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

        RebuildEntries();
        RestoreGroupSelection();
    }

    private bool Owns(TimedGroup group)
        => _manager.Groups.Values.Contains(group);

    private void RenameSelected(string name)
    {
        if (_selectedGroup is { } group && Owns(group))
        {
            if (_manager.RenameGroup(group, name))
            {
                _manager.Save();
                RebuildGroups();
            }
            else if (name != group.Name)
            {
                // Names are the command argument: blank ones and ones that differ only by case are refused.
                Communicator.Print(name.Length == 0 ? "A group needs a name." : $"There is already a group called {name}.");
            }
        }

        RefreshGroup();
    }

    // ---- Entries ----

    private sealed record EntryItem(TimedGroup Group, TimedGroupNode Node);

    // Which entry is up for each minute of the day, from the top: the same first match /gathergroup makes.
    private void ComputeCoverage(TimedGroup group)
    {
        _wins = [];
        _uncovered = 0;
        for (uint minute = 0; minute < RealTime.MinutesPerDay; minute++)
        {
            var node = group.CurrentNode(minute);
            if (node == null)
            {
                _uncovered++;
            }
            else
            {
                _wins[node] = _wins.GetValueOrDefault(node) + 1;
            }
        }
    }

    private void RebuildEntries()
    {
        if (_entries == null)
        {
            return;
        }

        var group = _selectedGroup;
        var items = group == null ? [] : group.Nodes.Select(node => new EntryItem(group, node)).ToList();
        if (group != null)
        {
            ComputeCoverage(group);
        }

        if (!_entries.Options.SequenceEqual(items))
        {
            _entries.Options = items;
        }

        _view.Wins = _wins;
        _view.CurrentNode = group?.CurrentNode((uint)GatherBuddy.Time.EorzeaMinuteOfDay);
        _entries.Update();
        _coverage!.String = group == null ? string.Empty
            : _uncovered > 0 ? $"{_uncovered} of {RealTime.MinutesPerDay} Eorzea minutes have no item."
            : "Every Eorzea minute has an item.";
        _coverage.TextColor = _uncovered > 0 ? WarnColor : FaintColor;
        _entries.SelectedOptions.Clear();
        var selected = items.Find(entry => ReferenceEquals(entry.Node, _selectedNode));
        if (selected != null)
        {
            _entries.SelectedOptions.Add(selected);
        }
        else
        {
            _selectedNode = null;
        }

        _entries.Update();
        RefreshDetails();
    }

    private void SelectEntry(EntryItem entry)
    {
        _selectedNode = entry.Node;
        RefreshDetails();
    }

    private void DeleteEntry(EntryItem entry)
    {
        if (Owns(entry.Group) && entry.Group.Nodes.IndexOf(entry.Node) is var index and >= 0
            && GatherGroupManager.ChangeGroupNode(entry.Group, index, null, null, null, null, true))
        {
            _manager.Save();
            if (ReferenceEquals(_selectedNode, entry.Node))
            {
                _selectedNode = null;
            }

            RebuildEntries();
            RebuildGroups();
        }
    }

    private sealed class View
    {
        public Action<TimedGroup, CircleButtonNode>? OpenGroupMenu;
        public Action<EntryItem, CircleButtonNode>? OpenEntryMenu;
        public Action<EntryItem>? DeleteEntry;
        public Action<DragSource, Action?>? BeginDrag;
        public Dictionary<TimedGroupNode, int> Wins = [];
        public TimedGroupNode? CurrentNode;
    }

    private sealed class GroupRow : ListItemNode<TimedGroup>, IListItemNode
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
            });
        }

        protected override void SetNodeData(TimedGroup group)
            => _label.String = $"{(string.IsNullOrWhiteSpace(group.Name) ? "(unnamed)" : group.Name)} ({group.Nodes.Count})";

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Width = Math.Max(0, Width - 40);
            _actions.Position = new Vector2(Math.Max(0, Width - 28), 1);
        }
    }

    private sealed class EntryRow : ListItemNode<EntryItem>, IListItemNode
    {
        public static float ItemHeight => RowHeight;
        private readonly IconImageNode _icon;
        private readonly TextNode _name;
        private readonly TextNode _detail;
        private readonly TextNode _length;
        private readonly CircleButtonNode _actions;
        private readonly CircleButtonNode _delete;

        public EntryRow()
        {
            _icon = new IconImageNode { Position = new Vector2(8, 4), Size = new Vector2(24, 24) };
            _icon.AttachNode(this);
            _name = MakeText(string.Empty, new Vector2(40, 1), new Vector2(200, 16), 14, TextColor);
            _name.AttachNode(this);
            _detail = MakeText(string.Empty, new Vector2(40, 16), new Vector2(200, 16), 14, FaintColor);
            _detail.AttachNode(this);
            _length = MakeText(string.Empty, new Vector2(0, 6), new Vector2(150, 20), 14, FaintColor, alignment: AlignmentType.Right);
            _length.AttachNode(this);
            _actions = new CircleButtonNode { Size = new Vector2(24, 24), Icon = CircleButtonIcon.GearCog };
            _actions.TextTooltip = "Actions";
            _actions.OnClick = () =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.OpenEntryMenu?.Invoke(entry, _actions);
                }
            };
            _actions.AttachNode(this);
            _delete = new CircleButtonNode { Size = new Vector2(28, 28), Icon = CircleButtonIcon.Cross };
            _delete.OnClick = () =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.DeleteEntry?.Invoke(entry);
                }
            };
            _delete.AttachNode(this);
            OnMouseDown(this, right =>
            {
                if (ItemData is not { } entry || ReferenceData is not View view)
                {
                    return;
                }

                if (right)
                {
                    view.OpenEntryMenu?.Invoke(entry, _actions);
                }
                else
                {
                    view.BeginDrag?.Invoke(new DragSource(entry.Group, entry.Node), null);
                }
            });
        }

        protected override void SetNodeData(EntryItem entry)
        {
            var node = entry.Node;
            var view = ReferenceData as View;
            _icon.IconId = node.Item.ItemData.Icon;
            _name.String = node.Item.Name[GatherBuddy.Language].ToString();
            var current = view != null && ReferenceEquals(view.CurrentNode, node);
            _name.TextColor = current ? ActiveColor : TextColor;
            var parts = new List<string> { Span(node), node.PreferLocation?.Name ?? "Automatic location" };
            if (!string.IsNullOrWhiteSpace(node.Annotation))
            {
                parts.Add(node.Annotation);
            }

            _detail.String = string.Join("  -  ", parts);
            // The length, with how much of it is lost to entries above, and a mark on the one that is up now.
            var length = node.Length();
            var won = view?.Wins.GetValueOrDefault(node) ?? length;
            _length.String = current ? "Up now" : $"{length} min";
            _length.TextColor = current ? ActiveColor : won < length ? WarnColor : FaintColor;
            if (won < length && !current)
            {
                _length.String = $"{length} min ({length - won} covered above)";
            }
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _delete.Position = new Vector2(Math.Max(0, Width - 36), 2);
            _actions.Position = new Vector2(Math.Max(0, Width - 68), 4);
            _length.Position = new Vector2(Math.Max(0, Width - 232), 6);
            _name.Size = new Vector2(Math.Max(0, Width - 280), 16);
            _detail.Size = new Vector2(Math.Max(0, Width - 280), 16);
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
