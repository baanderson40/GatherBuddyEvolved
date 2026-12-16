using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.Automation;
using GatherBuddy.Crafting;
using GatherBuddy.Plugin;

namespace GatherBuddy.Gui;

// The Vulcan-side window: the stock Crafting Log (RecipeNote) with the Evolved layout drawn over it.
internal sealed partial class CraftingLogAddon
{
    private uint? _stockRecipeId;
    private ulong _reopenForCharacter;

    // The materials sidecar can outlive the stock window for a few frames while it closes.
    internal override bool HasNativeInstance => _materialsAddon?.HasNativeInstance == true;

    internal override unsafe bool Open()
    {
        var agent = AgentRecipeNote.Instance();
        if (agent == null || !agent->IsActivatable())
        {
            return false;
        }

        agent->Show();
        return true;
    }

    protected override void OnShown()
        => _hiddenView = null;

    protected override unsafe void UpdateLayout(AtkUnitBase* addon)
    {
        var stockRecipeId = ReadStockRecipeId();
        if (_stockRecipeId != stockRecipeId)
        {
            _stockRecipeId = stockRecipeId;
            if (stockRecipeId is { } recipeId && CanFollowStockRecipe())
            {
                FollowStockRecipe(recipeId);
            }
        }

        UpdateLayoutCore();
    }

    private void RequestOpenAfterCrafting()
    {
        // An AutoRetainer completion handoff needs the player free to travel and interact.
        if (GatherBuddy.AutoRetainerIntegration?.Completion.Pending != true)
        {
            _reopenForCharacter = Dalamud.PlayerState.ContentId;
        }
    }

    internal void RestoreAfterCrafting()
    {
        if (_reopenForCharacter == 0)
        {
            return;
        }

        if (_reopenForCharacter != Dalamud.PlayerState.ContentId || IsOpen)
        {
            _reopenForCharacter = 0;
        }
        else if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleNormal
            && !Dalamud.Conditions[ConditionFlag.PreparingToCraft]
            && !Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction]
            && !Functions.BetweenAreas() && GenericHelpers.IsScreenReady() && Open())
        {
            _reopenForCharacter = 0;
        }
    }

    private bool CanFollowStockRecipe()
        => _stockSynthesis == null && !CraftingGatherBridge.IsQueueActive
            && !Dalamud.Conditions[ConditionFlag.Crafting];

    private static unsafe uint? ReadStockRecipeId()
    {
        var note = RecipeNote.Instance();
        return note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null
            ? null : note->RecipeList->SelectedRecipe->RecipeId;
    }
}
