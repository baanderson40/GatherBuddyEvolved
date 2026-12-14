using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Ipc;
using GatherBuddy.Automation;
using GatherBuddy.AutoGather.Collectables;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Crafting;
using GatherBuddy.Plugin;
using System;
using System.Linq;

namespace GatherBuddy.AutoGather;

public partial class AutoGather
{
    private const string FeeshPrefix = "WahTools.Feesh.";
    private ICallGateSubscriber<uint, bool, object>? _feeshCompletion;
    private FeeshTrip? _feeshTrip;
    private GatherTarget _feeshTarget;
    private long _feeshStopAt;
    private long _feeshNextStatusAt;
    private long _feeshSettledAt;
    private string _feeshStatus = string.Empty;
    private bool _feeshReleaseAttempted;

    internal bool HasFeeshTrip => _feeshTrip != null;

    internal static bool WahToolsLoaded => Dalamud.PluginInterface.InstalledPlugins
        .Any(plugin => plugin.IsLoaded && plugin.InternalName == "WahTools");

    internal static bool FeeshAvailable(bool collectable)
    {
        if (!WahToolsLoaded) return false;
        var ipc = Dalamud.PluginInterface;
        return (collectable
                ? ipc.GetIpcSubscriber<uint, int, int, bool>(FeeshPrefix + "CatchCollectable").HasFunction
                : ipc.GetIpcSubscriber<uint, int, bool>(FeeshPrefix + "Catch").HasFunction)
            && ipc.GetIpcSubscriber<bool>(FeeshPrefix + "Stop").HasFunction
            && ipc.GetIpcSubscriber<bool>(FeeshPrefix + "ReleaseHeldFish").HasFunction
            && ipc.GetIpcSubscriber<string>(FeeshPrefix + "CatchStatus").HasFunction;
    }

    private bool UsesFeesh(GatherTarget target)
        => GatherBuddy.Config.AutoGatherConfig.UseWahTools && target.Fish is { IsSpearFish: false };

    private bool WaitingForAutoHookAfterFeesh => _feeshSettledAt != 0
        && Environment.TickCount64 - _feeshSettledAt < 45000;

    private void StartFeeshTrip(GatherTarget target)
    {
        if (!WahToolsLoaded)
        {
            AbortAutoGather("Enable WahTools and its Feesh module for rod fishing.");
            return;
        }
        if (!GatherBuddy.Config.AutoGatherConfig.UseNavigation || !GatherBuddy.Config.AutoGatherConfig.DoGathering)
        {
            AbortAutoGather("WahTools fishing needs Auto-Gather navigation and gathering actions enabled.");
            return;
        }
        if (CraftingQueueProcessor.GetPlayerInventoryAvailability() != PlayerInventoryAvailability.Ready
            || Dalamud.PlayerState.ContentId == 0 || FeeshTravelBusy())
        {
            AutoStatus = "Waiting for travel and inventory before WahTools fishing...";
            return;
        }
        if (_navState.task != null || CurrentDestination != default)
            StopNavigation();
        if (VNavmesh.Enabled && (VNavmesh.Path.IsRunning() || VNavmesh.Nav.PathfindInProgress() || VNavmesh.SimpleMove.PathfindInProgress()))
        {
            AutoStatus = "Waiting for navigation before WahTools fishing...";
            return;
        }

        var demand = _plugin.AutoGatherListsManager.GetRemainingDemand(target.Item);
        if (demand <= 0) return;
        var collectable = target.Item.ItemData.IsCollectable;
        var minimum = collectable && GatherBuddy.Config.AutoGatherConfig.AutoCollectablesFishing
            ? CollectableInventoryHelper.GetMinimumShopCollectability(target.Item.ItemId) : null;
        var ipc = Dalamud.PluginInterface;
        var catchFish = ipc.GetIpcSubscriber<uint, int, bool>(FeeshPrefix + "Catch");
        var catchCollectable = ipc.GetIpcSubscriber<uint, int, int, bool>(FeeshPrefix + "CatchCollectable");
        try
        {
            // Do not touch external state if the Feesh module/contract is unavailable.
            if (!FeeshAvailable(collectable))
            {
                AbortAutoGather("WahTools Feesh is missing the required fishing IPCs.");
                return;
            }
            _ = ipc.GetIpcSubscriber<string>(FeeshPrefix + "CatchStatus").InvokeFunc();
            if (_feeshCompletion == null)
            {
                var completion = Dalamud.PluginInterface.GetIpcSubscriber<uint, bool, object>(FeeshPrefix + "CatchDone");
                completion.Subscribe(OnFeeshCompleted);
                _feeshCompletion = completion;
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[AutoGather] Feesh IPC unavailable: {ex.Message}");
            AbortAutoGather("WahTools Feesh is unavailable. Enable the Feesh module.");
            return;
        }

        if (_currentAutoHookTarget != null) CleanupAutoHook();
        var trip = new FeeshTrip(target.Item.ItemId, Dalamud.PlayerState.ContentId);
        _feeshTrip = trip;
        _feeshTarget = target;
        _feeshReleaseAttempted = false;
        _feeshStatus = "Waiting for WahTools to accept the fishing trip.";
        bool accepted;
        try
        {
            accepted = collectable
                ? catchCollectable.InvokeFunc(trip.FishId, demand, minimum ?? 0)
                : catchFish.InvokeFunc(trip.FishId, demand);
        }
        catch (Exception ex)
        {
            _feeshStatus = "WahTools request outcome uncertain; other automation is parked.";
            GatherBuddy.Log.Warning($"[AutoGather] {_feeshStatus} {ex.Message}");
            return;
        }

        if (!accepted && !trip.Accepted)
        {
            _feeshTrip = null;
            AbortAutoGather("WahTools Feesh declined the fishing request. See the Feesh log for the reason.");
            return;
        }
        trip.Accept();
        WentHome = false;
        _feeshNextStatusAt = 0;
        GatherBuddy.Log.Information($"[AutoGather] WahTools accepted {demand}x {target.Item.Name[GatherBuddy.Language]}.");
    }

    private void OnFeeshCompleted(uint fishId, bool done) => _feeshTrip?.ObserveCompletion(fishId, done);

    private void StopFeeshTrip()
    {
        var trip = _feeshTrip;
        if (trip == null || !trip.RequestStop()) return;
        _feeshStopAt = Environment.TickCount64;
        _feeshStatus = "Stopping WahTools fishing...";
        try
        {
            trip.AcknowledgeStop(Dalamud.PluginInterface.GetIpcSubscriber<bool>(FeeshPrefix + "Stop").InvokeFunc());
            if (!trip.StopAccepted)
                _feeshStatus = "WahTools refused Stop; waiting for Feesh to finish.";
            GatherBuddy.Log.Debug($"[AutoGather] WahTools Stop for fish {trip.FishId}: accepted={trip.StopAccepted}.");
        }
        catch (Exception ex)
        {
            _feeshStatus = "Could not stop WahTools; waiting for Feesh to finish.";
            GatherBuddy.Log.Warning($"[AutoGather] {_feeshStatus} {ex.Message}");
        }
    }

    private static bool FeeshTravelBusy()
        => Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51]
            || Lifestream.Enabled && Lifestream.IsBusy();

    internal void TickFeeshTrip()
    {
        if (!HasFeeshTrip) return;
        UpdateFeeshTrip(cancel: !Enabled || !GatherBuddy.Config.AutoGatherConfig.UseWahTools
            || !_plugin.AutoGatherListsManager.HasActiveDemand(_feeshTarget.Item)
            || GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true);
    }

    private void UpdateFeeshTrip(bool cancel)
    {
        var trip = _feeshTrip;
        if (trip == null) return;
        var now = Environment.TickCount64;
        if (cancel) StopFeeshTrip();

        var sameCharacter = Dalamud.ClientState.IsLoggedIn && Dalamud.PlayerState.ContentId == trip.CharacterId
            && Dalamud.Objects.LocalPlayer != null;
        var stable = sameCharacter && GenericHelpers.IsScreenReady() && !FeeshTravelBusy();
        var rodOut = FishingRodOut;
        if (trip.StopAccepted && stable && rodOut && now - _feeshStopAt >= 2000)
            TryQuitFishingForHandoff("WahTools");

        var ready = stable
            && CraftingQueueProcessor.GetPlayerInventoryAvailability() == PlayerInventoryAvailability.Ready
            && (!VNavmesh.Enabled || !VNavmesh.Path.IsRunning() && !VNavmesh.Nav.PathfindInProgress()
                && !VNavmesh.SimpleMove.PathfindInProgress());
        if (trip.CanSettle(ready, rodOut) && !_feeshReleaseAttempted)
        {
            _feeshReleaseAttempted = true;
            try
            {
                var released = Dalamud.PluginInterface.GetIpcSubscriber<bool>(FeeshPrefix + "ReleaseHeldFish").InvokeFunc();
                if (!released)
                {
                    _feeshStatus = "WahTools did not confirm the fish hold release; other automation is parked.";
                    GatherBuddy.Log.Warning($"[AutoGather] {_feeshStatus}");
                    return;
                }
            }
            catch (Exception ex)
            {
                _feeshStatus = "WahTools fish hold release failed; other automation is parked.";
                GatherBuddy.Log.Warning($"[AutoGather] {_feeshStatus} {ex.Message}");
                return;
            }

            var remaining = _plugin.AutoGatherListsManager.GetRemainingDemand(_feeshTarget.Item);
            GatherBuddy.Log.Information($"[AutoGather] WahTools trip settled: fish={trip.FishId}; done={trip.Completed}; remaining={remaining}; cancelled={trip.CancellationRequested}.");
            _feeshTrip = null;
            _feeshTarget = default;
            _feeshSettledAt = now;
            _nextAutoRetainerQuitFishingAttemptAt = 0;
            _activeItemList.ForceRefresh();
            _plugin.AutoGatherListsManager.RemoveCompletedItemsFromLists();
            if (!trip.CancellationRequested && remaining > 0)
                AbortAutoGather($"WahTools fishing ended with {remaining} still missing. Check Feesh before restarting.");
            else
                AutoStatus = Enabled ? "WahTools fishing settled; refreshing gather targets..." : "Idle...";
            return;
        }

        if (trip.Completed.HasValue && !_feeshReleaseAttempted)
            _feeshStatus = "Waiting for the character, rod, and travel to settle.";
        else if (trip.StopRequested && !trip.Completed.HasValue && now - _feeshStopAt >= 30000)
            _feeshStatus = "WahTools shutdown did not settle; other automation is parked.";
        else if (trip.Accepted && !trip.CancellationRequested && !trip.Completed.HasValue && now >= _feeshNextStatusAt)
        {
            _feeshNextStatusAt = now + 1000;
            try { _feeshStatus = Dalamud.PluginInterface.GetIpcSubscriber<string>(FeeshPrefix + "CatchStatus").InvokeFunc(); }
            catch { _feeshStatus = "WahTools IPC unavailable; waiting for confirmed completion."; }
        }
        AutoStatus = $"WahTools · {_feeshTarget.Item.Name[GatherBuddy.Language]}: {_feeshStatus}";
    }

    private void DisposeFeesh()
    {
        try
        {
            UpdateFeeshTrip(cancel: true);
            if (HasFeeshTrip)
                GatherBuddy.Log.Warning("[AutoGather] Unloading before WahTools settled; confirm Feesh is idle before starting another run.");
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[AutoGather] Could not settle WahTools during unload: {ex.Message}");
        }
        finally
        {
            _feeshCompletion?.Unsubscribe(OnFeeshCompleted);
        }
    }
}
