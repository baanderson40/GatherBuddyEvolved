using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using GatherBuddy.Marketboard;

namespace GatherBuddy.Plugin;

internal sealed class MarketboardOrderOperations(Func<IMarketboardOrderPort> createPort) : IDisposable
{
    public const int Version = 1;
    private const int HistoryLimit = 128;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record IpcRequest(int Version, string? Caller, string? RequestId, uint ItemId, uint Quantity,
        uint MaximumGil, string? Quality, string? Scope);
    private readonly record struct RequestKey(string Caller, string RequestId);
    private sealed record Entry(MarketboardOrder Order, RequestKey? Key);
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<Guid, Entry> _operations = [];
    private readonly Dictionary<RequestKey, MarketboardOrder> _requests = [];
    private readonly Queue<Guid> _history = [];
    private MarketboardOrder? _active;
    private MarketboardOrder? _lastCommand;
    private bool _disposed;
    public Action<string>? Announce { get; init; }

    public string Start(string requestJson)
    {
        IpcRequest? input;
        try
        {
            input = requestJson is { Length: > 0 and <= 4096 }
                ? JsonSerializer.Deserialize<IpcRequest>(requestJson, JsonOptions)
                : null;
        }
        catch (JsonException)
        {
            return Reject("InvalidRequest", "Invalid Market Board request JSON.");
        }

        if (input == null || input.Version != Version || input.Caller?.Trim() is not { Length: > 0 and <= 128 } caller
            || input.RequestId?.Trim() is not { Length: > 0 and <= 128 } requestId
            || input.ItemId == 0 || input.Quantity == 0 || input.MaximumGil == 0
            || input.Scope != null && input.Scope.Trim() is not { Length: > 0 and <= 64 })
            return Reject("InvalidRequest", "Provide version 1, caller, requestId, itemId, positive quantity and maximumGil, and optional quality and scope.");
        var quality = input.Quality?.Trim().ToLowerInvariant();
        if (quality is not (null or "nq" or "hq")) return Reject("InvalidRequest", "Quality must be nq or hq.");
        var request = new MarketboardOrderRequest(input.ItemId.ToString(CultureInfo.InvariantCulture), input.Quantity,
            input.MaximumGil, quality == "hq", input.Scope?.Trim().ToLowerInvariant());
        var key = new RequestKey(caller, requestId);

        lock (_gate)
        {
            if (_disposed) return Reject("Unavailable", "Market Board purchase IPC is shutting down.");
            if (_requests.TryGetValue(key, out var existing))
                return existing.Request == request
                    ? Serialize(new { accepted = true, duplicate = true, operationId = existing.Id, phase = existing.View.Phase })
                    : Reject("RequestConflict", "That caller and requestId already identify a different request.");
            if (!TryStart(request, key, out var order, out var code, out var reason)) return Reject(code, reason);
            return Serialize(new { accepted = true, duplicate = false, operationId = order!.Id, phase = order.View.Phase });
        }
    }

    public bool StartCommand(MarketboardOrderRequest request, out string reason)
    {
        lock (_gate) return TryStart(request, null, out _, out _, out reason);
    }

    // Caller holds _gate. Native work is only driven by Update, outside the lock.
    private bool TryStart(MarketboardOrderRequest request, RequestKey? key, out MarketboardOrder? order, out string code, out string reason)
    {
        order = null;
        if (_disposed)
        {
            code = "Unavailable";
            reason = "Market Board purchasing is shutting down.";
            return false;
        }
        if (_active is { View.Outcome: null })
        {
            code = "Busy";
            reason = "Another command or IPC Market Board purchase is active.";
            return false;
        }
        while (_history.Count >= HistoryLimit)
        {
            var id = _history.Dequeue();
            if (_operations.Remove(id, out var entry) && entry.Key is { } oldKey) _requests.Remove(oldKey);
        }
        order = new(request, createPort(), fromCommand: key == null);
        order.Finished += view => Announce?.Invoke($"Market Board purchase {view.Outcome?.ToString().ToLowerInvariant()}: {view.Message}");
        _operations.Add(order.Id, new(order, key));
        _history.Enqueue(order.Id);
        _active = order;
        if (key is { } ipcKey) _requests.Add(ipcKey, order);
        else _lastCommand = order;
        code = reason = string.Empty;
        return true;
    }

    public string GetStatus(string operationId)
    {
        if (!Guid.TryParse(operationId, out var id)) return Serialize(new { found = false, errorCode = "InvalidOperationId" });
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var entry)) return Serialize(new { found = false, errorCode = "NotFound" });
            return Serialize(new { found = true, cancelRequested = entry.Order.CancelRequested, status = entry.Order.View });
        }
    }

    public string GetResult(string operationId)
    {
        if (!Guid.TryParse(operationId, out var id)) return Serialize(new { found = false, errorCode = "InvalidOperationId" });
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var entry)) return Serialize(new { found = false, errorCode = "NotFound" });
            var view = entry.Order.View;
            return view.Outcome.HasValue
                ? Serialize(new { found = true, available = true, operationId = id, result = view })
                : Serialize(new { found = true, available = false, operationId = id, phase = view.Phase });
        }
    }

    public string Cancel(string operationId)
    {
        if (!Guid.TryParse(operationId, out var id)) return Reject("InvalidOperationId", "Invalid operation ID.");
        lock (_gate)
        {
            if (!_operations.TryGetValue(id, out var entry)) return Reject("NotFound", "Unknown Market Board operation.");
            if (entry.Order.View.Outcome.HasValue) return Reject("AlreadyFinished", "Market Board operation has already finished.");
            entry.Order.Cancel();
            return Serialize(new { accepted = true, operationId = id, cancelRequested = true });
        }
    }

    public MarketboardOrderView? CommandStatus()
    {
        lock (_gate) return _lastCommand?.View;
    }

    public bool CancelCommand()
    {
        lock (_gate)
        {
            if (_lastCommand is not { View.Outcome: null } order) return false;
            order.Cancel();
            return true;
        }
    }

    public void Update(Action<MarketboardOrderView> onCommandUpdate)
    {
        MarketboardOrder? order;
        lock (_gate) order = _disposed ? null : _active;
        if (order == null || order.View.Outcome.HasValue) return;
        var before = order.View;
        order.Tick(_clock.Elapsed);
        var after = order.View;
        if (order.FromCommand && after.Phase != before.Phase
            && after.Phase is MarketboardOrderPhase.Searching or MarketboardOrderPhase.Travelling or MarketboardOrderPhase.Finished)
            onCommandUpdate(after);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _active?.Cancel();
        }
    }

    private static string Reject(string code, string reason) => Serialize(new { accepted = false, errorCode = code, error = reason });
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
}
