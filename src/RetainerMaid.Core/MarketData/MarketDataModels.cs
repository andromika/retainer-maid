namespace RetainerMaid.Core.MarketData;

public enum MarketDataReliability
{
    Missing = 0,
    Fresh = 1,
    Cached = 2,
    Stale = 3,
    NonTradable = 4,
}

public enum MarketScope
{
    None = 0,
    HomeWorld = 1,
    DataCenter = 2,
}

public sealed class MarketDataSettings
{
    public int MaxBatchSize { get; init; } = 100;
    public int MaxRequestsPerSecond { get; init; } = 5;
    public double HighVelocityThresholdPerDay { get; init; } = 10.0;
    public TimeSpan HighVelocityCacheTtl { get; init; } = TimeSpan.FromHours(6);
    public TimeSpan LowVelocityCacheTtl { get; init; } = TimeSpan.FromHours(24);
    public bool AllowDataCenterFallback { get; init; } = true;
    public int MaxRetryAttempts { get; init; } = 3;
    public TimeSpan BaseRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
}

public sealed class MarketPriceRecord
{
    public required uint ItemId { get; init; }
    public required MarketScope Scope { get; init; }
    public required string ScopeName { get; init; }
    public int? MinPriceNq { get; init; }
    public int? MinPriceHq { get; init; }
    public double? CurrentAveragePrice { get; init; }
    public double? RegularSaleVelocity { get; init; }
    public double? NqSaleVelocity { get; init; }
    public double? HqSaleVelocity { get; init; }
    public DateTimeOffset? LastUploadTimeUtc { get; init; }
    public DateTimeOffset FetchedAtUtc { get; init; }

    public bool HasAnyPrice => MinPriceNq.HasValue || MinPriceHq.HasValue || CurrentAveragePrice.HasValue;

    public double EffectiveVelocity => RegularSaleVelocity
        ?? Math.Max(NqSaleVelocity ?? 0.0, HqSaleVelocity ?? 0.0);

    public int? GetPreferredUnitPrice(bool preferHq)
    {
        if (preferHq && MinPriceHq.HasValue)
        {
            return MinPriceHq;
        }

        if (MinPriceNq.HasValue)
        {
            return MinPriceNq;
        }

        if (MinPriceHq.HasValue)
        {
            return MinPriceHq;
        }

        return CurrentAveragePrice.HasValue ? (int)Math.Round(CurrentAveragePrice.Value) : null;
    }
}

public sealed class MarketPriceEvaluation
{
    public required uint ItemId { get; init; }
    public required MarketDataReliability Reliability { get; init; }
    public required MarketScope Scope { get; init; }
    public string ScopeName { get; init; } = string.Empty;
    public MarketPriceRecord? Record { get; init; }
    public string Reason { get; init; } = string.Empty;
}
