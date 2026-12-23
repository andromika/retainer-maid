namespace RetainerMaid.Core.MarketData;

public interface IUniversalisClient
{
    Task<IReadOnlyDictionary<uint, MarketPriceRecord>> FetchPricesAsync(
        string worldOrDc,
        MarketScope scope,
        IReadOnlyCollection<uint> itemIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);
}
