namespace RetainerMaid.Core.Disposition;

public enum ItemDisposition
{
    Unknown = 0,
    OffLimits = 1,
    Keep = 2,
    KeepAccessible = 3,
    MoveToFreeRetainer = 4,
    MoveToPaidRetainer = 5,
    MoveToSaddlebag = 6,
    Consolidate = 7,
    PrepareForMarketBoard = 8,
    PrepareForNpcSale = 9,
    ReviewOwnership = 10,
    ReviewManually = 11,
    AdvisoryOnly = 12,
}

public sealed class UserItemOverride
{
    public required uint ItemId { get; init; }
    public bool IsOffLimits { get; init; }
    public ItemDisposition? ForcedDisposition { get; init; }
    public string? PinnedContainerId { get; init; }
    public string? CustomTag { get; init; }
    public string? Note { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}
