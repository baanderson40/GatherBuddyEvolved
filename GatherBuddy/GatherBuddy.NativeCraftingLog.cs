using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.Crafting;
using GatherBuddy.Gui;
using GatherBuddy.Plugin;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private CraftingLogAddon? _nativeCraftingLog;
    private bool _openNativeCraftingLogRequested;
    private readonly NativeLogVisibility _craftingLogVisibility = new();

    internal void RequestNativeCraftingLog()
        => _openNativeCraftingLogRequested = true;

    private void UpdateNativeCraftingLog()
    {
        if (NativeLogUnavailable != null)
        {
            _openNativeCraftingLogRequested = false;
            _craftingLogVisibility.Reset();
            return;
        }

        var log = _nativeCraftingLog ??= new CraftingLogAddon();
        if (_openNativeCraftingLogRequested)
        {
            _openNativeCraftingLogRequested = false;
            CraftingLogAddon.Open();
        }

        // Let the game and Vulcan manage RecipeNote while synthesis is in progress.
        if (!CraftingGatherBridge.IsQueueActive && !Dalamud.Conditions[ConditionFlag.Crafting])
        {
            if (_craftingLogVisibility.ShouldReopen(log.IsOpen, hasNativeInstance: false) && CraftingLogAddon.Open())
            {
                return;
            }

            log.RestoreAfterCrafting();
        }
    }
}
