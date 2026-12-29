using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

public class CraftingListDefinition
{
    public int ID { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public int Order { get; set; } = -1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<CraftingListItem> Recipes { get; set; } = [];
    public List<uint> ExpandedList { get; set; } = [];
    public CraftingListConsumableSettings Consumables { get; set; } = new();
    public Dictionary<uint, ListItemOptions> PrecraftOptions { get; set; } = [];
    public Dictionary<uint, RecipeCraftSettings> PrecraftCraftSettings { get; set; } = [];
    public string? DefaultPrecraftMacroId { get; set; }
    public string? DefaultFinalMacroId { get; set; }
    public SolverOverrideMode DefaultPrecraftSolverOverride { get; set; } = SolverOverrideMode.Default;
    public SolverOverrideMode DefaultFinalSolverOverride { get; set; } = SolverOverrideMode.Default;

    public Dictionary<uint, uint> PrecraftRecipeOverrides { get; set; } = [];
    public bool SkipIfEnough { get; set; } = false;
    public bool SkipFinalIfEnough { get; set; } = false;
    internal const int MaxRepeatCount = 999;
    private int _repeatCount = 1;
    public int RepeatCount
    {
        get => _repeatCount;
        set => _repeatCount = System.Math.Clamp(value, 1, MaxRepeatCount);
    }
    public bool QuickSynthAll { get; set; } = false;
    public bool QuickSynthAllPreferNQ { get; set; } = false;
    public bool QuickSynthAllPrecraftsOnly { get; set; } = false;
    public bool UseAllHQ { get; set; } = false;
    public bool Materia { get; set; } = false;
    public bool Repair { get; set; } = false;
    public int RepairPercent { get; set; } = 50;
    public bool RetainerRestock { get; set; } = false;
    public VendorPurchaseListSettings VendorPurchases { get; set; } = new();
    public Marketboard.MarketboardPurchaseSettings? CustomMarketboardPurchases { get; set; }
    public MobHuntSettings? CustomMobHunting { get; set; }
    public Dictionary<uint, MaterialAcquisitionMethod> MaterialAcquisitionMethods { get; set; } = [];
    public bool Ephemeral { get; set; } = false;

    public bool ShouldApplyQuickSynthAllOverrides(bool isOriginalRecipe)
        => QuickSynthAll && (!QuickSynthAllPrecraftsOnly || !isOriginalRecipe);

    public bool ShouldForceQuickSynth(Recipe recipe, bool isOriginalRecipe)
        => ShouldApplyQuickSynthAllOverrides(isOriginalRecipe) && recipe.CanQuickSynth;

    public bool ShouldForcePreferNQ(bool isOriginalRecipe)
        => QuickSynthAllPreferNQ && ShouldApplyQuickSynthAllOverrides(isOriginalRecipe);

    public CraftingQualityOverrideMode GetQualityOverrideMode(Recipe recipe, bool isOriginalRecipe)
    {
        if (!ShouldApplyQuickSynthAllOverrides(isOriginalRecipe))
        {
            return CraftingQualityOverrideMode.None;
        }

        if (recipe.CanQuickSynth)
        {
            return QuickSynthAllPreferNQ
                ? CraftingQualityOverrideMode.RequireNQOnly
                : CraftingQualityOverrideMode.PreferNQWithHQFallback;
        }

        return QuickSynthAllPreferNQ
            ? CraftingQualityOverrideMode.RequireNQOnly
            : CraftingQualityOverrideMode.None;
    }

    public CraftingListPlan CreatePlan(bool useRetainerCraftableAvailability = false)
        => CraftingListPlanner.Build(this, new CraftingListPlannerOptions(useRetainerCraftableAvailability));

    public void BuildExpandedList()
    {
        var plan = CreatePlan();
        ExpandedList.Clear();
        foreach (var recipe in plan.OriginalRecipes)
        {
            for (var i = 0; i < recipe.Quantity; i++)
            {
                ExpandedList.Add(recipe.RecipeId);
            }
        }
    }

    public CraftingListDefinition CreateRetainerPlanningSnapshot()
    {
        var snapshot = new CraftingListDefinition
        {
            ID = ID,
            Name = Name,
            Description = Description,
            FolderPath = FolderPath,
            Order = Order,
            CreatedAt = CreatedAt,
            Consumables = Consumables.Clone(),
            DefaultPrecraftMacroId = DefaultPrecraftMacroId,
            DefaultFinalMacroId = DefaultFinalMacroId,
            DefaultPrecraftSolverOverride = DefaultPrecraftSolverOverride,
            DefaultFinalSolverOverride = DefaultFinalSolverOverride,
            SkipIfEnough = SkipIfEnough,
            SkipFinalIfEnough = SkipFinalIfEnough,
            RepeatCount = RepeatCount,
            QuickSynthAll = QuickSynthAll,
            QuickSynthAllPreferNQ = QuickSynthAllPreferNQ,
            QuickSynthAllPrecraftsOnly = QuickSynthAllPrecraftsOnly,
            UseAllHQ = UseAllHQ,
            Materia = Materia,
            Repair = Repair,
            RepairPercent = RepairPercent,
            RetainerRestock = RetainerRestock,
            VendorPurchases = VendorPurchases?.Clone() ?? new(),
            CustomMarketboardPurchases = CustomMarketboardPurchases?.Clone(),
            CustomMobHunting = CustomMobHunting?.Snapshot(),
            MaterialAcquisitionMethods = MaterialAcquisitionMethods == null
                ? []
                : MaterialAcquisitionMethods.ToDictionary(pair => pair.Key, pair => pair.Value),
            Ephemeral = Ephemeral,
        };

        foreach (var recipe in Recipes)
        {
            snapshot.Recipes.Add(new CraftingListItem(recipe.RecipeId, recipe.Quantity)
            {
                Options = new ListItemOptions
                {
                    Skipping = recipe.Options.Skipping,
                    NQOnly = recipe.Options.NQOnly,
                },
                IngredientPreferences = [with(recipe.IngredientPreferences)],
                ConsumableOverrides = recipe.ConsumableOverrides.Clone(),
                IsOriginalRecipe = recipe.IsOriginalRecipe,
                CraftSettings = recipe.CraftSettings?.Clone(),
            });
        }

        foreach (var (recipeId, options) in PrecraftOptions)
        {
            snapshot.PrecraftOptions[recipeId] = new ListItemOptions
            {
                Skipping = options.Skipping,
                NQOnly = options.NQOnly,
            };
        }

        foreach (var (recipeId, settings) in PrecraftCraftSettings)
        {
            snapshot.PrecraftCraftSettings[recipeId] = settings.Clone();
        }

        foreach (var (itemId, recipeId) in PrecraftRecipeOverrides)
        {
            snapshot.PrecraftRecipeOverrides[itemId] = recipeId;
        }

        return snapshot;
    }

    public Dictionary<uint, int> ListMaterials() => [with(CreatePlan().Materials)];

    /// <summary>
    /// Planning snapshot covering every repeat as one batch: each recipe quantity times <see cref="RepeatCount"/>, repeat 1.
    /// Planning the batch counts existing stock and precrafts once and rounds recipe yields across all runs, which is what
    /// gather-only actions need (the sequential Gather &amp; craft run still plans each run separately).
    /// </summary>
    public CraftingListDefinition CreateRepeatedPlanningSnapshot()
    {
        var snapshot = CreateRetainerPlanningSnapshot();
        var repeat   = RepeatCount;
        snapshot.RepeatCount = 1;
        if (repeat > 1)
            foreach (var recipe in snapshot.Recipes)
                recipe.Quantity = CraftingListRepeat.Total(recipe.Quantity, repeat);
        return snapshot;
    }

    public Dictionary<uint, int> ListPrecrafts()
        => [with(CreatePlan().Precrafts)];

    public void AddRecipe(uint recipeId, int quantity)
    {
        var existing = Recipes.Find(r => r.RecipeId == recipeId);
        if (existing != null)
        {
            existing.Quantity += quantity;
        }
        else
        {
            Recipes.Add(new CraftingListItem(recipeId, quantity));
        }
    }

    public void RemoveRecipe(uint recipeId)
    {
        Recipes.RemoveAll(r => r.RecipeId == recipeId);
    }

    public void UpdateRecipeQuantity(uint recipeId, int quantity)
    {
        var existing = Recipes.Find(r => r.RecipeId == recipeId);
        if (existing != null)
        {
            existing.Quantity = quantity;
        }
    }

    public ListItemOptions GetRecipeOptions(uint recipeId, bool isOriginalRecipe)
    {
        if (isOriginalRecipe)
        {
            var mainItem = Recipes.Find(r => r.RecipeId == recipeId);
            if (mainItem != null)
            {
                return mainItem.Options;
            }
        }

        if (!PrecraftOptions.TryGetValue(recipeId, out var options))
        {
            PrecraftOptions[recipeId] = options = new ListItemOptions();
        }

        return options;
    }

    public void SetRecipeQuickSynth(uint recipeId, bool useQuickSynth, bool isOriginalRecipe)
    {
        GetRecipeOptions(recipeId, isOriginalRecipe).NQOnly = useQuickSynth;
    }

    public void SetPrecraftCraftSettings(uint recipeId, RecipeCraftSettings? settings)
    {
        if (settings == null || !settings.HasAnySettings())
        {
            PrecraftCraftSettings.Remove(recipeId);
        }
        else
        {
            PrecraftCraftSettings[recipeId] = settings;
        }
    }

    public void Clear()
    {
        Recipes.Clear();
        ExpandedList.Clear();
        PrecraftOptions.Clear();
        PrecraftCraftSettings.Clear();
    }
}
