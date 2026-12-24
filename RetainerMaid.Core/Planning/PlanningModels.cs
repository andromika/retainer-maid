using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Validation;

namespace RetainerMaid.Core.Planning;

public enum StorageTier
{
    Excluded = 0,
    Tier0_PlayerInventory = 1,
    Tier0_5_Saddlebag = 2,
    Tier1_FreeRetainer = 3,
    Tier2_PaidRetainer = 4,
    Tier0_2_ArmouryChest = 5,
}

public enum OrganizationMode
{
    UserDefined = 0,
    MaidManaged = 1,
}

public sealed class RetainerRoleConfig
{
    public required string ContainerId { get; init; }
    public required string RoleName { get; set; }
    public StorageTier Tier { get; set; } = StorageTier.Tier1_FreeRetainer;
    public int Priority { get; set; } = 100;
    public bool ExcludedFromPlanning { get; set; }
    public double MaxUtilization { get; set; } = 0.95;
    public double MaxCategoryShare { get; set; } = 0.60;
    public double MinSecondaryShare { get; set; } = 0.0;
    public HashSet<string> PreferredHeuristicCategories { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> SecondaryHeuristicCategories { get; init; } = new(StringComparer.Ordinal);
    public HashSet<ItemDisposition> PreferredDispositions { get; init; } = [];
    public HashSet<string> PreferredUiCategories { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SecondaryCategories { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<StorageGroup> PreferredStorageGroups { get; init; } = [];
    public HashSet<StorageGroup> SecondaryStorageGroups { get; init; } = [];
}

public sealed class PlanningSettings
{
    public int PlayerInventoryFreeSlotReserve { get; set; } = PlayerInventoryPolicy.MinimumVacantSlots;
    public double DefaultMaxUtilization { get; set; } = 0.95;
    public bool AllowPaidRetainerFallbackToFree { get; set; } = true;
    public int CurrentItemLevel { get; set; } = 770;
    public OrganizationMode OrganizationMode { get; set; } = OrganizationMode.UserDefined;
    public StorageGroupSettings StorageGroups { get; init; } = new();
    public CuratedArrangementSettings Curated { get; set; } = new();
    public Dictionary<string, HeuristicCategoryPriorities> HeuristicCategoryPrioritiesByReceiver { get; init; } = new(StringComparer.Ordinal);
    public HashSet<uint> EssentialItemIds { get; init; } = [];
    public Dictionary<string, RetainerRoleConfig> RetainerRoles { get; init; } = new(StringComparer.Ordinal);
    public List<SavedAssignmentTemplate> SavedAssignmentTemplates { get; init; } = [];

    public double WeightMove { get; set; } = 1.0;
    public double WeightRetainerVisit { get; set; } = 3.0;
    public double WeightStaging { get; set; } = 0.5;
}

public sealed class SavedAssignmentTemplate
{
    public required string Name { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public Dictionary<string, RetainerRoleConfig> RetainerRoles { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, HeuristicCategoryPriorities> HeuristicCategoryPrioritiesByReceiver { get; init; } = new(StringComparer.Ordinal);
}

public sealed class HeuristicCategoryPriorities
{
    public HashSet<string> PreferredRuleIds { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> SecondaryRuleIds { get; init; } = new(StringComparer.Ordinal);
}

public static class HeuristicReceiverKey
{
    public static string ForContainer(CharacterInventoryState state, ContainerSnapshot snapshot)
    {
        return snapshot.Type switch
        {
            ContainerType.PlayerInventory => "player-inventory",
            ContainerType.Saddlebag => "saddlebag-free",
            ContainerType.PremiumSaddlebag => "saddlebag-premium",
            ContainerType.Retainer => GetRetainerKey(state, snapshot),
            _ => $"container:{snapshot.ContainerId}",
        };
    }

    private static string GetRetainerKey(CharacterInventoryState state, ContainerSnapshot snapshot)
    {
        var ordered = ContainerOrdering.OrderRetainersOldestFirst(state.Containers.Select(c => c.Snapshot));
        var index = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (string.Equals(ordered[i].ContainerId, snapshot.ContainerId, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }
        return $"retainer:{Math.Max(1, index + 1)}";
    }
}

public enum PlannedChangeKind
{
    Unchanged = 0,
    Protected = 1,
    Moved = 2,
    Consolidated = 3,
    PlannedNpcSale = 4,
}

public sealed class PlannedItemPlacement
{
    public required ItemStack OriginalStack { get; init; }
    public required string SourceContainerId { get; init; }
    public required string TargetContainerId { get; init; }
    public int PlannedQuantity { get; init; }
    public PlannedChangeKind ChangeKind { get; init; }
    public ItemDisposition Disposition { get; init; }
    public string Reason { get; init; } = string.Empty;
    public bool IsProtected { get; init; }
    public bool IsUserPinned { get; init; }
    public bool StageInInventory3Plus { get; init; }
    public int? PreferredTargetLinearSlot { get; init; }
    public string? ConsolidateIntoSlotKey { get; init; }
}

public sealed class PlannedContainerSummary
{
    public required string ContainerId { get; init; }
    public required string DisplayName { get; init; }
    public required ContainerType Type { get; init; }
    public required StorageTier Tier { get; init; }
    public required bool IsAvailable { get; init; }
    public required int Capacity { get; init; }
    public required int EffectiveCapacity { get; init; }
    public required int OriginalOccupiedSlots { get; init; }
    public required int PlannedOccupiedSlots { get; init; }
    public required int IncomingCount { get; init; }
    public required int OutgoingCount { get; init; }
    public required SnapshotFreshness Freshness { get; init; }
    public string? SuggestedDescriptor { get; init; }
}

public enum OrganizationPassStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
}

public sealed record OrganizationPassSummary(
    int PassNumber,
    int TotalPasses,
    string Name,
    OrganizationPassStatus Status,
    string Detail);

public sealed class ProposedLayout
{
    public required ulong CharacterContentId { get; init; }
    public required DateTimeOffset GeneratedAtUtc { get; init; }
    public IReadOnlyList<PlannedContainerSummary> Containers { get; init; } = [];
    public IReadOnlyList<PlannedItemPlacement> Placements { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<OrganizationPassSummary> Passes { get; init; } = [];
    public IReadOnlyList<string> CraftingMaterialPruningCandidateKeys { get; init; } = [];
    public int PhysicalMoveCount { get; init; }
    public int ConsolidationCount { get; init; }
    public int SlotsFreedByConsolidation { get; init; }
    public int PlannedNpcSaleCount { get; init; }
    public int RetainerVisitCount { get; init; }
}

public enum MoveOperationKind
{
    DirectMove = 0,
    ConsolidateMerge = 1,
    StageToPlayer = 2,
    DepositFromPlayer = 3,
}

public sealed class MoveOperation
{
    public required string OperationId { get; init; }
    public required MoveOperationKind Kind { get; init; }
    public required uint ItemId { get; init; }
    public required string IdentityKey { get; init; }
    public required int Quantity { get; init; }
    public required string SourceContainerId { get; init; }
    public required string SourceSubContainerKey { get; init; }
    public required int SourceSlotIndex { get; init; }
    public required string DestinationContainerId { get; init; }
    public ulong? RequiredRetainerId { get; init; }
    public IReadOnlyList<string> DependsOnOperationIds { get; init; } = [];
    public int WaveIndex { get; init; }
    public string Reason { get; init; } = string.Empty;
}

public sealed class MoveGraphBlockedTransfer
{
    public required string SourceContainerId { get; init; }
    public required string SourceContainerName { get; init; }
    public required string DestinationContainerId { get; init; }
    public required string DestinationContainerName { get; init; }
    public required int ItemCount { get; init; }
    public required bool IsStagedInPlayer { get; init; }
}

public sealed class MoveGraphContainerFillSnapshot
{
    public required string ContainerId { get; init; }
    public required string ContainerName { get; init; }
    public required int OccupiedSlots { get; init; }
    public required int Capacity { get; init; }
    public int FreeSlots => Math.Max(0, Capacity - OccupiedSlots);
}

public sealed class MoveGraphBlockedItem
{
    public required uint ItemId { get; init; }
    public required string IdentityKey { get; init; }
    public required int Quantity { get; init; }
    public required string OriginSlotKey { get; init; }
    public required string SourceContainerId { get; init; }
    public required string SourceContainerName { get; init; }
    public required string DestinationContainerId { get; init; }
    public required string DestinationContainerName { get; init; }
    public required string Reason { get; init; }
    public bool IsUniqueConflict { get; init; }
    public string? ConflictingScopeContainerId { get; init; }
    public string? ConflictingScopeContainerName { get; init; }
    public string? ConflictingSlotKey { get; init; }
}

public sealed class MoveGraphDeadlockInfo
{
    public required int StalledAtWaveIndex { get; init; }
    public required int CompletedOperationCount { get; init; }
    public required int PlayerFreeSlotsAtDeadlock { get; init; }
    public required int PlayerStagedItemsAtDeadlock { get; init; }
    public required string Reason { get; init; }
    public IReadOnlyList<MoveGraphBlockedTransfer> BlockedTransfers { get; init; } = [];
    public IReadOnlyList<MoveGraphBlockedItem> BlockedItems { get; init; } = [];
    public IReadOnlyList<MoveGraphContainerFillSnapshot> InvolvedContainers { get; init; } = [];
}

public sealed class MoveGraph
{
    public IReadOnlyList<MoveOperation> Operations { get; init; } = [];
    public IReadOnlyList<ulong> RetainersToVisit { get; init; } = [];
    public int InitialFreePlayerSlots { get; init; }
    public int PeakStagingSlotsUsed { get; init; }
    public bool IsFeasible { get; init; }
    public string? InfeasibilityReason { get; init; }
    public MoveGraphDeadlockInfo? Deadlock { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed class ReorganizationPlan
{
    public required ProposedLayout Layout { get; init; }
    public required MoveGraph MoveGraph { get; init; }
    public required PlanValidationResult Validation { get; init; }
    public int UnassignedStackCount { get; init; }
    public IReadOnlyList<string> DecisionLimboSlotKeys { get; init; } = [];
    public IReadOnlySet<string> NonMainContainerIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>
    /// Exact slot accounting for every container in the plan.
    /// </summary>
    public PlanSpaceBudget? SpaceBudget { get; init; }
    public bool HasUnresolvedLimbo => DecisionLimboSlotKeys.Count > 0;
    public bool IsComplete => UnassignedStackCount == 0 && DecisionLimboSlotKeys.Count == 0;
}

public sealed class ContainerSpaceBudget
{
    public required string ContainerId { get; init; }
    public required string DisplayName { get; init; }
    public required ContainerType Type { get; init; }
    public required int Capacity { get; init; }
    public required int CurrentOccupiedSlots { get; init; }
    public required int PlannedOccupiedSlots { get; init; }
    public required int IncomingSlots { get; init; }
    public required int OutgoingSlots { get; init; }
    public int CurrentFreeSlots => Math.Max(0, Capacity - CurrentOccupiedSlots);
    public int PlannedFreeSlots => Math.Max(0, Capacity - PlannedOccupiedSlots);
    public int OverflowSlots => Math.Max(0, PlannedOccupiedSlots - Capacity);
}

public sealed class PlanSpaceBudget
{
    public IReadOnlyList<ContainerSpaceBudget> Containers { get; init; } = [];
    public int TotalFreeSlots { get; init; }
    public int PlayerFreeSlots { get; init; }
    /// <summary>Free physical slots usable as staging (player inventory plus saddlebags).</summary>
    public int StagingSlots { get; init; }
    public int CrossContainerMoves { get; init; }
    public int SameContainerMoves { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = [];
    public bool HasStagingSpace => StagingSlots > 0;
    public bool RequiresStaging => CrossContainerMoves > 0;
    public bool IsFeasible => Issues.Count == 0;
}
