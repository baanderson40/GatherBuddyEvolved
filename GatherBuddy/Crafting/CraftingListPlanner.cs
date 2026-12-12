using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

public sealed class CraftingListPlan
{
    public List<CraftingListItem> OriginalRecipes { get; } = [];
    public List<CraftingListItem> Recipes { get; } = [];
    public Dictionary<uint, int> Materials { get; } = [];
    public Dictionary<uint, int> Precrafts { get; } = [];
    public Dictionary<uint, IngredientQualityDemand> IngredientDemands { get; } = [];
    public Dictionary<uint, int> RetainerConsumedCraftables { get; } = [];
    internal Dictionary<uint, IngredientQualityDemand> RetainerCraftableDemands { get; } = [];
    internal Dictionary<uint, AcquisitionInventory> InventoryCoveredFinalOutputs { get; } = [];
    internal bool AllFinalCraftsCoveredByInventory { get; set; }
}

public readonly record struct CraftingListPlannerOptions(
    bool UseRetainerCraftableAvailability = false,
    bool ConsumeIntermediateAvailability = true,
    bool ConsumeFinalAvailability = true)
{
    internal CraftingFolderInventory? FolderInventory { get; init; }
}

public static class CraftingListPlanner
{
    public static CraftingListPlan Build(CraftingListDefinition list, CraftingListPlannerOptions options = default)
        => new Planner(list, options).Build();

    private sealed class Planner
    {
        private readonly CraftingListDefinition _list;
        private readonly CraftingListPlan _plan = new();
        private readonly AvailabilityLedger _availability;
        private readonly bool _useRetainers;
        private readonly bool _consumeIntermediateAvailability;
        private readonly bool _consumeFinalAvailability;
        private readonly bool _isSequentialRun;
        private readonly Dictionary<uint, CraftingListItem> _originalRecipeLookup;
        private int _finalRecipesCoveredByInventory;

        public Planner(CraftingListDefinition list, CraftingListPlannerOptions options)
        {
            _list = list;
            _useRetainers = options.UseRetainerCraftableAvailability;
            _consumeIntermediateAvailability = options.ConsumeIntermediateAvailability;
            _consumeFinalAvailability = options.ConsumeFinalAvailability;
            _isSequentialRun = options.FolderInventory != null;
            _availability = new AvailabilityLedger(options.FolderInventory);
            _originalRecipeLookup = list.Recipes
                .GroupBy(item => item.RecipeId)
                .ToDictionary(group => group.Key, group => group.First());
        }

        public CraftingListPlan Build()
        {
            foreach (var item in GetOriginalRecipesInDependencyOrder())
            {
                if (item.Options.Skipping || item.Quantity <= 0)
                {
                    continue;
                }

                var recipe = RecipeManager.GetRecipe(item.RecipeId);
                if (!recipe.HasValue)
                {
                    continue;
                }

                PlanOriginalRecipe(item, recipe.Value);
            }

            _plan.AllFinalCraftsCoveredByInventory = _finalRecipesCoveredByInventory > 0
                && _finalRecipesCoveredByInventory == _list.Recipes.Count(item => !item.Options.Skipping && item.Quantity > 0);
            return _plan;
        }

        private List<CraftingListItem> GetOriginalRecipesInDependencyOrder()
        {
            var orderedRecipes = new List<CraftingListItem>();
            var processedRecipeIds = new HashSet<uint>();
            var visitingRecipeIds = new HashSet<uint>();

            foreach (var item in _list.Recipes)
            {
                VisitOriginalRecipe(item, processedRecipeIds, visitingRecipeIds, orderedRecipes);
            }

            return orderedRecipes;
        }

        private void VisitOriginalRecipe(
            CraftingListItem item,
            HashSet<uint> processedRecipeIds,
            HashSet<uint> visitingRecipeIds,
            List<CraftingListItem> orderedRecipes)
        {
            if (processedRecipeIds.Contains(item.RecipeId))
            {
                return;
            }

            if (!visitingRecipeIds.Add(item.RecipeId))
            {
                return;
            }

            var recipe = RecipeManager.GetRecipe(item.RecipeId);
            if (recipe.HasValue)
            {
                foreach (var (itemId, _) in RecipeManager.GetIngredients(recipe.Value))
                {
                    var dependencyRecipe = RecipeManager.GetRecipeForItem(itemId);
                    if (!dependencyRecipe.HasValue)
                    {
                        continue;
                    }

                    var dependencyItem = _list.Recipes.Find(candidate => candidate.RecipeId == dependencyRecipe.Value.RowId);
                    if (dependencyItem != null)
                    {
                        VisitOriginalRecipe(dependencyItem, processedRecipeIds, visitingRecipeIds, orderedRecipes);
                    }
                }
            }

            visitingRecipeIds.Remove(item.RecipeId);
            processedRecipeIds.Add(item.RecipeId);
            orderedRecipes.Add(item);
        }

        private void PlanOriginalRecipe(CraftingListItem item, Recipe recipe)
        {
            var resultItemId = recipe.ItemResult.RowId;
            var requestedItemCount = item.Quantity * (int)recipe.AmountResult;
            var remainingItemCount = requestedItemCount;

            if (!_isSequentialRun)
                remainingItemCount -= _availability.ConsumePlanned(resultItemId, remainingItemCount);

            if (_list.SkipIfEnough && _list.SkipFinalIfEnough && _consumeFinalAvailability
                && (!_isSequentialRun || !recipe.ItemResult.Value.AlwaysCollectable))
            {
                var demand = IngredientQualityDemand.FromPreferNQ(remainingItemCount);
                var remaining = _availability.ConsumeInventory(resultItemId, demand, out var nq, out var hq);
                var consumedInventory = nq + hq;
                if (requestedItemCount > 0 && consumedInventory == requestedItemCount)
                    _finalRecipesCoveredByInventory++;
                if (_isSequentialRun && consumedInventory > 0)
                {
                    var credited = _plan.InventoryCoveredFinalOutputs.GetValueOrDefault(resultItemId);
                    _plan.InventoryCoveredFinalOutputs[resultItemId] = new(checked(credited.NQ + nq), checked(credited.HQ + hq));
                }
                remainingItemCount = ConsumeRetainerCraftables(resultItemId, remaining).Total;
            }

            if (remainingItemCount <= 0)
            {
                return;
            }

            var craftCount = DivideRoundUp(remainingItemCount, (int)recipe.AmountResult);
            AddRecipe(_plan.OriginalRecipes, item.RecipeId, craftCount, true);
            AddRecipe(_plan.Recipes, item.RecipeId, craftCount, true);

            var surplus = craftCount * (int)recipe.AmountResult - remainingItemCount;
            _availability.AddPlanned(resultItemId, surplus);

            PlanIngredients(recipe, craftCount, true);
        }

        private void PlanIngredients(Recipe recipe, int craftCount, bool isOriginalRecipe)
        {
            var qualityPolicy = ResolveQualityPolicy(recipe, isOriginalRecipe);
            foreach (var (itemId, _) in RecipeManager.GetIngredients(recipe))
            {
                var itemDemand = qualityPolicy.GetDemand(itemId).Scale(craftCount);
                AddDemand(_plan.IngredientDemands, itemId, itemDemand);
                var subRecipe = ResolveSubRecipe(itemId);
                if (!subRecipe.HasValue)
                {
                    AddCount(_plan.Materials, itemId, itemDemand.Total);
                    continue;
                }

                AddCount(_plan.Precrafts, itemId, itemDemand.Total);
                PlanPrecraftDemand(subRecipe.Value, itemDemand);
            }
        }

        private void PlanPrecraftDemand(Recipe recipe, IngredientQualityDemand itemDemand)
        {
            var resultItemId = recipe.ItemResult.RowId;
            var remainingDemand = _availability.ConsumePlanned(resultItemId, itemDemand);

            if (_list.SkipIfEnough && _consumeIntermediateAvailability)
            {
                remainingDemand = _availability.ConsumeInventory(resultItemId, remainingDemand);

                remainingDemand = ConsumeRetainerCraftables(resultItemId, remainingDemand);
            }

            if (remainingDemand.Total <= 0)
            {
                return;
            }

            var craftCount = DivideRoundUp(remainingDemand.Total, (int)recipe.AmountResult);
            AddRecipe(_plan.Recipes, recipe.RowId, craftCount, false);

            var surplus = craftCount * (int)recipe.AmountResult - remainingDemand.Total;
            var qualityPolicy = ResolveQualityPolicy(recipe, false);
            var outputQuality = CraftingQualityPolicyResolver.ResolvePlannedOutputQuality(recipe, qualityPolicy, remainingDemand);
            _availability.AddPlanned(resultItemId, surplus, outputQuality);

            PlanIngredients(recipe, craftCount, false);
        }

        private IngredientQualityDemand ConsumeRetainerCraftables(uint itemId, IngredientQualityDemand demand)
        {
            if (!_useRetainers) return demand;
            var remaining = _availability.ConsumeRetainers(itemId, demand, out var nq, out var hq);
            AddCount(_plan.RetainerConsumedCraftables, itemId, nq + hq);
            if (_isSequentialRun && nq + hq > 0)
            {
                // Preserve the allocation: a flexible final can share an item ID with an HQ-only precraft.
                var allocated = new IngredientQualityDemand(hq, nq, 0, 0);
                _plan.RetainerCraftableDemands[itemId] = _plan.RetainerCraftableDemands.GetValueOrDefault(itemId).Add(allocated);
            }
            return remaining;
        }

        private Recipe? ResolveSubRecipe(uint itemId)
        {
            if (_list.PrecraftRecipeOverrides.TryGetValue(itemId, out var overrideRecipeId))
            {
                var overrideRecipe = RecipeManager.GetRecipe(overrideRecipeId);
                if (overrideRecipe.HasValue)
                {
                    return overrideRecipe;
                }
            }
            return RecipeManager.GetRecipeForItem(itemId);
        }

        private CraftingQualityPolicy ResolveQualityPolicy(Recipe recipe, bool isOriginalRecipe)
        {
            var settings = isOriginalRecipe
                ? _originalRecipeLookup.GetValueOrDefault(recipe.RowId)?.CraftSettings
                : _list.PrecraftCraftSettings.GetValueOrDefault(recipe.RowId);
            var overrideMode = _list.GetQualityOverrideMode(recipe, isOriginalRecipe);
            var effectiveSettings = CraftingQualityPolicyResolver.BuildEffectiveSettings(recipe, settings, _list.UseAllHQ);
            return CraftingQualityPolicyResolver.Resolve(recipe, effectiveSettings, overrideMode);
        }

        private static void AddRecipe(List<CraftingListItem> target, uint recipeId, int craftCount, bool isOriginalRecipe)
        {
            if (craftCount <= 0)
            {
                return;
            }

            var existing = target.Find(item => item.RecipeId == recipeId && item.IsOriginalRecipe == isOriginalRecipe);
            if (existing != null)
            {
                existing.Quantity += craftCount;
                return;
            }

            target.Add(new CraftingListItem(recipeId, craftCount)
            {
                IsOriginalRecipe = isOriginalRecipe,
            });
        }

        private static void AddCount(Dictionary<uint, int> target, uint itemId, int amount)
        {
            if (amount <= 0)
            {
                return;
            }

            target[itemId] = target.GetValueOrDefault(itemId) + amount;
        }

        private static void AddDemand(Dictionary<uint, IngredientQualityDemand> target, uint itemId, IngredientQualityDemand demand)
        {
            if (demand.Total <= 0)
            {
                return;
            }

            target[itemId] = target.TryGetValue(itemId, out var existing)
                ? existing.Add(demand)
                : demand;
        }

        private static int DivideRoundUp(int value, int divisor)
            => (int)Math.Ceiling((double)value / divisor);
    }

    private sealed class AvailabilityLedger
    {
        private readonly CraftingFolderInventory? _folderInventory;
        private readonly Dictionary<uint, PlannedAvailability> _plannedAvailable = [];
        private readonly Dictionary<uint, (int NQ, int HQ)> _inventoryAvailable = [];
        private readonly Dictionary<uint, (int NQ, int HQ)> _retainerAvailable = [];

        public AvailabilityLedger(CraftingFolderInventory? folderInventory)
            => _folderInventory = folderInventory;

        public int ConsumePlanned(uint itemId, int requested)
        {
            if (requested <= 0)
            {
                return 0;
            }

            var available = _plannedAvailable.GetValueOrDefault(itemId);
            var consumed = Math.Min(requested, available.Total);
            if (consumed <= 0)
            {
                return 0;
            }

            var remainingToConsume = consumed;
            var consumeUnknown = Math.Min(remainingToConsume, available.Unknown);
            remainingToConsume -= consumeUnknown;
            var consumeNQ = Math.Min(remainingToConsume, available.NQ);
            remainingToConsume -= consumeNQ;
            var consumeHQ = Math.Min(remainingToConsume, available.HQ);
            _plannedAvailable[itemId] = new PlannedAvailability(
                available.Unknown - consumeUnknown,
                available.NQ - consumeNQ,
                available.HQ - consumeHQ);
            return consumed;
        }

        public IngredientQualityDemand ConsumePlanned(uint itemId, IngredientQualityDemand demand)
        {
            if (demand.Total <= 0)
            {
                return demand;
            }

            var available = _plannedAvailable.GetValueOrDefault(itemId);
            if (available.Total <= 0)
            {
                return demand;
            }

            var remaining = demand.ConsumeSplit(available.NQ, available.HQ, out var consumedNQ, out var consumedHQ);
            remaining = remaining.ConsumeUnknownQuality(available.Unknown, out var consumedUnknown);
            _plannedAvailable[itemId] = new PlannedAvailability(
                available.Unknown - consumedUnknown,
                available.NQ - consumedNQ,
                available.HQ - consumedHQ);
            return remaining;
        }

        public IngredientQualityDemand ConsumeInventory(uint itemId, IngredientQualityDemand demand)
            => ConsumeInventory(itemId, demand, out _, out _);

        public IngredientQualityDemand ConsumeInventory(uint itemId, IngredientQualityDemand demand, out int nq, out int hq)
            => ConsumeSplit(_inventoryAvailable, itemId, demand, GetInventorySplitCounts, out nq, out hq);

        public IngredientQualityDemand ConsumeRetainers(uint itemId, IngredientQualityDemand demand, out int nq, out int hq)
            => ConsumeSplit(_retainerAvailable, itemId, demand, GetRetainerSplitCounts, out nq, out hq);

        public void AddPlanned(uint itemId, int amount, PlannedOutputQuality outputQuality = PlannedOutputQuality.Unknown)
        {
            if (amount <= 0)
            {
                return;
            }

            var available = _plannedAvailable.GetValueOrDefault(itemId);
            _plannedAvailable[itemId] = outputQuality switch
            {
                PlannedOutputQuality.NQ => available with { NQ = available.NQ + amount },
                PlannedOutputQuality.HQ => available with { HQ = available.HQ + amount },
                _ => available with { Unknown = available.Unknown + amount },
            };
        }

        private readonly record struct PlannedAvailability(int Unknown, int NQ, int HQ)
        {
            public int Total => Unknown + NQ + HQ;
        }

        private static IngredientQualityDemand ConsumeSplit(
            Dictionary<uint, (int NQ, int HQ)> ledger,
            uint itemId,
            IngredientQualityDemand demand,
            Func<uint, (int NQ, int HQ)> valueFactory, out int consumedNQ, out int consumedHQ)
        {
            consumedNQ = consumedHQ = 0;
            if (demand.Total <= 0)
            {
                return demand;
            }

            if (!ledger.TryGetValue(itemId, out var available))
            {
                available = valueFactory(itemId);
                ledger[itemId] = available;
            }

            if (available.NQ <= 0 && available.HQ <= 0)
            {
                return demand;
            }

            var remaining = demand.ConsumeSplit(available.NQ, available.HQ, out consumedNQ, out consumedHQ);
            ledger[itemId] = (Math.Max(0, available.NQ - consumedNQ), Math.Max(0, available.HQ - consumedHQ));
            return remaining;
        }

        private unsafe (int NQ, int HQ) GetInventorySplitCounts(uint itemId)
        {
            try
            {
                var inventory = InventoryManager.Instance();
                if (inventory == null)
                {
                    return (0, 0);
                }

                var owned = new AcquisitionInventory(
                    (int)inventory->GetInventoryItemCount(itemId, false, false, false),
                    (int)inventory->GetInventoryItemCount(itemId, true, false, false));
                var available = _folderInventory?.Available(itemId, owned) ?? owned;
                return (available.NQ, available.HQ);
            }
            catch
            {
                return (0, 0);
            }
        }

        private static (int NQ, int HQ) GetRetainerSplitCounts(uint itemId)
        {
            try
            {
                var snapshot = RetainerItemQuery.CreateSnapshot(new[] { itemId });
                return (snapshot.GetCountNQ(itemId), snapshot.GetCountHQ(itemId));
            }
            catch
            {
                return (0, 0);
            }
        }
    }
}
