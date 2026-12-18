using RetainerMaid.Core.MarketData;

namespace RetainerMaid.Core.Persistence;

public interface IMarketPriceRepository
{
    void UpsertMarketPrices(IEnumerable<MarketPriceRecord> records);
    MarketPriceRecord? GetMarketPrice(MarketScope scope, string scopeName, uint itemId);
    IReadOnlyDictionary<uint, MarketPriceRecord> GetMarketPrices(MarketScope scope, string scopeName, IEnumerable<uint> itemIds);
}

public interface IOwnershipCacheRepository
{
    void SaveOwnedItemSet(ulong characterContentId, string sourceKey, IEnumerable<uint> itemIds, DateTimeOffset capturedAtUtc);
    (IReadOnlySet<uint> ItemIds, DateTimeOffset? CapturedAtUtc) LoadOwnedItemSet(ulong characterContentId, string sourceKey);
}
