using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using GatherBuddy.Automation;
using GatherBuddy.Crafting;
using GatherBuddy.Plugin;

namespace GatherBuddy.AutoGather
{
    // Vulcan Reduce acquisition: reduce only the collectable sources of the run's reduction targets, slot by slot
    // through AgentPurify.ReduceItem. Never uses the item selector or the Automatic button.
    public partial class AutoGather
    {
        private TargetedReductionPass? _targetedReduction;
        private bool _generalReductionSkipLogged;

        /// <summary>
        /// The general Aetherial reduction setting reduces everything (Automatic), which would consume the sources a
        /// Vulcan Reduce run deliberately kept. Skip it for those runs; full bags still use it so gathering can't stall.
        /// </summary>
        private bool SkipGeneralReduction(string when)
        {
            if (!CraftingGatherBridge.HasReductionTargets)
            {
                _generalReductionSkipLogged = false;
                return false;
            }
            if (!_generalReductionSkipLogged)
            {
                _generalReductionSkipLogged = true;
                GatherBuddy.Log.Information($"[Reduction] Skipping general reduction ({when}): the Vulcan Reduce run keeps its remaining sources.");
            }
            return true;
        }

        /// <summary>Main-bag slots for targeted reduction.</summary>
        internal static List<ReductionBagSlot> ReadMainBagSlots()
            => ReadMainBagSlots(out _);

        /// <summary>Main-bag slots for targeted reduction, plus the number of empty main-bag slots.</summary>
        internal static unsafe List<ReductionBagSlot> ReadMainBagSlots(out int freeSlots)
        {
            freeSlots = 0;
            var slots = new List<ReductionBagSlot>();
            var manager = InventoryManager.Instance();
            if (manager == null) return slots;
            foreach (var container in AetherialReduction.MainBagContainers)
            {
                var bag = manager->GetInventoryContainer((InventoryType)container);
                if (bag == null || !bag->IsLoaded) continue;
                for (var index = 0; index < bag->Size; index++)
                {
                    var item = bag->GetInventorySlot(index);
                    if (item == null || item->ItemId == 0)
                    {
                        if (item != null) freeSlots++;
                        continue;
                    }
                    slots.Add(new(container, index, item->ItemId, (item->Flags & InventoryItem.ItemFlags.Collectable) != 0, item->Quantity));
                }
            }
            return slots;
        }

        /// <summary>Collectable copies of <paramref name="itemId"/> in the main bags.</summary>
        internal static int CountMainBagCollectables(uint itemId)
            => ReadMainBagSlots().Count(slot => slot.ItemId == itemId && slot.Collectable);

        private static unsafe int CountItem(uint itemId)
        {
            var manager = InventoryManager.Instance();
            return manager == null ? 0 : manager->GetInventoryItemCount(itemId, false, false, false);
        }

        /// <summary>A reduction target is missing results and collectable sources are already held.</summary>
        private static bool HasPendingReduction()
        {
            var targets = CraftingGatherBridge.ActiveReductionTargets;
            if (targets.Count == 0) return false;
            var slots = ReadMainBagSlots();
            return targets.Any(target => AetherialReduction.Missing(target.Target, CountItem(target.ResultItemId)) > 0
                && AetherialReduction.SelectCandidates(slots, target.Sources.ToArray(), int.MaxValue).Count > 0);
        }

        /// <summary>Ticks a running pass. True while AutoGather should yield this frame.</summary>
        private bool TickTargetedReduction()
        {
            if (_targetedReduction is not { } pass) return false;
            if (pass.Tick())
            {
                AutoStatus = pass.Status;
                return true;
            }

            _targetedReduction = null;
            if (pass.Failed)
            {
                GatherBuddy.Log.Warning($"[Reduction] {pass.Status}");
                Communicator.PrintError($"[{GatherBuddy.DisplayName}] Vulcan reduction stopped: {pass.Status}");
                AbortAutoGather(pass.Status);
                return true;
            }

            GatherBuddy.Log.Information($"[Reduction] {pass.Status}");
            CraftingGatherBridge.RefreshReductionTargets();
            return true;
        }

        /// <summary>
        /// Starts a targeted pass when a reduction target is short and enough sources are held, bags are nearly full,
        /// or nothing can be gathered right now. Only safe, dismounted, non-gathering states start a pass.
        /// </summary>
        private bool TryStartTargetedReduction(bool nothingToGatherNow)
        {
            var targets = CraftingGatherBridge.ActiveReductionTargets;
            if (targets.Count == 0 || _targetedReduction != null || IsGathering
                || Dalamud.Conditions[ConditionFlag.Mounted] || Dalamud.Conditions[ConditionFlag.InCombat]
                || Dalamud.Conditions[ConditionFlag.Occupied39])
                return false;

            var slots = ReadMainBagSlots();
            foreach (var target in targets)
            {
                var missing = AetherialReduction.Missing(target.Target, CountItem(target.ResultItemId));
                var sources = target.Sources.ToArray();
                var held = AetherialReduction.SelectCandidates(slots, sources, int.MaxValue).Count;
                if (!AetherialReduction.ShouldReduce(held, missing, (int)FreeInventorySlots, nothingToGatherNow)) continue;
                if (!ReductionSources.Unlocked)
                {
                    const string locked = "Aetherial reduction isn't unlocked yet (quest 67633), so Vulcan can't reduce the gathered sources.";
                    Communicator.PrintError($"[{GatherBuddy.DisplayName}] {locked}");
                    AbortAutoGather(locked);
                    return true;
                }

                var picks = AetherialReduction.SelectCandidates(slots, sources, missing);
                StopNavigation();
                _targetedReduction = new TargetedReductionPass(target.ResultItemId, target.Target, picks);
                AutoStatus = _targetedReduction.Status;
                GatherBuddy.Log.Information($"[Reduction] Reducing {picks.Count} collectable source(s) for item {target.ResultItemId}: " +
                    $"{missing} missing, {held} held, {FreeInventorySlots} free slots{(nothingToGatherNow ? ", nothing to gather now" : "")}.");
                return true;
            }
            return false;
        }

        private sealed unsafe class TargetedReductionPass(uint resultItemId, uint target, IReadOnlyList<ReductionBagSlot> slots)
        {
            private static readonly TimeSpan ConfirmWait = TimeSpan.FromSeconds(8);
            private int _index;
            private bool _asked;
            private DateTime _askedAt;
            private int _resultBefore;
            private int _reduced;
            private int _gained;

            public bool Failed { get; private set; }
            public string Status { get; private set; } = "Aetherial reduction (targeted)";

            /// <summary>Advances the pass; false once finished or failed.</summary>
            public bool Tick()
            {
                if (Dalamud.Conditions[ConditionFlag.Occupied39]) return true;
                var result = PurifyResultAddon;
                if (result != null)
                {
                    Callback.Fire(result, true, -1);
                    return true;
                }

                if (_index >= slots.Count)
                {
                    Status = $"Reduced {_reduced} collectable(s) for item {resultItemId}; gained {_gained}.";
                    return false;
                }

                var slotTarget = slots[_index];
                var item = GetSlot(slotTarget);
                var matches = item != null && item->ItemId == slotTarget.ItemId && (item->Flags & InventoryItem.ItemFlags.Collectable) != 0;
                if (_asked)
                {
                    var now = CountItem(resultItemId);
                    if (!matches && now > _resultBefore)
                    {
                        _gained += now - _resultBefore;
                        GatherBuddy.Log.Information($"[Reduction] Reduced item {slotTarget.ItemId} (bag {slotTarget.Container}, slot {slotTarget.Slot}): +{now - _resultBefore} of item {resultItemId}.");
                        _reduced++;
                        _index++;
                        _asked = false;
                        // A reduction can yield more than one; stop once the target is held and keep the rest.
                        if (AetherialReduction.Missing(target, now) == 0 && _index < slots.Count)
                        {
                            Status = $"Target reached after {_reduced} of {slots.Count} planned reductions for item {resultItemId}; " +
                                $"gained {_gained}, {slots.Count - _index} source(s) kept.";
                            return false;
                        }
                        return true;
                    }
                    if (DateTime.UtcNow - _askedAt < ConfirmWait) return true;
                    return Fail(matches
                        ? $"The game did not reduce item {slotTarget.ItemId}; it was left in the bags."
                        : $"Reducing item {slotTarget.ItemId} did not yield item {resultItemId}; check the reduction result.");
                }

                if (!matches)
                {
                    // The item moved or was used since the pass was planned; never reduce whatever is there now.
                    _index++;
                    return true;
                }
                if (Dalamud.Conditions[ConditionFlag.Mounted] || Dalamud.Conditions[ConditionFlag.InCombat] || Dalamud.Conditions[ConditionFlag.Gathering])
                    return Fail("Player became busy during reduction.");
                var agent = AgentPurify.Instance();
                if (agent == null)
                    return Fail("Aetherial reduction is unavailable; close other windows and retry.");

                var bagSlots = ReadMainBagSlots(out var freeSlots);
                if (!AetherialReduction.HasRoomForResult(freeSlots, bagSlots, resultItemId, ResultStackSize()))
                    return Fail($"Bags are full and no stack of item {resultItemId} has room; free a bag slot so the reduction result fits.");

                _resultBefore = CountItem(resultItemId);
                Status = $"Reducing item {slotTarget.ItemId} ({_index + 1} of {slots.Count})";
                agent->ReduceItem(item);
                _asked = true;
                _askedAt = DateTime.UtcNow;
                return true;
            }

            private int ResultStackSize()
                => Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Item>()?.TryGetRow(resultItemId, out var row) == true
                    ? (int)row.StackSize
                    : 1;

            private bool Fail(string reason)
            {
                Failed = true;
                Status = reason;
                return false;
            }

            private static InventoryItem* GetSlot(ReductionBagSlot slot)
            {
                var manager = InventoryManager.Instance();
                if (manager == null) return null;
                var bag = manager->GetInventoryContainer((InventoryType)slot.Container);
                return bag == null || slot.Slot >= bag->Size ? null : bag->GetInventorySlot(slot.Slot);
            }
        }
    }
}
