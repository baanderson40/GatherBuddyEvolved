using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.Services.Controllers;
using KamiToolKit.UI.Nodes;

namespace GatherBuddy.Gui;

internal sealed partial class GatheringLogAddon
{
    // GatheringNoteBook.uld's artwork and controls are siblings of the stock window frame.
    private readonly Dictionary<nint, byte> _stockPaneAlpha = [];
    private readonly AddonController _hostController;
    private unsafe AtkUnitBase* _host;
    private unsafe AtkUnitBase* _failedHost;
    private ResNode? _content;
    private byte[]? _stockTitle;
    private bool _layoutVisible;

    internal unsafe bool IsOpen => _layoutVisible && _host != null && _host->IsVisible;
    internal bool HasNativeInstance => false;

    internal unsafe bool TryGetHostBounds(out Vector2 position, out Vector2 size)
    {
        if (IsOpen)
        {
            position = new Vector2(_host->X, _host->Y);
            size = new Vector2(_host->GetScaledWidth(true), _host->GetScaledHeight(true));
            return true;
        }

        position = size = default;
        return false;
    }

    internal static unsafe bool Open()
    {
        var agent = AgentGatheringNote.Instance();
        if (agent == null || !agent->IsActivatable())
        {
            return false;
        }

        agent->Show();
        return true;
    }

    internal unsafe void Close()
    {
        if (_host != null && IsOpen)
        {
            _host->Close(true);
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

    private unsafe AddonController CreateHostController()
        => new()
        {
            AddonName = "GatheringNote",
            OnPostSetup = UpdateHost,
            OnPostShow = ShowHost,
            OnPreHide = HideHost,
            OnPostUpdate = UpdateHost,
            OnPostRefresh = SuppressStockInput,
            OnPostRequestedUpdate = SuppressStockInput,
            OnPreDraw = DrawHost,
            OnFinalize = DetachHost,
        };

    private unsafe void UpdateHost(AtkUnitBase* addon)
    {
        if (_host == null && !_closingForUnload && _failedHost != addon && addon->IsVisible && addon->IsReady)
        {
            AttachHost(addon);
        }

        if (_host == addon && IsOpen)
        {
            UpdateLayout(addon);
            SuppressStockInput(addon);
        }
    }

    private unsafe void AttachHost(AtkUnitBase* addon)
    {
        var frame = addon->WindowNode;
        var root = addon->RootNode;
        if (root == null || frame == null || frame->Component == null || frame->AtkResNode.ParentNode != root
            || root->Width != 868 || root->Height != 600)
        {
            _failedHost = addon;
            GatherBuddy.Log.Warning("[Gathering Log Evolved] GatheringNote has an unsupported layout; using the stock view.");
            return;
        }

        _host = addon;
        try
        {
            for (var pane = root->ChildNode; pane != null; pane = pane->PrevSiblingNode)
            {
                if (pane != (AtkResNode*)frame && pane->GetNodeType() != NodeType.Collision)
                {
                    _stockPaneAlpha.Add((nint)pane, pane->Color.A);
                }
            }

            _content = new ResNode { Size = new Vector2(root->Width, root->Height) };
            _content.AttachNode(addon);
            BuildLayout();
            var title = CraftingLogAddon.GetTitleNode(addon);
            if (title != null)
            {
                _stockTitle = [.. title->NodeText.AsSpan(), 0];
                title->SetText("Gathering Log Evolved");
            }

            ShowHost(addon);
            RefreshCollisionNodes();
        }
        catch (Exception exception)
        {
            DetachHost(addon);
            _failedHost = addon;
            GatherBuddy.Log.Error($"[Gathering Log Evolved] Could not replace GatheringNote's layout: {exception}");
        }
    }

    private unsafe void ShowHost(AtkUnitBase* addon)
    {
        if (_host == addon)
        {
            _layoutVisible = true;
            _hiddenView = null;
        }
    }

    private unsafe void HideHost(AtkUnitBase* addon)
    {
        if (_host == addon && _layoutVisible)
        {
            _layoutVisible = false;
            HideLayout();
        }
    }

    private unsafe void DrawHost(AtkUnitBase* addon)
    {
        if (_host != addon)
        {
            return;
        }

        for (var pane = addon->RootNode->ChildNode; pane != null; pane = pane->PrevSiblingNode)
        {
            // Keep visibility and enabled flags intact: the game's own logic still reads them.
            if (_stockPaneAlpha.ContainsKey((nint)pane) && pane->Color.A != 0)
            {
                _stockPaneAlpha[(nint)pane] = pane->Color.A;
                pane->SetAlpha(0);
            }
        }

        SuppressStockInput(addon);
    }

    private unsafe void DetachHost(AtkUnitBase* addon)
    {
        if (_failedHost == addon)
        {
            _failedHost = null;
        }

        if (_host != addon)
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
        var title = CraftingLogAddon.GetTitleNode(addon);
        if (_stockTitle is { } text && title != null)
        {
            title->SetText(text);
        }

        _stockTitle = null;
        _host = null;
        addon->UpdateCollisionNodeList(false);
        ClearLayout();
    }

    private void AddNode(NodeBase node) => node.AttachNode(_content);

    private unsafe void RefreshCollisionNodes()
    {
        _host->UpdateCollisionNodeList(false);
        SuppressStockInput(_host);
    }

    private unsafe void SuppressStockInput(AtkUnitBase* addon)
    {
        if (addon != _host || !_layoutVisible || addon->CollisionNodeList == null)
        {
            return;
        }

        if (IsStockPaneNode(addon->FocusNode) && addon->WindowHeaderCollisionNode != null)
        {
            addon->SetFocusNode((AtkResNode*)addon->WindowHeaderCollisionNode);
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

    private unsafe bool IsStockPaneNode(AtkResNode* node)
    {
        if (node != null && node->GetNodeType() == NodeType.Collision)
        {
            var component = ((AtkCollisionNode*)node)->LinkedComponent;
            if (component != null && component->OwnerNode != null)
            {
                node = (AtkResNode*)component->OwnerNode;
            }
        }

        while (node != null && node->ParentNode != _host->RootNode)
        {
            node = node->ParentNode;
        }

        return node != null && _stockPaneAlpha.ContainsKey((nint)node);
    }
}
