using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using GatherBuddy.Automation;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;
using GatherBuddy.Vulcan.Vendors;

namespace GatherBuddy.Crafting;

internal sealed class MobHuntService : IDisposable
{
    private const string Prefix = "WahTools.Hunter.";
    private ICallGateSubscriber<uint, bool, object>? _completion;
    private MobHuntRun? _run;
    private ulong _character;
    private Guid _owner;
    private uint _item;
    private int _target;
    private int _baseline;
    private int _have;
    private string _name = "";
    private string _hunterStatus = "";
    private long _nextStatus;
    private long _nextInventory;
    private long _readySince;
    // Respawn loop: Hunter finished short; wait, then hunt the same mob again for the same target.
    private long _respawnAt;
    private bool _respawnParked;
    private int _round;
    private int _roundStartHave;
    private int _barrenRounds;
    public Guid? Owner => _run == null ? null : _owner;
    public bool Active => _run != null;
    public string Status { get; private set; } = "";

    /// <summary>Item name and how many of the needed drops the active hunt has collected, for compact displays.</summary>
    public (string Name, int Acquired, int Needed)? Progress
        => _run is { Accepted: true, StopWanted: false } && _have >= 0
            ? (_name, Math.Max(0, _have - _baseline), _target - _baseline)
            : null;
    public static bool Available => Dalamud.PluginInterface.GetIpcSubscriber<uint, int, bool>(Prefix + "Hunt").HasFunction
        && Dalamud.PluginInterface.GetIpcSubscriber<bool>(Prefix + "Stop").HasFunction
        && Dalamud.PluginInterface.GetIpcSubscriber<string>(Prefix + "HuntStatus").HasFunction;
    public static bool HunterIdle
    {
        get
        {
            try { return ReadHunterStatus() == "Idle"; }
            catch (Exception) { return false; }
        }
    }

    public bool TryStart(Guid owner, uint mob, uint item, string name, int shortage, bool manual)
    {
        if (Active) return false;
        if (shortage <= 0 || !Available || !MarketboardTravelIntegration.CanStartAutomation(false)
            || GatherBuddy.AutoRetainerIntegration?.CanStartAutomation(false) == false
            || GatherBuddy.AutoGather.Enabled || GatherBuddy.CollectableManager.IsRunning
            || GatherBuddy.VendorBuyListManager.IsBusy || GatherBuddy.VendorPurchaseManager.IsRunning
            || GatherBuddy.VendorNavigator.IsActive || !VendorInteractionHelper.IsReadyToLeaveVendor()
            || manual && (CraftingGatherBridge.IsQueueActive || CraftingGatherBridge.HasAcquisitionOwnership || CraftingGatherBridge.HasFolderRun)
            || !PlayerReady() || !CraftingQueueProcessor.TryCaptureCraftInventory([item], out var inventory))
        {
            Status = "Hunter unavailable or the player is not ready to start another activity.";
            return false;
        }
        var character = Dalamud.PlayerState.ContentId;
        if (character == 0) return false;

        try
        {
            if (ReadHunterStatus() != "Idle")
            {
                Status = "WahTools Hunter is already active.";
                return false;
            }
            if (_completion == null)
            {
                var completion = Dalamud.PluginInterface.GetIpcSubscriber<uint, bool, object>(Prefix + "HuntDone");
                completion.Subscribe(OnDone);
                _completion = completion;
            }
        }
        catch (Exception ex)
        {
            Status = $"Could not reach WahTools Hunter: {ex.Message}";
            return false;
        }

        _character = character;
        _stopForAutoRetainer = false;
        _interrupted = null;
        _owner = owner;
        _item = item;
        _mob = mob;
        _name = name;
        _baseline = inventory[item].NQ;
        _target = checked(_baseline + shortage);
        _run = new(mob, _target);
        _readySince = _nextStatus = _nextInventory = 0;
        _have = _baseline;
        _hunterStatus = "";
        _respawnAt = 0;
        _respawnParked = false;
        _round = 1;
        _roundStartHave = _baseline;
        _barrenRounds = 0;
        var run = _run;
        bool accepted;
        try
        {
            accepted = Dalamud.PluginInterface.GetIpcSubscriber<uint, int, bool>(Prefix + "Hunt").InvokeFunc(mob, MobHuntRun.KillCap);
        }
        catch (Exception ex)
        {
            Status = $"Hunter start outcome uncertain; automation parked: {ex.Message}";
            GatherBuddy.Log.Warning($"[Mob Hunt] {Status}");
            return true;
        }

        if (!accepted && !run.Accepted)
        {
            _run = null;
            Status = "WahTools Hunter refused the request. Check your Hunter settings and the WahTools log.";
            if (!manual)
                Communicator.PrintError($"[Gather Buddy Evolved] Skipped hunting {name}: WahTools Hunter refused to start. Check your Hunter settings and the WahTools log.");
            return false;
        }

        run.Accepted = true;
        Status = $"Hunting for {shortage} × {name} (limit {MobHuntRun.KillCap} kills).";
        return true;
    }

    private bool _stopForAutoRetainer;
    private (Guid Owner, uint Item, uint Mob)? _interrupted;
    private uint _mob;

    public void RequestStop(Guid? owner = null, bool forAutoRetainer = false)
    {
        if (_run == null || owner.HasValue && owner != _owner) return;
        _run.StopWanted = true;
        if (forAutoRetainer) _stopForAutoRetainer = true;
    }

    /// <summary>Item of this owner's hunt that AutoRetainer stopped, so the acquisition can resume it. Read once.</summary>
    public (uint Item, uint Mob)? TakeInterrupted(Guid owner)
    {
        if (_interrupted is not { } hit || hit.Owner != owner) return null;
        _interrupted = null;
        return (hit.Item, hit.Mob);
    }

    private void OnDone(uint mob, bool done) => _run?.ObserveDone(mob, done);

    private static string ReadHunterStatus()
        => Dalamud.PluginInterface.GetIpcSubscriber<string>(Prefix + "HuntStatus").InvokeFunc();

    private static bool PlayerReady()
        => CraftingQueueProcessor.GetPlayerInventoryAvailability() == PlayerInventoryAvailability.Ready
            && !Dalamud.Conditions[ConditionFlag.InCombat] && !Dalamud.Conditions[ConditionFlag.Casting]
            && !Dalamud.Conditions[ConditionFlag.Gathering] && !Dalamud.Conditions[ConditionFlag.Crafting]
            && (!Lifestream.Enabled || !Lifestream.IsBusy())
            && !VNavmesh.IsNavigationBusy();

    public void Tick()
    {
        var run = _run;
        if (run == null || _character != Dalamud.PlayerState.ContentId) return;
        var now = Environment.TickCount64;
        if (_respawnAt != 0)
        {
            TickRespawnWait(run, now);
            return;
        }
        if (now >= _nextStatus)
        {
            _nextStatus = now + 500;
            try { _hunterStatus = ReadHunterStatus(); }
            catch (Exception) { _hunterStatus = "Hunter IPC unavailable; waiting for confirmed completion."; }
        }
        if (now >= _nextInventory)
        {
            _nextInventory = now + 250;
            _have = CraftingQueueProcessor.TryCaptureCraftInventory([_item], out var inventory) ? inventory[_item].NQ : -1;
        }
        var have = _have;
        var inCombat = Dalamud.Conditions[ConditionFlag.InCombat];
        if (run.ObserveInventory(have, inCombat || !Dalamud.ClientState.IsLoggedIn || Dalamud.Objects.LocalPlayer == null
                || Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51]
                || Dalamud.Conditions[ConditionFlag.Casting] || _hunterStatus == "Idle" || !Available))
        {
            try
            {
                if (!Dalamud.PluginInterface.GetIpcSubscriber<bool>(Prefix + "Stop").InvokeFunc())
                    GatherBuddy.Log.Warning("[Mob Hunt] Hunter refused Stop; waiting for confirmed completion.");
            }
            catch (Exception ex)
            {
                GatherBuddy.Log.Warning($"[Mob Hunt] Stop outcome uncertain: {ex.Message}");
            }
        }

        if (!run.Completed.HasValue || _hunterStatus != "Idle" || !PlayerReady() || have < 0)
        {
            _readySince = 0;
            if (run.Accepted)
                Status = run.StopWanted
                    ? inCombat ? "Waiting for combat to end before stopping Hunter." : $"Waiting for Hunter to settle: {_hunterStatus}"
                    : $"Hunting {_name}: {Math.Max(0, have - _baseline)}/{_target - _baseline} acquired. {_hunterStatus}";
            return;
        }
        // Let the last loot and movement updates land before recapturing the material plan.
        if (_readySince == 0) _readySince = now;
        if (now - _readySince < 750) return;
        Status = $"Hunter settled: {Math.Max(0, have - _baseline)} × {_name} acquired; {Math.Max(0, _target - have)} still missing.";
        GatherBuddy.Log.Information($"[Mob Hunt] {Status}");
        _barrenRounds = MobHuntRespawn.NextBarrenRounds(_barrenRounds, have - _roundStartHave);
        if (MobHuntRespawn.ShouldRestart(run.StopWanted, have, _target, _barrenRounds))
        {
            // Keep the hunt (and its hold on other automation) while the mobs respawn.
            _respawnAt = now + MobHuntRespawn.WaitMs;
            _respawnParked = false;
            GatherBuddy.Log.Information($"[Mob Hunt] Hunter finished round {_round} short; restarting in {MobHuntRespawn.WaitMs / 1000} s for respawns.");
            TickRespawnWait(run, now);
            return;
        }
        if (!run.StopWanted && have >= 0 && have < _target)
            GatherBuddy.Log.Information($"[Mob Hunt] {MobHuntRespawn.MaxBarrenRounds} rounds in a row found no {_name}; ending the hunt.");
        _interrupted = _stopForAutoRetainer && run.StopWanted ? (_owner, _item, _mob) : null;
        _stopForAutoRetainer = false;
        _run = null;
    }

    private void TickRespawnWait(MobHuntRun run, long now)
    {
        var acquired = $"{Math.Max(0, _have - _baseline)}/{_target - _baseline} {_name}";
        if (run.StopWanted)
        {
            Status = $"Hunt stopped while waiting for respawns: {acquired} acquired.";
            GatherBuddy.Log.Information($"[Mob Hunt] {Status}");
            EndHunt(run);
            return;
        }
        if (_respawnParked) return;
        if (now < _respawnAt)
        {
            Status = $"{acquired} — waiting {Math.Max(1, (_respawnAt - now + 999) / 1000)} s for respawns (round {_round + 1} next).";
            return;
        }
        if (RestartBlocker() is { } blocker)
        {
            Status = $"{acquired} — waiting to restart Hunter: {blocker}";
            return;
        }
        if (!CraftingQueueProcessor.TryCaptureCraftInventory([_item], out var inventory))
        {
            Status = $"{acquired} — waiting for inventory before restarting Hunter.";
            return;
        }
        _have = inventory[_item].NQ;
        if (_have >= _target)
        {
            Status = $"Hunter settled: {Math.Max(0, _have - _baseline)} × {_name} acquired; 0 still missing.";
            GatherBuddy.Log.Information($"[Mob Hunt] {Status}");
            EndHunt(run);
            return;
        }

        var next = new MobHuntRun(_mob, _target);
        _run = next;
        _respawnAt = 0;
        _round++;
        _roundStartHave = _have;
        _readySince = _nextStatus = _nextInventory = 0;
        _hunterStatus = "";
        bool accepted;
        try
        {
            accepted = Dalamud.PluginInterface.GetIpcSubscriber<uint, int, bool>(Prefix + "Hunt").InvokeFunc(_mob, MobHuntRun.KillCap);
        }
        catch (Exception ex)
        {
            // The request may have started a hunt: don't send another; the hunt stays parked until stopped.
            Status = $"Hunter restart outcome uncertain; automation parked: {ex.Message}";
            GatherBuddy.Log.Warning($"[Mob Hunt] {Status}");
            return;
        }
        if (!accepted && !next.Accepted)
        {
            // Pause instead of moving on to the Market Board; stopping the run releases it.
            _run = run;
            _respawnAt = now;
            _respawnParked = true;
            Status = $"{acquired}: WahTools Hunter refused to restart. Check Hunter's settings and log; stop the run to release it.";
            GatherBuddy.Log.Warning($"[Mob Hunt] {Status}");
            Communicator.PrintError($"[Gather Buddy Evolved] {Status}");
            return;
        }
        next.Accepted = true;
        Status = $"Hunting {_name} again (round {_round}): {Math.Max(0, _have - _baseline)}/{_target - _baseline} acquired.";
        GatherBuddy.Log.Information($"[Mob Hunt] {Status}");
    }

    private void EndHunt(MobHuntRun run)
    {
        _interrupted = _stopForAutoRetainer && run.StopWanted ? (_owner, _item, _mob) : null;
        _stopForAutoRetainer = false;
        _respawnAt = 0;
        _respawnParked = false;
        _run = null;
    }

    /// <summary>Why Hunter can't restart yet (other automation, readiness, Hunter busy), or null.</summary>
    private static string? RestartBlocker()
    {
        if (!Available) return "Hunter IPC unavailable.";
        if (GatherBuddy.AutoRetainerIntegration?.CanStartAutomation(false) == false) return "AutoRetainer is due.";
        if (GatherBuddy.AutoGather.Enabled || GatherBuddy.CollectableManager.IsRunning
            || GatherBuddy.VendorBuyListManager.IsBusy || GatherBuddy.VendorPurchaseManager.IsRunning
            || GatherBuddy.VendorNavigator.IsActive || !VendorInteractionHelper.IsReadyToLeaveVendor()
            || GatherBuddy.MarketboardTravel is { } travel && (travel.Coordinator.BlocksAutomation || travel.HasStandalonePurchase))
            return "other automation is active.";
        if (!PlayerReady()) return "player is busy.";
        try { return ReadHunterStatus() == "Idle" ? null : "Hunter is not idle."; }
        catch (Exception) { return "Hunter status unavailable."; }
    }

    public void Dispose()
    {
        RequestStop();
        try { Tick(); }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[Mob Hunt] Could not settle Hunter on unload: {ex.Message}");
        }
        finally
        {
            _completion?.Unsubscribe(OnDone);
            if (Active) GatherBuddy.Log.Warning("[Mob Hunt] Unloaded before Hunter settled; recover the hunt in WahTools.");
        }
    }
}
