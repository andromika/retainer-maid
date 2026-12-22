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

public enum ItemMarkKind
{
    GcTurnIn = 1,
    NpcSale = 2,
    Desynth = 3,
}

public sealed class UserItemOverride
{
    public required uint ItemId { get; init; }
    public bool IsOffLimits { get; init; }
    public ItemDisposition? ForcedDisposition { get; init; }
    public string? PinnedContainerId { get; init; }
    public string? CustomTag { get; init; }
    public string? Note { get; init; }
    public bool MarkedForGcTurnIn { get; init; }
    public bool MarkedForNpcSale { get; init; }
    public bool MarkedForDesynth { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }

    public bool HasAnyMark => MarkedForGcTurnIn || MarkedForNpcSale || MarkedForDesynth;

    public bool HasAnyValue =>
        IsOffLimits
        || ForcedDisposition.HasValue
        || !string.IsNullOrWhiteSpace(PinnedContainerId)
        || !string.IsNullOrWhiteSpace(CustomTag)
        || !string.IsNullOrWhiteSpace(Note)
        || HasAnyMark;

    public bool IsMarked(ItemMarkKind kind) => kind switch
    {
        ItemMarkKind.GcTurnIn => MarkedForGcTurnIn,
        ItemMarkKind.NpcSale => MarkedForNpcSale,
        ItemMarkKind.Desynth => MarkedForDesynth,
        _ => false,
    };

    public UserItemOverride WithMark(ItemMarkKind kind, bool marked, DateTimeOffset updatedAtUtc) => new()
    {
        ItemId = ItemId,
        IsOffLimits = IsOffLimits,
        ForcedDisposition = ForcedDisposition,
        PinnedContainerId = PinnedContainerId,
        CustomTag = CustomTag,
        Note = Note,
        MarkedForGcTurnIn = kind == ItemMarkKind.GcTurnIn ? marked : MarkedForGcTurnIn,
        MarkedForNpcSale = kind == ItemMarkKind.NpcSale ? marked : MarkedForNpcSale,
        MarkedForDesynth = kind == ItemMarkKind.Desynth ? marked : MarkedForDesynth,
        UpdatedAtUtc = updatedAtUtc,
    };
}
