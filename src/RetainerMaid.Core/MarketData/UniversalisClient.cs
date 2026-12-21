using System.Net;
using System.Text.Json;
using RetainerMaid.Core.Logging;

namespace RetainerMaid.Core.MarketData;

public sealed class UniversalisClient : IUniversalisClient
{
    private const string BaseUrl = "https://universalis.app/api/v2";
    private const string SingleItemFields =
        "itemID,lastUploadTime,minPriceNQ,minPriceHQ,currentAveragePrice,regularSaleVelocity,nqSaleVelocity,hqSaleVelocity";
    private const string MultiItemFields =
        "items.itemID,items.lastUploadTime,items.minPriceNQ,items.minPriceHQ,items.currentAveragePrice,items.regularSaleVelocity,items.nqSaleVelocity,items.hqSaleVelocity";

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
            // Do NOT pass entries=0: Universalis computes regularSaleVelocity / nqSaleVelocity / hqSaleVelocity
            // from the requested history entries, so entries=0 zeroes out all sale velocities.
            // Use `fields` instead to keep responses lightweight without stripping velocity calculation.
            var fields = batch.Length == 1 ? SingleItemFields : MultiItemFields;
            var url = $"{BaseUrl}/{Uri.EscapeDataString(worldOrDc)}/{string.Join(',', batch)}?listings=0&fields={fields}";

            using var doc = await SendWithRetryAsync(url, cancellationToken).ConfigureAwait(false);
            if (doc is null)
            {
                continue;
            }

            ParseResponse(doc.RootElement, worldOrDc, scope, nowUtc, results);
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
