using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Crafting;
using GatherBuddy.Interfaces;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;

namespace GatherBuddy.Gui;

/// <summary>
/// Auto-Gather Evolved: a native window, opened from Navigation, to run Auto-Gather and edit its lists. A run bar at the top
/// starts and pauses it and shows what it is doing; the lists are on the left, and the selected list's options and items on
/// the right. It edits the same lists, through the same manager, as the ImGui Auto-Gather page, and never starts or stops
/// gathering by being opened, closed or switched away from.
/// </summary>
internal sealed partial class AutoGatherAddon : NativeAddon, IDockedPage
{
    internal const string PageId = Interface.AutoGatherPageId;

    private const float LeftWidth = 250;
    private const float RightInset = 14;
    // Account for the button texture's padding when matching the visible gaps above and below the run bar.
    private const float PaneOffset = 32;
    // A button's artwork sits a little higher than a text input's, so buttons beside an input are lowered to match.
    private const float ButtonNudge = 2;
    private const float ListRowHeight = 26;
    private const float ItemRowHeight = 32;
    private const float ItemListOverhang = 8;
    private const float ItemListGutter = 16; // ListNode reserves 8 px for the scrollbar and 8 px before it.
    private const float HaveColumnOffset = 236;
    private const float TargetColumnOffset = 142;
    private const float HaveColumnWidth = 86;
    private const float TargetColumnWidth = 70;
    private const float PopupWidth = 260;
    private const float PopupHeight = 252;
    private static readonly Vector2 PopupParked = new(-2000, -2000);
    private static readonly Vector4 TextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    private static readonly Vector4 HeadingColor = new(160 / 255f, 160 / 255f, 160 / 255f, 1f);
    private static readonly Vector4 FaintColor = new(0.62f, 0.6f, 0.54f, 1f);
    private static readonly Vector4 ActiveColor = new(0.55f, 0.9f, 0.45f, 1f);
    private static readonly Vector4 Outline = new(0, 0, 0, 1);
    private static readonly string[] ViewOptions = ["Default order", "By region", "By uptime"];

    private readonly View _view = new();
    private ListNode<ListEntry, ListRow>? _lists;
    private ListNode<ItemEntry, ItemRow>? _items;
    private TextButtonNode? _toggle;
    private TextButtonNode? _stop;
    private TextNode? _status;
    private TextNode? _noList;
    private TextNode? _itemCount;
    private TextNode? _haveHeader;
    private ResNode? _editor;
    private TextInputNode? _nameInput;
    private TextInputNode? _descriptionInput;
    private TextInputNode? _listSearchInput;
    private TextInputNode? _itemSearchInput;
    private TextButtonNode? _enableList;
    private CheckboxNode? _fallback;
    private CheckboxNode? _removeCompleted;
    private CheckboxNode? _ignoreRetainers;
    private TextButtonNode? _enableShown;
    private TextButtonNode? _disableShown;
    private TextButtonNode? _addButton;
    private SimpleImageNode? _addArrow;
    private StringDropDownNode? _viewDropdown;
    private Vector2 _windowOrigin;
    private Vector2 _windowContent;
    private AutoGatherList? _selected;
    private string _listSearch = string.Empty;
    private string _itemSearch = string.Empty;
    private int _itemsShown = -1;
    private string _treeSignature = string.Empty;
    private IGatherable[] _itemOrder = [];
    private long _nextRefresh;
    private bool _closingForUnload;

    // Set by the other UI (Vulcan's Start Gather, resuming a session) to show a list here.
    internal static AutoGatherList? RequestedSelection { get; private set; }
    internal static Func<AutoGatherList, bool>? Handoff { get; set; }

    internal static void RequestSelect(AutoGatherList? list)
        => RequestedSelection = list;

    [SetsRequiredMembers]
    public AutoGatherAddon()
    {
        InternalName = "GBEAutoGather";
        Title = "Auto-Gather Evolved";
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
        _view.Changed = OnItemsChanged;
        _view.OpenItemMenu = OpenItemMenu;
        _view.OpenListMenu = OpenListMenu;
        _view.ToggleFolder = ToggleFolder;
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

    private static AutoGatherListsManager? Manager
        => GatherBuddy.GatherListsManager;

    private static AutoGatherConfig.AutoGatherListSortMode ViewMode
        => GatherBuddy.Config.AutoGatherConfig.AutoGatherListSort;

    private static TextNode MakeText(string text, Vector2 position, Vector2 size, uint fontSize, Vector4 color,
        FontType font = FontType.Axis, AlignmentType alignment = AlignmentType.Left)
        => new()
        {
            Position = position, Size = size, String = text, FontType = font, FontSize = fontSize,
            AlignmentType = alignment, TextColor = color, TextOutlineColor = Outline,
            TextFlags = TextFlags.Emboss | TextFlags.Ellipsis,
        };

    private static TextButtonNode MakeButton(string label, Vector2 position, Vector2 size, Action onClick)
        => new()
        {
            TextFlags = TextFlags.Emboss, Position = position, Size = size, String = label, OnClick = onClick,
        };

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        var origin = _windowOrigin = ContentStartPosition;
        var content = _windowContent = ContentSize;

        // Run bar.
        _toggle = MakeButton("Start Auto-Gather", origin, new Vector2(160, 30), () => GatherBuddy.VulcanGatherPanel?.ToggleAutoGather());
        AddNode(_toggle);
        _stop = MakeButton("Stop & Remove List", new Vector2(origin.X + content.X - 190, origin.Y), new Vector2(190, 30),
            VulcanGatherPanel.StopGatherFromEditor);
        _stop.IsVisible = false;
        AddNode(_stop);
        _status = MakeText(string.Empty, new Vector2(origin.X + 172, origin.Y), new Vector2(content.X - 372, 30), 14, TextColor);
        AddNode(_status);
        BuildRunBarButtons();

        // Left pane: search, new list and the list tree.
        var paneTop = origin.Y + PaneOffset;
        AddNode(new SimpleNineGridNode
        {
            Position = new Vector2(origin.X - 4, paneTop), Size = new Vector2(LeftWidth, 56),
            TexturePath = "ui/uld/BgParts.tex", TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16), Offsets = new Vector4(7),
        });
        AddNode(MakeText("List Search", new Vector2(origin.X, paneTop), new Vector2(LeftWidth - 12, 24), 20, HeadingColor,
            FontType.Jupiter));
        var search = _listSearchInput = new TextInputNode
        {
            Position = new Vector2(origin.X, paneTop + 26), Size = new Vector2(LeftWidth - 12, 28),
        };
        search.CurrentTextNode.TextColor = Vector4.One;
        search.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        search.SetValueSilent(_listSearch);
        search.OnInputReceived = value =>
        {
            _listSearch = value.ExtractText().Trim();
            _lists?.ResetScroll();
            RebuildLists();
        };
        AddNode(search);
        const float half = (LeftWidth - 12 - 8) / 2;
        AddNode(MakeButton("New List", new Vector2(origin.X, paneTop + 62), new Vector2(half, 26), NewList));
        AddNode(MakeButton("New Folder", new Vector2(origin.X + half + 8, paneTop + 62), new Vector2(half, 26),
            () => PromptNewFolder(Manager?.FileSystem.Root)));
        var importButton = MakeButton("Import...", new Vector2(origin.X, paneTop + 92), new Vector2(LeftWidth - 12, 26), () => { });
        importButton.OnClick = () => OpenImportMenu(importButton);
        AddNode(importButton);
        var listsTop = paneTop + 124;
        _lists = new ListNode<ListEntry, ListRow>
        {
            Position = new Vector2(origin.X, listsTop), Size = new Vector2(LeftWidth - 4, origin.Y + content.Y - listsTop),
            PlaceholderString = "No lists.", OnOptionSelected = SelectList,
            AutoResetScroll = false, NodeReferenceData = _view,
        };
        _lists.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_lists);
        AddNode(new VerticalLineNode { Position = new Vector2(origin.X + LeftWidth + 2, paneTop), Width = 4, Height = content.Y - PaneOffset });

        BuildEditor(new Vector2(origin.X + LeftWidth + 16, paneTop), new Vector2(content.X - LeftWidth - 16, content.Y - PaneOffset));
        BuildChoicePopup();
        BuildRequirementsPopup();
        BuildPromptPopup();
        BuildQuickSettingsPopup();
        BuildBaitPanel();
        BuildUndoPanel();
        BuildDragNodes();
        if (Manager is { } manager)
        {
            manager.ListOrderChanged += OnListOrderChanged;
        }

        _treeSignature = string.Empty;
        ConsumeRequestedSelection();
        RebuildLists();
        RefreshDetails();
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || _toggle == null)
        {
            return;
        }

        UpdateRunBar();
        UpdateDrag(addon);
        if (_undoList != null && Environment.TickCount64 > _undoExpiresAt)
        {
            HideUndo();
        }

        // Clicking outside the window, on another window or on nothing, takes the focus from it: the popups close too.
        // Not at once: a popup opened from the game's context menu starts while that menu still holds the focus.
        if (_popupDismiss is { IsVisible: true } && Environment.TickCount64 - _popupOpenedAt > 600)
        {
            var unitManager = RaptureAtkUnitManager.Instance();
            if (unitManager != null && unitManager->FocusedAddon != addon)
            {
                ClosePopup();
            }
        }

        if (RequestedSelection != null)
        {
            ConsumeRequestedSelection();
            RebuildLists();
            RefreshDetails();
        }

        // Lists, items and inventory change from elsewhere too (the other UI, a Vulcan run, the gathering itself).
        var now = Environment.TickCount64;
        if (now < _nextRefresh)
        {
            return;
        }

        _nextRefresh = now + 500;
        if (_listOrderDirty || _treeSignature != TreeSignature())
        {
            _listOrderDirty = false;
            RebuildLists();
        }

        if (_selected != null && Manager != null && !Manager.Lists.Contains(_selected))
        {
            ClosePopup();
            _selected = null;
            RefreshDetails();
        }
        else if (_selected != null && (!_selected.Items.SequenceEqual(_itemOrder) || ViewMode != AutoGatherConfig.AutoGatherListSortMode.Default))
        {
            RebuildItems();
        }
        else
        {
            _items?.Update();
        }

        _lists?.Update();
        UpdateRequirements();
    }

    protected override unsafe void OnHide(AtkUnitBase* addon)
    {
        CancelDrag();
        ClosePopup();
        CloseContextMenu(addon);
    }

    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        if (Manager is { } manager)
        {
            manager.ListOrderChanged -= OnListOrderChanged;
        }

        CloseContextMenu(addon);
        ClearAdditionalPopups();
        ClearDragNodes();
        RequestedSelection = null;
        _lists = null;
        _items = null;
        _toggle = _stop = _enableList = _enableShown = _disableShown = _addButton = null;
        _addArrow = null;
        _viewDropdown = null;
        _status = _noList = _itemCount = _haveHeader = null;
        _editor = null;
        _nameInput = _descriptionInput = _listSearchInput = _itemSearchInput = null;
        _fallback = _removeCompleted = _ignoreRetainers = null;
    }

    private void ConsumeRequestedSelection()
    {
        if (RequestedSelection is not { } requested)
        {
            return;
        }

        RequestedSelection = null;
        if (Manager?.Lists.Contains(requested) != true)
        {
            return;
        }

        _selected = requested;
        _listSearch = string.Empty;
        _listSearchInput?.SetValueSilent(string.Empty);
        _itemSearch = string.Empty;
        _itemSearchInput?.SetValueSilent(string.Empty);
        if (Manager.FileSystem.TryGetValue(requested, out var leaf))
        {
            // Show it even when the folders above it are collapsed.
            for (var folder = leaf.Parent; !folder.IsRoot; folder = folder.Parent)
            {
                _collapsedFolders.Remove(folder);
            }
        }
    }

    private void UpdateRunBar()
    {
        var auto = GatherBuddy.AutoGather;
        if (auto == null)
        {
            _status!.String = "Auto-Gather is not available.";
            _toggle!.IsEnabled = false;
            return;
        }

        var running = auto.Enabled;
        var locked = CraftingGatherBridge.LocksGatherWindowActions;
        _toggle!.String = running ? "Pause Auto-Gather" : "Start Auto-Gather";
        _toggle.IsEnabled = !locked;
        _stop!.IsVisible = CraftingGatherBridge.IsGatherOnlySessionActive;
        PositionRunBarButtons(_stop.IsVisible);
        var current = auto.CurrentGatherItem;
        var text = running && current != null
            ? $"Status: {auto.AutoStatus} ({current.Name[GatherBuddy.Language]})"
            : $"Status: {auto.AutoStatus}";
        _status!.String = locked ? $"{text}  -  controls are locked while a crafting run owns gathering" : text;
        _status.TextColor = running ? ActiveColor : TextColor;
        _view.ActiveItemId = running ? current?.ItemId : null;
    }

    private void BuildEditor(Vector2 origin, Vector2 size)
    {
        _noList = MakeText("Pick a list on the left, or create one.", origin + new Vector2(0, 8), new Vector2(size.X, 24), 16,
            HeadingColor);
        AddNode(_noList);

        _editor = new ResNode { Position = origin, Size = size, IsVisible = false };
        var editor = _editor;
        // One right edge for everything in the pane, with room left for the scroll bar.
        var right = size.X - RightInset;
        MakeText("Name", new Vector2(0, 5), new Vector2(96, 20), 14, TextColor).AttachNode(editor);
        _nameInput = new TextInputNode { Position = new Vector2(100, 0), Size = new Vector2(right - 146 - 100, 28) };
        _nameInput.CurrentTextNode.TextColor = Vector4.One;
        _nameInput.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        _nameInput.OnInputComplete = value =>
        {
            if (_selected != null && Manager != null)
            {
                Manager.ChangeName(_selected, value.ExtractText().Trim());
                RebuildLists();
            }

            RefreshDetails();
        };
        _nameInput.AttachNode(editor);
        MakeText("Description", new Vector2(0, 37), new Vector2(96, 20), 14, TextColor).AttachNode(editor);
        _descriptionInput = new TextInputNode { Position = new Vector2(100, 32), Size = new Vector2(right - 100, 28) };
        _descriptionInput.CurrentTextNode.TextColor = Vector4.One;
        _descriptionInput.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        _descriptionInput.OnInputComplete = value =>
        {
            if (_selected != null)
            {
                Manager?.ChangeDescription(_selected, value.ExtractText().Trim());
            }
        };
        _descriptionInput.AttachNode(editor);

        _enableList = MakeButton("Enable List", new Vector2(right - 138, ButtonNudge), new Vector2(138, 28), () =>
        {
            if (_selected != null)
            {
                Manager?.ToggleList(_selected);
                GatherBuddy.VulcanGatherPanel?.InvalidateCache();
                RefreshDetails();
                RebuildLists();
            }
        });
        _enableList.AttachNode(editor);
        var x = 0f;
        _fallback = Option("Fallback", ref x, (list, value) => Manager?.SetFallback(list, value));
        _removeCompleted = Option("Remove completed", ref x, (list, value) => Manager?.SetRemoveCompletedItems(list, value));
        _ignoreRetainers = Option("Ignore retainer inventory", ref x, (list, value) => Manager?.SetIgnoreRetainerInventory(list, value));

        var searchY = 98f;
        var itemSearch = _itemSearchInput = new TextInputNode
        {
            Position = new Vector2(0, searchY), Size = new Vector2(right - 378, 28), PlaceholderString = "Filter this list",
        };
        itemSearch.CurrentTextNode.TextColor = Vector4.One;
        itemSearch.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        itemSearch.SetValueSilent(_itemSearch);
        itemSearch.OnInputReceived = value =>
        {
            _itemSearch = value.ExtractText().Trim();
            _items?.ResetScroll();
            RebuildItems();
        };
        itemSearch.AttachNode(editor);
        // The same button as the two beside it, with an arrow that points right while the catalog is closed and down while it is open.
        _addButton = MakeButton("Add Item", new Vector2(right - 370, searchY + ButtonNudge), new Vector2(118, 28),
            () => OpenAddItemPopup(origin + new Vector2(right - 370, searchY + 30)));
        _addButton.AttachNode(editor);
        _addArrow = new SimpleImageNode
        {
            TexturePath = "ui/uld/DropDownA.tex", TextureCoordinates = new Vector2(44, 0), TextureSize = new Vector2(12, 12),
            Position = new Vector2(right - 370 + 12, searchY + ButtonNudge + 6), Size = new Vector2(12, 12),
            OriginX = 6, OriginY = 6, RotationDegrees = 270,
        };
        _addArrow.AttachNode(editor);
        _enableShown = MakeButton("Enable shown", new Vector2(right - 244, searchY + ButtonNudge), new Vector2(118, 28),
            () => ChangeShown(true));
        _enableShown.AttachNode(editor);
        _disableShown = MakeButton("Disable shown", new Vector2(right - 118, searchY + ButtonNudge), new Vector2(118, 28),
            () => ChangeShown(false));
        _disableShown.AttachNode(editor);

        // Column heads over the rows: the view and count on the left, the stock and target columns on the right.
        var headY = searchY + 36;
        var itemRowRight = right + ItemListOverhang - ItemListGutter;
        _viewDropdown = new StringDropDownNode
        {
            Position = new Vector2(0, headY), Size = new Vector2(150, 26), Options = [.. ViewOptions],
            SelectedOption = ViewOptions[(int)ViewMode],
        };
        _viewDropdown.LabelNode.String = ViewOptions[(int)ViewMode];
        _viewDropdown.OnOptionSelected = value =>
        {
            var index = Array.IndexOf(ViewOptions, value);
            if (index < 0 || index == (int)ViewMode)
            {
                return;
            }

            GatherBuddy.Config.AutoGatherConfig.AutoGatherListSort = (AutoGatherConfig.AutoGatherListSortMode)index;
            GatherBuddy.Config.Save();
            _viewDropdown.LabelNode.String = value;
            GatherBuddy.VulcanGatherPanel?.InvalidateCache();
            _items?.ResetScroll();
            RebuildItems();
        };
        _viewDropdown.AttachNode(editor);
        _itemCount = MakeText(string.Empty, new Vector2(162, headY + 4), new Vector2(Math.Max(0, itemRowRight - HaveColumnOffset - 170), 20), 12, FaintColor);
        _itemCount.AttachNode(editor);
        _haveHeader = MakeText("Have", new Vector2(itemRowRight - HaveColumnOffset, headY + 4), new Vector2(HaveColumnWidth, 20), 12, FaintColor,
            alignment: AlignmentType.Right);
        _haveHeader.AttachNode(editor);
        MakeText("Target", new Vector2(itemRowRight - TargetColumnOffset, headY + 4), new Vector2(TargetColumnWidth, 20), 12, FaintColor,
            alignment: AlignmentType.Center).AttachNode(editor);

        var listY = headY + 30;
        _items = new ListNode<ItemEntry, ItemRow>
        {
            Position = new Vector2(0, listY), Size = new Vector2(right + ItemListOverhang, size.Y - listY),
            PlaceholderString = "No items in this list.", EnableSelection = false, NodeReferenceData = _view,
            AutoResetScroll = false,
        };
        _items.ScrollBarNode.HideWhenDisabled = true;
        _items.AttachNode(editor);
        AddNode(editor);

        CheckboxNode Option(string label, ref float optionX, Action<AutoGatherList, bool> set)
        {
            var box = new CheckboxNode { Position = new Vector2(optionX, 66), Size = new Vector2(24, 24), String = label };
            box.TextColor = TextColor;
            box.TextFlags |= TextFlags.Emboss;
            box.OnChecked = value =>
            {
                if (_selected != null)
                {
                    set(_selected, value);
                    GatherBuddy.VulcanGatherPanel?.InvalidateCache();
                }
            };
            box.AttachNode(editor);
            optionX += box.Width + 16;
            return box;
        }
    }

    private void SetArrow(bool open)
    {
        if (_addArrow != null)
        {
            // The graphic points down; the dropdowns turn it to point right while closed.
            _addArrow.RotationDegrees = open ? 0 : 270;
        }
    }

    private void NewList()
        => NewListIn(Manager?.FileSystem.Root);

    private void SelectList(ListEntry entry)
    {
        // A folder opens and closes from its row's own click handler; the selection stays on the list.
        if (entry.List != null)
        {
            ClosePopup();
            _selected = entry.List;
            _view.List = entry.List;
            _itemSearch = string.Empty;
            _itemSearchInput?.SetValueSilent(string.Empty);
            _items?.ResetScroll();
            RefreshDetails();
        }

        RestoreListSelection();
    }

    private void ToggleFolder(FileSystem<AutoGatherList>.Folder folder)
    {
        if (!_collapsedFolders.Remove(folder))
        {
            _collapsedFolders.Add(folder);
        }

        RebuildLists();
    }

    // A mouse press on a row, told apart as a right click or not. The row's own selection handler has already run.
    private static unsafe void OnMouseDown(NodeBase node, Action<bool> onDown)
        => node.AddEvent(AtkEventType.MouseDown,
            (AtkEventListener* _, AtkEventType _, int _, AtkEvent* _, AtkEventData* data)
                => onDown(data != null && data->MouseData.ButtonId == 1));

    private void RestoreListSelection()
    {
        if (_lists == null)
        {
            return;
        }

        _lists.SelectedOptions.Clear();
        var match = _lists.Options.Find(entry => entry.List != null && ReferenceEquals(entry.List, _selected));
        if (match != null)
        {
            _lists.SelectedOptions.Add(match);
        }

        _lists.Update();
    }

    // Changes to the tree the list shows: structure, names, folders, enabled state and item counts.
    private string TreeSignature()
    {
        if (Manager == null)
        {
            return string.Empty;
        }

        var text = new System.Text.StringBuilder();
        foreach (var path in Manager.FileSystem.Root.GetAllDescendants(AutoGatherListsManager.SortMode))
        {
            switch (path)
            {
                case FileSystem<AutoGatherList>.Folder folder:
                    text.Append('F').Append(folder.Name).Append('\n');
                    break;
                case FileSystem<AutoGatherList>.Leaf leaf:
                    text.Append('L').Append(leaf.Parent.Name).Append('/').Append(leaf.Value.Name).Append(leaf.Value.Enabled)
                        .Append(leaf.Value.Items.Count).Append('\n');
                    break;
            }
        }

        return text.ToString();
    }

    // The folder tree in list order, flattened: folders are headings that open and close, lists are indented under them.
    // A search lists the matching lists on their own, whichever folder they are in.
    private void RebuildLists()
    {
        if (_lists == null || Manager == null)
        {
            return;
        }

        _treeSignature = TreeSignature();
        var entries = new List<ListEntry>();
        if (_listSearch.Length > 0)
        {
            foreach (var list in Manager.Lists.Where(list => list.Name.Contains(_listSearch, StringComparison.CurrentCultureIgnoreCase)))
            {
                entries.Add(new ListEntry(list, 0));
            }
        }
        else
        {
            Walk(Manager.FileSystem.Root, 0);
        }

        // Folders that were deleted are no longer remembered as closed.
        _collapsedFolders.RemoveWhere(folder => !Manager.FileSystem.Root.Contains(folder));
        _lists.Options = entries;
        RestoreListSelection();

        void Walk(FileSystem<AutoGatherList>.Folder folder, int depth)
        {
            foreach (var child in folder.GetChildren(AutoGatherListsManager.SortMode))
            {
                switch (child)
                {
                    case FileSystem<AutoGatherList>.Folder sub:
                        var collapsed = _collapsedFolders.Contains(sub);
                        entries.Add(new ListEntry(null, depth, sub, collapsed));
                        if (!collapsed)
                        {
                            Walk(sub, depth + 1);
                        }

                        break;
                    case FileSystem<AutoGatherList>.Leaf leaf:
                        entries.Add(new ListEntry(leaf.Value, depth));
                        break;
                }
            }
        }
    }

    // Shows the selected list's current values: its name, options and items.
    private void RefreshDetails()
    {
        if (_editor == null || _noList == null)
        {
            return;
        }

        var list = _selected;
        _view.List = list;
        _editor.IsVisible = list != null;
        _noList.IsVisible = list == null;
        UpdateRequirements();
        if (list == null)
        {
            return;
        }

        if (!_nameInput!.IsFocused)
        {
            _nameInput.SetValueSilent(list.Name);
        }

        if (!_descriptionInput!.IsFocused)
        {
            _descriptionInput.SetValueSilent(list.Description);
        }

        _enableList!.String = list.Enabled ? "Disable List" : "Enable List";
        _fallback!.SetValueSilent(list.Fallback);
        _removeCompleted!.SetValueSilent(list.RemoveCompletedItems);
        _ignoreRetainers!.IsVisible = GatherBuddy.Config.AutoGatherConfig.CheckRetainers;
        _ignoreRetainers.SetValueSilent(list.IgnoreRetainerInventory);
        _haveHeader!.String = GatherableExtensions.CanReadRetainerInventory && list.UsesRetainerInventory
            && !list.IgnoreRetainerInventory ? "Have (+ret)" : "Have";
        _viewDropdown!.LabelNode.String = ViewOptions[(int)ViewMode];
        RebuildItems();
        RestoreListSelection();
    }

    private IEnumerable<IGatherable> VisibleItems()
    {
        if (_selected == null)
        {
            return [];
        }

        if (_itemSearch.Length == 0)
        {
            return _selected.Items;
        }

        var keywords = _itemSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return _selected.Items.Where(item =>
        {
            var name = item.Name[GatherBuddy.Language].ToString();
            return keywords.All(keyword => name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        });
    }

    private void RebuildItems()
    {
        if (_items == null || _selected == null)
        {
            return;
        }

        _view.List = _selected;
        _itemOrder = [.. _selected.Items];
        _itemsShown = _itemOrder.Length;
        var entries = BuildItemEntries();
        if (!_items.Options.SequenceEqual(entries))
        {
            _items.Options = entries;
        }
        else
        {
            _items.Update();
        }

        var shown = entries.Count(entry => entry.Item != null);
        _itemCount!.String = _itemSearch.Length > 0 ? $"{shown} of {_itemsShown} items" : $"{_itemsShown} items";
    }

    private void OnItemsChanged()
    {
        GatherBuddy.VulcanGatherPanel?.InvalidateCache();
        RebuildItems();
        _lists?.Update();
    }

    private void ChangeShown(bool enabled)
    {
        if (_selected == null || Manager == null)
        {
            return;
        }

        Manager.ChangeEnabled(_selected, VisibleItems().ToList(), enabled);
        GatherBuddy.VulcanGatherPanel?.InvalidateCache();
        _items?.Update();
    }

    private sealed class View
    {
        public AutoGatherList? List;
        public uint? ActiveItemId;
        public Action? Changed;
        public Action<AutoGatherList, IGatherable, CircleButtonNode>? OpenItemMenu;
        public Action<ListEntry, CircleButtonNode>? OpenListMenu;
        public Action<FileSystem<AutoGatherList>.Folder>? ToggleFolder;
        public Action<DragSource, Action?>? BeginDrag;
    }

    // A list or a folder in the tree. A closed folder hides what is under it.
    private sealed record ListEntry(AutoGatherList? List, int Depth, FileSystem<AutoGatherList>.Folder? Folder = null, bool Collapsed = false);

    // A row of the item list: an item, with a line of detail under its name, or a heading of the region and uptime views.
    private sealed record ItemEntry(IGatherable? Item, string? Heading = null, string? Detail = null);

    private sealed class ListRow : ListItemNode<ListEntry>, IListItemNode
    {
        public static float ItemHeight => ListRowHeight;
        private readonly TextNode _label;
        private readonly CircleButtonNode _actions;
        private readonly SimpleImageNode _arrow;

        public ListRow()
        {
            _arrow = new SimpleImageNode
            {
                TexturePath = "ui/uld/DropDownA.tex", TextureCoordinates = new Vector2(44, 0), TextureSize = new Vector2(12, 12),
                Position = new Vector2(8, 7), Size = new Vector2(12, 12), OriginX = 6, OriginY = 6, IsVisible = false,
            };
            _arrow.AttachNode(this);
            _label = MakeText(string.Empty, new Vector2(8, 3), new Vector2(200, 20), 14, TextColor);
            _label.AttachNode(this);
            _actions = new CircleButtonNode { Size = new Vector2(24, 24), Icon = CircleButtonIcon.GearCog };
            _actions.TextTooltip = "Actions";
            _actions.OnClick = () =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.OpenListMenu?.Invoke(entry, _actions);
                }
            };
            _actions.AttachNode(this);
            // Right click opens the same menu as the gear button; a left click on a folder opens or closes it.
            OnMouseDown(this, right =>
            {
                if (ItemData is not { } entry || ReferenceData is not View view)
                {
                    return;
                }

                if (right)
                {
                    view.OpenListMenu?.Invoke(entry, _actions);
                }
                else
                {
                    // A folder opens or closes on a click that does not turn into a drag.
                    view.BeginDrag?.Invoke(new DragSource(entry, null, null),
                        entry.Folder is { } folder ? () => view.ToggleFolder?.Invoke(folder) : null);
                }
            });
        }

        protected override void SetNodeData(ListEntry entry)
        {
            var x = 8 + entry.Depth * 14;
            _arrow.IsVisible = entry.Folder != null;
            _arrow.Position = new Vector2(x, 7);
            _arrow.RotationDegrees = entry.Collapsed ? 270 : 0;
            _label.Position = new Vector2(entry.Folder != null ? x + 18 : x, 3);
            _label.Width = Math.Max(0, Width - _label.X - 32);
            if (entry.List is { } list)
            {
                _label.String = $"{(string.IsNullOrWhiteSpace(list.Name) ? "(unnamed)" : list.Name)} ({list.Items.Count})";
                _label.TextColor = list.Enabled ? ActiveColor : FaintColor;
            }
            else
            {
                _label.String = entry.Folder?.Name ?? string.Empty;
                _label.TextColor = HeadingColor;
            }
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Width = Math.Max(0, Width - _label.X - 32);
            _actions.Position = new Vector2(Math.Max(0, Width - 28), 1);
        }
    }

    private sealed class ItemRow : ListItemNode<ItemEntry>, IListItemNode
    {
        public static float ItemHeight => ItemRowHeight;
        private readonly CheckboxNode _enabled;
        private readonly IconImageNode _icon;
        private readonly TextNode _name;
        private readonly TextNode _detail;
        private readonly TextNode _heading;
        private readonly TextNode _have;
        private readonly TextInputNode _quantity;
        private readonly CircleButtonNode _remove;
        private readonly CircleButtonNode _actions;

        public ItemRow()
        {
            _heading = MakeText(string.Empty, new Vector2(8, 6), new Vector2(300, 20), 14, HeadingColor);
            _heading.IsVisible = false;
            _heading.AttachNode(this);
            _enabled = new CheckboxNode { Position = new Vector2(4, 4), Size = new Vector2(24, 24) };
            _enabled.OnChecked = value =>
            {
                if (ItemData?.Item is { } item && ReferenceData is View { List: { } list })
                {
                    Manager?.ChangeEnabled(list, item, value);
                    GatherBuddy.VulcanGatherPanel?.InvalidateCache();
                }
            };
            _enabled.AttachNode(this);
            _icon = new IconImageNode { Position = new Vector2(32, 4), Size = new Vector2(24, 24) };
            _icon.AttachNode(this);
            _name = MakeText(string.Empty, new Vector2(64, 6), new Vector2(200, 20), 14, TextColor);
            _name.AttachNode(this);
            _detail = MakeText(string.Empty, new Vector2(64, 18), new Vector2(200, 14), 11, FaintColor);
            _detail.AttachNode(this);
            _have = MakeText(string.Empty, new Vector2(0, 6), new Vector2(HaveColumnWidth, 20), 14, FaintColor, alignment: AlignmentType.Right);
            _have.AttachNode(this);
            _quantity = new TextInputNode { Position = new Vector2(0, 2), Size = new Vector2(TargetColumnWidth, 28) };
            _quantity.CurrentTextNode.TextColor = Vector4.One;
            _quantity.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
            _quantity.OnInputComplete = value =>
            {
                if (ItemData?.Item is { } item && ReferenceData is View { List: { } list }
                    && uint.TryParse(value.ExtractText().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var quantity))
                {
                    Manager?.ChangeQuantity(list, item, quantity);
                    GatherBuddy.VulcanGatherPanel?.InvalidateCache();
                }

                Refresh();
            };
            _quantity.AttachNode(this);
            _remove = new CircleButtonNode { Position = new Vector2(0, 2), Size = new Vector2(28, 28), Icon = CircleButtonIcon.Cross };
            _remove.OnClick = () =>
            {
                if (ItemData?.Item is { } item && ReferenceData is View { List: { } list } view)
                {
                    var index = list.Items.ToList().IndexOf(item);
                    if (index >= 0)
                    {
                        Manager?.RemoveItem(list, index);
                        view.Changed?.Invoke();
                    }
                }
            };
            _remove.AttachNode(this);
            _actions = new CircleButtonNode { Size = new Vector2(24, 24), Icon = CircleButtonIcon.GearCog };
            _actions.TextTooltip = "Actions";
            _actions.OnClick = () =>
            {
                if (ItemData?.Item is { } item && ReferenceData is View { List: { } list } view)
                {
                    view.OpenItemMenu?.Invoke(list, item, _actions);
                }
            };
            _actions.AttachNode(this);
            OnMouseDown(this, right =>
            {
                if (ItemData?.Item is not { } item || ReferenceData is not View { List: { } list } view)
                {
                    return;
                }

                if (right)
                {
                    view.OpenItemMenu?.Invoke(list, item, _actions);
                }
                else
                {
                    view.BeginDrag?.Invoke(new DragSource(null, list, item), null);
                }
            });
        }

        protected override void SetNodeData(ItemEntry entry)
        {
            var heading = entry.Item == null;
            _heading.IsVisible = heading;
            _heading.String = entry.Heading ?? string.Empty;
            _enabled.IsVisible = _icon.IsVisible = _name.IsVisible = _detail.IsVisible = !heading;
            _have.IsVisible = _quantity.IsVisible = _remove.IsVisible = _actions.IsVisible = !heading;
            if (entry.Item is not { } item || ReferenceData is not View { List: { } list } view)
            {
                return;
            }

            var target = list.Quantities.GetValueOrDefault(item, 1u);
            var usesRetainers = GatherableExtensions.CanReadRetainerInventory && list.UsesRetainerInventory
                && !list.IgnoreRetainerInventory;
            _enabled.SetValueSilent(list.EnabledItems.GetValueOrDefault(item, true));
            _name.String = item.Name[GatherBuddy.Language].ToString();
            _name.TextColor = view.ActiveItemId == item.ItemId ? ActiveColor : TextColor;
            _name.Y = string.IsNullOrEmpty(entry.Detail) ? 6 : 2;
            _detail.String = entry.Detail ?? string.Empty;
            _icon.IconId = item.ItemData.Icon;
            _have.String = item.GetTotalCount(usesRetainers).ToString(CultureInfo.InvariantCulture);
            // The target is rewritten on every refresh, but not while it is being typed.
            if (!_quantity.IsFocused)
            {
                _quantity.SetValueSilent(target.ToString(CultureInfo.InvariantCulture));
            }
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _remove.Position = new Vector2(Math.Max(0, Width - 36), 2);
            _quantity.Position = new Vector2(Math.Max(0, Width - TargetColumnOffset), 2);
            _have.Position = new Vector2(Math.Max(0, Width - HaveColumnOffset), 6);
            _actions.Position = new Vector2(Math.Max(0, Width - 64), 4);
            _name.Size = new Vector2(Math.Max(0, Width - 306), 20);
            _detail.Size = new Vector2(Math.Max(0, Width - 306), 14);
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
