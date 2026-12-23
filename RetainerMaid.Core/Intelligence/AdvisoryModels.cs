using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Intelligence;

public enum AdvisoryCategory
{
    MarketBoardDeal = 0,
    NpcSale = 1,
    GrandCompanyExpertDelivery = 2,
    DomanEnclave = 3,
    Desynthesis = 4,
    Armoire = 5,
    UnregisteredTripleTriad = 6,
    DuplicateCoffers = 7,

    // Legacy / unused categories kept for enum stability if referenced externally.
    GlamourDresser = 100,
    CalamitySalvager = 101,
    OwnershipReview = 102,
    Relocation = 103,
    Consolidation = 104,
    CuratedReview = 105,
}

public enum AdvisorySafetyStatus
{
    Informational = 0,
    SafeToReview = 1,
    StoredCopyConfirmed = 2,
    ReacquisitionVerified = 3,
    Protected = 4,
    UnknownOwnership = 5,
    UnknownReacquisition = 6,
    RequiresManualReview = 7,
    Deferred = 8,
}

/// <summary>One physical affected stack instance referenced by a recommendation.</summary>
public sealed record AdvisoryAffectedStack
{
    public required string SlotKey { get; init; }
    public required uint ItemId { get; init; }
    public required string ItemName { get; init; }
    public ushort? IconId { get; init; }
    public required int Quantity { get; init; }
    public bool IsHq { get; init; }
    public required string SourceContainerId { get; init; }
    public required string SourceContainerName { get; init; }
    public string? DestinationContainerId { get; init; }
    public string? DestinationContainerName { get; init; }
    public string ProtectionState { get; init; } = "None";
    public long EstimatedGil { get; init; }
    public string? Detail { get; init; }
}

public sealed class AdvisoryRecommendation
{
    public required AdvisoryCategory Category { get; init; }
    public required string SlotKey { get; init; }
    public required uint ItemId { get; init; }
    public required string ItemName { get; init; }
    public required int Quantity { get; init; }
    public required string ContainerId { get; init; }
    public required string ContainerName { get; init; }
    public required string SuggestedAction { get; init; }

    /// <summary>Plain-language player description. Technical details go in DiagnosticExplanation.</summary>
    public required string Reason { get; init; }
    public string EstimatedBenefit { get; init; } = "-";

    public string PlayerDescription => Reason;
    public string? DiagnosticExplanation { get; init; }
    public string? Warning { get; init; }
    public StorageGroup StorageGroup { get; init; } = StorageGroup.Miscellaneous;
    public string? DestinationContainerId { get; init; }
    public string? DestinationContainerName { get; init; }
    public string? RoleName { get; init; }
    public int SlotsFreed { get; init; }
    public int SlotsConsumedAtDestination { get; init; }
    public bool IsSlotImpactKnown { get; init; } = true;
    public bool FreesPlayerInventorySlots { get; init; }
    public bool FreesRetainerSlots { get; init; }
    public string? SlotImpactNote { get; init; }
    public IReadOnlyList<AdvisoryAffectedStack> AffectedStacks { get; init; } = [];
    public AdvisorySafetyStatus SafetyStatus { get; init; } = AdvisorySafetyStatus.Informational;
    public bool IsDeferred { get; init; }
    public bool IsDisposalSuggestion { get; init; }
    public long EstimatedGil { get; init; }
}

/// <summary>
/// Aggregated user-facing recommendation card data. Preserves references to every
/// affected stack and to the underlying item-level recommendations.
/// </summary>
public sealed class AdvisoryGroup
{
    public required string Id { get; init; }
    public required AdvisoryCategory Category { get; init; }
    public required string Action { get; init; }
    public required string Description { get; init; }
    public StorageGroup StorageGroup { get; init; } = StorageGroup.Miscellaneous;
    public IReadOnlyList<AdvisoryAffectedStack> AffectedStacks { get; init; } = [];
    public int TotalQuantity { get; init; }
    public int StackCount { get; init; }
    public int SlotsFreed { get; init; }
    public int SlotsConsumedAtDestination { get; init; }
    public int PlayerInventorySlotsFreed { get; init; }
    public int RetainerSlotsFreed { get; init; }
    public bool IsSlotImpactKnown { get; init; } = true;
    public string? SlotImpactNote { get; init; }
    public IReadOnlyList<string> SourceContainerNames { get; init; } = [];
    public string? SuggestedDestination { get; init; }
    public AdvisorySafetyStatus SafetyStatus { get; init; } = AdvisorySafetyStatus.Informational;
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public bool IsDeferred { get; init; }
    public long EstimatedGil { get; init; }
    public IReadOnlyList<AdvisoryRecommendation> Recommendations { get; init; } = [];
}
