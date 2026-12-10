using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;

namespace GatherBuddy.Crafting;

public partial class CraftingQueueProcessor
{
    private readonly JobSwitchGuard _jobSwitchGuard = new();
    private readonly Stopwatch _runClock = Stopwatch.StartNew();
    private bool _readinessSelected;
    private uint _resultItemId;
    private bool _resultCollectable;
    private int _resultOutputQuantity;
    private int _resultBefore;
    private AcquisitionInventory _resultBeforeByQuality;
    private int _resultRequested;
    private int _resultReported;
    private bool _resultCancelled;
    private TimeSpan _resultDeadline;

    internal long MaterialResultRevision { get; private set; }

    internal bool HasUnsettledMaterialConsumption
        => _currentState is QueueState.Crafting or QueueState.WaitingForCraftResult
            || _currentState == QueueState.WaitingForPlayerInventory
                && _inventoryContinuation is QueueState.Crafting or QueueState.WaitingForCraftResult;

    internal Dictionary<uint, IngredientQualityDemand> CaptureRemainingMaterialDisplayDemands()
        => BuildRemainingRequirements();

    internal Dictionary<uint, int> CaptureRemainingPrecraftDisplayCounts()
        => CapturePendingCrafts().Where(craft => craft.IsPrecraft && !craft.Skipped)
            .GroupBy(craft => craft.OutputItemId)
            .ToDictionary(group => group.Key, group => group.Sum(craft => craft.OutputQuantity));

    private List<PendingCraft> CapturePendingCrafts()
    {
        var pending = new List<PendingCraft>();
        foreach (var item in QueueItems.Skip(_currentQueueIndex))
        {
            var recipe = RecipeManager.GetRecipe(item.RecipeId)
                ?? throw new InvalidOperationException($"Recipe {item.RecipeId} is unavailable; queue retained.");
            var context = CraftingContextResolver.ResolveExecutionContext(item, recipe, _listConsumables);
            pending.Add(new(item.RecipeId, recipe.ItemResult.RowId, recipe.AmountResult,
                context.QualityPolicy.IngredientDemands, item.Options.Skipping, !item.IsOriginalRecipe));
        }
        return pending;
    }

    private Dictionary<uint, IngredientQualityDemand> BuildRemainingRequirements()
        => CraftReadiness.ExternalRequirements(CapturePendingCrafts());

    internal static unsafe bool TryCaptureCraftInventory(IEnumerable<uint> items, out Dictionary<uint, AcquisitionInventory> inventory)
    {
        inventory = new();
        if (GetPlayerInventoryAvailability() != PlayerInventoryAvailability.Ready) return false;
        var manager = InventoryManager.Instance();
        if (manager == null) return false;
        inventory = items.Distinct().ToDictionary(id => id, id => new AcquisitionInventory(
            checked((int)manager->GetInventoryItemCount(id, false, false, false)),
            checked((int)manager->GetInventoryItemCount(id, true, false, false))));
        return true;
    }

    private bool TryCaptureUsableInventory(IEnumerable<uint> items, out Dictionary<uint, AcquisitionInventory> inventory)
    {
        if (!TryCaptureCraftInventory(items, out inventory)) return false;
        if (_executionPlan?.FolderInventory is { } folder)
        {
            foreach (var id in inventory.Keys.ToArray())
                inventory[id] = folder.Available(id, inventory[id]);
        }
        return true;
    }

    internal static FolderInventoryCheck ValidateFolderInventory(CraftingFolderInventory folder, out string reason)
    {
        reason = "Waiting for inventory to verify reserved folder deliverables.";
        if (!IsCraftPlanningInventoryReady() || !TryCaptureCraftInventory(folder.ItemIds, out var inventory))
            return FolderInventoryCheck.Unreadable;
        foreach (var id in folder.ItemIds)
        {
            var result = folder.CheckItem(id, inventory.TryGetValue(id, out var owned) ? owned : null, out var missing);
            if (result == FolderInventoryCheck.Verified) continue;
            if (result == FolderInventoryCheck.Missing)
                reason = $"Reserved deliverable {FolderItemName(id)} is missing. Restore {missing.NQ} NQ"
                    + $" and {missing.HQ} HQ to inventory before continuing.";
            return result;
        }
        foreach (var id in folder.Collectables.Keys)
        {
            var result = folder.CheckCollectables(id, TryCaptureCraftOutputCount(id, true, out var owned) ? owned : null, out var missing);
            if (result == FolderInventoryCheck.Verified) continue;
            if (result == FolderInventoryCheck.Missing)
                reason = $"Reserved deliverable {FolderItemName(id)} is missing. Restore {missing} collectable(s) before continuing.";
            return result;
        }
        reason = string.Empty;
        return FolderInventoryCheck.Verified;
    }

    private static string FolderItemName(uint id)
        => Dalamud.GameData.GetExcelSheet<Item>()?.TryGetRow(id, out var item) == true
            ? item.Name.ExtractText() : $"item {id}";

    private bool CheckFolderDeliverables()
    {
        if (_executionPlan?.FolderInventory is not { } folder) return true;
        var result = ValidateFolderInventory(folder, out var reason);
        if (result == FolderInventoryCheck.Unreadable)
            WaitForInventory(QueueState.WaitingForJobSwitch);
        else if (result == FolderInventoryCheck.Missing)
            Pause(reason);
        return result == FolderInventoryCheck.Verified;
    }

    internal static unsafe bool TryCaptureCraftOutputCount(uint itemId, bool collectable, out int count)
    {
        count = 0;
        if (!collectable)
        {
            // Preserve existing ordinary-output and ingredient NQ/HQ accounting.
            if (!TryCaptureCraftInventory(new[] { itemId }, out var inventory)) return false;
            count = checked(inventory[itemId].NQ + inventory[itemId].HQ);
            return true;
        }
        if (itemId == 0 || GetPlayerInventoryAvailability() != PlayerInventoryAvailability.Ready) return false;
        var manager = InventoryManager.Instance();
        if (manager == null) return false;
        var counter = new CollectableCraftOutputCounter(itemId);
        foreach (var type in new[] { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 })
        {
            var container = manager->GetInventoryContainer(type);
            // Unavailable/unsupported bags are not an observed zero or a partial snapshot.
            if (container == null || !container->IsLoaded || container->Size <= 0 || container->Size > 140) return false;
            for (var i = 0; i < container->Size; ++i)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null) return false;
                counter.Add(slot->GetBaseItemId(), slot->Quantity, slot->IsCollectable());
            }
        }
        count = counter.Count;
        return true;
    }

    private bool SelectReadyCraft()
    {
        if (DeferForInventory(QueueState.WaitingForJobSwitch)) return false;
        if (!CheckFolderDeliverables()) return false;
        if (_currentQueueIndex >= QueueItems.Count) return true;
        try
        {
            // Explicit user exclusions are not missing-material skips.
            while (_currentQueueIndex < QueueItems.Count && QueueItems[_currentQueueIndex].Options.Skipping)
                _currentQueueIndex++;
            if (_currentQueueIndex >= QueueItems.Count) return true;
            var pending = CapturePendingCrafts();
            if (!TryCaptureUsableInventory(pending.SelectMany(c => c.Ingredients.Keys), out var inventory))
            {
                WaitForInventory(QueueState.WaitingForJobSwitch);
                return false;
            }
            var selected = CraftReadiness.Select(pending, inventory, _missingIngredientFailures.Keys.ToHashSet());
            if (selected < 0)
            {
                AcquisitionShortages = CraftReadiness.ExternalRequirements(pending).Select(p =>
                {
                    var owned = inventory.GetValueOrDefault(p.Key);
                    var missing = p.Value.ConsumeSplit(owned.NQ, owned.HQ, out _, out _);
                    var sheet = Dalamud.GameData.GetExcelSheet<Item>();
                    var name = sheet != null && sheet.TryGetRow(p.Key, out var row) ? row.Name.ExtractText() : $"Item {p.Key}";
                    return (missing, text: $"{missing.Total} × {name} (required HQ={missing.RequiredHQ}, required NQ={missing.RequiredNQ})");
                }).Where(p => p.missing.Total > 0).Select(p => p.text).ToArray();
                var recovery = _executionPlan?.InventoryOnly == true
                    ? "Restock manually, then recheck; this queue never gathers or purchases materials."
                    : "Recheck materials or Retry acquisition; no automatic vendor retry.";
                BlockAcquisition($"No ready recipes. {QueueItems.Count - _currentQueueIndex} queue entries retained. "
                    + (_missingIngredientFailures.Count > 0 ? "Ingredient assignment failed; recheck after correcting materials/settings. " : string.Empty)
                    + recovery);
                return false;
            }
            if (selected > 0)
            {
                var next = QueueItems[_currentQueueIndex + selected];
                QueueItems.RemoveAt(_currentQueueIndex + selected);
                QueueItems.Insert(_currentQueueIndex, next);
                EstimateQueueRevision++;
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Deferred {selected} blocked queue entries; selected ready recipe {next.RecipeId}");
            }
            _readinessSelected = true;
            AcquisitionStatus = $"Crafting ready work; {QueueItems.Count - _currentQueueIndex} entries remain.";
            return true;
        }
        catch (Exception ex)
        {
            BlockAcquisition($"Readiness check failed: {ex.Message}", QueueState.AcquisitionFailed);
            return false;
        }
    }

    private bool RevalidateCurrentCraft(CraftingListItem item, Recipe recipe)
    {
        if (DeferForInventory(QueueState.WaitingForJobSwitch)) return false;
        if (!CheckFolderDeliverables()) return false;
        try
        {
            if (Dalamud.Objects.LocalPlayer?.ClassJob.RowId != recipe.CraftType.RowId + 8)
            {
                _currentState = QueueState.WaitingForJobSwitch;
                _readinessSelected = false;
                StateChanged?.Invoke(_currentState);
                return false;
            }
            var policy = CraftingContextResolver.ResolveExecutionContext(item, recipe, _listConsumables).QualityPolicy;
            if (!TryCaptureUsableInventory(policy.IngredientDemands.Keys, out var inventory))
            {
                WaitForInventory(QueueState.WaitingForJobSwitch);
                return false;
            }
            if (CraftReadiness.Missing(new(item.RecipeId, recipe.ItemResult.RowId, recipe.AmountResult,
                    policy.IngredientDemands), inventory).Count == 0) return true;
            _readinessSelected = false;
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
        catch (Exception ex) { BlockAcquisition($"Inventory revalidation failed: {ex.Message}", QueueState.AcquisitionFailed); }
        return false;
    }

    private bool BeginResultTracking(Recipe recipe, int requested)
    {
        var id = recipe.ItemResult.RowId;
        var collectable = recipe.ItemResult.Value.AlwaysCollectable;
        int owned;
        if (_executionPlan?.FolderInventory != null && !collectable)
        {
            if (!TryCaptureCraftInventory([id], out var inventory)) return false;
            _resultBeforeByQuality = inventory[id];
            owned = checked(_resultBeforeByQuality.NQ + _resultBeforeByQuality.HQ);
        }
        else if (!TryCaptureCraftOutputCount(id, collectable, out owned)) return false;
        _resultItemId = id;
        _resultCollectable = collectable;
        _resultOutputQuantity = recipe.AmountResult;
        _resultBefore = owned;
        _resultRequested = requested;
        _resultReported = 0;
        _resultCancelled = false;
        return true;
    }

    internal bool CaptureFolderSubmission(uint recipeId)
        => _executionPlan?.FolderInventory != null && !_paused && _currentState == QueueState.Crafting
            && CurrentRecipeItem?.RecipeId == recipeId && RecipeManager.GetRecipe(recipeId) is { } recipe
            && BeginResultTracking(recipe, _resultRequested);

    private void UpdateCraftResult()
    {
        int confirmed;
        int observedOutputCount;
        AcquisitionInventory afterByQuality = default;
        try
        {
            if (_executionPlan?.FolderInventory != null && !_resultCollectable)
            {
                if (!TryCaptureCraftInventory([_resultItemId], out var inventory))
                {
                    WaitForInventory(QueueState.WaitingForCraftResult);
                    return;
                }
                afterByQuality = inventory[_resultItemId];
                observedOutputCount = checked(afterByQuality.NQ + afterByQuality.HQ);
            }
            else if (!TryCaptureCraftOutputCount(_resultItemId, _resultCollectable, out observedOutputCount))
            {
                WaitForInventory(QueueState.WaitingForCraftResult);
                return;
            }
            confirmed = CraftReadiness.ConfirmedCrafts(_resultBefore, observedOutputCount,
                _resultOutputQuantity, _resultRequested);
        }
        catch (Exception ex)
        {
            BlockAcquisition($"Craft output reconciliation failed: {ex.Message}", QueueState.AcquisitionFailed);
            return;
        }
        var attempted = CraftReadiness.AttemptedCrafts(_lastCraftWasQuickSynth, _resultRequested, _resultReported, _arQuickSynthStop);
        if (confirmed < attempted && _runClock.Elapsed < _resultDeadline) return;
        CraftTimings.Record(_craftTimingAttempt,
            confirmed == 1 && _timingStartMatched && !_resultCancelled && !_lastCraftWasQuickSynth);
        _craftTimingAttempt = null;
        var entry = CurrentRecipeItem;
        var recipeId = entry?.RecipeId ?? 0;
        var previousIndex = _currentQueueIndex;
        _currentQueueIndex += confirmed;
        // Publish even on failed or partial results: ingredients may have been spent.
        MaterialResultRevision++;
        var progress = Progress;
        GatherBuddy.Log.Debug($"[Vulcan Crafting][{_executionPlan?.AcquisitionRunId}][Result] recipe={recipeId}; outputItem={_resultItemId}; before={_resultBefore}; after={observedOutputCount}; yield={_resultOutputQuantity}; requested={_resultRequested}; attempted={attempted}; confirmed={confirmed}; cancelled={_resultCancelled}; index={previousIndex}->{_currentQueueIndex}; confirmedTotal={progress.ConfirmedCrafts}; explicitlySkipped={progress.ExplicitSkips}; remaining={progress.RemainingCrafts}; collectable={_resultCollectable}");
        _readinessSelected = false;
        _jobSwitchGuard.Reset();
        if (confirmed > 0) _missingIngredientFailures.Clear();
        var intentionalArStop = _arQuickSynthStop && _lastCraftWasQuickSynth && confirmed == attempted;
        _arQuickSynthStop = false;
        if (confirmed > 0 && entry?.IsOriginalRecipe == true && _executionPlan is { FolderInventory: { } folder } plan)
        {
            var confirmedOutput = checked(confirmed * _resultOutputQuantity);
            var quantity = Math.Min(plan.PendingDeliverables.GetValueOrDefault(_resultItemId), confirmedOutput);
            if (quantity > 0)
            {
                if (_resultCollectable) folder.ReserveCollectables(_resultItemId, quantity);
                else if (!folder.TryReserve(_resultItemId, quantity, confirmedOutput, _resultBeforeByQuality, afterByQuality))
                {
                    BlockAcquisition($"Could not verify NQ/HQ output of {FolderItemName(_resultItemId)}. Folder stopped at this list.", QueueState.AcquisitionFailed);
                    return;
                }
                var remaining = plan.PendingDeliverables[_resultItemId] - quantity;
                if (remaining == 0) plan.PendingDeliverables.Remove(_resultItemId);
                else plan.PendingDeliverables[_resultItemId] = remaining;
            }
        }
        if (confirmed < attempted || _resultCancelled && !intentionalArStop)
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
            Pause($"Confirmed {confirmed}/{attempted} attempted crafts from inventory results. Unconfirmed work retained; inspect failed/cancelled synthesis before resuming.");
            return;
        }
        if (_currentQueueIndex >= QueueItems.Count) CompleteQueue();
        else
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
    }
}
