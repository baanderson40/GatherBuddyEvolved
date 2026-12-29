using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GatherBuddy.Marketboard;

/// <summary>Three attempts per fetch: 2 s then 4 s backoff, or the server's Retry-After when it fits the budget.</summary>
public static class UniversalisRetryPolicy
{
    public const int MaxAttempts = 3;
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(10);

    /// <summary>Timeouts, rate limits and server-side failures; other 4xx responses are permanent.</summary>
    public static bool IsTransient(HttpStatusCode status)
        => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>Delay before the next attempt after <paramref name="failedAttempt"/> (0-based) failed, or null to give up.</summary>
    public static TimeSpan? NextDelay(int failedAttempt, TimeSpan? retryAfter)
    {
        if (failedAttempt >= MaxAttempts - 1) return null;
        var backoff = TimeSpan.FromSeconds(2 * (failedAttempt + 1));
        if (retryAfter is not { } requested) return backoff;
        if (requested > MaxRetryAfter) return null;
        return requested > backoff ? requested : backoff;
    }
}

public sealed class UniversalisService : IMarketDataSource, IDisposable
{
    private const int MaxResponseBytes = 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _throttle = new(3, 3);

    /// <summary>Backoff delay; tests replace it to avoid real waits.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public UniversalisService(HttpClient? client = null)
    {
        _http = client ?? new HttpClient();
        _ownsClient = client == null;
        if (_ownsClient) _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "GatherBuddyReborn-Vulcan");
    }

    public async Task<MarketItemData> FetchAsync(MarketCatalogItem item, MarketTarget target, CancellationToken cancellationToken)
    {
        // Fetch each requested quality independently so cheap NQ stacks cannot crowd HQ out.
        var singleQuality = target.HqFilter;
        var first = await FetchQuality(item.ItemId, target, item.CanBeHq ? singleQuality ?? false : null, cancellationToken).ConfigureAwait(false);
        var second = item.CanBeHq && singleQuality == null
            ? await FetchQuality(item.ItemId, target, true, cancellationToken).ConfigureAwait(false) : null;
        return new MarketItemData
        {
            ItemId = item.ItemId, ItemName = item.Name, IconId = item.IconId,
            Listings = first.Listings.Concat(second?.Listings ?? Enumerable.Empty<MarketListing>()).ToList(),
            SourceUpdatedAt = Latest(first.SourceUpdatedAt, second?.SourceUpdatedAt),
        };
    }

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b)
        => a == null ? b : b == null ? a : a > b ? a : b;

    private async Task<MarketItemData> FetchQuality(uint itemId, MarketTarget target, bool? hq, CancellationToken ct)
    {
        var quality = hq.HasValue ? $"&hq={(hq.Value ? 1 : 0)}" : string.Empty;
        var url = $"https://universalis.app/api/v2/{Uri.EscapeDataString(target.ApiScope)}/{itemId}?listings={target.ListingLimit}&entries=0{quality}";
        var nextDelay = TimeSpan.Zero;
        for (var attempt = 0; ; attempt++)
        {
            if (attempt > 0) await Delay(nextDelay, ct).ConfigureAwait(false);
            await _throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new InvalidDataException("Universalis has no data for this item/scope (HTTP 404).");
                if (!response.IsSuccessStatusCode)
                {
                    var status = response.StatusCode;
                    var retryAfter = response.Headers.RetryAfter is { } header
                        ? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null)
                        : null;
                    if (UniversalisRetryPolicy.IsTransient(status)
                        && UniversalisRetryPolicy.NextDelay(attempt, retryAfter) is { } wait)
                    {
                        nextDelay = wait;
                        continue;
                    }
                    throw new HttpRequestException(retryAfter is { } ra && ra > UniversalisRetryPolicy.MaxRetryAfter
                        ? $"Universalis is rate limiting (HTTP {(int)status}); retry after {ra.TotalSeconds:0} s."
                        : $"Universalis returned HTTP {(int)status}.", null, status);
                }
                if (response.Content.Headers.ContentLength > MaxResponseBytes)
                    throw new InvalidDataException("Market response exceeds size limit.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxResponseBytes) throw new InvalidDataException("Market response exceeds size limit.");
                    buffer.Write(chunk, 0, read);
                }
                return Parse(buffer.ToArray(), itemId, target);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                nextDelay = UniversalisRetryPolicy.NextDelay(attempt, null)
                    ?? throw new TimeoutException("Universalis request timed out.");
            }
            // Network failure (no HTTP status): retry. Status failures were classified above.
            catch (HttpRequestException ex) when (ex.StatusCode == null && UniversalisRetryPolicy.NextDelay(attempt, null) is { } wait)
            {
                nextDelay = wait;
            }
            finally { _throttle.Release(); }
        }
    }

    public static MarketItemData Parse(byte[] json, uint expectedItemId, MarketTarget target)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("itemID", out var id) || id.GetUInt32() != expectedItemId)
            throw new InvalidDataException("Universalis response item did not match request.");
        if (!root.TryGetProperty("listings", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Universalis response has no listings array.");
        var listings = new List<MarketListing>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("pricePerUnit", out var price) || !price.TryGetInt32(out var unitPrice) || unitPrice <= 0
             || !row.TryGetProperty("quantity", out var quantity) || !quantity.TryGetInt32(out var count) || count <= 0) continue;
            var world = row.TryGetProperty("worldName", out var worldName) && worldName.ValueKind == JsonValueKind.String
                ? worldName.GetString() : null;
            listings.Add(new MarketListing
            {
                ListingId = row.TryGetProperty("listingID", out var listingId)
                    ? listingId.ValueKind == JsonValueKind.Number && listingId.TryGetUInt64(out var numericId) ? numericId
                    : listingId.ValueKind == JsonValueKind.String && ulong.TryParse(listingId.GetString(), out var stringId) ? stringId : 0
                    : 0,
                PricePerUnit = unitPrice, Quantity = count,
                IsHq = row.TryGetProperty("hq", out var hq) && hq.ValueKind == JsonValueKind.True,
                WorldName = string.IsNullOrEmpty(world) ? target.IsWorld ? target.Name : "Unknown world" : world,
                DataCenter = target.DataCenter,
            });
        }
        DateTimeOffset? uploaded = null;
        if (root.TryGetProperty("lastUploadTime", out var timestamp) && timestamp.TryGetInt64(out var milliseconds) && milliseconds > 0)
        {
            try { uploaded = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds); }
            catch (ArgumentOutOfRangeException) { }
        }
        return new MarketItemData { ItemId = expectedItemId, Listings = listings, SourceUpdatedAt = uploaded };
    }

    // Owner waits for cancelled requests before disposing the HTTP/semaphore resources.
    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
        _throttle.Dispose();
    }
}
