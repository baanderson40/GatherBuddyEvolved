using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace GatherBuddy.Crafting;

internal unsafe class RetainerTaskExecutor
{
    private enum Phase
    {
        InteractBell,
        WaitOccupied,
        WaitRetainerList,
        SelectRetainer,
        WaitRetainerMenu,
        SelectEntrustWithdraw,
        WaitInventory,
        WithdrawNextItem,
        FindItemSlot,
        DispatchRetrieveCommand,
        WaitNumericInput,
        InputNumericValue,
        WaitWithdrawComplete,
        CloseRetainerInventory,
        WaitInventoryClosed,
        SelectQuit,
        WaitQuit,
        CloseRetainerList,
        WaitListClosed,
        Complete,
        Aborted
    }

    private record struct RetainerEntry(uint SortedIndex, ulong RetainerId);

    private record struct WithdrawTarget(uint ItemId, int AmountHQ, int AmountNQ)
    {
        public int RemainingHQ = AmountHQ;
        public int RemainingNQ = AmountNQ;
        public int Total => RemainingHQ + RemainingNQ;
    }

    private Phase _phase = Phase.InteractBell;
    private DateTime _nextRetry = DateTime.MinValue;

    private readonly List<RetainerEntry> _retainersToVisit = [];
    private int _retainerVisitIndex = 0;

    private List<WithdrawTarget> _currentRetainerItems = [];
    private int _currentItemIndex = 0;
    private bool _lookingForHQ = false;
    private int _foundSlotQty = 0;
    private InventoryType _foundSlotInventory = InventoryType.Invalid;
    private uint _foundSlotIndex = uint.MaxValue;
    private bool _foundSlotRequiresQuantityInput = false;

    private int _addonRetryCount = 0;
    private const int MaxAddonRetries = 40;
    private readonly Dictionary<uint, int> _materials;
    private readonly Dictionary<uint, IngredientQualityDemand> _qualityTargets;
    private readonly HashSet<uint> _precraftItemIds;
    private readonly CraftingFolderInventory? _folderInventory;
    private bool _withdrawalPlanBuilt;

    // Pending withdrawal confirmation (plan section 9 item 1): the target is reduced only by the bag gain observed
    // after the command is sent.
    private bool _pending;
    private uint _pendingItemId;
    private bool _pendingHQ;
    private int _pendingAmount;
    private int _pendingBagBefore;
    private DateTime _pendingSince;
    private bool _unmetTallied;
    private static readonly TimeSpan WithdrawalConfirmTimeout = TimeSpan.FromSeconds(3);

    // Amount planned but not withdrawn, summed over the retainers visited so far. Zero when everything arrived.
    public int UnmetTotal { get; private set; }

    // Items confirmed in the bags by this executor.
    public int WithdrawnTotal { get; private set; }

    // (retainer, item) pairs where a planned pull came up short. A replan skips these so it tries other retainers.
    public HashSet<(ulong RetainerId, uint ItemId, bool Hq)> ShortStock { get; } = [];
    private readonly IReadOnlySet<(ulong RetainerId, uint ItemId, bool Hq)> _excludedStock;

    // Demand the plan could not allocate to any retainer (no stock, excluded stock or unscanned retainers).
    public int UnallocatedTotal { get; private set; }

    public bool IsComplete => _phase == Phase.Complete;
    public bool IsAborted  => _phase == Phase.Aborted;
    public bool NeedsBellInteraction => _phase == Phase.InteractBell;
    public bool HasWithdrawalTargets => _retainersToVisit.Count > 0;
    public string? PlanningFailure { get; private set; }

    public RetainerTaskExecutor(
        Dictionary<uint, int> materials,
        Dictionary<uint, IngredientQualityDemand> qualityTargets,
        HashSet<uint>? precraftItemIds = null,
        CraftingFolderInventory? folderInventory = null,
        IReadOnlySet<(ulong RetainerId, uint ItemId, bool Hq)>? excludedStock = null)
    {
        _excludedStock = excludedStock ?? new HashSet<(ulong, uint, bool)>();
        _materials = materials;
        _qualityTargets = qualityTargets;
        _precraftItemIds = precraftItemIds ?? [];
        _folderInventory = folderInventory;
    }

    private bool BuildWithdrawalPlan()
    {
        PlanningFailure = null;
        UnallocatedTotal = 0;
        _retainersToVisit.Clear();
        var perRetainerPlan = new Dictionary<ulong, Dictionary<uint, (int NeedHQ, int NeedNQ)>>();
        var sequential = _folderInventory != null;
        HashSet<ulong> retainerIds;
        var retainerMgr = RetainerManager.Instance();
        var source = RetainerItemQuery.ResolveSource();
        if (source is not { IsReady: true })
        {
            PlanningFailure = "Retainer stock is not available yet. Open a retainer at a summoning bell so Vulcan can count its items, then resume.";
            return false;
        }

        if (sequential)
        {
            if (retainerMgr == null || !retainerMgr->IsReady
                || !CraftingQueueProcessor.IsCraftPlanningInventoryReady())
            {
                PlanningFailure = "Player or retainer inventory data did not become ready. Resume to retry restock.";
                return false;
            }
            retainerIds = GetRetainerIdsFromManager();
            if (retainerIds.Count != retainerMgr->GetRetainerCount())
            {
                PlanningFailure = "The retainer list is incomplete. Resume to retry restock.";
                return false;
            }
        }
        else
        {
            retainerIds = source.GetOwnedRetainerIds().Where(id => id != 0).ToHashSet();
            if (retainerIds.Count == 0)
                retainerIds = GetRetainerIdsFromManager();
            if (retainerIds.Count == 0)
            {
                GatherBuddy.Log.Debug("[RetainerTaskExecutor] No retainer ids available to build withdrawal plan yet");
                return false;
            }
        }

        foreach (var (itemId, totalNeeded) in _materials)
        {
            var demand = _qualityTargets.TryGetValue(itemId, out var qualityDemand)
                ? qualityDemand
                : IngredientQualityDemand.FromPreferHQ(totalNeeded);

            IngredientQualityDemand remainingDemand;
            if (_precraftItemIds.Contains(itemId))
            {
                GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Precraft item {itemId}: pulling exact retainer amount {demand.Total} (inventory already accounted for in plan)");
                remainingDemand = demand;
            }
            else
            {
                int inBagHQ = 0, inBagNQ = 0;
                var inventoryMgr = InventoryManager.Instance();
                if (inventoryMgr != null)
                {
                    inBagHQ = (int)inventoryMgr->GetInventoryItemCount(itemId, true, false, false);
                    inBagNQ = (int)inventoryMgr->GetInventoryItemCount(itemId, false, false, false);
                }
                var owned = new AcquisitionInventory(inBagNQ, inBagHQ);
                var available = _folderInventory?.Available(itemId, owned) ?? owned;
                remainingDemand = demand.ConsumeSplit(available.NQ, available.HQ, out _, out _);
            }

            if (remainingDemand.Total <= 0)
            {
                continue;
            }

            var allocation = RetainerStockMath.Allocate(remainingDemand, ReadRetainerStock(source, itemId, retainerIds, _excludedStock), sequential);
            if (allocation.Inconsistent)
            {
                PlanningFailure = $"Retainer quality counts for item {itemId} are inconsistent. Resume to retry restock.";
                return false;
            }

            // Known stock is pulled even when other retainers are unscanned; only a plan with nothing to pull fails.
            if (allocation.Remaining.Total > 0 && allocation.Takes.Count == 0 && HasUnscanned(source, itemId, retainerIds))
            {
                PlanningFailure = $"Some retainers have not been scanned, so stock for item {itemId} is unknown. Open each retainer once at a summoning bell, then resume.";
                return false;
            }

            foreach (var take in allocation.Takes)
            {
                if (!perRetainerPlan.ContainsKey(take.RetainerId))
                {
                    perRetainerPlan[take.RetainerId] = [];
                }

                if (perRetainerPlan[take.RetainerId].TryGetValue(itemId, out var existing))
                {
                    perRetainerPlan[take.RetainerId][itemId] = (existing.NeedHQ + take.HQ, existing.NeedNQ + take.NQ);
                }
                else
                {
                    perRetainerPlan[take.RetainerId][itemId] = (take.HQ, take.NQ);
                }
            }

            remainingDemand = allocation.Remaining;
            UnallocatedTotal += Math.Max(0, allocation.Remaining.Total);
        }

        _perRetainerPlan = perRetainerPlan;
        if (_perRetainerPlan.Count == 0)
        {
            GatherBuddy.Log.Debug("[RetainerTaskExecutor] No retainer items to withdraw, completing immediately");
            return true;
        }

        if (retainerMgr == null)
        {
            GatherBuddy.Log.Debug("[RetainerTaskExecutor] RetainerManager unavailable while mapping withdrawal plan");
            return false;
        }

        for (uint i = 0; i < retainerMgr->GetRetainerCount(); i++)
        {
            var retainer = retainerMgr->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0)
            {
                continue;
            }

            if (!_perRetainerPlan.TryGetValue(retainer->RetainerId, out var items))
            {
                continue;
            }

            if (!HasPendingWithdrawals(items))
            {
                continue;
            }

            _retainersToVisit.Add(new RetainerEntry(i, retainer->RetainerId));
        }

        GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Plan: {_retainersToVisit.Count} retainer(s) to visit");
        foreach (var r in _retainersToVisit)
        {
            var items = _perRetainerPlan[r.RetainerId];
            foreach (var (itemId, amounts) in items)
            {
                GatherBuddy.Log.Debug($"[RetainerTaskExecutor]   Retainer {r.SortedIndex} ({r.RetainerId}): item {itemId} HQ={amounts.NeedHQ} NQ={amounts.NeedNQ}");
            }
        }

        return _retainersToVisit.Count > 0;
    }

    // Per-retainer stock from the configured source. A retainer the source has not scanned reports zero here;
    // the caller checks HasUnscanned before trusting a shortfall.
    private static IEnumerable<RetainerStockEntry> ReadRetainerStock(IRetainerStockSource source, uint itemId, IEnumerable<ulong> retainerIds,
        IReadOnlySet<(ulong RetainerId, uint ItemId, bool Hq)> excluded)
    {
        var counts = source.GetCounts(itemId).ToDictionary(c => c.RetainerId);
        foreach (var retainerId in retainerIds)
        {
            yield return counts.TryGetValue(retainerId, out var c) && c.IsKnown
                ? new RetainerStockEntry(retainerId, excluded.Contains((retainerId, itemId, false)) ? 0 : c.NQ,
                    excluded.Contains((retainerId, itemId, true)) ? 0 : c.HQ)
                : new RetainerStockEntry(retainerId, 0, 0);
        }
    }

    private static bool HasUnscanned(IRetainerStockSource source, uint itemId, IEnumerable<ulong> retainerIds)
    {
        var counts = source.GetCounts(itemId).ToDictionary(c => c.RetainerId);
        return retainerIds.Any(id => !counts.TryGetValue(id, out var c) || !c.IsKnown);
    }

    private Dictionary<ulong, Dictionary<uint, (int NeedHQ, int NeedNQ)>> _perRetainerPlan = [];

    public CraftingTasks.TaskResult Tick()
    {
        if (DateTime.Now < _nextRetry)
        {
            return CraftingTasks.TaskResult.Retry;
        }

        return _phase switch
        {
            Phase.InteractBell => TickInteractBell(),
            Phase.WaitOccupied => TickWaitOccupied(),
            Phase.WaitRetainerList => TickWaitRetainerList(),
            Phase.SelectRetainer => TickSelectRetainer(),
            Phase.WaitRetainerMenu => TickWaitRetainerMenu(),
            Phase.SelectEntrustWithdraw => TickSelectEntrustWithdraw(),
            Phase.WaitInventory => TickWaitInventory(),
            Phase.WithdrawNextItem => TickWithdrawNextItem(),
            Phase.FindItemSlot => TickFindItemSlot(),
            Phase.DispatchRetrieveCommand => TickDispatchRetrieveCommand(),
            Phase.WaitNumericInput => TickWaitNumericInput(),
            Phase.InputNumericValue => TickInputNumericValue(),
            Phase.WaitWithdrawComplete => TickWaitWithdrawComplete(),
            Phase.CloseRetainerInventory => TickCloseRetainerInventory(),
            Phase.WaitInventoryClosed => TickWaitInventoryClosed(),
            Phase.SelectQuit => TickSelectQuit(),
            Phase.WaitQuit => TickWaitQuit(),
            Phase.CloseRetainerList => TickCloseRetainerList(),
            Phase.WaitListClosed => TickWaitListClosed(),
            Phase.Complete => CraftingTasks.TaskResult.Done,
            Phase.Aborted => CraftingTasks.TaskResult.Done,
            _ => CraftingTasks.TaskResult.Done
        };
    }

    private CraftingTasks.TaskResult TickInteractBell()
    {
        if (Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell])
        {
            GatherBuddy.Log.Debug("[RetainerTaskExecutor] Already at bell, waiting for retainer list");
            _phase = Phase.WaitRetainerList;
            return CraftingTasks.TaskResult.Retry;
        }

        var bell = FindNearestBell();
        if (bell == null)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] No reachable retainer bell found, aborting retainer stage");
            _phase = Phase.Aborted;
            return CraftingTasks.TaskResult.Done;
        }

        TargetSystem.Instance()->OpenObjectInteraction((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)bell.Address);
        _phase = Phase.WaitOccupied;
        _addonRetryCount = 0;
        Delay(600);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitOccupied()
    {
        if (Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell])
        {
            _phase = Phase.WaitRetainerList;
            _addonRetryCount = 0;
            return CraftingTasks.TaskResult.Retry;
        }

        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
        {
            GatherBuddy.Log.Debug("[RetainerTaskExecutor] Talk dialog visible, dismissing");
            new AddonMaster.Talk((nint)talk).Click();
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        _addonRetryCount++;
        if (_addonRetryCount > MaxAddonRetries)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] Timed out waiting for OccupiedSummoningBell");
            _phase = Phase.Aborted;
            return CraftingTasks.TaskResult.Done;
        }

        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitRetainerList()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("RetainerList", out var addon) && addon->IsVisible)
        {
            if (!_withdrawalPlanBuilt)
            {
                if (!BuildWithdrawalPlan())
                {
                    _addonRetryCount++;
                    if (_addonRetryCount > MaxAddonRetries)
                    {
                        GatherBuddy.Log.Warning($"[RetainerTaskExecutor] {PlanningFailure ?? "Timed out building retainer withdrawal plan after opening RetainerList"}");
                        _phase = Phase.Aborted;
                        return CraftingTasks.TaskResult.Done;
                    }

                    Delay(150);
                    return CraftingTasks.TaskResult.Retry;
                }

                _withdrawalPlanBuilt = true;
            }
            _retainerVisitIndex = 0;
            _addonRetryCount = 0;
            _phase = _retainersToVisit.Count == 0 ? Phase.CloseRetainerList : Phase.SelectRetainer;
            return CraftingTasks.TaskResult.Retry;
        }

        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
        {
            new AddonMaster.Talk((nint)talk).Click();
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        _addonRetryCount++;
        if (_addonRetryCount > MaxAddonRetries)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] Timed out waiting for RetainerList");
            _phase = Phase.Aborted;
            return CraftingTasks.TaskResult.Done;
        }

        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickSelectRetainer()
    {
        if (_retainerVisitIndex >= _retainersToVisit.Count)
        {
            _phase = Phase.CloseRetainerList;
            return CraftingTasks.TaskResult.Retry;
        }

        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>("RetainerList", out var addon) || !addon->IsVisible)
        {
            Delay(150);
            return CraftingTasks.TaskResult.Retry;
        }

        var entry = _retainersToVisit[_retainerVisitIndex];
        Callback.Fire(addon, true, 2, (uint)entry.SortedIndex);
        _addonRetryCount = 0;
        _phase = Phase.WaitRetainerMenu;
        Delay(300);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitRetainerMenu()
    {
        if (GenericHelpers.TryGetAddonByName<AddonSelectString>("SelectString", out var menu) &&
            menu->AtkUnitBase.IsVisible)
        {
            _phase = Phase.SelectEntrustWithdraw;
            _addonRetryCount = 0;
            Delay(200);
            return CraftingTasks.TaskResult.Retry;
        }

        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
        {
            GatherBuddy.Log.Debug("[RetainerTaskExecutor] Dismissing Talk dialog before retainer menu");
            new AddonMaster.Talk((nint)talk).Click();
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        _addonRetryCount++;
        if (_addonRetryCount > MaxAddonRetries)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] Timed out waiting for retainer SelectString");
            _phase = Phase.Aborted;
            return CraftingTasks.TaskResult.Done;
        }

        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickSelectEntrustWithdraw()
    {
        if (!GenericHelpers.TryGetAddonByName<AddonSelectString>("SelectString", out var menu) ||
            !menu->AtkUnitBase.IsVisible)
        {
            Delay(150);
            return CraftingTasks.TaskResult.Retry;
        }

        var entryCount = menu->PopupMenu.PopupMenu.EntryCount;
        if (entryCount == 0)
        {
            Delay(100);
            return CraftingTasks.TaskResult.Retry;
        }

        new AddonMaster.SelectString((nint)menu).Entries[0].Select();
        _addonRetryCount = 0;
        _phase = Phase.WaitInventory;
        Delay(200);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitInventory()
    {
        var agentRetainer = AgentModule.Instance()->GetAgentByInternalId(AgentId.Retainer);
        if (agentRetainer != null && agentRetainer->IsAgentActive())
        {
            var entry = _retainersToVisit[_retainerVisitIndex];
            _currentRetainerItems = BuildItemListForRetainer(entry.RetainerId);
            _currentItemIndex = 0;
            _unmetTallied = false;
            _addonRetryCount = 0;
            _phase = Phase.WithdrawNextItem;
            Delay(500);
            return CraftingTasks.TaskResult.Retry;
        }

        _addonRetryCount++;
        if (_addonRetryCount > MaxAddonRetries)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] Timed out waiting for retainer inventory agent");
            _phase = Phase.CloseRetainerInventory;
            return CraftingTasks.TaskResult.Retry;
        }

        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWithdrawNextItem()
    {
        ClearFoundSlot();
        while (_currentItemIndex < _currentRetainerItems.Count)
        {
            var target = _currentRetainerItems[_currentItemIndex];
            if (target.Total <= 0)
            {
                _currentItemIndex++;
                continue;
            }

            if (target.RemainingHQ > 0)
            {
                _lookingForHQ = true;
                GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Withdrawing {target.RemainingHQ} HQ of item {target.ItemId}");
            }
            else
            {
                _lookingForHQ = false;
                GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Withdrawing {target.RemainingNQ} NQ of item {target.ItemId}");
            }

            _phase = Phase.FindItemSlot;
            return CraftingTasks.TaskResult.Retry;
        }

        _phase = Phase.CloseRetainerInventory;
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickFindItemSlot()
    {
        var target = _currentRetainerItems[_currentItemIndex];
        var itemId = target.ItemId;

        var inventories = new[]
        {
            InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
            InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
            InventoryType.RetainerPage7, InventoryType.RetainerCrystals
        };
        var inventoryManager = InventoryManager.Instance();
        if (inventoryManager == null)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] InventoryManager was unavailable while searching retainer slots");
            _phase = Phase.CloseRetainerInventory;
            return CraftingTasks.TaskResult.Retry;
        }

        foreach (var inv in inventories)
        {
            var container = inventoryManager->GetInventoryContainer(inv);
            if (container == null)
            {
                continue;
            }

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId != itemId)
                {
                    continue;
                }

                var slotIsHQ = slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
                if (slotIsHQ != _lookingForHQ)
                {
                    continue;
                }

                var wantQty = _lookingForHQ ? target.RemainingHQ : target.RemainingNQ;

                _foundSlotQty = (int)slot->Quantity;
                _foundSlotInventory = inv;
                _foundSlotIndex = (uint)i;
                _foundSlotRequiresQuantityInput = itemId <= 19 || wantQty < _foundSlotQty;
                GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Found item {itemId} (HQ={slotIsHQ}) in {inv} slot {i}, qty={_foundSlotQty}, mode={(_foundSlotRequiresQuantityInput ? "quantity" : "all")}");

                _addonRetryCount = 0;
                _phase = Phase.DispatchRetrieveCommand;
                return CraftingTasks.TaskResult.Retry;
            }
        }

        GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Item {itemId} (HQ={_lookingForHQ}) not found in retainer inventory, skipping quality pass");
        ClearFoundSlot();

        var t = _currentRetainerItems[_currentItemIndex];
        if (_lookingForHQ && t.RemainingNQ > 0)
        {
            _lookingForHQ = false;
            _phase = Phase.FindItemSlot;
        }
        else
        {
            _currentItemIndex++;
            _phase = Phase.WithdrawNextItem;
        }

        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickDispatchRetrieveCommand()
    {
        if (_foundSlotInventory == InventoryType.Invalid || _foundSlotIndex == uint.MaxValue)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] Lost tracked retainer slot before dispatching retrieve command");
            _phase = Phase.FindItemSlot;
            return CraftingTasks.TaskResult.Retry;
        }

        var target = _currentRetainerItems[_currentItemIndex];
        var wantQty = _lookingForHQ ? target.RemainingHQ : target.RemainingNQ;

        if (_foundSlotRequiresQuantityInput)
        {
            GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Dispatching RetrieveQuantity for item {target.ItemId} from {_foundSlotInventory} slot {_foundSlotIndex} (want={wantQty}, slot={_foundSlotQty})");
            if (!RetainerItemCommandDispatcher.TryRetrieveQuantity(_foundSlotInventory, _foundSlotIndex))
            {
                return HandleRetrieveDispatchFailure("RetrieveQuantity");
            }

            _addonRetryCount = 0;
            _phase = Phase.WaitNumericInput;
            Delay(200);
            return CraftingTasks.TaskResult.Retry;
        }

        GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Dispatching Retrieve for item {target.ItemId} from {_foundSlotInventory} slot {_foundSlotIndex} (want={wantQty}, slot={_foundSlotQty})");
        if (!RetainerItemCommandDispatcher.TryRetrieve(_foundSlotInventory, _foundSlotIndex))
        {
            return HandleRetrieveDispatchFailure("Retrieve");
        }

        // The target is reduced only once the bag count confirms the transfer (ReconcilePending).
        BeginPending(target.ItemId, _lookingForHQ, _foundSlotQty);
        _addonRetryCount = 0;
        _phase = Phase.WaitWithdrawComplete;
        Delay(300);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitNumericInput()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("InputNumeric", out var input) && input->IsVisible)
        {
            _phase = Phase.InputNumericValue;
            return CraftingTasks.TaskResult.Retry;
        }

        _addonRetryCount++;
        if (_addonRetryCount > 20)
        {
            var target = _currentRetainerItems[_currentItemIndex];
            GatherBuddy.Log.Warning($"[RetainerTaskExecutor] InputNumeric did not appear after RetrieveQuantity for item {target.ItemId} from {_foundSlotInventory} slot {_foundSlotIndex}");
            _currentItemIndex++;
            _phase = Phase.WithdrawNextItem;
            return CraftingTasks.TaskResult.Retry;
        }

        Delay(100);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickInputNumericValue()
    {
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>("InputNumeric", out var input) || !input->IsVisible)
        {
            var failedTarget = _currentRetainerItems[_currentItemIndex];
            GatherBuddy.Log.Warning($"[RetainerTaskExecutor] InputNumeric closed before quantity entry for item {failedTarget.ItemId}");
            _currentItemIndex++;
            _phase = Phase.WithdrawNextItem;
            return CraftingTasks.TaskResult.Retry;
        }

        var target = _currentRetainerItems[_currentItemIndex];
        var wantQty = _lookingForHQ ? target.RemainingHQ : target.RemainingNQ;
        var value = Math.Min(wantQty, _foundSlotQty);

        GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Inputting quantity {value} (want={wantQty}, slot={_foundSlotQty})");
        BeginPending(target.ItemId, _lookingForHQ, value);
        Callback.Fire(input, true, value);

        _phase = Phase.WaitWithdrawComplete;
        Delay(400);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitWithdrawComplete()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("InputNumeric", out var input) && input->IsVisible)
        {
            Delay(100);
            return CraftingTasks.TaskResult.Retry;
        }

        if (_pending && !ReconcilePending())
        {
            Delay(150);
            return CraftingTasks.TaskResult.Retry;
        }

        if (_phase != Phase.WaitWithdrawComplete)
            return CraftingTasks.TaskResult.Retry;

        var target = _currentRetainerItems[_currentItemIndex];

        if (_lookingForHQ && target.RemainingHQ > 0)
        {
            GatherBuddy.Log.Debug($"[RetainerTaskExecutor] More HQ needed ({target.RemainingHQ}), re-entering FindItemSlot");
            ClearFoundSlot();
            _phase = Phase.FindItemSlot;
            Delay(500);
            return CraftingTasks.TaskResult.Retry;
        }

        if (!_lookingForHQ && target.RemainingNQ > 0)
        {
            GatherBuddy.Log.Debug($"[RetainerTaskExecutor] More NQ needed ({target.RemainingNQ}), re-entering FindItemSlot");
            ClearFoundSlot();
            _phase = Phase.FindItemSlot;
            Delay(500);
            return CraftingTasks.TaskResult.Retry;
        }

        if (_lookingForHQ && target.RemainingHQ <= 0 && target.RemainingNQ > 0)
        {
            GatherBuddy.Log.Debug($"[RetainerTaskExecutor] HQ pass done, switching to NQ pass for item {target.ItemId}");
            _lookingForHQ = false;
            ClearFoundSlot();
            _phase = Phase.FindItemSlot;
            Delay(500);
            return CraftingTasks.TaskResult.Retry;
        }
        ClearFoundSlot();

        _currentItemIndex++;
        _phase = Phase.WithdrawNextItem;
        Delay(200);
        return CraftingTasks.TaskResult.Retry;
    }

    private static int BagCount(uint itemId, bool hq)
    {
        var inventory = InventoryManager.Instance();
        return inventory == null ? 0 : (int)inventory->GetInventoryItemCount(itemId, hq, false, false);
    }

    private void BeginPending(uint itemId, bool hq, int amount)
    {
        _pending = true;
        _pendingItemId = itemId;
        _pendingHQ = hq;
        _pendingAmount = amount;
        _pendingBagBefore = BagCount(itemId, hq);
        _pendingSince = DateTime.Now;
    }

    // True once settled (confirmed, or given back after a timeout). False while still waiting for the bags.
    private bool ReconcilePending()
    {
        var decision = WithdrawalConfirmationRule.Decide(_pendingAmount, _pendingBagBefore, BagCount(_pendingItemId, _pendingHQ),
            DateTime.Now - _pendingSince, WithdrawalConfirmTimeout, out var gained);
        if (decision == WithdrawalConfirmation.Waiting)
            return false;

        _pending = false;
        var confirmed = decision == WithdrawalConfirmation.Confirmed ? _pendingAmount : gained;
        WithdrawnTotal += confirmed;

        // Reduce the target by what actually reached the bags, never by what was requested.
        var target = _currentRetainerItems[_currentItemIndex];
        if (_pendingHQ)
            target.RemainingHQ -= confirmed;
        else
            target.RemainingNQ -= confirmed;
        _currentRetainerItems[_currentItemIndex] = target;
        if (decision == WithdrawalConfirmation.Confirmed)
            return true;

        // The transfer did not complete. Move on instead of retrying blindly (full bags or changed stock would loop);
        // the unmet remainder stays on the target and the queue rebuilds from the real inventory afterwards.
        var missing = _pendingAmount - gained;
        GatherBuddy.Log.Warning($"[RetainerTaskExecutor] Withdrawal of item {_pendingItemId} (HQ={_pendingHQ}) did not reach the bags: expected {_pendingAmount}, gained {gained}. Moving on.");
        ClearFoundSlot();
        _currentItemIndex++;
        _phase = Phase.WithdrawNextItem;
        Delay(200);
        return true;
    }

    private void TallyUnmet()
    {
        if (_unmetTallied)
            return;

        _unmetTallied = true;
        if (_retainerVisitIndex < _retainersToVisit.Count)
            foreach (var t in _currentRetainerItems)
            {
                var retainerId = _retainersToVisit[_retainerVisitIndex].RetainerId;
                if (t.RemainingHQ > 0) ShortStock.Add((retainerId, t.ItemId, true));
                if (t.RemainingNQ > 0) ShortStock.Add((retainerId, t.ItemId, false));
            }
        var unmet = WithdrawalConfirmationRule.UnmetTotal(_currentRetainerItems.Select(t => (t.RemainingHQ, t.RemainingNQ)));
        if (unmet > 0)
            GatherBuddy.Log.Warning($"[RetainerTaskExecutor] Left a retainer with {unmet} planned item(s) not withdrawn");
        UnmetTotal += unmet;
    }

    private CraftingTasks.TaskResult HandleRetrieveDispatchFailure(string commandName)
    {
        var target = _currentItemIndex < _currentRetainerItems.Count
            ? _currentRetainerItems[_currentItemIndex]
            : default;
        GatherBuddy.Log.Warning($"[RetainerTaskExecutor] Failed to dispatch {commandName} for item {target.ItemId} from {_foundSlotInventory} slot {_foundSlotIndex}; closing current retainer inventory");
        ClearFoundSlot();
        _phase = Phase.CloseRetainerInventory;
        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private void ClearFoundSlot()
    {
        _foundSlotInventory = InventoryType.Invalid;
        _foundSlotIndex = uint.MaxValue;
        _foundSlotQty = 0;
        _foundSlotRequiresQuantityInput = false;
    }

    private CraftingTasks.TaskResult TickCloseRetainerInventory()
    {
        TallyUnmet();
        var agentModule = AgentModule.Instance();
        if (agentModule == null)
        { _phase = Phase.SelectQuit; return CraftingTasks.TaskResult.Retry; }

        var retainerAgent = agentModule->GetAgentByInternalId(AgentId.Retainer);
        if (retainerAgent != null && retainerAgent->IsAgentActive())
        {
            retainerAgent->Hide();
            _addonRetryCount = 0;
            _phase = Phase.WaitInventoryClosed;
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        _phase = Phase.SelectQuit;
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitInventoryClosed()
    {
        var agentModule = AgentModule.Instance();
        if (agentModule == null)
        { _phase = Phase.SelectQuit; return CraftingTasks.TaskResult.Retry; }
        var retainerAgent = agentModule->GetAgentByInternalId(AgentId.Retainer);
        if (retainerAgent == null || !retainerAgent->IsAgentActive())
        {
            _phase = Phase.SelectQuit;
            _addonRetryCount = 0;
            return CraftingTasks.TaskResult.Retry;
        }

        _addonRetryCount++;
        if (_addonRetryCount > 20)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] Retainer agent did not close, continuing anyway");
            _phase = Phase.SelectQuit;
            return CraftingTasks.TaskResult.Retry;
        }

        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickSelectQuit()
    {
        if (!GenericHelpers.TryGetAddonByName<AddonSelectString>("SelectString", out var menu) ||
            !menu->AtkUnitBase.IsVisible)
        {
            _addonRetryCount++;
            if (_addonRetryCount > 20)
            {
                GatherBuddy.Log.Warning("[RetainerTaskExecutor] SelectString not available for Quit, advancing to next retainer");
                _retainerVisitIndex++;
                _phase = Phase.SelectRetainer;
                _addonRetryCount = 0;
                return CraftingTasks.TaskResult.Retry;
            }
            Delay(150);
            return CraftingTasks.TaskResult.Retry;
        }

        var quitText = GetAddonText(2383);
        var entryCount = menu->PopupMenu.PopupMenu.EntryCount;

        for (var i = 0; i < entryCount; i++)
        {
            var label = MemoryHelper.ReadSeStringNullTerminated((nint)menu->PopupMenu.PopupMenu.EntryNames[i].Value).TextValue;
            if (!label.Contains(quitText, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            new AddonMaster.SelectString((nint)menu).Entries[i].Select();
            _retainerVisitIndex++;
            _addonRetryCount = 0;
            _phase = Phase.WaitQuit;
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        GatherBuddy.Log.Warning("[RetainerTaskExecutor] Could not find 'Quit' in retainer menu, advancing anyway");
        _retainerVisitIndex++;
        _phase = Phase.SelectRetainer;
        _addonRetryCount = 0;
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitQuit()
    {
        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
        {
            GatherBuddy.Log.Debug("[RetainerTaskExecutor] Dismissing Talk dialog after Quit");
            new AddonMaster.Talk((nint)talk).Click();
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        if (!GenericHelpers.TryGetAddonByName<AddonSelectString>("SelectString", out var menu) ||
            !menu->AtkUnitBase.IsVisible)
        {
            _phase = Phase.SelectRetainer;
            _addonRetryCount = 0;
            Delay(200);
            return CraftingTasks.TaskResult.Retry;
        }

        _addonRetryCount++;
        if (_addonRetryCount > 20)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] Retainer menu did not close after Quit");
            _phase = Phase.SelectRetainer;
            _addonRetryCount = 0;
            return CraftingTasks.TaskResult.Retry;
        }

        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickCloseRetainerList()
    {
        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
        {
            GatherBuddy.Log.Debug("[RetainerTaskExecutor] Dismissing Talk dialog before closing RetainerList");
            new AddonMaster.Talk((nint)talk).Click();
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>("RetainerList", out var addon) || !addon->IsVisible)
        {
            if (Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell])
            {
                _addonRetryCount++;
                if (_addonRetryCount > MaxAddonRetries)
                {
                    GatherBuddy.Log.Warning("[RetainerTaskExecutor] Still at bell but RetainerList never appeared, marking complete");
                    _phase = Phase.Complete;
                    return CraftingTasks.TaskResult.Done;
                }
                Delay(150);
                return CraftingTasks.TaskResult.Retry;
            }

            _phase = Phase.Complete;
            return CraftingTasks.TaskResult.Done;
        }

        Callback.Fire(addon, true, -1);
        _addonRetryCount = 0;
        _phase = Phase.WaitListClosed;
        Delay(300);
        return CraftingTasks.TaskResult.Retry;
    }

    private CraftingTasks.TaskResult TickWaitListClosed()
    {
        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
        {
            new AddonMaster.Talk((nint)talk).Click();
            Delay(300);
            return CraftingTasks.TaskResult.Retry;
        }

        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>("RetainerList", out var addon) || !addon->IsVisible)
        {
            _phase = Phase.Complete;
            return CraftingTasks.TaskResult.Done;
        }

        _addonRetryCount++;
        if (_addonRetryCount > 20)
        {
            GatherBuddy.Log.Warning("[RetainerTaskExecutor] RetainerList did not close, marking complete anyway");
            _phase = Phase.Complete;
            return CraftingTasks.TaskResult.Done;
        }

        Delay(150);
        return CraftingTasks.TaskResult.Retry;
    }

    private static bool HasPendingWithdrawals(Dictionary<uint, (int NeedHQ, int NeedNQ)> items)
    {
        foreach (var v in items.Values)
        {
            if (v.NeedHQ > 0 || v.NeedNQ > 0)
            {
                return true;
            }
        }

        return false;
    }

    private List<WithdrawTarget> BuildItemListForRetainer(ulong retainerId)
    {
        var list = new List<WithdrawTarget>();
        if (!_perRetainerPlan.TryGetValue(retainerId, out var items))
        {
            return list;
        }

        var orderedItems = new List<KeyValuePair<uint, (int NeedHQ, int NeedNQ)>>(items.Count);
        foreach (var kv in items)
        {
            if (kv.Value.NeedHQ > 0)
            {
                orderedItems.Add(kv);
            }
        }

        foreach (var kv in items)
        {
            if (kv.Value.NeedHQ <= 0)
            {
                orderedItems.Add(kv);
            }
        }

        foreach (var (itemId, amounts) in orderedItems)
        {
            if (amounts.NeedHQ > 0 || amounts.NeedNQ > 0)
            {
                list.Add(new WithdrawTarget(itemId, amounts.NeedHQ, amounts.NeedNQ));
            }
        }

        GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Built item list for retainer {retainerId}: {list.Count} item(s)");
        return list;
    }

    private static HashSet<ulong> GetRetainerIdsFromManager()
    {
        var retainerIds = new HashSet<ulong>();
        var retainerMgr = RetainerManager.Instance();
        if (retainerMgr == null)
        {
            return retainerIds;
        }

        for (uint i = 0; i < retainerMgr->GetRetainerCount(); i++)
        {
            var retainer = retainerMgr->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0)
            {
                continue;
            }

            retainerIds.Add(retainer->RetainerId);
        }

        if (retainerIds.Count > 0)
        {
            GatherBuddy.Log.Debug($"[RetainerTaskExecutor] Falling back to RetainerManager ids for {retainerIds.Count} retainer(s)");
        }

        return retainerIds;
    }

    public static IGameObject? FindNearestBellForNavigation()
    {
        var player = Dalamud.Objects.LocalPlayer;
        if (player == null)
        {
            return null;
        }

        var bellName = GetBellName();
        IGameObject? nearest = null;
        var nearestDistance = float.MaxValue;

        foreach (var obj in Dalamud.Objects)
        {
            if (obj.ObjectKind != ObjectKind.HousingEventObject && obj.ObjectKind != ObjectKind.EventObj)
            {
                continue;
            }

            var name = obj.Name.TextValue;
            if (!name.Equals(bellName, StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("リテイナーベル", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!obj.IsTargetable)
            {
                continue;
            }

            var distance = Vector3.Distance(obj.Position, player.Position);
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = obj;
            }
        }

        return nearest;
    }

    internal static IGameObject? FindNearestBell()
    {
        var player = Dalamud.Objects.LocalPlayer;
        if (player == null)
        {
            return null;
        }

        var bellName = GetBellName();

        foreach (var obj in Dalamud.Objects)
        {
            if (obj.ObjectKind != ObjectKind.HousingEventObject && obj.ObjectKind != ObjectKind.EventObj)
            {
                continue;
            }

            var name = obj.Name.TextValue;
            if (!name.Equals(bellName, StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("リテイナーベル", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!RetainerBellGeometry.InRange(player.Position, obj.Position, obj.HitboxRadius))
                continue;

            if (!obj.IsTargetable)
            {
                continue;
            }

            return obj;
        }

        return null;
    }

    private static string GetBellName()
    {
        try
        {
            var sheet = Dalamud.GameData.GetExcelSheet<EObjName>();
            if (sheet != null && sheet.TryGetRow(2000401, out var row))
            {
                return row.Singular.ExtractText();
            }
        }
        catch { }
        return "Summoning Bell";
    }

    private static string GetAddonText(uint rowId)
    {
        try
        {
            var sheet = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Addon>();
            if (sheet != null && sheet.TryGetRow(rowId, out var row))
            {
                return row.Text.ExtractText();
            }
        }
        catch { }
        return string.Empty;
    }

    private void Delay(int ms)
    {
        _nextRetry = DateTime.Now.AddMilliseconds(ms);
    }


    internal static Dictionary<uint, IngredientQualityDemand> ComputeQualityTargets(
        Dictionary<uint, int> materials,
        List<CraftingListItem> expandedQueue)
    {
        var targets = new Dictionary<uint, IngredientQualityDemand>(materials.Count);
        foreach (var itemId in materials.Keys)
        {
            targets.Add(itemId, default);
        }

        foreach (var queueItem in expandedQueue)
        {
            var recipe = RecipeManager.GetRecipe(queueItem.RecipeId);
            if (recipe == null)
            {
                continue;
            }

            var qualityPolicy = queueItem.QualityPolicy ?? CraftingQualityPolicyResolver.Resolve(recipe.Value, queueItem.CraftSettings);
            foreach (var (itemId, _) in RecipeManager.GetIngredients(recipe.Value))
            {
                if (!targets.ContainsKey(itemId))
                {
                    continue;
                }

                targets[itemId] = targets[itemId].Add(qualityPolicy.GetDemand(itemId).Scale(Math.Max(1, queueItem.Quantity)));
            }
        }

        foreach (var (itemId, totalNeeded) in materials)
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
}
