namespace RetainerMaid.Core.Intelligence;

public enum ItemUsageTier
{
    Unknown = 0,
    Dormant = 1,
    Occasional = 2,
    Frequent = 3,
}

public enum UsageEventType
{
    Consumed = 1,
    CraftedWith = 2,
    Sold = 3,
    Withdrawn = 4,
    Deposited = 5,
}

public sealed class UsageTrackingSettings
{
    public bool Enabled { get; set; } = true;
    public int RetentionDays { get; set; } = 90;
    public int DefaultWindowDays { get; set; } = 30;
}

public sealed class ItemUsageEvent
{
    public required ulong CharacterContentId { get; init; }
    public required uint ItemId { get; init; }
    public bool IsHq { get; init; }
    public required UsageEventType EventType { get; init; }
    public required int Quantity { get; init; }
    public required string ContainerId { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
}

public sealed class ItemUsageDailyRollup
{
    public required ulong CharacterContentId { get; init; }
    public required uint ItemId { get; init; }
    public required DateOnly DayUtc { get; init; }
    public int ConsumedQty { get; set; }
    public int CraftedQty { get; set; }
    public int SoldQty { get; set; }
    public int WithdrawnQty { get; set; }
    public int DepositedQty { get; set; }
    public int EventCount { get; set; }
}

public sealed class ItemUsageRecord
{
    public required ulong CharacterContentId { get; init; }
    public required uint ItemId { get; init; }
    public int SeenCount { get; set; }
    public int QuantityChangeEvents { get; set; }
    public int RetrievalEvents { get; set; }
    public DateTimeOffset FirstSeenUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; set; }
    public DateTimeOffset LastActivityUtc { get; set; }
}

public sealed class ItemUsageProfile
{
    public required uint ItemId { get; init; }
    public double UsageScore { get; init; }
    public float Confidence { get; init; }
    public DateTimeOffset? LastUsedUtc { get; init; }
    public double UsesPerWeek { get; init; }
    public int TotalEvents { get; init; }
    public ItemUsageTier Tier { get; init; }
    public string EvidenceSummary { get; init; } = string.Empty;
}
