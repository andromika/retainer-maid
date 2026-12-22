using RetainerMaid.Core.Disposition;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Stack/identity-based desired-layout override for a specific physical inventory stack.
/// Replaces per-ItemId destination pinning so distinct physical stacks of the same ItemId
/// remain independently addressable across containers and slots.
/// </summary>
public sealed record StackLayoutOverride
{
    /// <summary>
    /// Canonical slot key ("{ContainerId}|{SubContainerKey}|{SlotIndex}") in the observed snapshot.
    /// </summary>
    public required string OriginSlotKey { get; init; }

    /// <summary>
    /// Deterministic stack/instance identity key from InventoryIdentityService.
    /// </summary>
    public required string IdentityKey { get; init; }

    public required uint ItemId { get; init; }
    public bool IsHq { get; init; }
    public int LastKnownQuantity { get; init; }

    /// <summary>
    /// Explicit user-selected destination container for this stack, or null if not destination-pinned.
    /// </summary>
    public string? TargetContainerId { get; init; }

    /// <summary>
    /// Optional 0-based visual linear slot index preferred inside TargetContainerId.
    /// </summary>
    public int? PreferredTargetLinearSlot { get; init; }

    /// <summary>
    /// Optional stack-specific protection lock (true = locked in current slot).
    /// </summary>
    public bool? IsProtectedOverride { get; init; }

    public bool MarkedForGcTurnIn { get; init; }
    public bool MarkedForNpcSale { get; init; }
    public bool MarkedForDesynth { get; init; }

    public bool HasAnyMark => MarkedForGcTurnIn || MarkedForNpcSale || MarkedForDesynth;

    public bool IsMarked(ItemMarkKind kind) => kind switch
    {
        ItemMarkKind.GcTurnIn => MarkedForGcTurnIn,
        ItemMarkKind.NpcSale => MarkedForNpcSale,
        ItemMarkKind.Desynth => MarkedForDesynth,
        _ => false,
    };

    public StackLayoutOverride WithMark(ItemMarkKind kind, bool marked, DateTimeOffset updatedAtUtc) => this with
    {
        MarkedForGcTurnIn = kind == ItemMarkKind.GcTurnIn ? marked : MarkedForGcTurnIn,
        MarkedForNpcSale = kind == ItemMarkKind.NpcSale ? marked : MarkedForNpcSale,
        MarkedForDesynth = kind == ItemMarkKind.Desynth ? marked : MarkedForDesynth,
        UpdatedAtUtc = updatedAtUtc,
    };

    /// <summary>
    /// True when a snapshot refresh moved/altered the origin slot and could not uniquely match
    /// this override without risking silent reassignment to another stack.
    /// </summary>
    public bool IsAmbiguous { get; init; }

    public string? AmbiguityReason { get; init; }

    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public enum DesiredLayoutRejectionCode
{
    None = 0,
    NoSelection = 1,
    SourceNotFound = 2,
    SourceReadOnly = 3,
    ProtectedItem = 4,
    DestinationNotFound = 5,
    DestinationUnavailable = 6,
    DestinationReadOnly = 7,
    DestinationCapacityExceeded = 8,
    UniqueItemConflict = 9,
    InvalidSlotIndex = 10,
    PlanLockedForExecution = 11,
}

public sealed class DesiredLayoutEditResult
{
    public required bool Accepted { get; init; }
    public DesiredLayoutRejectionCode RejectionCode { get; init; }
    public required string Message { get; init; }
    public ReorganizationPlan? UpdatedPlan { get; init; }

    public static DesiredLayoutEditResult Ok(string message, ReorganizationPlan? plan) => new()
    {
        Accepted = true,
        RejectionCode = DesiredLayoutRejectionCode.None,
        Message = message,
        UpdatedPlan = plan,
    };

    public static DesiredLayoutEditResult Rejected(DesiredLayoutRejectionCode code, string message) => new()
    {
        Accepted = false,
        RejectionCode = code,
        Message = message,
    };
}
