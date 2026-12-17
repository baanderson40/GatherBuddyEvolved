using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Interfaces;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.ContextMenu;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;
using NativeContextMenu = KamiToolKit.UI.ContextMenu.ContextMenu;

namespace GatherBuddy.Gui;

// Popups and menus: the run bar's buttons, the choice picker, the requirements panel, the prompt and the game's own
// context menu. Only one popup is open at a time; a click anywhere else, or the window losing focus, closes it.
internal sealed partial class AutoGatherAddon
{
    private const float RequirementsWidth = 154;
    private const float RunBarGap = 8;
    private const int MaxMenuEntries = 30;
    private TextButtonNode? _requirementsButton;
    private CircleButtonNode? _quickButton;
    private ResNode? _requirementsPopup;
    private TextNode? _requirementsTitle;
    private ListNode<VulcanGatherPanel.Warning, RequirementRow>? _requirementsList;
    private CollisionNode? _popupDismiss;
    private ResNode? _choicePopup;
    private TextInputNode? _choiceSearch;
    private ListNode<string, ChoiceRow>? _choiceList;
    private Dictionary<string, Action> _choices = [];
    private NativeContextMenu? _menu;
    private readonly HashSet<FileSystem<AutoGatherList>.Folder> _collapsedFolders = [];
    private bool _listOrderDirty;
    private long _popupOpenedAt;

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

    // A panel opens at a position in the window, kept inside it. Anywhere else a click closes it.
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
        HidePopup(_requirementsPopup);
        HidePopup(_promptPopup);
        HidePopup(_quickPopup);
        HidePopup(_baitPanel);
        SetArrow(open: false);
        _popupDismiss.IsVisible = false;
        _popupDismiss.Size = Vector2.Zero;
    }

    private void ClearAdditionalPopups()
    {
        _requirementsButton = null;
        _quickButton = null;
        _requirementsPopup = _choicePopup = _promptPopup = _quickPopup = _baitPanel = _undoPanel = null;
        _baitTitle = _baitSummary = _baitHeading = _undoText = null;
        _baitList = null;
        _undoList = null;
        _undoFolder = null;
        _requirementsTitle = null;
        _requirementsList = null;
        _choiceSearch = null;
        _choiceList = null;
        _popupDismiss = null;
        _promptTitle = _promptMessage = null;
        _promptInput = null;
        _promptAction = null;
        _quickRefresh.Clear();
        _choices = [];
        _menu?.Dispose();
        _menu = null;
    }

    // A position in the window, for putting a popup under a button.
    private unsafe Vector2 AnchorOf(NodeBase node)
    {
        if (InternalAddon == null)
        {
            return _windowOrigin;
        }

        var addonPosition = new Vector2(InternalAddon->X, InternalAddon->Y);
        return (node.ScreenPosition - addonPosition) / InternalAddon->Scale;
    }

    // Run bar: Requirements and Quick Settings sit at its right end, left of the stop button when that shows.
    private void BuildRunBarButtons()
    {
        _requirementsButton = MakeButton("Requirements", Vector2.Zero, new Vector2(RequirementsWidth, 30), () =>
        {
            if (_requirementsPopup is { } popup && _requirementsButton is { } button)
            {
                UpdateRequirements();
                ShowPopup(popup, new Vector2(button.X + button.Width - popup.Width, button.Y + button.Height));
            }
        });
        _requirementsButton.TextTooltip = "Show requirements for the selected list.";
        AddNode(_requirementsButton);
        _quickButton = new CircleButtonNode { Size = new Vector2(28, 28), Icon = CircleButtonIcon.GearCog };
        _quickButton.TextTooltip = "Quick settings";
        _quickButton.OnClick = () =>
        {
            if (_quickPopup is { } popup && _quickButton is { } button)
            {
                RefreshQuickSettings();
                ShowPopup(popup, new Vector2(button.X + button.Width - popup.Width, button.Y + button.Height + 2));
            }
        };
        AddNode(_quickButton);
        PositionRunBarButtons(stopVisible: false);
    }

    private void PositionRunBarButtons(bool stopVisible)
    {
        if (_requirementsButton is not { } requirements || _quickButton is not { } quick || _status is not { } status)
        {
            return;
        }

        var right = _windowOrigin.X + _windowContent.X;
        if (stopVisible)
        {
            right = _stop!.X - RunBarGap;
        }

        var quickX = right - quick.Width;
        var requirementsX = quickX - RunBarGap - RequirementsWidth;
        if (quick.X != quickX || quick.Y != _windowOrigin.Y + 1 || requirements.X != requirementsX)
        {
            quick.Position = new Vector2(quickX, _windowOrigin.Y + 1);
            requirements.Position = new Vector2(requirementsX, _windowOrigin.Y);
            status.Width = Math.Max(0, requirementsX - status.X - RunBarGap);
        }
    }

    private void BuildRequirementsPopup()
    {
        _requirementsPopup = MakePanel(new Vector2(438, 252));
        _requirementsTitle = MakeText("Selected list", new Vector2(10, 8), new Vector2(418, 24), 14, TextColor);
        _requirementsTitle.AttachNode(_requirementsPopup);
        _requirementsList = new ListNode<VulcanGatherPanel.Warning, RequirementRow>
        {
            Position = new Vector2(8, 36), Size = new Vector2(422, 208), EnableSelection = false,
            AutoResetScroll = false, PlaceholderString = "No requirements flagged.",
        };
        _requirementsList.ScrollBarNode.HideWhenDisabled = true;
        _requirementsList.AttachNode(_requirementsPopup);
        AddNode(_requirementsPopup);
    }

    private void UpdateRequirements()
    {
        if (_requirementsButton is not { } button || _requirementsList is not { } rows || _requirementsTitle is not { } title)
        {
            return;
        }

        var list = _selected;
        var warnings = list != null && GatherBuddy.VulcanGatherPanel is { } panel
            ? panel.GetCachedWarnings(list.Items) : [];
        button.IsEnabled = list != null;
        button.String = warnings.Count == 0 ? "Requirements" : $"Requirements ({warnings.Count})";
        button.TextColor = warnings.Any(warning => warning.IsError) ? RequirementRow.ErrorColor
            : warnings.Count > 0 ? RequirementRow.WarningColor : TextColor;
        title.String = list == null ? "Selected list" : $"Selected list: {list.Name}";
        if (!rows.Options.SequenceEqual(warnings))
        {
            rows.Options = [.. warnings];
        }
    }

    // One picker with a search box and a scrolling list, for the items to add, a preferred location, a list to move to...
    private void BuildChoicePopup()
    {
        // A hidden collision node still takes the mouse, so it has no size and sits off-screen until a popup opens.
        _popupDismiss = new CollisionNode { Size = Vector2.Zero, IsVisible = false };
        _popupDismiss.AddEvent(AtkEventType.MouseClick, ClosePopup);
        _popupDismiss.AddEvent(AtkEventType.MouseDown, ClosePopup);
        AddNode(_popupDismiss);

        _choicePopup = MakePanel(new Vector2(PopupWidth, PopupHeight));
        _choiceSearch = new TextInputNode { Position = new Vector2(8, 8), Size = new Vector2(PopupWidth - 16, 28) };
        _choiceSearch.CurrentTextNode.TextColor = Vector4.One;
        _choiceSearch.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        _choiceSearch.OnInputReceived = value => RefreshChoices(value.ExtractText().Trim());
        _choiceSearch.AttachNode(_choicePopup);
        _choiceList = new ListNode<string, ChoiceRow>
        {
            Position = new Vector2(8, 40), Size = new Vector2(PopupWidth - 16, 200),
            PlaceholderString = "No matches.", SelectOnNavigation = false, EnableSelection = false,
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
    }

    // Each choice runs its action when clicked and decides itself whether the picker closes.
    private void OpenChoices(Dictionary<string, Action> choices, Vector2 position, bool addArrow = false)
    {
        if (_choicePopup == null || _choiceSearch == null)
        {
            return;
        }

        _choices = choices;
        _choiceSearch.SetValueSilent(string.Empty);
        RefreshChoices(string.Empty);
        ShowPopup(_choicePopup, position);
        SetArrow(addArrow);
        // So the name can be typed straight away.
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

    private static List<(string Name, IGatherable Item)>? _catalog;

    // Gathered items that have a node somewhere, then fish and spearfish, once each.
    private static List<(string Name, IGatherable Item)> Catalog()
    {
        if (_catalog != null)
        {
            return _catalog;
        }

        var all = new List<(string Name, IGatherable Item)>();
        var seen = new HashSet<uint>();
        foreach (var gatherable in GatherBuddy.GameData.Gatherables.Values)
        {
            if (gatherable.NodeList.Any(node => node.WorldPositions.Values.Any(positions => positions.Count > 0))
                && seen.Add(gatherable.ItemId))
            {
                all.Add((gatherable.Name[GatherBuddy.Language].ToString(), gatherable));
            }
        }

        foreach (var fish in GatherBuddy.GameData.Fishes.Values)
        {
            if (seen.Add(fish.ItemId))
            {
                all.Add((fish.Name[GatherBuddy.Language].ToString(), fish));
            }
        }

        return _catalog = [.. all.OrderBy(entry => entry.Name, StringComparer.CurrentCulture)];
    }

    private void OpenAddItemPopup(Vector2 position)
    {
        if (_selected is not { } list)
        {
            return;
        }

        // Every item Auto-Gather can collect, in name order. Ones already on the list are shown, but can't be added again.
        var choices = new Dictionary<string, Action>();
        foreach (var (name, item) in Catalog())
        {
            if (list.Items.Contains(item))
            {
                choices.TryAdd($"{name}  (already added)", () => { });
            }
            else
            {
                choices.TryAdd(name, () =>
                {
                    if (Manager != null && ReferenceEquals(_selected, list) && !list.Items.Contains(item))
                    {
                        Manager.AddItem(list, item);
                        GatherBuddy.VulcanGatherPanel?.InvalidateCache();
                        ClosePopup();
                        RebuildItems();
                    }
                });
            }
        }

        OpenChoices(choices, position, addArrow: true);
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

    private static ContextMenuSubItem SubMenu(string name, IEnumerable<(string Name, Action Action)> entries, bool enabled = true)
    {
        var sub = new ContextMenuSubItem { Name = name, IsEnabled = enabled, OnClick = () => { } };
        foreach (var (entryName, action) in entries.Take(MaxMenuEntries))
        {
            sub.AddItem(entryName, action);
        }

        return sub;
    }

    private unsafe void CloseContextMenu(AtkUnitBase* addon)
    {
        var agent = AgentContext.Instance();
        if (_menu != null && agent != null && agent->OwnerAddon == addon->Id)
        {
            agent->Hide();
            _menu.Close();
        }
    }

    private void OnListOrderChanged()
        => _listOrderDirty = true;

    private sealed class RequirementRow : ListItemNode<VulcanGatherPanel.Warning>, IListItemNode
    {
        public static float ItemHeight => 44;
        internal static readonly Vector4 ErrorColor = new(1f, 0.43f, 0.4f, 1f);
        internal static readonly Vector4 WarningColor = new(1f, 0.79f, 0.4f, 1f);
        private readonly TextNode _label;

        public RequirementRow()
        {
            _label = MakeText(string.Empty, new Vector2(4, 2), new Vector2(392, 40), 14, TextColor);
            _label.TextFlags = TextFlags.Emboss | TextFlags.WordWrap | TextFlags.MultiLine;
            _label.AttachNode(this);
        }

        protected override void SetNodeData(VulcanGatherPanel.Warning warning)
        {
            _label.String = warning.Text;
            _label.TextColor = warning.IsError ? ErrorColor : WarningColor;
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Width = Math.Max(0, Width - 8);
        }
    }
}
