using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.Crafting;
using GatherBuddy.Gui;
using GatherBuddy.Plugin;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private CraftingLogAddon? _nativeCraftingLog;
    private readonly NativeLogVisibility _craftingLogVisibility = new();

    private void UpdateNativeCraftingLog()
    {
        if (NativeLogUnavailable != null)
        {
            _craftingLogVisibility.Reset();
            return;
        }

        var log = _nativeCraftingLog ??= RegisterNativeWindow(new CraftingLogAddon());
        // Let the game and Vulcan manage RecipeNote while synthesis is in progress.
        if (!CraftingGatherBridge.IsQueueActive && !Dalamud.Conditions[ConditionFlag.Crafting])
        {
            if (_craftingLogVisibility.ShouldReopen(log.IsOpen, hasNativeInstance: false) && log.Open())
            {
                return;
            }

            log.RestoreAfterCrafting();
        }
    }
}
