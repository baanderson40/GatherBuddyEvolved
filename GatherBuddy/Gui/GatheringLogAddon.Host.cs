using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace GatherBuddy.Gui;

internal sealed partial class GatheringLogAddon
{
    // The navigation's Gatherables page opens this window.
    internal override string? NavigationPageId => Interface.ItemsPageId;

    internal override unsafe bool Open()
    {
        var agent = AgentGatheringNote.Instance();
        if (agent == null || !agent->IsActivatable())
        {
            return false;
        }

        agent->Show();
        return true;
    }

    protected override void OnShown()
        => _hiddenView = null;
}
