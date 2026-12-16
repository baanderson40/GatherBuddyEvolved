using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace GatherBuddy.Gui;

// The GBE-side Fishing Log: the stock FishingNote with the Evolved layout drawn over it.
// FishingNoteBook.uld is 1012x640: a 512x640 window frame, and a 508x644 map pane to its right. The map pane is
// hidden with the other stock panes for now; a map sidecar can come later.
internal sealed partial class FishingLogAddon
{
    // The navigation's Fish page opens this window.
    internal override string? NavigationPageId => Interface.FishPageId;

    internal override unsafe bool Open()
    {
        var agent = AgentFishingNote.Instance();
        if (agent == null || !agent->IsActivatable())
        {
            return false;
        }

        agent->Show();
        return true;
    }

    // The stock window's close button (node 3) stays visible and clickable. The Evolved layout has no close button of
    // its own; this one closes the stock addon as it always did.
    private const uint StockCloseButtonNodeId = 3;

    protected override unsafe bool IsPaneRevealed(AtkResNode* pane)
        => pane->NodeId == StockCloseButtonNodeId || pane->NodeId == StockMapPaneNodeId;

    private const uint StockMapPaneNodeId = 15;

    protected override void OnShown()
    {
        _hiddenView = null;
        RedockMapAfterShow();
    }

    // The root also spans the hidden map pane, so the visible frame is narrower than the addon.
    protected override unsafe Vector2 GetVisibleSize(AtkUnitBase* addon)
    {
        var frame = addon->WindowNode;
        return frame == null
            ? base.GetVisibleSize(addon)
            : new Vector2(frame->AtkResNode.Width * addon->Scale, frame->AtkResNode.Height * addon->Scale);
    }
}
