using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Alarms;
using GatherBuddy.GatherHelper;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;

namespace GatherBuddy.Gui;

/// <summary>
/// Gather Window Evolved presets: a native window, opened from Navigation, to edit the presets of items that the small Gather
/// Window shows. It edits the same presets, through the same <see cref="GatherWindowManager"/>, as the ImGui page. Enabling
/// or disabling a preset here changes what the Gather Window shows at once; selecting one to edit does not enable it.
/// </summary>
internal sealed partial class GatherWindowPresetsAddon : NativeAddon, IDockedPage
{
    internal const string PageId = "gather_window";

    private const float LeftWidth = 250;
    private const float RightInset = 14;
    private const float PaneOffset = 32;
    private const float ButtonNudge = 2;
    private const float RowHeight = 30;
    private const float GroupRowHeight = 26;
    private const float PopupWidth = 300;
    private const float PopupHeight = 252;
    private static readonly Vector2 PopupParked = new(-2000, -2000);
    private static readonly Vector4 TextColor = new(238 / 255f, 225 / 255f, 197 / 255f, 1f);
    private static readonly Vector4 HeadingColor = new(160 / 255f, 160 / 255f, 160 / 255f, 1f);
    private static readonly Vector4 FaintColor = new(0.62f, 0.6f, 0.54f, 1f);
    private static readonly Vector4 ActiveColor = new(0.55f, 0.9f, 0.45f, 1f);
    private static readonly Vector4 Outline = new(0, 0, 0, 1);

    private readonly GatherWindowManager _manager;
    private readonly AlarmManager _alarmManager;
    private readonly View _view = new();
    private ListNode<GatherWindowPreset, PresetRow>? _presets;
    private ListNode<ItemEntry, ItemRow>? _items;
    private TextButtonNode? _showButton;
    private TextButtonNode? _nativeButton;
    private TextButtonNode? _enablePreset;
    private TextNode? _noPreset;
    private TextNode? _itemCount;
    private ResNode? _presetView;
    private TextInputNode? _searchInput;
    private TextInputNode? _nameInput;
    private TextInputNode? _descriptionInput;
    private Vector2 _windowOrigin;
    private Vector2 _windowContent;
    private GatherWindowPreset? _selected;
    private string _search = string.Empty;
    private string _signature = string.Empty;
    private long _nextRefresh;
    private bool _closingForUnload;

    [SetsRequiredMembers]
    public GatherWindowPresetsAddon(GatherWindowManager manager, AlarmManager alarms)
    {
        _manager = manager;
        _alarmManager = alarms;
        InternalName = "GBEGatherWindowPresets";
        Title = "Gather Window Presets Evolved";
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
        _view.OpenPresetMenu = OpenPresetMenu;
        _view.OpenItemMenu = OpenItemMenu;
        _view.RemoveItem = RemoveItem;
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

        // Run bar: whether the Gather Window is shown, and which Gather Window draws it.
        _showButton = MakeButton("Hide Overlay", origin, new Vector2(170, 30), () =>
        {
            GatherBuddy.Config.ShowGatherWindow = !GatherBuddy.Config.ShowGatherWindow;
            GatherBuddy.Config.Save();
        });
        AddNode(_showButton);
        _nativeButton = MakeButton("Native window", new Vector2(origin.X + 182, origin.Y), new Vector2(170, 30), () =>
        {
            GatherBuddy.Config.UseNativeGatherWindow = !GatherBuddy.Config.UseNativeGatherWindow;
            GatherBuddy.Config.Save();
        });
        AddNode(_nativeButton);
        AddNode(MakeText("Shows active preset, alarm, and Auto-Gather items.",
            new Vector2(origin.X + 366, origin.Y), new Vector2(content.X - 366, 30), 14, FaintColor));

        var paneTop = origin.Y + PaneOffset;
        AddNode(new SimpleNineGridNode
        {
            Position = new Vector2(origin.X - 4, paneTop), Size = new Vector2(LeftWidth, 56),
            TexturePath = "ui/uld/BgParts.tex", TextureCoordinates = new Vector2(61, 37),
            TextureSize = new Vector2(16, 16), Offsets = new Vector4(7),
        });
        AddNode(MakeText("Preset Search", new Vector2(origin.X, paneTop), new Vector2(LeftWidth - 12, 24), 20, HeadingColor, FontType.Jupiter));
        _searchInput = MakeInput(new Vector2(origin.X, paneTop + 26), new Vector2(LeftWidth - 12, 28));
        _searchInput.SetValueSilent(_search);
        _searchInput.OnInputReceived = value =>
        {
            _search = value.ExtractText().Trim();
            _presets?.ResetScroll();
            RebuildPresets();
        };
        AddNode(_searchInput);
        const float half = (LeftWidth - 12 - 8) / 2;
        AddNode(MakeButton("New Preset", new Vector2(origin.X, paneTop + 62), new Vector2(half, 26), PromptNewPreset));
        AddNode(MakeButton("Import...", new Vector2(origin.X + half + 8, paneTop + 62), new Vector2(half, 26), PromptImportPreset));
        var listTop = paneTop + 94;
        _presets = new ListNode<GatherWindowPreset, PresetRow>
        {
            Position = new Vector2(origin.X, listTop), Size = new Vector2(LeftWidth - 4, origin.Y + content.Y - listTop),
            PlaceholderString = "No presets.", OnOptionSelected = SelectPreset, AutoResetScroll = false, NodeReferenceData = _view,
        };
        _presets.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_presets);
        AddNode(new VerticalLineNode { Position = new Vector2(origin.X + LeftWidth + 2, paneTop), Width = 4, Height = content.Y - PaneOffset });

        BuildPresetView(new Vector2(origin.X + LeftWidth + 16, paneTop), new Vector2(content.X - LeftWidth - 16, content.Y - PaneOffset));
        BuildPopups();
        BuildDragNodes();
        _signature = string.Empty;
        RebuildPresets();
        RefreshPreset();
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || _showButton == null)
        {
            return;
        }

        UpdateDrag(addon);
        _showButton.String = GatherBuddy.Config.ShowGatherWindow ? "Hide Overlay" : "Show Overlay";
        _nativeButton!.String = GatherBuddy.Config.UseNativeGatherWindow ? "Native window: on" : "Native window: off";
        // Not at once: a popup opened from the game's context menu starts while that menu still holds the focus.
        if (_popupDismiss is { IsVisible: true } && Environment.TickCount64 - _popupOpenedAt > 600)
        {
            var unitManager = RaptureAtkUnitManager.Instance();
            if (unitManager != null && unitManager->FocusedAddon != addon)
            {
                ClosePopup();
            }
        }

        var now = Environment.TickCount64;
        if (now < _nextRefresh)
        {
            return;
        }

        _nextRefresh = now + 500;
        if (_selected != null && !_manager.Presets.Contains(_selected))
        {
            ClosePopup();
            _selected = null;
            RefreshPreset();
        }

        if (_signature != Signature())
        {
            RebuildPresets();
            RebuildItems();
        }

        _presets?.Update();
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
        _presets = null;
        _items = null;
        _showButton = _nativeButton = _enablePreset = null;
        _noPreset = _itemCount = null;
        _presetView = null;
        _searchInput = _nameInput = _descriptionInput = null;
    }

    // ---- Presets ----

    private string Signature()
        => string.Join('\n', _manager.Presets.Select(preset => $"{preset.Name}|{preset.Enabled}|{preset.Items.Count}"));

    private void RebuildPresets()
    {
        if (_presets == null)
        {
            return;
        }

        _signature = Signature();
        var presets = _manager.Presets
            .Where(preset => _search.Length == 0 || preset.Name.Contains(_search, StringComparison.CurrentCultureIgnoreCase)).ToList();
        if (!_presets.Options.SequenceEqual(presets))
        {
            _presets.Options = presets;
        }

        RestorePresetSelection();
    }

    private void RestorePresetSelection()
    {
        if (_presets == null)
        {
            return;
        }

        _presets.SelectedOptions.Clear();
        if (_selected != null && _presets.Options.Contains(_selected))
        {
            _presets.SelectedOptions.Add(_selected);
        }

        _presets.Update();
    }

    private void SelectPreset(GatherWindowPreset preset)
    {
        ClosePopup();
        _selected = preset;
        _items?.ResetScroll();
        RefreshPreset();
    }

    private void SelectNewPreset(GatherWindowPreset preset)
    {
        _search = string.Empty;
        _searchInput?.SetValueSilent(string.Empty);
        RebuildPresets();
        SelectPreset(preset);
    }

    private void BuildPresetView(Vector2 origin, Vector2 size)
    {
        _noPreset = MakeText("Pick a preset on the left, or create one.", origin + new Vector2(0, 8), new Vector2(size.X, 24), 16, HeadingColor);
        AddNode(_noPreset);

        _presetView = new ResNode { Position = origin, Size = size, IsVisible = false };
        var view = _presetView;
        var right = size.X - RightInset;
        MakeText("Name", new Vector2(0, 5), new Vector2(96, 20), 14, TextColor).AttachNode(view);
        _nameInput = MakeInput(new Vector2(100, 0), new Vector2(right - 146 - 100, 28));
        _nameInput.OnInputComplete = value =>
        {
            if (_selected is { } preset && Owns(preset))
            {
                _manager.ChangeName(preset, value.ExtractText().Trim());
                RebuildPresets();
            }

            RefreshPreset();
        };
        _nameInput.AttachNode(view);
        MakeText("Description", new Vector2(0, 35), new Vector2(96, 20), 14, TextColor).AttachNode(view);
        _descriptionInput = MakeInput(new Vector2(100, 30), new Vector2(right - 100, 28));
        _descriptionInput.OnInputComplete = value =>
        {
            if (_selected is { } preset && Owns(preset))
            {
                _manager.ChangeDescription(preset, value.ExtractText().Trim());
            }
        };
        _descriptionInput.AttachNode(view);
        _enablePreset = MakeButton("Enable Preset", new Vector2(right - 138, ButtonNudge), new Vector2(138, 28), () =>
        {
            if (_selected is { } preset && Owns(preset))
            {
                _manager.TogglePreset(preset);
                RefreshPreset();
                RebuildPresets();
            }
        });
        _enablePreset.AttachNode(view);

        const float rowY = 62;
        MakeButton("Add Item", new Vector2(0, rowY + ButtonNudge), new Vector2(118, 28), OpenAddItemChoices).AttachNode(view);
        _itemCount = MakeText(string.Empty, new Vector2(130, rowY + 7), new Vector2(Math.Max(0, right - 130), 20), 14, FaintColor);
        _itemCount.AttachNode(view);

        var listY = rowY + 32;
        _items = new ListNode<ItemEntry, ItemRow>
        {
            Position = new Vector2(0, listY), Size = new Vector2(right + 8, size.Y - listY),
            PlaceholderString = "No items in this preset. Use Add Item.", EnableSelection = false,
            AutoResetScroll = false, NodeReferenceData = _view,
        };
        _items.ScrollBarNode.HideWhenDisabled = true;
        _items.AttachNode(view);
        AddNode(view);
    }

    private bool Owns(GatherWindowPreset preset)
        => _manager.Presets.Contains(preset);

    // Shows the selected preset's current values: its name, whether it is on, and its items.
    private void RefreshPreset()
    {
        if (_presetView == null || _noPreset == null)
        {
            return;
        }

        var preset = _selected;
        _presetView.IsVisible = preset != null;
        _noPreset.IsVisible = preset == null;
        if (preset == null)
        {
            RestorePresetSelection();
            return;
        }

        if (!_nameInput!.IsFocused)
        {
            _nameInput.SetValueSilent(preset.Name);
        }

        if (!_descriptionInput!.IsFocused)
        {
            _descriptionInput.SetValueSilent(preset.Description);
        }

        _enablePreset!.String = preset.Enabled ? "Disable Preset" : "Enable Preset";
        RebuildItems();
        RestorePresetSelection();
    }

    // ---- Items ----

    private sealed record ItemEntry(GatherWindowPreset Preset, IGatherable Item);

    private void RebuildItems()
    {
        if (_items == null)
        {
            return;
        }

        var preset = _selected;
        var entries = preset == null ? [] : preset.Items.Select(item => new ItemEntry(preset, item)).ToList();
        if (!_items.Options.SequenceEqual(entries))
        {
            _items.Options = entries;
        }
        else
        {
            _items.Update();
        }

        _itemCount!.String = preset == null ? string.Empty : $"{preset.Items.Count} items";
    }

    private void RemoveItem(ItemEntry entry)
    {
        if (Owns(entry.Preset) && entry.Preset.Items.IndexOf(entry.Item) is var index and >= 0)
        {
            _manager.RemoveItem(entry.Preset, index);
            RebuildItems();
            RebuildPresets();
        }
    }

    private sealed class View
    {
        public Action<GatherWindowPreset, CircleButtonNode>? OpenPresetMenu;
        public Action<ItemEntry, CircleButtonNode>? OpenItemMenu;
        public Action<ItemEntry>? RemoveItem;
        public Action<DragSource, Action?>? BeginDrag;
    }

    private sealed class PresetRow : ListItemNode<GatherWindowPreset>, IListItemNode
    {
        public static float ItemHeight => GroupRowHeight;
        private readonly TextNode _label;
        private readonly CircleButtonNode _actions;

        public PresetRow()
        {
            _label = MakeText(string.Empty, new Vector2(8, 3), new Vector2(200, 20), 14, TextColor);
            _label.AttachNode(this);
            _actions = new CircleButtonNode { Size = new Vector2(24, 24), Icon = CircleButtonIcon.GearCog };
            _actions.TextTooltip = "Actions";
            _actions.OnClick = () =>
            {
                if (ItemData is { } preset && ReferenceData is View view)
                {
                    view.OpenPresetMenu?.Invoke(preset, _actions);
                }
            };
            _actions.AttachNode(this);
            OnMouseDown(this, right =>
            {
                if (ItemData is not { } preset || ReferenceData is not View view)
                {
                    return;
                }

                if (right)
                {
                    view.OpenPresetMenu?.Invoke(preset, _actions);
                }
                else
                {
                    view.BeginDrag?.Invoke(new DragSource(preset, null), null);
                }
            });
        }

        protected override void SetNodeData(GatherWindowPreset preset)
        {
            _label.String = $"{(string.IsNullOrWhiteSpace(preset.Name) ? "(unnamed)" : preset.Name)} ({preset.Items.Count})";
            _label.TextColor = preset.Enabled ? ActiveColor : FaintColor;
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _label.Width = Math.Max(0, Width - 40);
            _actions.Position = new Vector2(Math.Max(0, Width - 28), 1);
        }
    }

    private sealed class ItemRow : ListItemNode<ItemEntry>, IListItemNode
    {
        public static float ItemHeight => RowHeight;
        private readonly IconImageNode _icon;
        private readonly TextNode _name;
        private readonly CircleButtonNode _actions;
        private readonly CircleButtonNode _remove;

        public ItemRow()
        {
            _icon = new IconImageNode { Position = new Vector2(8, 3), Size = new Vector2(24, 24) };
            _icon.AttachNode(this);
            _name = MakeText(string.Empty, new Vector2(40, 5), new Vector2(200, 20), 14, TextColor);
            _name.AttachNode(this);
            _actions = new CircleButtonNode { Size = new Vector2(24, 24), Icon = CircleButtonIcon.GearCog };
            _actions.TextTooltip = "Actions";
            _actions.OnClick = () =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.OpenItemMenu?.Invoke(entry, _actions);
                }
            };
            _actions.AttachNode(this);
            _remove = new CircleButtonNode { Size = new Vector2(28, 28), Icon = CircleButtonIcon.Cross };
            _remove.OnClick = () =>
            {
                if (ItemData is { } entry && ReferenceData is View view)
                {
                    view.RemoveItem?.Invoke(entry);
                }
            };
            _remove.AttachNode(this);
            OnMouseDown(this, right =>
            {
                if (ItemData is not { } entry || ReferenceData is not View view)
                {
                    return;
                }

                if (right)
                {
                    view.OpenItemMenu?.Invoke(entry, _actions);
                }
                else
                {
                    view.BeginDrag?.Invoke(new DragSource(entry.Preset, entry.Item), null);
                }
            });
        }

        protected override void SetNodeData(ItemEntry entry)
        {
            _icon.IconId = entry.Item.ItemData.Icon;
            _name.String = entry.Item.Name[GatherBuddy.Language].ToString();
        }

        protected override void OnSizeChanged()
        {
            base.OnSizeChanged();
            _remove.Position = new Vector2(Math.Max(0, Width - 36), 1);
            _actions.Position = new Vector2(Math.Max(0, Width - 68), 3);
            _name.Size = new Vector2(Math.Max(0, Width - 120), 20);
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
