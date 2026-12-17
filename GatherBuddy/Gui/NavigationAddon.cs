using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Interface.Textures.TextureWraps;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Extensions;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Simplified;
using Lumina.Text.ReadOnly;
using RebornMaterial;

namespace GatherBuddy.Gui;

/// <summary>Native copy of the main window's navigation sidebar: brand row, sections and page rows, or an icon strip.</summary>
internal sealed class NavigationAddon : NativeAddon
{
    internal delegate bool HostBounds(out Vector2 position, out Vector2 size);

    /// <summary>Pages that have a native window: <see cref="TryOpen"/> opens it, <see cref="OpenPageId"/> names the one that is showing.</summary>
    internal sealed record NativePages(Func<string, bool> TryOpen, Func<string?> OpenPageId, Action<Vector2> MovePage);

    private const float HeaderLogoSize = 24;
    private const float HeaderLogoShift = 30;
    // The scroll pane ends this far inside the window panel.
    private const float BottomInset = 2;
    private const float StripWidth = 44;
    private const long ReopenTimeout = 5000;
    private const float DefaultHeight = 650;
    private const float ScrollGutter = 10;
    private const float IconBox = 26;
    private const float MinimumDrawerWidth = 190;
    private const string TextureNamespace = "GatherBuddy.RebornUI.Images.Nav.";

    private readonly HostBounds _hostBounds;
    private readonly NativePages _nativePages;
    private readonly List<NavRow> _rows = [];
    private readonly List<ContentSpan> _spans = [];
    private ResNode? _root;
    private ResNode? _viewport;
    private ResNode? _content;
    private ScrollBarNode? _scrollBar;
    private Vector2 _chrome;
    private float _windowWidth;
    private float _targetHeight = DefaultHeight;
    private float _viewportTop;
    private float _viewportHeight;
    private float _contentHeight;
    private float _step = 40;
    private int _scroll;
    private string _signature = string.Empty;
    private string? _selectedId;
    // Survives closing and reopening, so the same row is selected afterwards.
    private string? _selection;
    private string? _lastNative;
    private string? _lastInterface;
    private int _generation;
    private int _session;
    private bool _closingForUnload;
    private bool _reopenQueued;
    private long _reopenExpiresAt;
    private Vector2? _pendingRestorePosition;
    private Vector2? _lastDocked;
    private bool _dockedLeft = true;

    [SetsRequiredMembers]
    public NavigationAddon(HostBounds hostBounds, NativePages nativePages)
    {
        _hostBounds = hostBounds;
        _nativePages = nativePages;
        InternalName = "GBENavigation";
        Title = GatherBuddy.DisplayName;
        Subtitle = string.Empty;
        CreateWindowNode = static () =>
        {
            var window = new KamiToolKit.UI.Nodes.Components.WindowNode { NodeId = 2 };
            window.TitleNode.AddTextFlags(TextFlags.Emboss);
            return window;
        };
        Size = new Vector2(240, 400);
        DisableClamping = false;
        RememberClosePosition = false;
    }

    internal unsafe bool HasNativeInstance => InternalAddon != null;

    internal void CloseForUnload()
    {
        _closingForUnload = true;
        if (HasNativeInstance)
        {
            Close();
        }
    }

    /// <summary>
    /// Keeps the window open the way the logs do: it reopens after a zoning or dialog it was open for
    /// (<paramref name="visibilityReopen"/>). A window the user closed by hand stays closed. Closing a log does not close
    /// it; it stays where it was, with the same size, scroll position and selection.
    /// </summary>
    /// <param name="hostRestorePending">A log is hidden by a zoning or dialog and will come back; wait for it so this docks at once.</param>
    /// <param name="visibilityReopen">The visibility tracker says this window was open through a zoning or dialog.</param>
    /// <param name="openRequested">Open requested from the Tools tab; consumed here.</param>
    internal void Tick(bool hostRestorePending, bool visibilityReopen, ref bool openRequested)
    {
        if (_closingForUnload)
        {
            return;
        }

        if (openRequested || visibilityReopen)
        {
            openRequested = false;
            _reopenQueued = true;
            _reopenExpiresAt = Environment.TickCount64 + ReopenTimeout;
        }

        if (hostRestorePending && _reopenQueued)
        {
            // The timeout starts once the log is back, not while a long loading screen is still running.
            _reopenExpiresAt = Environment.TickCount64 + ReopenTimeout;
        }

        if (!_reopenQueued || hostRestorePending)
        {
            return;
        }

        if (IsOpen)
        {
            _reopenQueued = false;
        }
        else if (Environment.TickCount64 > _reopenExpiresAt)
        {
            _reopenQueued = false;
        }
        else if (!HasNativeInstance)
        {
            // Opening while the previous instance is still closing is ignored, so wait until it is gone.
            Open();
        }
    }

    protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
    {
        addon->DisableCloseOnLoadScreen = true;
        _pendingRestorePosition = GatherBuddy.Config.NativeNavigationPosition;
        _lastDocked = null;
        _session++;
        _lastNative = _nativePages.OpenPageId();
        _lastInterface = GatherBuddy.MainInterface?.CurrentNavigationPageId;
        _chrome = Size - ContentSize;
        _signature = string.Empty;
        AddHeaderLogo();
        Rebuild();
    }

    protected override unsafe void OnUpdate(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen)
        {
            return;
        }

        var navigation = GatherBuddy.MainInterface;
        if (navigation == null)
        {
            return;
        }

        if (_signature != ComputeSignature(navigation))
        {
            Rebuild();
            return;
        }

        // The selection follows what changes: a native window opening, or the ImGui window changing page. Closing a
        // native window leaves it where it is.
        var native = _nativePages.OpenPageId();
        var page = navigation.CurrentNavigationPageId;
        string? target = null;
        if (native != _lastNative)
        {
            _lastNative = native;
            target = native;
        }

        if (page != _lastInterface)
        {
            _lastInterface = page;
            target ??= page;
        }

        if (target != null && target != _selectedId)
        {
            SetSelected(target);
        }
    }

    protected override unsafe void OnDraw(AtkUnitBase* addon)
    {
        if (_closingForUnload || !IsOpen || !addon->IsReady)
        {
            return;
        }

        var screen = AtkStage.Instance()->ScreenSize;
        var width = addon->GetScaledWidth(true);
        var height = addon->GetScaledHeight(true);
        var maxX = Math.Max(0, screen.Width - width);
        var maxY = Math.Max(0, screen.Height - height);
        if (_hostBounds(out var hostPosition, out var hostSize))
        {
            // Dock to the left of the open Evolved log; the materials sidecar uses the right.
            _pendingRestorePosition = null;
            ApplyHeight(hostSize.Y / addon->Scale);
            var current = new Vector2(addon->X, addon->Y);
            if (_lastDocked is { } last && current != last)
            {
                // This window was dragged, so the docked window goes with it.
                var target = hostPosition + (current - last);
                var pageMaxX = Math.Max(0, screen.Width - hostSize.X - (_dockedLeft ? 0 : width + 1));
                var pageMinX = _dockedLeft ? width + 1 : 0;
                target = new Vector2(Math.Clamp(target.X, Math.Min(pageMinX, pageMaxX), pageMaxX),
                    Math.Clamp(target.Y, 0, Math.Max(0, screen.Height - hostSize.Y)));
                _nativePages.MovePage(target);
                hostPosition = target;
            }

            _dockedLeft = hostPosition.X - width - 1 >= 0;
            var x = _dockedLeft ? hostPosition.X - width - 1 : hostPosition.X + hostSize.X + 1;
            var dockedX = (short)Math.Clamp(x, 0, maxX);
            var dockedY = (short)Math.Clamp(hostPosition.Y, 0, maxY);
            if (addon->X != dockedX || addon->Y != dockedY)
            {
                SetWindowPosition(new Vector2(dockedX, dockedY));
            }

            _lastDocked = new Vector2(dockedX, dockedY);
            return;
        }

        _lastDocked = null;

        // Undocked it stays where it was, at the size it had.
        if (_pendingRestorePosition is { } position)
        {
            if (float.IsFinite(position.X) && float.IsFinite(position.Y))
            {
                SetWindowPosition(new Vector2(Math.Clamp(position.X, 0, maxX), Math.Clamp(position.Y, 0, maxY)));
            }

            _pendingRestorePosition = null;
            return;
        }

        var visible = new Vector2(addon->X, addon->Y);
        if (GatherBuddy.Config.NativeNavigationPosition != visible)
        {
            GatherBuddy.Config.NativeNavigationPosition = visible;
            GatherBuddy.Config.Save();
        }
    }

    protected override unsafe void OnFinalize(AtkUnitBase* addon)
    {
        _generation++;
        _session++;
        _rows.Clear();
        _spans.Clear();
        _root = null;
        _viewport = null;
        _content = null;
        _scrollBar = null;
        _selectedId = null;
        _signature = string.Empty;
    }

    private static string ComputeSignature(Interface navigation)
    {
        var scheme = M3.Scheme;
        var pages = string.Join(',', navigation.NavigationPages.Where(page => page.IsVisible).Select(page => page.Id));
        return $"{GatherBuddy.Config.UiCompactLayout}|{GatherBuddy.Config.UiIconSidebar}|{pages}|"
            + $"{HashCode.Combine(scheme.IsLight, scheme.Primary, scheme.Tertiary, scheme.SecondaryContainer, scheme.OnSurfaceVariant)}";
    }

    private unsafe void Rebuild()
    {
        var navigation = GatherBuddy.MainInterface;
        if (navigation == null || InternalAddon == null)
        {
            return;
        }

        _generation++;
        _rows.Clear();
        _spans.Clear();
        _root?.Dispose();
        _signature = ComputeSignature(navigation);
        var tight = GatherBuddy.Config.UiCompactLayout;
        var strip = GatherBuddy.Config.UiIconSidebar;
        var scheme = M3.Scheme;
        var pages = navigation.NavigationPages.Where(page => page.IsVisible).ToList();

        // Rows are slim by default (36 px, as in the ImGui tight density); Compact layout tightens them further.
        var rowGap = 0f;
        var padLeft = tight ? 10f : 12f;
        var iconGap = tight ? 8f : 10f;
        // Rows match the Gathering Log middle pane: 35 px with no gap (31 px in compact layout).
        var rowHeight = tight ? 31f : 35f;
        var widest = 0f;
        if (!strip)
        {
            widest = Measure(pages);
        }

        // Native text runs wider than ImGui's, so keep a slack margin beyond the ImGui drawer formula.
        var labelWidth = padLeft + Math.Max(IconBox, 18) + iconGap + widest + 24;
        ApplyHeader(strip);
        var headerMinimum = strip ? 0 : HeaderMinimumWidth();
        var width = strip ? StripWidth : Math.Max(MinimumDrawerWidth, Math.Max(labelWidth, headerMinimum));
        _windowWidth = width;
        var inset = (_windowWidth - width) / 2;
        var root = new ResNode
        {
            Position = ContentStartPosition,
            Size = new Vector2(_windowWidth + ScrollGutter, 100),
        };
        _root = root;

        // Everything scrolls inside the clipped viewport; the brand lives in the title bar.
        _viewportTop = 4;
        _viewport = new ResNode { Position = new Vector2(0, _viewportTop), Size = new Vector2(_windowWidth + ScrollGutter, 100) };
        _viewport.AddNodeFlags(NodeFlags.Clip | NodeFlags.HasCollision);
        _viewport.AddEvent(AtkEventType.MouseWheel, OnWheel);
        _viewport.AttachNode(root);
        _content = new ResNode { Position = new Vector2(inset, 0), Size = new Vector2(width, 100) };
        _content.AttachNode(_viewport);

        var y = 2f;
        string? section = null;
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (page.Section != section)
            {
                if (i > 0)
                {
                    y += 4 + rowGap;
                    var divider = new ColorImageNode { Position = new Vector2(0, y), Size = new Vector2(width, 1), Color = scheme.OutlineVariant with { W = 0.7f } };
                    divider.AttachNode(_content);
                    _spans.Add(new ContentSpan(divider, null, y, y + 1));
                    y += 1 + 4 + rowGap;
                }

                if (!strip)
                {
                    y += 2;
                    var header = MakeText(page.Section, new Vector2(padLeft, y), new Vector2(width - padLeft, 16), 12);
                    header.TextColor = scheme.OnSurfaceVariant;
                    header.AttachNode(_content);
                    _spans.Add(new ContentSpan(header, null, y, y + 16));
                    y += 16 + 2 + rowGap;
                }

                section = page.Section;
            }

            var row = new NavRow(page, strip, scheme, width, rowHeight, IconBox, padLeft, iconGap, this)
            {
                Position = new Vector2(0, y),
            };
            row.AttachNode(_content);
            _rows.Add(row);
            _spans.Add(new ContentSpan(row, row, y, y + rowHeight));
            y += rowHeight + rowGap;
        }

        _contentHeight = y;
        _content.Height = y;
        _step = rowHeight + rowGap;
        _scrollBar = new ScrollBarNode { OnScrollChanged = ApplyScroll, ScrollSpeed = (int)_step, HideWhenDisabled = true };
        _scrollBar.AttachNode(_viewport);
        root.AttachNode(this);
        ApplyHeight(_targetHeight, force: true);
        _selectedId = null;
        // The window that is open decides the highlight; what was selected last is only a fallback for when none is.
        SetSelected(_nativePages.OpenPageId() ?? _selection ?? EffectiveSelection(navigation), scrollIntoView: false);
        InternalAddon->UpdateCollisionNodeList(false);
    }

    private unsafe void ApplyHeight(float height, bool force = false)
    {
        if (!force && Math.Abs(height - _targetHeight) < 0.5f || _viewport == null || _scrollBar == null || InternalAddon == null)
        {
            return;
        }

        _targetHeight = height;
        SetWindowSize(new Vector2(_windowWidth + ScrollGutter + _chrome.X, height));
        // Resizing the addon nudges the content root; put it back on the window's content origin.
        if (_root != null)
        {
            _root.Position = ContentStartPosition;
        }

        // Measure the panel after the resize: the pane ends a couple of pixels inside its bottom edge.
        var panelHeight = WindowNode?.ContentSize.Y ?? height - _chrome.Y;
        _viewportHeight = Math.Max(0, panelHeight - BottomInset - _viewportTop);
        _viewport.Height = _viewportHeight;
        _scrollBar.Size = new Vector2(8, _viewportHeight);
        _scrollBar.Position = new Vector2(_viewport.Width - 8, 0);
        _scrollBar.UpdateScrollParams((int)_viewportHeight, (int)_contentHeight);
        SetScroll(_scroll);
        InternalAddon->UpdateCollisionNodeList(false);
    }

    private void SetScroll(float position)
    {
        var clamped = (int)Math.Clamp(position, 0, Math.Max(0, _contentHeight - _viewportHeight));
        if (_scrollBar != null)
        {
            _scrollBar.ScrollPosition = clamped;
        }

        ApplyScroll(clamped);
    }

    private unsafe void ApplyScroll(int position)
    {
        _scroll = position;
        if (_content == null)
        {
            return;
        }

        _content.Y = -position;
        var changed = false;
        foreach (var span in _spans)
        {
            // Clipping alone let partial rows draw over the window frame, so anything not fully inside is hidden.
            var visible = span.Top >= position && span.Bottom <= position + _viewportHeight;
            if (span.Node.IsVisible != visible)
            {
                span.Node.IsVisible = visible;
                changed = true;
            }
        }

        if (changed && InternalAddon != null)
        {
            InternalAddon->UpdateCollisionNodeList(false);
        }
    }

    private unsafe void OnWheel(AtkEventListener* thisPtr, AtkEventType eventType, int eventParam, AtkEvent* atkEvent, AtkEventData* atkEventData)
    {
        SetScroll(_scroll + (atkEventData->IsScrollUp ? -_step : _step));
        atkEvent->SetEventIsHandled();
    }

    private void EnsureVisible(string? pageId)
    {
        var span = _spans.Find(entry => entry.Row?.PageId == pageId);
        if (span == null || _viewportHeight <= 0)
        {
            return;
        }

        if (span.Top < _scroll)
        {
            SetScroll(span.Top - 4);
        }
        else if (span.Bottom > _scroll + _viewportHeight)
        {
            SetScroll(span.Bottom - _viewportHeight + 4);
        }
    }

    private sealed record ContentSpan(NodeBase Node, NavRow? Row, float Top, float Bottom);

    private static float Measure(List<M3Page> pages)
    {
        var probe = new TextNode { FontType = FontType.Axis, FontSize = 14 };
        try
        {
            var widest = 0f;
            foreach (var page in pages)
            {
                widest = Math.Max(widest, probe.GetTextDrawSize(new ReadOnlySeString(page.Label)).X);
            }

            return widest;
        }
        finally
        {
            probe.Dispose();
        }
    }

    // The title bar shows the logo, then the title, then the close button.
    private float HeaderMinimumWidth()
        => WindowNode is KamiToolKit.UI.Nodes.Components.WindowNode window
            ? HeaderLogoShift + 12 + window.TitleNode.GetTextDrawSize().X + 56 - ScrollGutter - _chrome.X
            : 0;

    // Text mode shows the logo and the title; the icon strip shows only the logo, so the window can stay narrow.
    private void ApplyHeader(bool strip)
    {
        if (WindowNode is not KamiToolKit.UI.Nodes.Components.WindowNode window)
        {
            return;
        }

        window.TitleNode.String = strip ? string.Empty : GatherBuddy.DisplayName;
        window.TitleNode.X = 12 + (strip ? 0 : HeaderLogoShift);
        window.SubtitleNode.IsVisible = false;
    }

    private unsafe void AddHeaderLogo()
    {
        if (WindowNode is not KamiToolKit.UI.Nodes.Components.WindowNode window)
        {
            return;
        }

        var logo = new ImGuiImageNode
        {
            Position = new Vector2(12, 10),
            Size = new Vector2(HeaderLogoSize, HeaderLogoSize),
            FitTexture = true,
        };
        logo.AttachNode(window.HeaderContainerNode);
        LoadTexture("logo", texture =>
        {
            logo.LoadTexture(texture);
            logo.TextureSize = texture.Size;
        }, persistent: true);
        var hit = new CollisionNode
        {
            Position = logo.Position, Size = logo.Size, ShowClickableCursor = true,
            TextTooltip = $"{GatherBuddy.DisplayName} v{GatherBuddy.Version}",
        };
        hit.AddEvent(AtkEventType.MouseClick, () => Navigate(GatherBuddy.MainInterface?.NavigationPages.FirstOrDefault(page => page.IsVisible)?.Id));
        hit.AttachNode(window.HeaderContainerNode);
    }

    private void Navigate(string? pageId)
    {
        if (pageId == null || _closingForUnload)
        {
            return;
        }

        // Pages with a native window open that; the rest open their ImGui page.
        if (_nativePages.TryOpen(pageId))
        {
            SetSelected(pageId);
            return;
        }

        GatherBuddy.MainInterface?.Open(pageId);
        SetSelected(pageId);
    }

    // A page whose native window is open is the selected one; otherwise follow the ImGui window.
    private string? EffectiveSelection(Interface navigation)
        => _nativePages.OpenPageId() ?? navigation.CurrentNavigationPageId;

    private void SetSelected(string? pageId, bool scrollIntoView = true)
    {
        _selectedId = pageId;
        _selection = pageId ?? _selection;
        foreach (var row in _rows)
        {
            row.SetSelected(row.PageId == pageId);
        }

        if (scrollIntoView)
        {
            EnsureVisible(pageId);
        }
    }

    // Native image nodes multiply the texture by Color; zero it and add the target so a white glyph takes any colour.
    private static void Tint(NodeBase node, Vector4 color)
    {
        node.Color = new Vector4(0, 0, 0, color.W);
        node.AddColor = new Vector3(color.X, color.Y, color.Z);
    }

    internal static TextNode MakeText(string text, Vector2 position, Vector2 size, uint fontSize, AlignmentType alignment = AlignmentType.Left)
        => new()
        {
            Position = position, Size = size, String = text,
            FontType = FontType.Axis, FontSize = fontSize, AlignmentType = alignment,
            TextFlags = TextFlags.Ellipsis,
        };

    private void LoadTexture(string name, Action<IDalamudTextureWrap> apply, bool persistent = false)
    {
        var generation = persistent ? _session : _generation;
        var bytes = ReadTexture(name);
        if (bytes == null)
        {
            return;
        }

        Dalamud.Textures.CreateFromImageAsync(bytes, $"GBE navigation {name}").ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully)
            {
                return;
            }

            var texture = task.Result;
            Dalamud.Framework.Run(() =>
            {
                if (generation == (persistent ? _session : _generation) && !_closingForUnload)
                {
                    apply(texture);
                }
                else
                {
                    texture.Dispose();
                }
            });
        }, TaskScheduler.Default);
    }

    private static byte[]? ReadTexture(string name)
    {
        using var stream = typeof(NavigationAddon).Assembly.GetManifestResourceStream($"{TextureNamespace}{name}.png");
        if (stream == null)
        {
            return null;
        }

        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private sealed class NavRow : ResNode
    {
        private readonly M3Scheme _scheme;
        private readonly bool _strip;
        private readonly Vector4 _accent;
        // The Gathering Log's list rows use these stock gradients for selected and hovered items.
        private static readonly Vector4 SelectedText = new(238 / 255f, 225 / 255f, 197 / 255f, 1);
        private readonly SimpleNineGridNode _selectedBackground = MakeListBackground(0);
        private readonly SimpleNineGridNode _hoverBackground = MakeListBackground(22);
        private readonly ImGuiImageNode _icon = new() { FitTexture = true };
        private readonly TextNode? _label;
        private bool _selected;
        private bool _hovered;
        private bool _pressed;

        public unsafe NavRow(M3Page page, bool strip, M3Scheme scheme, float width, float height, float iconBox,
            float padLeft, float iconGap, NavigationAddon owner)
        {
            PageId = page.Id;
            _scheme = scheme;
            _strip = strip;
            _accent = page.Tool ? scheme.Tertiary : scheme.Primary;
            Size = new Vector2(width, height);

            foreach (var background in new[] { _selectedBackground, _hoverBackground })
            {
                background.Position = new Vector2(0, 1);
                background.Size = new Vector2(width, height - 2);
                background.AttachNode(this);
            }

            var iconX = strip ? (width - iconBox) / 2 : padLeft;
            _icon.Position = new Vector2(iconX, (height - iconBox) / 2);
            _icon.Size = new Vector2(iconBox, iconBox);
            _icon.AttachNode(this);
            owner.LoadTexture($"icon_{(int)page.Icon:x}", texture =>
            {
                _icon.LoadTexture(texture);
                _icon.TextureSize = texture.Size;
                Refresh();
            });

            // Same style as an item name in the Gathering Log middle pane.
            var labelX = padLeft + Math.Max(iconBox, 18) + iconGap;
            var label = strip ? null : new TextNode
            {
                Position = new Vector2(labelX, 0),
                Size = new Vector2(width - labelX - 12, height),
                String = page.Label,
                FontType = FontType.Axis,
                FontSize = 14,
                AlignmentType = AlignmentType.Left,
                TextColor = SelectedText,
                TextOutlineColor = new Vector4(0, 0, 0, 1),
                TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            };
            _label = label;
            label?.AttachNode(this);

            var hit = new CollisionNode { Size = new Vector2(width, height), ShowClickableCursor = true };
            hit.AddEvent(AtkEventType.MouseOver, () => { _hovered = true; Refresh(); });
            hit.AddEvent(AtkEventType.MouseOut, () => { _hovered = false; _pressed = false; Refresh(); });
            hit.AddEvent(AtkEventType.MouseDown, () => { _pressed = true; Refresh(); });
            hit.AddEvent(AtkEventType.MouseUp, () => { _pressed = false; Refresh(); });
            hit.AddEvent(AtkEventType.MouseClick, () => owner.Navigate(page.Id));
            hit.AddEvent(AtkEventType.MouseWheel, owner.OnWheel);
            var tooltip = page.Tooltip ?? page.Description;
            hit.TextTooltip = strip
                ? (string.IsNullOrEmpty(tooltip) ? page.Label : $"{page.Label}\n \n{tooltip}")
                : tooltip ?? string.Empty;
            hit.AttachNode(this);
            Refresh();
        }

        public string PageId { get; }

        private static SimpleNineGridNode MakeListBackground(float v)
            => new()
            {
                TexturePath = "ui/uld/ListItemA.tex",
                TextureCoordinates = new Vector2(0, v),
                TextureSize = new Vector2(64, 22),
                TopOffset = 6, BottomOffset = 6, LeftOffset = 16, RightOffset = 1,
                IsVisible = false,
            };

        public void SetSelected(bool selected)
        {
            _selected = selected;
            Refresh();
        }

        private void Refresh()
        {
            _selectedBackground.IsVisible = _selected;
            _hoverBackground.IsVisible = (_hovered || _pressed) && !_selected;
            Tint(_icon, _selected ? SelectedText : _scheme.OnSurfaceVariant);
        }
    }
}
