using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;

namespace RetainerMaid.Core.MarketData;

public interface IMarketDataService
{
    MarketPriceEvaluation EvaluatePrice(
        uint itemId,
        ItemMetadata? metadata,
        string homeWorld,
        string dataCenter,
        DateTimeOffset nowUtc);

    IReadOnlyDictionary<uint, MarketPriceEvaluation> EvaluatePricesBatch(
        IEnumerable<uint> itemIds,
        IMetadataService metadataService,
        string homeWorld,
        string dataCenter,
        DateTimeOffset nowUtc);

    Task<IReadOnlyDictionary<uint, MarketPriceEvaluation>> RefreshPricesAsync(
        IEnumerable<uint> itemIds,
        IMetadataService metadataService,
        string homeWorld,
        string dataCenter,
        DateTimeOffset nowUtc,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);
}

public sealed class MarketDataService : IMarketDataService
{
    private readonly IUniversalisClient _client;
    private readonly IMarketPriceRepository _repository;
    private readonly MarketDataSettings _settings;
    private readonly ILogSink _log;

    public MarketDataService(
        IUniversalisClient client,
        IMarketPriceRepository repository,
        MarketDataSettings? settings = null,
        ILogSink? log = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _settings = settings ?? new MarketDataSettings();
        _log = log ?? NullLogSink.Instance;
    }

    public MarketPriceEvaluation EvaluatePrice(
        uint itemId,
        ItemMetadata? metadata,
        string homeWorld,
        string dataCenter,
        DateTimeOffset nowUtc)
    {
        if (itemId == 0)
        {
            return new MarketPriceEvaluation
            {
                ItemId = itemId,
                Reliability = MarketDataReliability.Missing,
                Scope = MarketScope.None,
                Reason = "Invalid item ID.",
            };
        }

        if (metadata?.IsUntradable == true)
        {
            return new MarketPriceEvaluation
            {
                ItemId = itemId,
                Reliability = MarketDataReliability.NonTradable,
                Scope = MarketScope.None,
                Reason = "Item is untradable.",
            };
        }

        var worldRecord = !string.IsNullOrWhiteSpace(homeWorld)
            ? _repository.GetMarketPrice(MarketScope.HomeWorld, homeWorld, itemId)
            : null;
        var dcRecord = _settings.AllowDataCenterFallback && !string.IsNullOrWhiteSpace(dataCenter)
            ? _repository.GetMarketPrice(MarketScope.DataCenter, dataCenter, itemId)
            : null;

        return EvaluateFromRecords(itemId, metadata, homeWorld, dataCenter, worldRecord, dcRecord, nowUtc);
    }

    public IReadOnlyDictionary<uint, MarketPriceEvaluation> EvaluatePricesBatch(
        IEnumerable<uint> itemIds,
        IMetadataService metadataService,
        string homeWorld,
        string dataCenter,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(metadataService);

        var distinctIds = itemIds.Where(id => id != 0).Distinct().ToList();
        var metadataById = metadataService.GetItemMetadataBatch(distinctIds);
        var worldMap = !string.IsNullOrWhiteSpace(homeWorld)
            ? _repository.GetMarketPrices(MarketScope.HomeWorld, homeWorld, distinctIds)
            : new Dictionary<uint, MarketPriceRecord>();
        var dcMap = _settings.AllowDataCenterFallback && !string.IsNullOrWhiteSpace(dataCenter)
            ? _repository.GetMarketPrices(MarketScope.DataCenter, dataCenter, distinctIds)
            : new Dictionary<uint, MarketPriceRecord>();

        var result = new Dictionary<uint, MarketPriceEvaluation>(distinctIds.Count);
        foreach (var id in distinctIds)
        {
            metadataById.TryGetValue(id, out var meta);
            worldMap.TryGetValue(id, out var worldRec);
            dcMap.TryGetValue(id, out var dcRec);
            result[id] = EvaluateFromRecords(id, meta, homeWorld, dataCenter, worldRec, dcRec, nowUtc);
        }

        return result;
    }

    private MarketPriceEvaluation EvaluateFromRecords(
        uint itemId,
        ItemMetadata? metadata,
        string homeWorld,
        string dataCenter,
        MarketPriceRecord? worldRecord,
        MarketPriceRecord? dcRecord,
        DateTimeOffset nowUtc)
    {
        if (itemId == 0)
        {
            return new MarketPriceEvaluation
            {
                ItemId = itemId,
                Reliability = MarketDataReliability.Missing,
                Scope = MarketScope.None,
                Reason = "Invalid item ID.",
            };
        }

        if (metadata?.IsUntradable == true)
        {
            return new MarketPriceEvaluation
            {
                ItemId = itemId,
                Reliability = MarketDataReliability.NonTradable,
                Scope = MarketScope.None,
                Reason = "Item is untradable.",
            };
        }

        if (worldRecord is not null && worldRecord.HasAnyPrice)
        {
            var isFresh = !IsExpired(worldRecord, nowUtc);
            return new MarketPriceEvaluation
            {
                ItemId = itemId,
                Reliability = isFresh ? MarketDataReliability.Fresh : MarketDataReliability.Stale,
                Scope = MarketScope.HomeWorld,
                ScopeName = homeWorld,
                Record = worldRecord,
                Reason = isFresh ? $"Home World ({homeWorld}) price within TTL." : $"Home World ({homeWorld}) price expired.",
            };
        }

        if (_settings.AllowDataCenterFallback && dcRecord is not null && dcRecord.HasAnyPrice)
        {
            var isWithinTtl = !IsExpired(dcRecord, nowUtc);
            return new MarketPriceEvaluation
            {
                ItemId = itemId,
                Reliability = isWithinTtl ? MarketDataReliability.Cached : MarketDataReliability.Stale,
                Scope = MarketScope.DataCenter,
                ScopeName = dataCenter,
                Record = dcRecord,
                Reason = isWithinTtl
                    ? $"Data Center ({dataCenter}) fallback price within TTL."
                    : $"Data Center ({dataCenter}) fallback price expired.",
            };
        }

        return new MarketPriceEvaluation
        {
            ItemId = itemId,
            Reliability = MarketDataReliability.Missing,
            Scope = MarketScope.None,
            Reason = "No market price data available.",
        };
    }

    public async Task<IReadOnlyDictionary<uint, MarketPriceEvaluation>> RefreshPricesAsync(
        IEnumerable<uint> itemIds,
        IMetadataService metadataService,
        string homeWorld,
        string dataCenter,
        DateTimeOffset nowUtc,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadataService);

        var distinctIds = itemIds.Where(id => id != 0).Distinct().ToList();
        var metadataById = metadataService.GetItemMetadataBatch(distinctIds);
        var toFetchWorld = new List<uint>();

        foreach (var id in distinctIds)
        {
            metadataById.TryGetValue(id, out var meta);
            if (meta?.IsUntradable == true)
            {
                continue;
            }

            if (forceRefresh)
            {
                toFetchWorld.Add(id);
                continue;
            }

            var current = EvaluatePrice(id, meta, homeWorld, dataCenter, nowUtc);
            if (current.Reliability is MarketDataReliability.Missing or MarketDataReliability.Stale)
            {
                toFetchWorld.Add(id);
            }
        }

        var missingOrEmptyWorld = new List<uint>();
        if (toFetchWorld.Count > 0 && !string.IsNullOrWhiteSpace(homeWorld))
        {
            var worldPrices = await _client.FetchPricesAsync(homeWorld, MarketScope.HomeWorld, toFetchWorld, nowUtc, cancellationToken).ConfigureAwait(false);
            if (worldPrices.Count > 0)
            {
                _repository.UpsertMarketPrices(worldPrices.Values);
            }

            foreach (var id in toFetchWorld)
            {
                if (!worldPrices.TryGetValue(id, out var record) || !record.HasAnyPrice)
                {
                    missingOrEmptyWorld.Add(id);
                }
            }
        }
        else
        {
            missingOrEmptyWorld.AddRange(toFetchWorld);
        }

        if (_settings.AllowDataCenterFallback && missingOrEmptyWorld.Count > 0 && !string.IsNullOrWhiteSpace(dataCenter))
        {
            var dcPrices = await _client.FetchPricesAsync(dataCenter, MarketScope.DataCenter, missingOrEmptyWorld, nowUtc, cancellationToken).ConfigureAwait(false);
            if (dcPrices.Count > 0)
            {
                _repository.UpsertMarketPrices(dcPrices.Values);
            }
        }

        _log.Debug($"Refreshed market prices for {toFetchWorld.Count} items (DC fallback for {missingOrEmptyWorld.Count}).");

        return EvaluatePricesBatch(distinctIds, metadataService, homeWorld, dataCenter, nowUtc);
    }

    private bool IsExpired(MarketPriceRecord record, DateTimeOffset nowUtc)
    {
        var ttl = record.EffectiveVelocity >= _settings.HighVelocityThresholdPerDay
            ? _settings.HighVelocityCacheTtl
            : _settings.LowVelocityCacheTtl;

        return (nowUtc - record.FetchedAtUtc) > ttl;
    }
}
