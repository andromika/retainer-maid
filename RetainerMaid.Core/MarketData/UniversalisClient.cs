using System.Net;
using System.Text.Json;
using RetainerMaid.Core.Logging;

namespace RetainerMaid.Core.MarketData;

public sealed class UniversalisClient : IUniversalisClient
{
    private const string BaseUrl = "https://universalis.app/api/v2/aggregated";
    private const string HistoryBaseUrl = "https://universalis.app/api/v2/history";
    private const int HistoryEntriesWithinSeconds = 604_800; // 7 days

    private readonly HttpClient _httpClient;
    private readonly MarketDataSettings _settings;
    private readonly ILogSink _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _rateLimitGate = new(1, 1);
    private DateTimeOffset _nextAllowedRequestUtc = DateTimeOffset.MinValue;

    public UniversalisClient(
        HttpClient httpClient,
        MarketDataSettings? settings = null,
        ILogSink? log = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _settings = settings ?? new MarketDataSettings();
        _log = log ?? NullLogSink.Instance;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    public async Task<IReadOnlyDictionary<uint, MarketPriceRecord>> FetchPricesAsync(
        string worldOrDc,
        MarketScope scope,
        IReadOnlyCollection<uint> itemIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<uint, MarketPriceRecord>();
        if (string.IsNullOrWhiteSpace(worldOrDc) || scope == MarketScope.None || itemIds.Count == 0)
        {
            return results;
        }

        var distinctIds = itemIds.Where(id => id != 0).Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return results;
        }

        var batchSize = Math.Clamp(_settings.MaxBatchSize, 1, 100);
        foreach (var batch in distinctIds.Chunk(batchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var idList = string.Join(',', batch);
            var escapedScope = Uri.EscapeDataString(worldOrDc);

            // Use Universalis /api/v2/aggregated (same endpoint as PriceInsight) for true uncapped
            // dailySaleVelocity, minListing, recentPurchase, and averageSalePrice.
            var url = $"{BaseUrl}/{escapedScope}/{idList}";

            using var doc = await SendWithRetryAsync(url, cancellationToken).ConfigureAwait(false);
            if (doc is null)
            {
                continue;
            }

            var batchResults = new Dictionary<uint, MarketPriceRecord>();
            ParseResponse(doc.RootElement, worldOrDc, scope, nowUtc, batchResults);

            // Also fetch 7-day purchase history to compute outlier-filtered 3-day actual purchase
            // averages and verify whether items were actually bought within the last 7 days.
            var historyUrl = $"{HistoryBaseUrl}/{escapedScope}/{idList}?entriesWithin={HistoryEntriesWithinSeconds}";
            using var historyDoc = await SendWithRetryAsync(historyUrl, cancellationToken).ConfigureAwait(false);
            if (historyDoc is not null)
            {
                var historyByItem = ParseHistoryResponse(historyDoc.RootElement);
                ApplyPurchaseHistory(batchResults, historyByItem, worldOrDc, scope, nowUtc, _settings.MaxOverblownPriceMultiplier);
            }

            foreach (var (itemId, record) in batchResults)
            {
                results[itemId] = record;
            }
        }

        return results;
    }

    private async Task<JsonDocument?> SendWithRetryAsync(string url, CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, _settings.MaxRetryAttempts);
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            await WaitForRateLimitSlotAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                var isRetryable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (!isRetryable || attempt == maxAttempts - 1)
                {
                    _log.Warning($"Universalis returned HTTP {(int)response.StatusCode} for {url}");
                    return null;
                }

                var delay = response.Headers.RetryAfter?.Delta
                    ?? TimeSpan.FromMilliseconds(_settings.BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt));
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (attempt == maxAttempts - 1)
                {
                    _log.Warning($"Universalis request failed after {maxAttempts} attempts: {ex.Message}");
                    return null;
                }

                var delay = TimeSpan.FromMilliseconds(_settings.BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt));
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private async Task WaitForRateLimitSlotAsync(CancellationToken cancellationToken)
    {
        var rps = Math.Max(1, _settings.MaxRequestsPerSecond);
        var minInterval = TimeSpan.FromSeconds(1.0 / rps);

        await _rateLimitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_nextAllowedRequestUtc > now)
            {
                await _delayAsync(_nextAllowedRequestUtc - now, cancellationToken).ConfigureAwait(false);
                now = DateTimeOffset.UtcNow;
            }

            _nextAllowedRequestUtc = now + minInterval;
        }
        finally
        {
            _rateLimitGate.Release();
        }
    }

    private static void ParseResponse(
        JsonElement root,
        string scopeName,
        MarketScope scope,
        DateTimeOffset fetchedAtUtc,
        Dictionary<uint, MarketPriceRecord> output)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (root.TryGetProperty("results", out var resultsElement) && resultsElement.ValueKind == JsonValueKind.Array)
        {
            var scopeKey = scope == MarketScope.HomeWorld ? "world" : "dc";
            foreach (var itemElem in resultsElement.EnumerateArray())
            {
                if (itemElem.ValueKind == JsonValueKind.Object
                    && itemElem.TryGetProperty("itemId", out var aggIdProp)
                    && aggIdProp.TryGetUInt32(out var aggItemId))
                {
                    output[aggItemId] = ParseAggregatedItemRecord(aggItemId, itemElem, scopeKey, scopeName, scope, fetchedAtUtc);
                }
            }
            return;
        }

        if (root.TryGetProperty("items", out var itemsElement) && itemsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in itemsElement.EnumerateObject())
            {
                if (uint.TryParse(prop.Name, out var itemId) && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    output[itemId] = ParseItemRecord(itemId, prop.Value, scopeName, scope, fetchedAtUtc);
                }
            }
            return;
        }

        if (root.TryGetProperty("itemID", out var idProp) && idProp.TryGetUInt32(out var singleItemId))
        {
            output[singleItemId] = ParseItemRecord(singleItemId, root, scopeName, scope, fetchedAtUtc);
        }
    }

    private static MarketPriceRecord ParseAggregatedItemRecord(
        uint itemId,
        JsonElement elem,
        string scopeKey,
        string scopeName,
        MarketScope scope,
        DateTimeOffset fetchedAtUtc)
    {
        var hasNq = elem.TryGetProperty("nq", out var nqElem) && nqElem.ValueKind == JsonValueKind.Object;
        var hasHq = elem.TryGetProperty("hq", out var hqElem) && hqElem.ValueKind == JsonValueKind.Object;

        // Safety invariant: 0 or missing in Universalis means no active price/listing, never 0 gil.
        var minNq = hasNq ? ReadNestedPositiveInt(nqElem, "minListing", scopeKey, "price") : null;
        var minHq = hasHq ? ReadNestedPositiveInt(hqElem, "minListing", scopeKey, "price") : null;

        var avgNq = hasNq ? ReadNestedPositiveDouble(nqElem, "averageSalePrice", scopeKey, "price") : null;
        var avgHq = hasHq ? ReadNestedPositiveDouble(hqElem, "averageSalePrice", scopeKey, "price") : null;
        var avg = avgNq ?? avgHq;

        var recentPurchaseNqTs = hasNq ? ReadNestedTimestampUtc(nqElem, "recentPurchase", scopeKey, "timestamp") : null;
        var recentPurchaseHqTs = hasHq ? ReadNestedTimestampUtc(hqElem, "recentPurchase", scopeKey, "timestamp") : null;
        var lastPurchase = MaxTimestamp(recentPurchaseNqTs, recentPurchaseHqTs);

        var nqVel = hasNq ? ReadNestedNonNegativeDouble(nqElem, "dailySaleVelocity", scopeKey, "quantity") : null;
        var hqVel = hasHq ? ReadNestedNonNegativeDouble(hqElem, "dailySaleVelocity", scopeKey, "quantity") : null;
        double? regVel = (nqVel.HasValue || hqVel.HasValue)
            ? (nqVel ?? 0.0) + (hqVel ?? 0.0)
            : null;

        DateTimeOffset? lastUpload = null;
        if (elem.TryGetProperty("worldUploadTimes", out var uploadTimes) && uploadTimes.ValueKind == JsonValueKind.Array)
        {
            long maxMs = 0;
            foreach (var entry in uploadTimes.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("timestamp", out var tsProp)
                    && tsProp.TryGetInt64(out var tsMs)
                    && tsMs > maxMs)
                {
                    maxMs = tsMs;
                }
            }

            if (maxMs > 0)
            {
                lastUpload = DateTimeOffset.FromUnixTimeMilliseconds(maxMs);
            }
        }

        return new MarketPriceRecord
        {
            ItemId = itemId,
            Scope = scope,
            ScopeName = scopeName,
            MinPriceNq = minNq,
            MinPriceHq = minHq,
            CurrentAveragePrice = avg,
            LastPurchaseTimeUtc = lastPurchase,
            RegularSaleVelocity = regVel,
            NqSaleVelocity = nqVel,
            HqSaleVelocity = hqVel,
            LastUploadTimeUtc = lastUpload,
            FetchedAtUtc = fetchedAtUtc,
        };
    }

    private static Dictionary<uint, List<MarketPurchaseEntry>> ParseHistoryResponse(JsonElement root)
    {
        var byItem = new Dictionary<uint, List<MarketPurchaseEntry>>();
        if (root.ValueKind != JsonValueKind.Object)
        {
            return byItem;
        }

        if (root.TryGetProperty("items", out var itemsElem) && itemsElem.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in itemsElem.EnumerateObject())
            {
                if (uint.TryParse(prop.Name, out var itemId) && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    byItem[itemId] = ParseHistoryEntries(prop.Value);
                }
            }
            return byItem;
        }

        if (root.TryGetProperty("itemID", out var idProp) && idProp.TryGetUInt32(out var singleItemId))
        {
            byItem[singleItemId] = ParseHistoryEntries(root);
        }

        return byItem;
    }

    private static List<MarketPurchaseEntry> ParseHistoryEntries(JsonElement itemElem)
    {
        var list = new List<MarketPurchaseEntry>();
        if (!itemElem.TryGetProperty("entries", out var entriesElem) || entriesElem.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var entry in entriesElem.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var price = ReadPositiveInt(entry, "pricePerUnit");
            if (!price.HasValue)
            {
                continue;
            }

            var ts = ReadTimestampUtc(entry, "timestamp");
            if (!ts.HasValue)
            {
                continue;
            }

            var isHq = entry.TryGetProperty("hq", out var hqProp) && hqProp.ValueKind == JsonValueKind.True;
            var qty = ReadPositiveInt(entry, "quantity") ?? 1;
            list.Add(new MarketPurchaseEntry(isHq, price.Value, qty, ts.Value));
        }

        return list;
    }

    private static void ApplyPurchaseHistory(
        Dictionary<uint, MarketPriceRecord> batchResults,
        Dictionary<uint, List<MarketPurchaseEntry>> historyByItem,
        string scopeName,
        MarketScope scope,
        DateTimeOffset nowUtc,
        double maxOverblownMultiplier)
    {
        foreach (var (itemId, entries) in historyByItem)
        {
            batchResults.TryGetValue(itemId, out var existing);
            var stats = MarketPurchaseStats.Compute(
                entries,
                nowUtc,
                existing?.CurrentAveragePrice,
                existing?.CurrentAveragePrice,
                maxOverblownMultiplier);

            if (existing is null)
            {
                if (!stats.AveragePurchasePrice3Days.HasValue && !stats.FilteredAveragePrice7Days.HasValue)
                {
                    continue;
                }

                batchResults[itemId] = new MarketPriceRecord
                {
                    ItemId = itemId,
                    Scope = scope,
                    ScopeName = scopeName,
                    CurrentAveragePrice = stats.FilteredAveragePrice7Days,
                    AveragePurchasePrice3DaysNq = stats.AveragePurchasePrice3DaysNq,
                    AveragePurchasePrice3DaysHq = stats.AveragePurchasePrice3DaysHq,
                    AveragePurchasePrice3Days = stats.AveragePurchasePrice3Days,
                    LastPurchaseTimeUtc = stats.LastPurchaseTimeUtc,
                    FetchedAtUtc = nowUtc,
                };
                continue;
            }

            // If history returned actual entries in the 7-day window, prefer the filtered stats;
            // otherwise retain any older recentPurchase timestamp from the aggregated response.
            var lastPurchase = entries.Count > 0
                ? stats.LastPurchaseTimeUtc
                : existing.LastPurchaseTimeUtc;

            batchResults[itemId] = new MarketPriceRecord
            {
                ItemId = existing.ItemId,
                Scope = existing.Scope,
                ScopeName = existing.ScopeName,
                MinPriceNq = existing.MinPriceNq,
                MinPriceHq = existing.MinPriceHq,
                CurrentAveragePrice = stats.FilteredAveragePrice7Days ?? existing.CurrentAveragePrice,
                AveragePurchasePrice3DaysNq = stats.AveragePurchasePrice3DaysNq,
                AveragePurchasePrice3DaysHq = stats.AveragePurchasePrice3DaysHq,
                AveragePurchasePrice3Days = stats.AveragePurchasePrice3Days,
                LastPurchaseTimeUtc = lastPurchase,
                RegularSaleVelocity = existing.RegularSaleVelocity,
                NqSaleVelocity = existing.NqSaleVelocity,
                HqSaleVelocity = existing.HqSaleVelocity,
                LastUploadTimeUtc = existing.LastUploadTimeUtc,
                FetchedAtUtc = existing.FetchedAtUtc,
            };
        }
    }

    private static DateTimeOffset? ReadNestedTimestampUtc(JsonElement parent, string section, string scopeKey, string field)
    {
        if (!TryGetNestedProperty(parent, section, scopeKey, out var scopeElem))
        {
            return null;
        }

        return ReadTimestampUtc(scopeElem, field);
    }

    private static DateTimeOffset? ReadTimestampUtc(JsonElement elem, string propName)
    {
        if (!elem.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out var raw) || raw <= 0)
        {
            return null;
        }

        // Universalis aggregated recentPurchase uses Unix milliseconds, while history entries use Unix seconds.
        return raw >= 100_000_000_000L
            ? DateTimeOffset.FromUnixTimeMilliseconds(raw)
            : DateTimeOffset.FromUnixTimeSeconds(raw);
    }

    private static DateTimeOffset? MaxTimestamp(DateTimeOffset? a, DateTimeOffset? b) => (a, b) switch
    {
        (null, null) => null,
        (not null, null) => a,
        (null, not null) => b,
        (not null, not null) => a.Value >= b.Value ? a : b,
    };

    private static int? ReadNestedPositiveInt(JsonElement parent, string section, string scopeKey, string field)
    {
        if (!TryGetNestedProperty(parent, section, scopeKey, out var scopeElem))
        {
            return null;
        }

        return ReadPositiveInt(scopeElem, field);
    }

    private static double? ReadNestedPositiveDouble(JsonElement parent, string section, string scopeKey, string field)
    {
        if (!TryGetNestedProperty(parent, section, scopeKey, out var scopeElem))
        {
            return null;
        }

        return ReadPositiveDouble(scopeElem, field);
    }

    private static double? ReadNestedNonNegativeDouble(JsonElement parent, string section, string scopeKey, string field)
    {
        if (!TryGetNestedProperty(parent, section, scopeKey, out var scopeElem))
        {
            return null;
        }

        return ReadNonNegativeDouble(scopeElem, field);
    }

    private static bool TryGetNestedProperty(JsonElement parent, string section, string scopeKey, out JsonElement result)
    {
        result = default;
        return parent.TryGetProperty(section, out var sectionElem)
            && sectionElem.ValueKind == JsonValueKind.Object
            && sectionElem.TryGetProperty(scopeKey, out result)
            && result.ValueKind == JsonValueKind.Object;
    }

    private static MarketPriceRecord ParseItemRecord(
        uint itemId,
        JsonElement elem,
        string scopeName,
        MarketScope scope,
        DateTimeOffset fetchedAtUtc)
    {
        // Safety invariant: 0 in Universalis means no active price/listing, never 0 gil.
        var minNq = ReadPositiveInt(elem, "minPriceNQ");
        var minHq = ReadPositiveInt(elem, "minPriceHQ");
        var avg = ReadPositiveDouble(elem, "currentAveragePrice");

        var regVel = ReadNonNegativeDouble(elem, "regularSaleVelocity");
        var nqVel = ReadNonNegativeDouble(elem, "nqSaleVelocity");
        var hqVel = ReadNonNegativeDouble(elem, "hqSaleVelocity");

        DateTimeOffset? lastUpload = null;
        if (elem.TryGetProperty("lastUploadTime", out var uploadElem) && uploadElem.TryGetInt64(out var uploadMs) && uploadMs > 0)
        {
            lastUpload = DateTimeOffset.FromUnixTimeMilliseconds(uploadMs);
        }

        return new MarketPriceRecord
        {
            ItemId = itemId,
            Scope = scope,
            ScopeName = scopeName,
            MinPriceNq = minNq,
            MinPriceHq = minHq,
            CurrentAveragePrice = avg,
            RegularSaleVelocity = regVel,
            NqSaleVelocity = nqVel,
            HqSaleVelocity = hqVel,
            LastUploadTimeUtc = lastUpload,
            FetchedAtUtc = fetchedAtUtc,
        };
    }

    private static int? ReadPositiveInt(JsonElement elem, string propName)
    {
        if (!elem.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var val) && val > 0)
        {
            return (int)Math.Round(val);
        }

        return null;
    }

    private static double? ReadPositiveDouble(JsonElement elem, string propName)
    {
        if (!elem.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var val) && val > 0)
        {
            return val;
        }

        return null;
    }

    private static double? ReadNonNegativeDouble(JsonElement elem, string propName)
    {
        if (!elem.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var val) && val >= 0)
        {
            return val;
        }

        return null;
    }
}
