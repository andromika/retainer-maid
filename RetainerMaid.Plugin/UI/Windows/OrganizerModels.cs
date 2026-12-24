using Dalamud.Bindings.ImGui;
using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Heuristics;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using ItemMetadata = RetainerMaid.Core.Metadata.ItemMetadata;

namespace RetainerMaid.Plugin.UI.Windows;

public enum MaidNavSection
{
    Dashboard = 0,
    Organizer = 1,
    Assignments = 2,
    Advisor = 3,
    Execution = 4,
    Selling = 5,
    Settings = 6,
}

public enum OrganizerViewMode
{
    Original = 0,
    Planned = 1,
    Diff = 2,
}

public enum OrganizerQualityFilter
{
    All = 0,
    HqOnly = 1,
    NqOnly = 2,
}

public enum OrganizerProtectionFilter
{
    All = 0,
    ProtectedOnly = 1,
    UnlockedOnly = 2,
}

public enum OrganizerMovementFilter
{
    All = 0,
    ChangedOnly = 1,
    MovingOnly = 2,
    ConsolidatingOnly = 3,
    UserPinnedOnly = 4,
    NpcSaleOnly = 5,
    UnchangedOnly = 6,
}

public sealed class OrganizerFilterState
{
    public string SearchQuery { get; set; } = string.Empty;
    public ExactItemSearch? ExactSearch { get; set; }
    public string? CategoryFilter { get; set; }
    public string? ContainerFilter { get; set; }
    public byte? RarityFilter { get; set; }
    public OrganizerQualityFilter QualityFilter { get; set; } = OrganizerQualityFilter.All;
    public OrganizerProtectionFilter ProtectionFilter { get; set; } = OrganizerProtectionFilter.All;
    public string? ClassificationTagFilter { get; set; }
    public ItemDisposition? DispositionFilter { get; set; }
    public OrganizerMovementFilter MovementFilter { get; set; } = OrganizerMovementFilter.All;

    public bool HasAnyActiveFilter =>
        ExactSearch is not null
        || !string.IsNullOrWhiteSpace(SearchQuery)
        || !string.IsNullOrWhiteSpace(CategoryFilter)
        || !string.IsNullOrWhiteSpace(ContainerFilter)
        || RarityFilter.HasValue
        || QualityFilter != OrganizerQualityFilter.All
        || ProtectionFilter != OrganizerProtectionFilter.All
        || !string.IsNullOrWhiteSpace(ClassificationTagFilter)
        || DispositionFilter.HasValue
        || MovementFilter != OrganizerMovementFilter.All;

    public int ActiveFilterCount
    {
        get
        {
            var count = 0;
            if (ExactSearch is not null || !string.IsNullOrWhiteSpace(SearchQuery)) count++;
            if (!string.IsNullOrWhiteSpace(CategoryFilter)) count++;
            if (!string.IsNullOrWhiteSpace(ContainerFilter)) count++;
            if (RarityFilter.HasValue) count++;
            if (QualityFilter != OrganizerQualityFilter.All) count++;
            if (ProtectionFilter != OrganizerProtectionFilter.All) count++;
            if (!string.IsNullOrWhiteSpace(ClassificationTagFilter)) count++;
            if (DispositionFilter.HasValue) count++;
            if (MovementFilter != OrganizerMovementFilter.All) count++;
            return count;
        }
    }

    public void Clear()
    {
        SearchQuery = string.Empty;
        ExactSearch = null;
        CategoryFilter = null;
        ContainerFilter = null;
        RarityFilter = null;
        QualityFilter = OrganizerQualityFilter.All;
        ProtectionFilter = OrganizerProtectionFilter.All;
        ClassificationTagFilter = null;
        DispositionFilter = null;
        MovementFilter = OrganizerMovementFilter.All;
    }
}

public enum InventoryCellVisualKind
{
    Empty = 0,
    Occupied = 1,
    OutgoingGhost = 2,
}

public sealed class InventoryCellViewModel
{
    public required int LinearSlotIndex { get; init; }
    public required string SubContainerKey { get; init; }
    public required int SubSlotIndex { get; init; }
    public required InventoryCellVisualKind VisualKind { get; init; }

    public string? OriginSlotKey { get; init; }
    public ItemStack? Stack { get; init; }
    public ItemMetadata? Metadata { get; init; }
    public int DisplayQuantity { get; init; }
    public PlannedItemPlacement? Placement { get; init; }
    public DispositionDecision? Disposition { get; init; }
    public MarketPriceEvaluation? PriceEvaluation { get; init; }
    public OwnershipAssessment? Ownership { get; init; }
    public StackLayoutOverride? StackOverride { get; init; }
    public UserItemOverride? ItemOverride { get; init; }

    public bool IsProtected { get; init; }
    public bool IsLocked { get; init; }
    public bool IsSystemProtected { get; init; }
    public bool IsUserPinned { get; init; }
    public bool IsNewlyAssigned { get; init; }
    public bool IsConsolidated { get; init; }
    public bool IsMovingOut { get; init; }
    public bool IsProposedNpcSale { get; init; }
    public bool IsDisposalSuggested { get; init; }
    public bool IsDiffMoved { get; init; }
    public bool IsDraggable { get; init; }
    public bool MatchesActiveFilter { get; init; } = true;
    public bool IsSearchHighlight { get; init; }
    public ItemSupercategory Supercategory { get; init; }
}

public sealed class ContainerSubBlockGeometry
{
    public required string BlockLabel { get; init; }
    public required int Columns { get; init; }
    public required int Rows { get; init; }
    public required int StartLinearSlot { get; init; }
    public required int SlotCount { get; init; }
    public int RowIndex { get; init; }
}

public sealed class ContainerGridViewModel
{
    public required string ContainerId { get; init; }
    public required string DisplayName { get; init; }
    public string? RoleName { get; init; }
    public required ContainerType Type { get; init; }
    public required StorageTier Tier { get; init; }
    public required SnapshotFreshness Freshness { get; init; }
    public required bool IsAvailable { get; init; }
    public required bool IsEditable { get; init; }
    public required bool IsReadOnlyType { get; init; }
    public bool IsDimmedNonMain { get; init; }
    public required int Capacity { get; init; }
    public required int EffectiveCapacity { get; init; }
    public required int OriginalOccupiedSlots { get; init; }
    public required int PlannedOccupiedSlots { get; init; }
    public required int DisplayedOccupiedSlots { get; init; }
    public required int IncomingCount { get; init; }
    public required int OutgoingCount { get; init; }
    public required int MatchingItemCount { get; init; }
    public required int ProtectedItemCount { get; init; }
    public required int PreferredBlocksPerRow { get; init; }
    public required IReadOnlyList<ContainerSubBlockGeometry> Blocks { get; init; }
    public required IReadOnlyList<InventoryCellViewModel> Cells { get; init; }
}
