using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public sealed class CraftingExecutionPlan
{
    private readonly CraftingListDefinition _planningSnapshot;
    private readonly bool _useRetainerCraftableAvailability;
    private bool _finalInventoryCredited;

    public int ListId { get; }
    public string ListName { get; }
    public int Version { get; private set; }
    public bool SkipIfEnough { get; }
    public bool SkipFinalIfEnough { get; }
    public bool RetainerRestock { get; }
    public bool InventoryOnly { get; }
    internal CraftingAcquisitionRun AcquisitionRun { get; } = new();
    public Guid AcquisitionRunId => AcquisitionRun.RunId;
    public Guid AcquisitionSessionId => AcquisitionRun.SessionId;
    public ResolvedVendorPurchasePolicy PurchasePolicy { get; }
    internal MarketboardPurchaseSettings MarketboardPurchases { get; }
    internal MobHuntSettings MobHunting { get; }
    public IReadOnlyDictionary<uint, MaterialAcquisitionMethod> MaterialAcquisitionMethods { get; }
    public CraftingListPlan ResolvedPlan { get; private set; }

    internal List<CraftingListItem> Queue { get; private set; } = [];
    internal List<CraftingListItem> OriginalRecipes { get; private set; } = [];
    internal Dictionary<uint, int> Materials { get; private set; } = [];
    internal Dictionary<uint, int> Precrafts { get; private set; } = [];
    internal Dictionary<uint, int> RetainerConsumedCraftables { get; private set; } = [];
    internal Dictionary<uint, IngredientQualityDemand> IngredientDemands { get; private set; } = [];
    internal CraftingListDefinition PlanningSnapshot => _planningSnapshot;
    internal CraftingFolderInventory? FolderInventory { get; }
    internal Dictionary<uint, int> PendingDeliverables { get; } = [];

    public IReadOnlyList<CraftingListItem> QueueView => Queue;
    public IReadOnlyList<CraftingListItem> OriginalRecipesView => OriginalRecipes;
    public IReadOnlyDictionary<uint, int> MaterialsView => Materials;
    public IReadOnlyDictionary<uint, int> PrecraftsView => Precrafts;
    public IReadOnlyDictionary<uint, int> RetainerConsumedCraftablesView => RetainerConsumedCraftables;
    public IReadOnlyDictionary<uint, IngredientQualityDemand> IngredientDemandsView => IngredientDemands;

    private CraftingExecutionPlan(
        CraftingListDefinition planningSnapshot,
        bool useRetainerCraftableAvailability,
        bool inventoryOnly,
        CraftingListPlan resolvedPlan, CraftingFolderInventory? folderInventory,
        MarketboardPurchaseSettings? capturedGlobalMarketboard, MobHuntSettings? capturedMobHunting)
    {
        _planningSnapshot = planningSnapshot;
        _useRetainerCraftableAvailability = useRetainerCraftableAvailability;
        FolderInventory = folderInventory;
        if (folderInventory != null)
        {
            foreach (var item in planningSnapshot.Recipes.Where(item => !item.Options.Skipping && item.Quantity > 0))
            {
                var recipe = RecipeManager.GetRecipe(item.RecipeId)
                    ?? throw new InvalidOperationException($"Requested recipe {item.RecipeId} is unavailable.");
                var id = recipe.ItemResult.RowId;
                PendingDeliverables[id] = checked(PendingDeliverables.GetValueOrDefault(id) + item.Quantity * recipe.AmountResult);
            }
        }
        ListId = planningSnapshot.ID;
        ListName = planningSnapshot.Name;
        SkipIfEnough = planningSnapshot.SkipIfEnough;
        SkipFinalIfEnough = planningSnapshot.SkipFinalIfEnough;
        RetainerRestock = planningSnapshot.RetainerRestock;
        InventoryOnly = inventoryOnly;
        PurchasePolicy = ResolvedVendorPurchasePolicy.Resolve(GatherBuddy.Config.AutomaticVendorPurchases, planningSnapshot.VendorPurchases);
        MobHunting = inventoryOnly ? new() : MobHuntSettings.Resolve(planningSnapshot.VendorPurchases.Mode,
            capturedMobHunting ?? GatherBuddy.Config.MobHunting, planningSnapshot.CustomMobHunting);
        MarketboardPurchases = ResolveMarketboardSettings(planningSnapshot, capturedGlobalMarketboard).Clone();
        MaterialAcquisitionMethods = new Dictionary<uint, MaterialAcquisitionMethod>(
            planningSnapshot.MaterialAcquisitionMethods ?? []);
        ApplyResolvedPlan(resolvedPlan);
    }

    internal static MarketboardPurchaseSettings ResolveMarketboardSettings(CraftingListDefinition list,
        MarketboardPurchaseSettings? capturedGlobal = null)
        => list.VendorPurchases.Mode switch
        {
            VendorPurchaseOverrideMode.Disabled => new(),
            VendorPurchaseOverrideMode.Custom when list.CustomMarketboardPurchases is { } custom => custom,
            _ => capturedGlobal ?? GatherBuddy.Config.AutomaticMarketboardPurchases,
        };

    public static CraftingExecutionPlan Create(CraftingListDefinition list, bool inventoryOnly = false)
        => Create(list, inventoryOnly, null, null, null);

    internal static CraftingExecutionPlan CreateForFolder(CraftingListDefinition list, CraftingFolderInventory inventory,
        MarketboardPurchaseSettings? capturedGlobalMarketboard, MobHuntSettings? capturedMobHunting)
        => Create(list, false, inventory, capturedGlobalMarketboard, capturedMobHunting);

    private static CraftingExecutionPlan Create(CraftingListDefinition list, bool inventoryOnly, CraftingFolderInventory? folderInventory,
        MarketboardPurchaseSettings? capturedGlobalMarketboard, MobHuntSettings? capturedMobHunting)
    {
        var planningSnapshot = list.CreateRetainerPlanningSnapshot();
        var useRetainerCraftableAvailability = planningSnapshot.SkipIfEnough
            && planningSnapshot.RetainerRestock
            && (folderInventory != null || AllaganTools.Enabled);
        var resolvedPlan = BuildPlan(planningSnapshot, useRetainerCraftableAvailability && folderInventory == null, folderInventory);
        return new CraftingExecutionPlan(planningSnapshot, useRetainerCraftableAvailability, inventoryOnly, resolvedPlan, folderInventory,
            capturedGlobalMarketboard, capturedMobHunting);
    }

    private static CraftingListPlan BuildPlan(CraftingListDefinition snapshot, bool useRetainers, CraftingFolderInventory? folderInventory)
        => CraftingListPlanner.Build(snapshot, new CraftingListPlannerOptions(useRetainers) { FolderInventory = folderInventory });

    public bool MatchesList(int listId)
        => ListId == listId;


    public void RefreshForRetainerWithdrawal()
    {
        if (!_useRetainerCraftableAvailability && FolderInventory == null)
        {
            return;
        }

        ApplyResolvedPlan(BuildPlan(_planningSnapshot, _useRetainerCraftableAvailability, FolderInventory));
    }

    public void RefreshFromCurrentInventory()
    {
        // A fresh expansion after reservation would treat this list's own credited stock as missing.
        if (!_finalInventoryCredited)
            ApplyResolvedPlan(BuildPlan(_planningSnapshot, false, FolderInventory));
    }

    internal bool TryRefreshForAcquisition()
    {
        if (_finalInventoryCredited) return true;
        if (FolderInventory != null && !CraftingQueueProcessor.IsCraftPlanningInventoryReady()) return false;
        RefreshFromCurrentInventory();
        if (FolderInventory is not { } folder || ResolvedPlan.InventoryCoveredFinalOutputs.Count == 0) return true;

        var credits = ResolvedPlan.InventoryCoveredFinalOutputs;
        foreach (var (itemId, count) in credits)
            if (checked(count.NQ + count.HQ) > PendingDeliverables.GetValueOrDefault(itemId))
                throw new InvalidOperationException($"Inventory credit exceeds the requested output for item {itemId}.");
        if (!CraftingQueueProcessor.TryCaptureCraftInventory(credits.Keys, out var owned)
            || !folder.TryReserveExisting(credits, owned)) return false;

        foreach (var (itemId, count) in credits)
        {
            var remaining = PendingDeliverables[itemId] - count.NQ - count.HQ;
            if (remaining == 0) PendingDeliverables.Remove(itemId);
            else PendingDeliverables[itemId] = remaining;
        }
        _finalInventoryCredited = true;
        GatherBuddy.Log.Information($"[Vulcan] {CraftingGatherBridge.FolderHeader}: reserved inventory for {credits.Count} requested output type(s).");
        return true;
    }

    public Dictionary<uint, IngredientQualityDemand> BuildQualityTargetsForItems(IReadOnlyDictionary<uint, int> requestedItems)
    {
        var targets = new Dictionary<uint, IngredientQualityDemand>(requestedItems.Count);
        foreach (var itemId in requestedItems.Keys)
        {
            targets.Add(itemId, IngredientDemands.GetValueOrDefault(itemId));
        }

        foreach (var (itemId, totalNeeded) in requestedItems)
        {
            var target = targets[itemId];
            if (target.Total < totalNeeded)
            {
                targets[itemId] = target.Add(IngredientQualityDemand.FromPreferHQ(totalNeeded - target.Total));
                continue;
            }

            if (target.Total > totalNeeded)
            {
                targets[itemId] = target.ConsumeUnknownQuality(target.Total - totalNeeded, out _);
            }
        }

        return targets;
    }

    [MemberNotNull(nameof(ResolvedPlan))]
    private void ApplyResolvedPlan(CraftingListPlan resolvedPlan)
    {
        Version++;
        ResolvedPlan = resolvedPlan;
        Materials = [with(resolvedPlan.Materials)];
        Precrafts = [with(resolvedPlan.Precrafts)];
        RetainerConsumedCraftables = [with(resolvedPlan.RetainerConsumedCraftables)];
        IngredientDemands = [with(resolvedPlan.IngredientDemands)];
        OriginalRecipes = resolvedPlan.OriginalRecipes.ConvertAll(item => new CraftingListItem(item.RecipeId, item.Quantity)
        {
            IsOriginalRecipe = true,
        });
        Queue = CraftingListQueueBuilder.CreateExpandedQueue(_planningSnapshot, resolvedPlan);
    }
}
