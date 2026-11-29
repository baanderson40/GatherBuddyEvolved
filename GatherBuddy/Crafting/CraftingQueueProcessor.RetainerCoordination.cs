using System;
using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public partial class CraftingQueueProcessor
{
    private bool _retainerRestartAfterAr;
    private bool _retainerUsesLocalBell, _retainerLocationFallback;
    private RetainerHomeWorldGate? _retainerHomeWorld;
    private string _lastNavigationAdmission = string.Empty;
    private DateTime _nextNavigationAdmissionLog;
    public string RetainerCoordinationStatus { get; private set; } = string.Empty;

    private static bool IsOnRetainerHomeWorld()
        => Dalamud.Objects.LocalPlayer is { } player
            && RetainerHomeWorldGate.IsHome(player.HomeWorld.RowId, player.CurrentWorld.RowId);

    private RetainerWorldAdmission ObserveRetainerHomeWorld(RetainerHomeWorldGate gate)
    {
        var player = Dalamud.Objects.LocalPlayer;
        return gate.Observe(_runClock.Elapsed,
            Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0,
            player?.HomeWorld.RowId ?? 0, player?.CurrentWorld.RowId ?? 0,
            CapturePreparationBlockers() == CraftPreparationBlocker.None
                && !Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell]
                && !Dalamud.Conditions[ConditionFlag.OccupiedInEvent]
                && !Dalamud.Conditions[ConditionFlag.Casting],
            Lifestream.Enabled && Lifestream.IsBusy());
    }

    private bool EnsureRetainerHomeWorld()
    {
        if (_retainerHomeWorld is not { } gate) return false;
        try
        {
            if (gate.Pending && !Lifestream.Enabled)
                gate.Fail("Lifestream disappeared during return to the home world. Inspect travel and restart.");
            var admission = ObserveRetainerHomeWorld(gate);
            if (admission == RetainerWorldAdmission.Ready) return true;
            RetainerCoordinationStatus = "Waiting for stable home-world access before retainer restock";
            if (admission == RetainerWorldAdmission.NeedsReturn)
            {
                var home = Dalamud.Objects.LocalPlayer?.HomeWorld.RowId ?? 0;
                var changeWorld = Dalamud.PluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.ChangeWorldById");
                if (Dalamud.Conditions[ConditionFlag.BoundByDuty] || !Lifestream.Enabled || !changeWorld.HasFunction)
                    gate.Fail("Cannot return to the home world for retainer restock. Leave duty and check Lifestream.");
                else if (gate.TrySubmit(_runClock.Elapsed, home))
                {
                    GatherBuddy.Log.Information($"[Vulcan] Returning to home world {home} before retainer restock");
                    if (!changeWorld.InvokeFunc(home))
                        gate.Fail("Lifestream rejected the home-world return for retainer restock. Inspect travel and restart.");
                }
            }
        }
        catch (Exception ex)
        {
            gate.Fail($"Home-world return could not be confirmed ({ex.GetType().Name}). Inspect travel and restart.");
        }
        if (gate.Error is { } error) Pause(error);
        return false;
    }

    private bool CheckRetainerBellArrival()
        => _retainerUsesLocalBell || _homeTravel?.CheckBellArrival() != false;

    private void HandleUnavailableRetainerBell(string reason)
    {
        if (_retainerUsesLocalBell && !_retainerLocationFallback && GatherBuddy.Config.VulcanReturnHomeBeforeCrafting)
        {
            _retainerLocationFallback = true;
            _retainerUsesLocalBell = false;
            _retainerBellNavigator = null;
            _tasks.Clear();
            ResetPreparationGate();
            _currentState = QueueState.WaitingForRetainerTravel;
            RetainerCoordinationStatus = "Local bell unavailable; trying Lifestream location fallback";
            GatherBuddy.Log.Warning($"[RetainerBellNavigator] {reason} Trying configured Lifestream location after cleanup.");
            StateChanged?.Invoke(_currentState);
            return;
        }
        Pause($"{reason} Move into range of a home-world summoning bell, then resume.");
    }

    private bool EnsureRetainerNavigationAdmission()
    {
        if (!IsOnRetainerHomeWorld()) return RedirectRetainerWorldAdmission();
        if (_retainerUsesLocalBell && _retainerBellNavigator == null
            && CapturePreparationBlockers() != CraftPreparationBlocker.None)
        { RetainerCoordinationStatus = "Waiting for local bell navigation readiness"; return false; }
        if (_retainerBellNavigator == null && !CheckRetainerBellArrival())
        { RetainerCoordinationStatus = _homeTravel!.Status; return false; }
        if (GatherBuddy.AutoRetainerIntegration is not { } integration)
            return !RetainerBellNavigator.CleanupPending && SeFunctions.TeleportData.IsReady;
        var admitted = integration.CanNavigateToRetainerBell(out var reason);
        RetainerCoordinationStatus = reason;
        if (reason != _lastNavigationAdmission && DateTime.UtcNow >= _nextNavigationAdmissionLog)
        {
            _lastNavigationAdmission = reason;
            _nextNavigationAdmissionLog = DateTime.UtcNow.AddSeconds(5);
            GatherBuddy.Log.Debug($"[RetainerBellNavigator] run={_executionPlan?.AcquisitionRunId}; admission={admitted}; {reason}");
        }
        return admitted;
    }

    private bool EnsureRetainerWithdrawalProtection()
    {
        if (RetainerBellNavigator.HasOutstanding)
        { RetainerCoordinationStatus = "Settling bell movement before withdrawal"; return false; }
        if (!IsOnRetainerHomeWorld()) return RedirectRetainerWorldAdmission();
        if (_retainerExecutor == null || _retainerExecutor.NeedsBellInteraction)
        {
            if (_retainerUsesLocalBell && CapturePreparationBlockers() != CraftPreparationBlocker.None)
            { RetainerCoordinationStatus = "Waiting for local bell interaction readiness"; return false; }
            if (!CheckRetainerBellArrival())
            { RetainerCoordinationStatus = _homeTravel!.Status; return false; }
            if (!Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell] && RetainerTaskExecutor.FindNearestBell() == null)
            {
                ReleaseRetainerWithdrawalProtection();
                _retainerExecutor = null;
                HandleUnavailableRetainerBell("No summoning bell in interaction range.");
                return false;
            }
        }
        var integration = GatherBuddy.AutoRetainerIntegration;
        if (integration == null) return true;
        if (integration.Coordinator.YieldRequested)
        { RetainerCoordinationStatus = "Waiting for AutoRetainer handoff before bell access"; return false; }
        if (_executionPlan == null) return false;
        var ready = integration.Withdrawal.TryAcquire(_executionPlan.AcquisitionRunId, Environment.TickCount64);
        RetainerCoordinationStatus = integration.Withdrawal.Status;
        if (integration.Withdrawal.Faulted) Pause(RetainerCoordinationStatus);
        return ready;
    }

    private bool RedirectRetainerWorldAdmission()
    {
        // Never continue bell work on a visited world, even if an AR restart reused these tasks.
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
        _retainerExecutor = null;
        ReleaseRetainerWithdrawalProtection();
        _tasks.Clear();
        ResetPreparationGate();
        _currentState = QueueState.WaitingForRetainerTravel;
        StateChanged?.Invoke(_currentState);
        return false;
    }

    private void ReleaseRetainerWithdrawalProtection()
    {
        if (_executionPlan != null)
            GatherBuddy.AutoRetainerIntegration?.Withdrawal.RequestRelease(_executionPlan.AcquisitionRunId);
    }

    private bool FinishRetainerWithdrawalProtection()
    {
        ReleaseRetainerWithdrawalProtection();
        var guard = GatherBuddy.AutoRetainerIntegration?.Withdrawal;
        if (guard?.Owner.HasValue == true)
        { RetainerCoordinationStatus = guard.Status; return false; }
        RetainerCoordinationStatus = string.Empty;
        return true;
    }

    private void SuspendRetainerStageForAutoRetainer()
    {
        _retainerRestartAfterAr = true;
        _tasks.Clear();
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
        _retainerExecutor = null;
        ReleaseRetainerWithdrawalProtection();
    }

    private void RestartRetainerStageAfterAutoRetainer()
    {
        if (!_retainerRestartAfterAr) return;
        _retainerRestartAfterAr = false;
        _retainerExecutor = null;
        _tasks.Clear();
        // Planning is rebuilt behind the entry guard, after AR cleanup/character readiness.
        if (_currentState == QueueState.NavigatingToRetainerBell) QueueRetainerBellNavigationTasks();
        else QueueRetainerWithdrawalTasks();
    }
}
