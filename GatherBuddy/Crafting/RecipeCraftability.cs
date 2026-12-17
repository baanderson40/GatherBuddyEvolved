using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace GatherBuddy.Crafting;

internal sealed class RecipeCraftability
{
    public const int MaxQuantity = 9999;

    private uint _recipeId = uint.MaxValue;
    private bool _usesRetainers;
    private RecipeCraftSettings? _settings;
    private long _expiresAt;
    private int _quantity;

    public int? GetQuantity(Recipe recipe, RecipeCraftSettings? settings, bool useRetainers)
    {
        if (useRetainers && !RetainerItemQuery.IsReady)
        {
            return null;
        }

        var now = Environment.TickCount64;
        if (_recipeId == recipe.RowId && _usesRetainers == useRetainers && ReferenceEquals(_settings, settings) && now < _expiresAt)
        {
            return _quantity;
        }

        var low = 0;
        var high = MaxQuantity;
        while (low < high)
        {
            var candidate = low + (high - low + 1) / 2;
            if (CanCraft(recipe, candidate, settings, useRetainers))
            {
                low = candidate;
            }
            else
            {
                high = candidate - 1;
            }
        }

        _recipeId = recipe.RowId;
        _usesRetainers = useRetainers;
        _settings = settings;
        _expiresAt = now + 1_000;
        _quantity = low;
        return low;
    }

    private static bool CanCraft(Recipe recipe, int quantity, RecipeCraftSettings? settings, bool useRetainers)
    {
        var plan = BuildPlan(recipe, quantity, settings, useRetainers);
        var retainers = useRetainers ? RetainerItemQuery.CreateSnapshot(plan.Materials.Keys) : RetainerItemSnapshot.Empty;
        foreach (var itemId in plan.Materials.Keys)
        {
            var demand = plan.IngredientDemands.GetValueOrDefault(itemId);
            var (nq, hq) = GetInventoryCounts(itemId);
            if (!CraftableMaterialAvailability.CanSatisfy(demand, nq, hq, retainers.GetCountNQ(itemId), retainers.GetCountHQ(itemId)))
            {
                return false;
            }
        }

        return true;
    }

    private static CraftingListPlan BuildPlan(Recipe recipe, int quantity, RecipeCraftSettings? settings, bool useRetainers)
    {
        var list = new CraftingListDefinition
        {
            SkipIfEnough = true,
            SkipFinalIfEnough = false,
            RetainerRestock = useRetainers,
        };
        list.Recipes.Add(new CraftingListItem(recipe.RowId, quantity)
        {
            IsOriginalRecipe = true,
            CraftSettings = settings?.Clone(),
        });

        return list.CreatePlan(useRetainers);
    }

    private static unsafe (int Nq, int Hq) GetInventoryCounts(uint itemId)
    {
        try
        {
            var inventory = InventoryManager.Instance();
            return inventory == null ? (0, 0)
                : (inventory->GetInventoryItemCount(itemId, false, false, false),
                    inventory->GetInventoryItemCount(itemId, true, false, false));
        }
        catch
        {
            return (0, 0);
        }
    }
}
