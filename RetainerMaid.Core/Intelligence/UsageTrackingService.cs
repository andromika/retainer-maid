using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Persistence;

namespace RetainerMaid.Core.Intelligence;

public sealed class UsageTrackingService
{
    private readonly IUsageStatsRepository _repository;
    private readonly UsageTrackingSettings _settings;

    public UsageTrackingSettings Settings => _settings;

    public UsageTrackingService(IUsageStatsRepository repository, UsageTrackingSettings? settings = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _settings = settings ?? new UsageTrackingSettings();
    }

    public void RecordEvents(IEnumerable<ItemUsageEvent> events, bool isPluginAutomatedMove = false)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (!_settings.Enabled || isPluginAutomatedMove)
        {
            return;
        }

        _repository.AppendUsageEvents(events);
    }

    public double GetUsageScore(ulong characterContentId, uint itemId, TimeSpan window, DateTimeOffset nowUtc)
    {
        var profile = GetUsageProfile(characterContentId, itemId, window, nowUtc);
        return profile.UsageScore;
    }

    public ItemUsageProfile GetUsageProfile(ulong characterContentId, uint itemId, TimeSpan window, DateTimeOffset nowUtc)
    {
        var all = GetUsageProfiles(characterContentId, window, nowUtc);
        if (all.TryGetValue(itemId, out var profile))
        {
            return profile;
        }

        return new ItemUsageProfile
        {
            ItemId = itemId,
            UsageScore = 0.0,
            Confidence = 0.0f,
            LastUsedUtc = null,
            UsesPerWeek = 0.0,
            TotalEvents = 0,
            Tier = ItemUsageTier.Unknown,
            EvidenceSummary = "No recorded usage history.",
        };
    }

    public IReadOnlyDictionary<uint, ItemUsageProfile> GetUsageProfiles(
        ulong characterContentId,
        TimeSpan window,
        DateTimeOffset nowUtc)
    {
        if (characterContentId == 0)
        {
            return new Dictionary<uint, ItemUsageProfile>();
        }

        var effectiveWindowDays = Math.Max(1.0, window.TotalDays);
        var sinceDay = DateOnly.FromDateTime(nowUtc.UtcDateTime.AddDays(-effectiveWindowDays));

        var rollups = _repository.LoadUsageRollups(characterContentId, sinceDay);
        var lastUsedMap = _repository.LoadLastUsedUtcByItem(characterContentId);
        var scanStats = _repository.LoadUsageStats(characterContentId);

        var rollupsByItem = rollups
            .GroupBy(r => r.ItemId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var allItemIds = new HashSet<uint>(rollupsByItem.Keys);
        foreach (var id in scanStats.Keys)
        {
            allItemIds.Add(id);
        }

        var result = new Dictionary<uint, ItemUsageProfile>(allItemIds.Count);
        var weeks = Math.Max(1.0 / 7.0, effectiveWindowDays / 7.0);

        foreach (var itemId in allItemIds)
        {
            rollupsByItem.TryGetValue(itemId, out var itemRollups);
            scanStats.TryGetValue(itemId, out var scanRec);
            lastUsedMap.TryGetValue(itemId, out var lastEventUtc);

            var totalEvents = 0;
            double weightedUsage = 0.0;
            var consumed = 0;
            var crafted = 0;
            var withdrawn = 0;
            var deposited = 0;
            var sold = 0;

            if (itemRollups is not null)
            {
                foreach (var r in itemRollups)
                {
                    totalEvents += r.EventCount;
                    consumed += r.ConsumedQty;
                    crafted += r.CraftedQty;
                    withdrawn += r.WithdrawnQty;
                    deposited += r.DepositedQty;
                    sold += r.SoldQty;

                    // Weight active usage (consumed, crafted, withdrawn) higher than passive deposits/sales.
                    var ageDays = Math.Max(0.0, (DateOnly.FromDateTime(nowUtc.UtcDateTime).DayNumber - r.DayUtc.DayNumber));
                    var recencyWeight = Math.Exp(-ageDays / 21.0);
                    var dayActivity = (r.ConsumedQty > 0 ? 1.2 : 0.0)
                        + (r.CraftedQty > 0 ? 1.0 : 0.0)
                        + (r.WithdrawnQty > 0 ? 1.1 : 0.0)
                        + (r.DepositedQty > 0 ? 0.35 : 0.0)
                        + (r.SoldQty > 0 ? 0.25 : 0.0);

                    weightedUsage += Math.Max(dayActivity, r.EventCount * 0.5) * recencyWeight;
                }
            }

            DateTimeOffset? lastUsedUtc = lastEventUtc != default
                ? lastEventUtc
                : scanRec?.LastActivityUtc;

            var usesPerWeek = totalEvents / weeks;
            var rawScore = Math.Clamp(1.0 - Math.Exp(-weightedUsage / 4.5), 0.0, 1.0);

            // Confidence scales with sample size (events + scans seen) so thin data falls back to defaults.
            var eventConfidence = Math.Min(1.0, totalEvents / 5.0);
            var scanDormancyConfidence = scanRec is not null && scanRec.SeenCount >= 2
                ? Math.Min(1.0, (nowUtc - scanRec.LastActivityUtc).TotalDays / 30.0) * 0.75
                : 0.0;
            var confidence = (float)Math.Clamp(Math.Max(eventConfidence, scanDormancyConfidence), 0.0, 1.0);

            var daysSinceLastUse = lastUsedUtc.HasValue ? (nowUtc - lastUsedUtc.Value).TotalDays : double.MaxValue;
            var tier = ItemUsageTier.Unknown;
            if (confidence >= 0.4f && (rawScore >= 0.65 || usesPerWeek >= 3.0))
            {
                tier = ItemUsageTier.Frequent;
            }
            else if (confidence >= 0.35f && totalEvents == 0 && daysSinceLastUse >= 30.0)
            {
                tier = ItemUsageTier.Dormant;
            }
            else if (totalEvents > 0 || scanRec is { SeenCount: > 0 })
            {
                tier = rawScore <= 0.15 && daysSinceLastUse >= 30.0 ? ItemUsageTier.Dormant : ItemUsageTier.Occasional;
            }

            var evidence = totalEvents > 0
                ? $"Usage: {usesPerWeek:0.0}/wk ({totalEvents} events: {consumed} consumed, {crafted} crafted, {withdrawn} withdrawn; score {rawScore:0.00}, conf {confidence:0.00}, last {(lastUsedUtc?.ToString("yyyy-MM-dd") ?? "n/a")})."
                : (tier == ItemUsageTier.Dormant
                    ? $"Dormant: 0 usage events over {daysSinceLastUse:0}d (conf {confidence:0.00})."
                    : "Thin usage history; using default classification.");

            result[itemId] = new ItemUsageProfile
            {
                ItemId = itemId,
                UsageScore = rawScore,
                Confidence = confidence,
                LastUsedUtc = lastUsedUtc,
                UsesPerWeek = usesPerWeek,
                TotalEvents = totalEvents,
                Tier = tier,
                EvidenceSummary = evidence,
            };
        }

        return result;
    }

    public int PruneOldData(ulong characterContentId, DateTimeOffset nowUtc)
    {
        if (characterContentId == 0)
        {
            return 0;
        }

        var retentionDays = Math.Max(7, _settings.RetentionDays);
        return _repository.PruneUsageData(characterContentId, nowUtc.AddDays(-retentionDays));
    }

    public void ClearAllData(ulong characterContentId)
    {
        if (characterContentId == 0)
        {
            return;
        }

        _repository.ClearUsageData(characterContentId);
    }

    public IReadOnlyDictionary<uint, ItemUsageRecord> RecordScanDelta(
        CharacterInventoryState? previous,
        CharacterInventoryState current,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (!_settings.Enabled || current.CharacterContentId == 0)
        {
            return current.CharacterContentId != 0
                ? _repository.LoadUsageStats(current.CharacterContentId)
                : new Dictionary<uint, ItemUsageRecord>();
        }

        var existing = _repository.LoadUsageStats(current.CharacterContentId);
        var updated = new Dictionary<uint, ItemUsageRecord>(existing);

        var currentTotals = AggregateTotals(current);
        var previousTotals = previous is not null && previous.CharacterContentId == current.CharacterContentId
            ? AggregateTotals(previous)
            : new Dictionary<uint, ItemBagTotals>();

        var changedRecords = new List<ItemUsageRecord>();

        foreach (var (itemId, cur) in currentTotals)
        {
            if (!updated.TryGetValue(itemId, out var rec))
            {
                rec = new ItemUsageRecord
                {
                    CharacterContentId = current.CharacterContentId,
                    ItemId = itemId,
                    SeenCount = 0,
                    QuantityChangeEvents = 0,
                    RetrievalEvents = 0,
                    FirstSeenUtc = nowUtc,
                    LastSeenUtc = nowUtc,
                    LastActivityUtc = nowUtc,
                };
                updated[itemId] = rec;
            }

            rec.SeenCount++;
            rec.LastSeenUtc = nowUtc;

            if (previousTotals.TryGetValue(itemId, out var prev))
            {
                var totalDelta = cur.TotalQty != prev.TotalQty;
                var retrievedToPlayer = cur.PlayerQty > prev.PlayerQty && cur.StorageQty < prev.StorageQty;

                if (totalDelta)
                {
                    rec.QuantityChangeEvents++;
                    rec.LastActivityUtc = nowUtc;
                }

                if (retrievedToPlayer)
                {
                    rec.RetrievalEvents++;
                    rec.LastActivityUtc = nowUtc;
                }
            }

            changedRecords.Add(rec);
        }

        if (changedRecords.Count > 0)
        {
            _repository.UpsertUsageStats(current.CharacterContentId, changedRecords);
        }

        return updated;
    }

    public static ItemUsageTier ClassifyUsage(ItemUsageRecord record, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(record);

        var daysSinceActivity = (nowUtc - record.LastActivityUtc).TotalDays;
        if ((record.RetrievalEvents >= 3 || record.QuantityChangeEvents >= 5) && daysSinceActivity <= 14.0)
        {
            return ItemUsageTier.Frequent;
        }

        if (record.SeenCount >= 2 && daysSinceActivity >= 30.0)
        {
            return ItemUsageTier.Dormant;
        }

        return record.SeenCount == 0 ? ItemUsageTier.Unknown : ItemUsageTier.Occasional;
    }

    private static Dictionary<uint, ItemBagTotals> AggregateTotals(CharacterInventoryState state)
    {
        var map = new Dictionary<uint, ItemBagTotals>();

        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            var isPlayer = snap.Type is ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped;
            var isStorage = snap.Type is ContainerType.Retainer or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag;

            foreach (var item in snap.Items)
            {
                map.TryGetValue(item.ItemId, out var cur);
                map[item.ItemId] = new ItemBagTotals(
                    cur.TotalQty + item.Quantity,
                    cur.PlayerQty + (isPlayer ? item.Quantity : 0),
                    cur.StorageQty + (isStorage ? item.Quantity : 0));
            }
        }

        return map;
    }

    private readonly record struct ItemBagTotals(int TotalQty, int PlayerQty, int StorageQty);
}
