namespace RetainerMaid.Core.Ownership;

public enum OwnershipStatus
{
    Unknown = 0,
    NotOwned = 1,
    Owned = 2,
}

public enum OwnershipConfidence
{
    Unverified = 0,
    Cached = 1,
    Verified = 2,
}

public enum OwnershipSource
{
    None = 0,
    Equipped = 1,
    Gearset = 2,
    Armoire = 3,
    GlamourDresser = 4,
    UnlockState = 5,
    InventoryDuplicate = 6,
}

[Flags]
public enum OwnershipFlags
{
    None = 0,
    AlreadyOwned = 1 << 0,
    Redundant = 1 << 1,
    TradableDuplicate = 1 << 2,
    Reclaimable = 1 << 3,
    Irreplaceable = 1 << 4,
    Protected = 1 << 5,
}

public sealed record OwnershipEvidence(
    OwnershipSource Source,
    OwnershipStatus Status,
    OwnershipConfidence Confidence,
    string Detail);

public sealed class GearsetMembershipSnapshot
{
    public bool IsAvailable { get; init; }
    public IReadOnlyDictionary<uint, IReadOnlyList<string>> ItemIdToGearsets { get; init; }
        = new Dictionary<uint, IReadOnlyList<string>>();
}

public sealed class OwnershipAssessment
{
    public required uint ItemId { get; init; }
    public required string IdentityKey { get; init; }
    public required OwnershipStatus OverallStatus { get; init; }
    public required OwnershipConfidence HighestConfidence { get; init; }
    public required OwnershipFlags Flags { get; init; }
    public int TotalOwnedQuantity { get; init; }
    public IReadOnlyList<string> ContainerLocations { get; init; } = [];
    public IReadOnlyList<OwnershipEvidence> Evidences { get; init; } = [];
    public string Summary { get; init; } = string.Empty;

    public static string MakeSlotKey(string containerId, string subContainerKey, int slotIndex)
        => $"{containerId}|{subContainerKey}|{slotIndex}";
}

public sealed class OwnershipAnalysisResult
{
    public required IReadOnlyDictionary<string, OwnershipAssessment> AssessmentsBySlotKey { get; init; }
    public bool GearsetsLoaded { get; init; }
    public bool ArmoireLoaded { get; init; }
    public bool GlamourDresserLive { get; init; }
    public DateTimeOffset? GlamourDresserCachedAtUtc { get; init; }
}
