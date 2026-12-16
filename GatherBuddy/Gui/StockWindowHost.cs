using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.Services.Controllers;
using KamiToolKit.UI.Nodes;

namespace GatherBuddy.Gui;

/// <summary>
/// Hosts an Evolved layout inside one of the game's own windows. The stock addon keeps running, so its callbacks,
/// agent and automation stay intact. This class only draws over it: the stock panes are made invisible, their hit
/// areas are filtered out of the collision list, and an <see cref="AddNode"/> content root holds our nodes.
/// </summary>
/// <remarks>
/// Subclasses provide the stock addon name, the expected size of its root node (a different size means the game's
/// layout changed, and the stock view is kept), how to open it, and the layout itself. Create one through
/// <c>GatherBuddy.RegisterNativeWindow</c>, which starts it and includes it in unload, bounds and navigation.
/// </remarks>
internal abstract unsafe class StockWindowHost : IDisposable
{
    private readonly Dictionary<nint, byte> _stockPaneAlpha = [];
    private readonly AddonController _hostController;
    private readonly string _addonName;
    private readonly Vector2 _expectedRootSize;
    private readonly string _evolvedTitle;
    private AtkUnitBase* _failedHost;
    private ResNode? _content;
    private byte[]? _stockTitle;
    private bool _layoutVisible;
    private bool _started;

    protected StockWindowHost(string addonName, Vector2 expectedRootSize, string evolvedTitle)
    {
        _addonName = addonName;
        _expectedRootSize = expectedRootSize;
        _evolvedTitle = evolvedTitle;
        _hostController = new AddonController
        {
            AddonName = addonName,
            OnPostSetup = UpdateHost,
            OnPostShow = ShowHost,
            OnPreHide = HideHost,
            OnPostUpdate = UpdateHost,
            OnPostRefresh = SuppressStockInput,
            OnPostRequestedUpdate = SuppressStockInput,
            OnPreDraw = DrawHost,
            OnFinalize = DetachHost,
        };
    }

    /// <summary>The stock addon, while the Evolved layout is attached to it. Null otherwise.</summary>
    internal AtkUnitBase* Host { get; private set; }

    /// <summary>True while the Evolved layout is attached to a visible stock window.</summary>
    internal bool IsOpen => _layoutVisible && Host != null && Host->IsVisible;

    /// <summary>True while this window still owns a native instance that must finish closing before unload.</summary>
    internal virtual bool HasNativeInstance => false;

    /// <summary>The navigation page that opens this window, if it has one.</summary>
    internal virtual string? NavigationPageId => null;

    protected bool ClosingForUnload { get; private set; }


    /// <summary>Asks the game to open the stock window. False if it can't be opened right now.</summary>
    internal abstract bool Open();

    internal void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _hostController.Enable();
    }

    internal void Close()
    {
        if (IsOpen)
        {
            Host->Close(true);
        }
    }

    internal void Toggle()
    {
        if (IsOpen)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    /// <summary>Moves the stock window, for keeping it docked with Navigation.</summary>
    internal void MoveTo(Vector2 position)
    {
        if (IsOpen)
        {
            Host->SetPosition((short)position.X, (short)position.Y);
        }
    }

    internal bool TryGetHostBounds(out Vector2 position, out Vector2 size)
    {
        if (IsOpen)
        {
            position = new Vector2(Host->X, Host->Y);
            size = GetVisibleSize(Host);
            return true;
        }

        position = size = default;
        return false;
    }

    /// <summary>The size of the visible window frame, scaled. A stock addon whose root is wider than its frame overrides this.</summary>
    protected virtual Vector2 GetVisibleSize(AtkUnitBase* addon)
        => new(addon->GetScaledWidth(true), addon->GetScaledHeight(true));

    internal virtual void CloseForUnload()
    {
        ClosingForUnload = true;
        _hostController.Disable();
    }

    public virtual void Dispose()
        => CloseForUnload();

    /// <summary>Build the layout with <see cref="AddNode"/>. Called once per stock addon instance.</summary>
    protected abstract void BuildLayout();

    /// <summary>Called every update while the layout is attached and visible.</summary>
    protected virtual void UpdateLayout(AtkUnitBase* addon)
    {
    }

    /// <summary>Called every draw while attached, before the stock panes are hidden again.</summary>
    protected virtual void DrawLayout(AtkUnitBase* addon)
    {
    }

    /// <summary>
    /// A stock pane to leave alone instead of hiding it, such as the Fishing Log's map: the game keeps controlling it.
    /// Checked once, when the layout is attached.
    /// </summary>
    protected virtual bool IsPaneRevealed(AtkResNode* pane)
        => false;

    /// <summary>The stock window was shown (also after being hidden by a zone change or dialog).</summary>
    protected virtual void OnShown()
    {
    }

    /// <summary>The stock window is being hidden. Remember view state here to restore it on the next show.</summary>
    protected abstract void HideLayout();

    /// <summary>The stock addon is going away. Drop every reference to nodes built in <see cref="BuildLayout"/>.</summary>
    protected abstract void ClearLayout();

    protected void AddNode(NodeBase node)
        => node.AttachNode(_content);

    protected void RefreshCollisionNodes()
    {
        Host->UpdateCollisionNodeList(false);
        SuppressStockInput(Host);
    }

    private void UpdateHost(AtkUnitBase* addon)
    {
        if (Host == null && !ClosingForUnload && _failedHost != addon && addon->IsVisible && addon->IsReady)
        {
            AttachHost(addon);
        }

        if (Host == addon && IsOpen)
        {
            UpdateLayout(addon);
            SuppressStockInput(addon);
        }
    }

    private void AttachHost(AtkUnitBase* addon)
    {
        var frame = addon->WindowNode;
        var root = addon->RootNode;
        if (root == null || frame == null || frame->Component == null || frame->AtkResNode.ParentNode != root
            || root->Width != _expectedRootSize.X || root->Height != _expectedRootSize.Y)
        {
            _failedHost = addon;
            var actual = root == null ? "no root" : $"root {root->Width}x{root->Height}";
            GatherBuddy.Log.Warning($"[{_evolvedTitle}] {_addonName} has an unsupported layout ({actual}, expected "
                + $"{_expectedRootSize.X}x{_expectedRootSize.Y}); using the stock view.");
            return;
        }

        Host = addon;
        try
        {
            // The stock artwork and controls are siblings of the window frame, which stays.
            for (var pane = root->ChildNode; pane != null; pane = pane->PrevSiblingNode)
            {
                if (pane != (AtkResNode*)frame && pane->GetNodeType() != NodeType.Collision && !IsPaneRevealed(pane))
                {
                    _stockPaneAlpha.Add((nint)pane, pane->Color.A);
                }
            }

            _content = new ResNode { Size = new Vector2(root->Width, root->Height) };
            _content.AttachNode(addon);
            BuildLayout();
            var title = GetTitleNode(addon);
            if (title != null)
            {
                _stockTitle = [.. title->NodeText.AsSpan(), 0];
                title->SetText(_evolvedTitle);
            }

            ShowHost(addon);
            RefreshCollisionNodes();
        }
        catch (Exception exception)
        {
            DetachHost(addon);
            _failedHost = addon;
            GatherBuddy.Log.Error($"[{_evolvedTitle}] Could not replace {_addonName}'s layout: {exception}");
        }
    }

    private void ShowHost(AtkUnitBase* addon)
    {
        if (Host == addon)
        {
            _layoutVisible = true;
            OnShown();
        }
    }

    private void HideHost(AtkUnitBase* addon)
    {
        if (Host == addon && _layoutVisible)
        {
            _layoutVisible = false;
            HideLayout();
        }
    }

    private void DrawHost(AtkUnitBase* addon)
    {
        if (Host != addon)
        {
            return;
        }

        DrawLayout(addon);
        for (var pane = addon->RootNode->ChildNode; pane != null; pane = pane->PrevSiblingNode)
        {
            // Keep visibility and enabled flags intact: the game's own logic still reads them.
            if (!_stockPaneAlpha.TryGetValue((nint)pane, out var alpha))
            {
                continue;
            }

            if (IsPaneRevealed(pane))
            {
                if (pane->Color.A == 0)
                {
                    pane->SetAlpha(alpha);
                }
            }
            else if (pane->Color.A != 0)
            {
                _stockPaneAlpha[(nint)pane] = pane->Color.A;
                pane->SetAlpha(0);
            }
        }

        SuppressStockInput(addon);
    }

    private void DetachHost(AtkUnitBase* addon)
    {
        if (_failedHost == addon)
        {
            _failedHost = null;
        }

        if (Host != addon)
        {
            return;
        }

        HideHost(addon);
        _content?.Dispose();
        _content = null;
        for (var pane = addon->RootNode->ChildNode; pane != null; pane = pane->PrevSiblingNode)
        {
            if (pane->Color.A == 0 && _stockPaneAlpha.TryGetValue((nint)pane, out var alpha))
            {
                pane->SetAlpha(alpha);
            }
        }

        _stockPaneAlpha.Clear();
        var title = GetTitleNode(addon);
        if (_stockTitle is { } text && title != null)
        {
            title->SetText(text);
        }

        _stockTitle = null;
        Host = null;
        addon->UpdateCollisionNodeList(false);
        ClearLayout();
    }

    private void SuppressStockInput(AtkUnitBase* addon)
    {
        if (addon != Host || !_layoutVisible || addon->CollisionNodeList == null)
        {
            return;
        }

        // Filter hit targets, not the nodes themselves: direct game callbacks still work.
        uint kept = 0;
        for (uint index = 0; index < addon->CollisionNodeListCount; index++)
        {
            var node = addon->CollisionNodeList[index];
            if (!IsStockPaneNode(node))
            {
                addon->CollisionNodeList[kept++] = node;
            }
        }

        addon->CollisionNodeListCount = kept;
    }

    private bool IsStockPaneNode(AtkResNode* node)
    {
        if (node != null && node->GetNodeType() == NodeType.Collision)
        {
            var component = ((AtkCollisionNode*)node)->LinkedComponent;
            if (component != null && component->OwnerNode != null)
            {
                node = (AtkResNode*)component->OwnerNode;
            }
        }

        while (node != null && node->ParentNode != Host->RootNode)
        {
            node = node->ParentNode;
        }

        return node != null && _stockPaneAlpha.ContainsKey((nint)node) && !IsPaneRevealed(node);
    }

    private static AtkTextNode* GetTitleNode(AtkUnitBase* addon)
    {
        if (addon->WindowNode == null)
        {
            return null;
        }

        var window = addon->WindowNode->AtkResNode.GetAsAtkComponentWindow();
        return window == null ? null : window->GetTextNodeById((uint)window->NodeIds[0]);
    }
}
