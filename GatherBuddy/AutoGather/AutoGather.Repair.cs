using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GatherBuddy.Automation;
using GatherBuddy.Crafting;
using GatherBuddy.Helpers;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;
using System;

namespace GatherBuddy.AutoGather;

public unsafe partial class AutoGather
{
    private Item? EquipmentNeedingRepair()
    {
        const int defaultThreshold = 5;
        var repairConfig = GatherBuddy.Config.VulcanRepairConfig;
        var threshold = repairConfig.Enabled ? repairConfig.RepairThreshold : defaultThreshold;

        var equippedItems = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        for (var i = 0; i < equippedItems->Size; i++)
        {
            var equippedItem = equippedItems->GetInventorySlot(i);
            if (equippedItem != null && equippedItem->ItemId > 0)
            {
                if (equippedItem->Condition / 300 <= threshold)
                {
                    return Dalamud.GameData.Excel.GetSheet<Item>().GetRow(equippedItem->ItemId);
                }
            }
        }

        return null;
    }

    private bool HasRepairJob(Item itemToRepair)
    {
        if (itemToRepair.ClassJobRepair.RowId > 0)
        {
            var repairJobLevel =
                PlayerState.Instance()->ClassJobLevels[
                    Dalamud.GameData.GetExcelSheet<ClassJob>()?.GetRow(itemToRepair.ClassJobRepair.RowId).ExpArrayIndex ?? 0];
            if (Math.Max(1, itemToRepair.LevelEquip - 10) <= repairJobLevel)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDarkMatter(Item itemToRepair)
    {
        var darkMatters = Dalamud.GameData.Excel.GetSheet<ItemRepairResource>();
        foreach (var darkMatter in darkMatters)
        {
            if (darkMatter.Item.RowId < itemToRepair.ItemRepair.Value.Item.RowId)
            {
                continue;
            }

            if (GetInventoryItemCount(darkMatter.Item.RowId) > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool? Step(Func<Crafting.CraftingTasks.TaskResult> task)
        => task() switch
        {
            Crafting.CraftingTasks.TaskResult.Done => true,
            Crafting.CraftingTasks.TaskResult.Retry => false,
            _ => null,
        };

    // NPC repair reuses the crafting queue's mender tasks: travel, interact, open the repair window, repair, close.
    private void QueueNpcRepair(RepairChoice choice)
    {
        TaskManager.Enqueue(() => Crafting.CraftingTasks.ResetRepairState(), "Reset repair state.");
        if (choice.NavigateTo is { } target)
            TaskManager.Enqueue(() => Step(() => Crafting.CraftingTasks.TaskNavigateToRepairNPC(target)), 180000, true, "Travel to repair NPC.");
        TaskManager.Enqueue(() => Step(Crafting.CraftingTasks.TaskInteractWithRepairNPC), 15000, true, "Interact with repair NPC.");
        TaskManager.Enqueue(() => Step(Crafting.CraftingTasks.TaskSelectRepairFromMenu), 15000, true, "Open the repair window.");
        TaskManager.Enqueue(() => Step(() => Crafting.CraftingTasks.TaskExecuteRepair()), 30000, true, "Repair at the NPC.");
        TaskManager.Enqueue(() => Step(Crafting.CraftingTasks.TaskCloseRepairWindow), 15000, true, "Close the repair window.");
    }

    private bool RepairIfNeeded()
    {
        if (Dalamud.Conditions[ConditionFlag.Mounted] || Player.Job is not 16 /* MIN */ and not 17 /* BTN */ and not 18 /* FSH */)
        {
            return false;
        }

        var itemToRepair = EquipmentNeedingRepair();

        if (itemToRepair == null)
        {
            return false;
        }

        if (!GatherBuddy.Config.VulcanRepairConfig.Enabled)
        {
            Communicator.PrintError("Your gear is almost broken. Repair it before enabling Auto-Gather.");
            AbortAutoGather("Repairs needed.");
            return true;
        }

        // Self-repair needs the repair job level and Dark Matter; otherwise (or when NPC repair is preferred) a mender is used.
        var choice = RepairPlanner.Choose(HasRepairJob((Item)itemToRepair) && HasDarkMatter((Item)itemToRepair));
        if (choice.Method == RepairMethod.None)
        {
            AbortAutoGather($"Repairs needed, but {choice.Reason}.");
            return true;
        }

        AutoStatus = "Repairing...";
        StopNavigation();

        if (choice.Method == RepairMethod.Npc)
        {
            QueueNpcRepair(choice);
            return true;
        }

        var delay = (int)GatherBuddy.Config.AutoGatherConfig.ExecutionDelay;
        if (RepairAddon == null)
        {
            ActionManager.Instance()->UseAction(ActionType.GeneralAction, 6);
        }

        TaskManager.Enqueue(() => RepairAddon != null, 1000, true, "Wait until repair menu is ready.");
        TaskManager.DelayNext(delay);
        TaskManager.Enqueue(() => { if (RepairAddon is var addon && addon != null) { GatherBuddy.Log.Debug("[Repair] Clicking RepairAll button"); new AddonMaster.Repair(addon).RepairAll(); } }, 1000, "Repairing all.");
        TaskManager.Enqueue(() => SelectYesnoAddon != null, 1000, true, "Wait until YesnoAddon is ready.");
        TaskManager.DelayNext(delay);
        TaskManager.Enqueue(() => { if (SelectYesnoAddon is var addon && addon != null) { Callback.Fire(&addon->AtkUnitBase, true, 0); } }, 1000, "Confirm repairs.");
        TaskManager.Enqueue(() => !Dalamud.Conditions[ConditionFlag.Occupied39], 5000, "Wait for repairs.");
        TaskManager.DelayNext(delay);
        TaskManager.Enqueue(() => { if (RepairAddon is var addon and not null) { Callback.Fire(&addon->AtkUnitBase, true, -1); } }, 1000, true, "Close repair menu.");
        TaskManager.DelayNext(1000);
        TaskManager.Enqueue(() =>
        {
            var repairAutoAddon = GetAddon<FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase>("RepairAuto");
            if (repairAutoAddon == null || !repairAutoAddon->IsVisible)
            {
                return true;
            }

            GatherBuddy.Log.Debug("[Repair] RepairAuto window still visible, closing it");
            repairAutoAddon->Close(true);
            return true;
        }, 3000, "Wait for RepairAuto window to close or force close it.");
        TaskManager.DelayNext(delay);

        return true;
    }

    private DateTime _lastRepairTime = DateTime.MinValue;

    private bool RepairIfNeededForFishing()
    {
        if (Dalamud.Conditions[ConditionFlag.Mounted] || Player.Job is not 18 /* FSH */)
        {
            return false;
        }

        var itemToRepair = EquipmentNeedingRepair();

        if (itemToRepair == null)
        {
            _lastRepairTime = DateTime.MinValue;
            return false;
        }

        if (GatherBuddy.Config.AutoGatherConfig.DeferRepairDuringFishingBuffs && (IsFishing || HasActiveFishingBuff()))
        {
            return false;
        }

        if ((DateTime.Now - _lastRepairTime).TotalSeconds < 5)
        {
            return false;
        }

        if (!GatherBuddy.Config.VulcanRepairConfig.Enabled)
        {
            Communicator.PrintError("Your gear is almost broken. Repair it before enabling Auto-Gather.");
            AbortAutoGather("Repairs needed.");
            return true;
        }

        // Self-repair needs the repair job level and Dark Matter; otherwise (or when NPC repair is preferred) a mender is used.
        var choice = RepairPlanner.Choose(HasRepairJob((Item)itemToRepair) && HasDarkMatter((Item)itemToRepair));
        if (choice.Method == RepairMethod.None)
        {
            AbortAutoGather($"Repairs needed, but {choice.Reason}.");
            return true;
        }

        AutoStatus = "Repairing...";
        _lastRepairTime = DateTime.Now;
        var delay = (int)GatherBuddy.Config.AutoGatherConfig.ExecutionDelay;

        TaskManager.Enqueue(StopNavigation);

        if (GatherBuddy.Config.AutoGatherConfig.UseAutoHook && AutoHook.Enabled)
        {
            TaskManager.Enqueue(() =>
            {
                AutoHook.SetPluginState?.Invoke(false);
                AutoHook.SetAutoStartFishing?.Invoke(false);
            });
        }

        if (IsGathering || IsFishing)
        {
            QueueQuitFishingTasks();
            TaskManager.Enqueue(() => !IsFishing, 5000, "Wait until fishing stopped.");
        }

        if (choice.Method == RepairMethod.Npc)
        {
            QueueNpcRepair(choice);
            TaskManager.Enqueue(() =>
            {
                if (GatherBuddy.Config.AutoGatherConfig.UseAutoHook && AutoHook.Enabled)
                {
                    AutoHook.SetPluginState?.Invoke(true);
                    AutoHook.SetAutoStartFishing?.Invoke(true);
                }
            });
            return true;
        }

        if (RepairAddon == null)
        {
            EnqueueActionWithDelay(() => ActionManager.Instance()->UseAction(ActionType.GeneralAction, 6));
        }

        TaskManager.Enqueue(() => RepairAddon != null, 1000, true, "Wait until repair menu is ready.");
        TaskManager.DelayNext(delay);
        TaskManager.Enqueue(() => { if (RepairAddon is var addon && addon != null) { new AddonMaster.Repair(addon).RepairAll(); } }, 1000, "Repairing all.");
        TaskManager.Enqueue(() => SelectYesnoAddon != null, 1000, true, "Wait until YesnoAddon is ready.");
        TaskManager.DelayNext(delay);
        TaskManager.Enqueue(() => { if (SelectYesnoAddon is var addon && addon != null) { new AddonMaster.SelectYesno(addon).Yes(); } }, 1000, "Confirm repairs.");
        TaskManager.Enqueue(() => !Dalamud.Conditions[ConditionFlag.Occupied39], 5000, "Wait for repairs.");
        TaskManager.DelayNext(delay);
        TaskManager.Enqueue(() => { if (RepairAddon is var addon and not null) { Callback.Fire(&addon->AtkUnitBase, true, -1); } }, 1000, true, "Close repair menu.");
        TaskManager.DelayNext(1000);
        TaskManager.Enqueue(() =>
        {
            var repairAutoAddon = GetAddon<FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase>("RepairAuto");
            if (repairAutoAddon == null || !repairAutoAddon->IsVisible)
            {
                return true;
            }

            GatherBuddy.Log.Debug("[Repair] RepairAuto window still visible, closing it");
            repairAutoAddon->Close(true);
            return true;
        }, 3000, "Wait for RepairAuto window to close or force close it.");
        TaskManager.DelayNext(delay);
        TaskManager.Enqueue(() =>
        {
            if (GatherBuddy.Config.AutoGatherConfig.UseAutoHook && AutoHook.Enabled)
            {
                AutoHook.SetPluginState?.Invoke(true);
                AutoHook.SetAutoStartFishing?.Invoke(true);
            }
        });

        return true;
    }
}
