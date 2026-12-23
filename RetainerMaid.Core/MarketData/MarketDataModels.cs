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
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);

    public int MaxBatchSize { get; set; } = 100;
    public int MaxRequestsPerSecond { get; set; } = 5;
    public double HighVelocityThresholdPerDay { get; set; } = 10.0;
    public TimeSpan HighVelocityCacheTtl { get; set; } = DefaultCacheTtl;
    public TimeSpan LowVelocityCacheTtl { get; set; } = DefaultCacheTtl;
    public bool AllowDataCenterFallback { get; set; } = true;
    public int MaxRetryAttempts { get; set; } = 3;
    public TimeSpan BaseRetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    public double MaxOverblownPriceMultiplier { get; set; } = MarketPriceRecord.DefaultMaxOverblownPriceMultiplier;
}

public readonly record struct MarketPurchaseEntry(
    bool IsHq,
    int PricePerUnit,
    int Quantity,
    DateTimeOffset TimestampUtc);

public sealed class MarketPurchaseStats
{
    public double? AveragePurchasePrice3DaysNq { get; init; }
    public double? AveragePurchasePrice3DaysHq { get; init; }
    public double? AveragePurchasePrice3Days { get; init; }
    public double? FilteredAveragePrice7Days { get; init; }
    public DateTimeOffset? LastPurchaseTimeUtc { get; init; }

    public static MarketPurchaseStats Compute(
        IEnumerable<MarketPurchaseEntry> entries,
        DateTimeOffset nowUtc,
        double? fallbackAveragePriceNq = null,
        double? fallbackAveragePriceHq = null,
        double maxOverblownMultiplier = MarketPriceRecord.DefaultMaxOverblownPriceMultiplier)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var cutoff3Days = nowUtc - MarketPriceRecord.ActualPurchaseAverageWindow;
        var validEntries = entries.Where(e => e.PricePerUnit > 0).ToList();
        if (validEntries.Count == 0)
        {
            return new MarketPurchaseStats();
        }

        var nqAll = FilterOverblownEntries(
            validEntries.Where(e => !e.IsHq).ToList(),
            fallbackAveragePriceNq,
            maxOverblownMultiplier);
        var hqAll = FilterOverblownEntries(
            validEntries.Where(e => e.IsHq).ToList(),
            fallbackAveragePriceHq,
            maxOverblownMultiplier);

        var combinedFiltered = new List<MarketPurchaseEntry>(nqAll.Count + hqAll.Count);
        combinedFiltered.AddRange(nqAll);
        combinedFiltered.AddRange(hqAll);

        if (combinedFiltered.Count == 0)
        {
            return new MarketPurchaseStats();
        }

        var nq3Days = nqAll.Where(e => e.TimestampUtc >= cutoff3Days).ToList();
        var hq3Days = hqAll.Where(e => e.TimestampUtc >= cutoff3Days).ToList();
        var combined3Days = combinedFiltered.Where(e => e.TimestampUtc >= cutoff3Days).ToList();

        return new MarketPurchaseStats
        {
            AveragePurchasePrice3DaysNq = ComputeWeightedAverage(nq3Days),
            AveragePurchasePrice3DaysHq = ComputeWeightedAverage(hq3Days),
            AveragePurchasePrice3Days = ComputeWeightedAverage(combined3Days),
            FilteredAveragePrice7Days = ComputeWeightedAverage(combinedFiltered),
            LastPurchaseTimeUtc = combinedFiltered.Max(e => e.TimestampUtc),
        };
    }

    private static List<MarketPurchaseEntry> FilterOverblownEntries(
        List<MarketPurchaseEntry> entries,
        double? externalBaseline,
        double maxOverblownMultiplier)
    {
        if (entries.Count == 0)
        {
            return entries;
        }

        double? baseline;
        if (entries.Count >= 2)
        {
            var sorted = entries.OrderBy(e => e.PricePerUnit).ToList();
            // Lower median resists outliers even for 2-element samples (e.g. [100, 100_000] -> 100).
            baseline = sorted[(sorted.Count - 1) / 2].PricePerUnit;
        }
        else
        {
            baseline = externalBaseline is > 0 ? externalBaseline : null;
        }

        if (!baseline.HasValue || baseline.Value <= 0 || maxOverblownMultiplier <= 0)
        {
            return entries;
        }

        return entries
            .Where(e => !MarketPriceRecord.IsOverblownPrice(e.PricePerUnit, baseline.Value, maxOverblownMultiplier))
            .ToList();
    }

    private static double? ComputeWeightedAverage(List<MarketPurchaseEntry> entries)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        double totalPrice = 0;
        long totalQty = 0;
        foreach (var e in entries)
        {
            var qty = Math.Max(1, e.Quantity);
            totalPrice += (double)e.PricePerUnit * qty;
            totalQty += qty;
        }

        return totalQty > 0 ? totalPrice / totalQty : null;
    }
}

public sealed class MarketPriceRecord
{
    public const double DefaultMaxOverblownPriceMultiplier = 200.0;
    public static readonly TimeSpan ActualPurchaseAverageWindow = TimeSpan.FromDays(3);
    public static readonly TimeSpan AdvisorRecentPurchaseWindow = TimeSpan.FromDays(7);

    public required uint ItemId { get; init; }
    public required MarketScope Scope { get; init; }
    public required string ScopeName { get; init; }
    public int? MinPriceNq { get; init; }
    public int? MinPriceHq { get; init; }
    public double? CurrentAveragePrice { get; init; }
    public double? AveragePurchasePrice3DaysNq { get; init; }
    public double? AveragePurchasePrice3DaysHq { get; init; }
    public double? AveragePurchasePrice3Days { get; init; }
    public DateTimeOffset? LastPurchaseTimeUtc { get; init; }
    public double? RegularSaleVelocity { get; init; }
    public double? NqSaleVelocity { get; init; }
    public double? HqSaleVelocity { get; init; }
    public DateTimeOffset? LastUploadTimeUtc { get; init; }
    public DateTimeOffset FetchedAtUtc { get; init; }

    public bool HasAnyPrice =>
        AveragePurchasePrice3DaysNq.HasValue
        || AveragePurchasePrice3DaysHq.HasValue
        || AveragePurchasePrice3Days.HasValue
        || MinPriceNq.HasValue
        || MinPriceHq.HasValue
        || CurrentAveragePrice.HasValue;

    public double EffectiveVelocity => RegularSaleVelocity
        ?? Math.Max(NqSaleVelocity ?? 0.0, HqSaleVelocity ?? 0.0);

    public bool WasPurchasedWithin(TimeSpan window, DateTimeOffset referenceTimeUtc)
        => LastPurchaseTimeUtc.HasValue
            && (referenceTimeUtc - LastPurchaseTimeUtc.Value) <= window;

    public static bool IsOverblownPrice(
        double candidatePrice,
        double referenceAveragePrice,
        double maxMultiplier = DefaultMaxOverblownPriceMultiplier)
        => candidatePrice > 0
            && referenceAveragePrice > 0
            && maxMultiplier > 0
            && candidatePrice > referenceAveragePrice * maxMultiplier;

    public int? GetPreferredUnitPrice(bool preferHq)
        => GetEstimatedUnitPrice(preferHq);

    /// <summary>
    /// Estimates unit price using the outlier-filtered 3-day actual purchase average first,
    /// falling back to overall average sale price, then current listing price (ignoring overblown
    /// prices that exceed <paramref name="maxOverblownMultiplier"/> times the reference average).
    /// </summary>
    public int? GetEstimatedUnitPrice(
        bool preferHq,
        double maxOverblownMultiplier = DefaultMaxOverblownPriceMultiplier)
    {
        var referenceAvg = GetReferenceAveragePrice(preferHq);

        // 1. Prefer average price of actual purchases in the last 3 days.
        var recent3Day = preferHq
            ? FirstPositive(AveragePurchasePrice3DaysHq, AveragePurchasePrice3Days, AveragePurchasePrice3DaysNq)
            : FirstPositive(AveragePurchasePrice3DaysNq, AveragePurchasePrice3Days, AveragePurchasePrice3DaysHq);
        if (recent3Day.HasValue
            && (!referenceAvg.HasValue || !IsOverblownPrice(recent3Day.Value, referenceAvg.Value, maxOverblownMultiplier)))
        {
            return (int)Math.Round(recent3Day.Value);
        }

        // 2. Fallback to overall average sale price.
        if (CurrentAveragePrice is > 0)
        {
            return (int)Math.Round(CurrentAveragePrice.Value);
        }

        // 3. Fallback to current min listing price, ignoring overblown listings.
        var listing = preferHq
            ? FirstPositiveInt(MinPriceHq, MinPriceNq)
            : FirstPositiveInt(MinPriceNq, MinPriceHq);
        if (listing.HasValue
            && (!referenceAvg.HasValue || !IsOverblownPrice(listing.Value, referenceAvg.Value, maxOverblownMultiplier)))
        {
            return listing.Value;
        }

        return referenceAvg is > 0 ? (int)Math.Round(referenceAvg.Value) : null;
    }

    private double? GetReferenceAveragePrice(bool preferHq)
    {
        var candidates = new List<double>(4);
        if (CurrentAveragePrice is > 0)
        {
            candidates.Add(CurrentAveragePrice.Value);
        }

        if (AveragePurchasePrice3Days is > 0)
        {
            candidates.Add(AveragePurchasePrice3Days.Value);
        }

        var qualitySpecific = preferHq ? AveragePurchasePrice3DaysHq : AveragePurchasePrice3DaysNq;
        if (qualitySpecific is > 0)
        {
            candidates.Add(qualitySpecific.Value);
        }

        var otherQuality = preferHq ? AveragePurchasePrice3DaysNq : AveragePurchasePrice3DaysHq;
        if (otherQuality is > 0)
        {
            candidates.Add(otherQuality.Value);
        }

        return candidates.Count > 0 ? candidates.Min() : null;
    }

    private static double? FirstPositive(params double?[] values)
    {
        foreach (var v in values)
        {
            if (v is > 0)
            {
                return v.Value;
            }
        }

        return null;
    }

    private static int? FirstPositiveInt(params int?[] values)
    {
        foreach (var v in values)
        {
            if (v is > 0)
            {
                return v.Value;
            }
        }

        return null;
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
