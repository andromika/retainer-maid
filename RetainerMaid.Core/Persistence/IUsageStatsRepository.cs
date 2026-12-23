using RetainerMaid.Core.Intelligence;

namespace RetainerMaid.Core.Persistence;

public interface IUsageStatsRepository
{
    void UpsertUsageStats(ulong characterContentId, IEnumerable<ItemUsageRecord> records);
    IReadOnlyDictionary<uint, ItemUsageRecord> LoadUsageStats(ulong characterContentId);
    void AppendUsageEvents(IEnumerable<ItemUsageEvent> events);
    IReadOnlyList<ItemUsageDailyRollup> LoadUsageRollups(ulong characterContentId, DateOnly sinceDayUtc);
    IReadOnlyDictionary<uint, DateTimeOffset> LoadLastUsedUtcByItem(ulong characterContentId);
    int PruneUsageData(ulong characterContentId, DateTimeOffset olderThanUtc);
    void ClearUsageData(ulong characterContentId);
}
