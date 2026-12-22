using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using GatherBuddy.Marketboard;

namespace GatherBuddy.Plugin;

public sealed class GatherBuddyIpc : IDisposable
{
    public const int IpcVersion = 2;

    private readonly GatherBuddy _plugin;
    internal VendorPurchaseIpcOperations VendorPurchases { get; }
    internal CraftingListIpcOperations CraftingLists { get; } = new();
    internal MarketboardOrderOperations MarketboardOrders { get; } = new(() => new MarketboardOrderPort()) { Announce = message => Communicator.Print(message) };
    private readonly EzIPCDisposalToken[] _ipcTokens;
    private int _disposed;

    private bool IsDisposed
        => Volatile.Read(ref _disposed) != 0;

    public GatherBuddyIpc(GatherBuddy plugin)
    {
        _plugin = plugin;
        VendorPurchases = new(payload => VendorPurchaseCompleted?.Invoke(payload));
        _ipcTokens = EzIPC.Init(this, GatherBuddy.IpcNamespace, aliasPrefix: GatherBuddy.LegacyIpcNamespace);
        Debug.Assert(AutoGatherWaiting != null);
        Debug.Assert(AutoGatherEnabledChanged != null);
        Debug.Assert(VendorPurchaseCompleted != null);
    }

#pragma warning disable CA1822 // Mark members as static
    [EzIPC]
    public int Version()
        => IpcVersion;

    [EzIPC("VendorPurchase.Version")]
    public int VendorPurchaseVersion()
        => 1;

    [EzIPC("CraftingList.Version")]
    public int CraftingListVersion()
        => 1;

    [EzIPC("CraftingList.Start")]
    public string StartCraftingList(int listId)
        => CraftingLists.Start(listId);

    [EzIPC("CraftingList.GetStartStatus")]
    public string GetCraftingListStartStatus(string operationId)
        => CraftingLists.GetStatus(operationId);

    [EzIPC("CraftingRun.Version")]
    public int CraftingRunVersion() => 2;

    [EzIPC("CraftingRun.StartFolder")]
    public string StartFolder(string folderPath, bool includeSubfolders) => CraftingLists.StartFolder(folderPath, includeSubfolders);

    [EzIPC("CraftingRun.StartRecipe")]
    public string StartRecipe(uint recipeId, int quantity) => CraftingLists.StartRecipe(recipeId, quantity);

    [EzIPC("CraftingRun.GetStatus")]
    public string GetCraftingRunStatus(string operationId) => CraftingLists.GetRun(operationId, result: false);

    [EzIPC("CraftingRun.GetResult")]
    public string GetCraftingRunResult(string operationId) => CraftingLists.GetRun(operationId, result: true);

    [EzIPC("CraftingRun.Cancel")]
    public string CancelCraftingRun(string operationId) => CraftingLists.CancelRun(operationId);

    [EzIPC("VendorPurchase.Start")]
    public string StartVendorPurchase(string requestJson)
        => VendorPurchases.Start(requestJson);

    [EzIPC("VendorPurchase.StartWithBudget")]
    public string StartBudgetedVendorPurchase(string requestJson)
        => VendorPurchases.StartWithBudget(requestJson);

    [EzIPC("VendorPurchase.GetStatus")]
    public string GetVendorPurchaseStatus(string operationId)
        => VendorPurchases.GetStatus(operationId);

    [EzIPC("VendorPurchase.GetResult")]
    public string GetVendorPurchaseResult(string operationId)
        => VendorPurchases.GetResult(operationId);

    [EzIPC("VendorPurchase.Cancel")]
    public string CancelVendorPurchase(string operationId)
        => VendorPurchases.Cancel(operationId);

    [EzIPC("MarketboardPurchase.Version")]
    public int MarketboardPurchaseVersion() => MarketboardOrderOperations.Version;

    [EzIPC("MarketboardPurchase.Start")]
    public string StartMarketboardPurchase(string requestJson) => MarketboardOrders.Start(requestJson);

    [EzIPC("MarketboardPurchase.GetStatus")]
    public string GetMarketboardPurchaseStatus(string operationId) => MarketboardOrders.GetStatus(operationId);

    [EzIPC("MarketboardPurchase.GetResult")]
    public string GetMarketboardPurchaseResult(string operationId) => MarketboardOrders.GetResult(operationId);

    [EzIPC("MarketboardPurchase.Cancel")]
    public string CancelMarketboardPurchase(string operationId) => MarketboardOrders.Cancel(operationId);

    public void UpdateVendorPurchases()
    {
        VendorPurchases.Update();
        CraftingLists.Update();
    }

    [EzIPC]
    public uint Identify(string text)
    {
        if (IsDisposed)
        {
            return 0;
        }

        var identificator = _plugin.Executor?.Identificator;
        return identificator?.IdentifyGatherable(text)?.ItemId
         ?? identificator?.IdentifyFish(text)?.ItemId ?? 0;
    }

    [EzIPC("Gather.Start")]
    public string StartGatheringTrip(uint itemId, string mode)
    {
        if (!Dalamud.Framework.IsInFrameworkUpdateThread)
            return JsonSerializer.Serialize(new { accepted = false, itemId, mode, reason = "Call Gather.Start on the Dalamud framework thread." });
        try
        {
            var accepted = _plugin.Executor.TryStartGatherTrip(itemId, mode, out var reason);
            return JsonSerializer.Serialize(new { accepted, itemId, mode, reason });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { accepted = false, itemId, mode, reason = ex.GetBaseException().Message });
        }
    }

    [EzIPC]
    public bool IsAutoGatherEnabled()
        => !IsDisposed && GatherBuddy.AutoGather?.Enabled == true;

    [EzIPC]
    public string GetAutoGatherStatusText()
        => IsDisposed ? string.Empty : GatherBuddy.AutoGather?.AutoStatus ?? string.Empty;

    [EzIPC]
    public void SetAutoGatherEnabled(bool enabled)
    {
        if (IsDisposed || GatherBuddy.AutoGather == null)
        {
            return;
        }

        GatherBuddy.AutoGather.Enabled = enabled;
    }

    [EzIPC]
    public bool TrySetAutoGatherEnabled(bool enabled)
    {
        SetAutoGatherEnabled(enabled);
        return IsAutoGatherEnabled() == enabled;
    }

    [EzIPC]
    public bool IsAutoGatherWaiting()
        => !IsDisposed && GatherBuddy.AutoGather?.Waiting == true;

    [EzIPCEvent]
    public Action AutoGatherWaiting;

    [EzIPCEvent]
    public Action<bool> AutoGatherEnabledChanged;

    [EzIPCEvent("VendorPurchase.Completed")]
    public Action<string> VendorPurchaseCompleted;

#pragma warning restore CA1822 // Mark members as static

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        VendorPurchases.Dispose();
        CraftingLists.Dispose();
        MarketboardOrders.Dispose();

        foreach (var token in _ipcTokens)
        {
            try
            {
                token.Dispose();
            }
            catch (Exception ex)
            {
                GatherBuddy.Log?.Error($"[GatherBuddyIpc] Error while unregistering IPC provider: {ex}");
            }
        }

        AutoGatherWaiting = null!;
        AutoGatherEnabledChanged = null!;
        VendorPurchaseCompleted = null!;
    }
}
