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

/// <summary>
/// Shared presentation state synchronized across OrganizerWindow and all detached ContainerWindows.
/// Caches computed ContainerGridViewModels to avoid per-frame allocations and Lumina lookups.
/// </summary>
public sealed class OrganizerState
{
    private OrganizerViewMode _viewMode = OrganizerViewMode.Planned;
    private bool _dirty = true;

    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private IMetadataService? _metadataService;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();
    private HashSet<string> _disposalSuggestionKeys = new(StringComparer.Ordinal);
    private Dictionary<string, ContainerType> _containerTypes = new(StringComparer.Ordinal);
    private OwnershipAnalysisResult? _ownership;
    private IReadOnlyDictionary<uint, UserItemOverride> _itemOverrides = new Dictionary<uint, UserItemOverride>();
    private IReadOnlyDictionary<string, StackLayoutOverride> _stackOverrides = new Dictionary<string, StackLayoutOverride>();
    private PlanningSettings _planningSettings = new();

    public const string DecisionLimboContainerId = "__decision_limbo__";

    private List<ContainerGridViewModel> _cachedContainers = [];
    private List<ContainerGridViewModel>? _sourceContainers;
    private ContainerGridViewModel? _limboContainer;
    private bool _limboDirty = true;
    private Dictionary<string, ContainerGridViewModel> _cachedById = new(StringComparer.Ordinal);
    private Dictionary<string, string> _containerDisplayNames = new(StringComparer.Ordinal);
    private HashSet<string>? _wizardNonMainContainerIds;
    private readonly object _passLock = new();
    private readonly List<OrganizationPassSummary> _livePasses = [];
    private bool _isOrganizing;
    private bool _showOrganizationPasses;

    public bool IsOrganizing
    {
        get { lock (_passLock) return _isOrganizing; }
    }

    public bool ShowOrganizationPasses
    {
        get { lock (_passLock) return _showOrganizationPasses && (_isOrganizing || _livePasses.Count > 0); }
    }

    public void BeginIntelligentOrganization()
    {
        lock (_passLock)
        {
            _isOrganizing = true;
            _showOrganizationPasses = true;
            _livePasses.Clear();
        }
    }

    public void ReportOrganizationPass(OrganizationPassSummary pass)
    {
        lock (_passLock)
        {
            var idx = _livePasses.FindIndex(p => p.PassNumber == pass.PassNumber);
            if (idx >= 0)
            {
                _livePasses[idx] = pass;
            }
            else
            {
                _livePasses.Add(pass);
                _livePasses.Sort((a, b) => a.PassNumber.CompareTo(b.PassNumber));
            }
        }
    }

    public void CompleteIntelligentOrganization(IReadOnlyList<OrganizationPassSummary>? finalPasses = null)
    {
        lock (_passLock)
        {
            if (finalPasses is { Count: > 0 })
            {
                _livePasses.Clear();
                _livePasses.AddRange(finalPasses);
            }
            _isOrganizing = false;
        }
    }

    public IReadOnlyList<OrganizationPassSummary> GetOrganizationPasses()
    {
        lock (_passLock)
        {
            return _livePasses.ToList();
        }
    }

    public void DismissOrganizationPasses()
    {
        lock (_passLock)
        {
            if (!_isOrganizing)
            {
                _showOrganizationPasses = false;
                _livePasses.Clear();
            }
        }
    }

    public void SetWizardNonMainContainers(IReadOnlyCollection<string>? containerIds)
    {
        if (containerIds is null || containerIds.Count == 0)
        {
            if (_wizardNonMainContainerIds is not null)
            {
                _wizardNonMainContainerIds = null;
                MarkDirty();
            }
            return;
        }

        if (_wizardNonMainContainerIds is not null
            && _wizardNonMainContainerIds.Count == containerIds.Count
            && _wizardNonMainContainerIds.SetEquals(containerIds))
        {
            return;
        }

        _wizardNonMainContainerIds = new HashSet<string>(containerIds, StringComparer.Ordinal);
        MarkDirty();
    }

    public bool IsNonMainAvailabilityContainer(string containerId)
        => _wizardNonMainContainerIds is not null
            ? _wizardNonMainContainerIds.Contains(containerId)
            : _plan?.NonMainContainerIds.Contains(containerId) == true;

    public OrganizerViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (_viewMode != value)
            {
                _viewMode = value;
                _dirty = true;
            }
        }
    }

    public OrganizerFilterState Filters { get; } = new();
    public HashSet<string> SelectedSlotKeys { get; } = new(StringComparer.Ordinal);
    public string? LastClickedSlotKey { get; set; }

    private readonly OrganizerNavigationState _navigation = new();
    private float? _focusCellMinY;
    private float? _focusCellMaxY;
    private int _focusScrollFramesRemaining;

    /// <summary>Exact slot key the Organizer should scroll into view while navigation focus is pending.</summary>
    public string? PendingFocusSlotKey => _navigation.PendingFocusSlotKey;
    public string? NavigationHighlightSlotKey => _navigation.HighlightSlotKey;
    public string? NavigationDestinationContainerId => _navigation.HighlightDestinationContainerId;

    /// <summary>
    /// Locates one physical stack by its exact SlotKey. Item names are deliberately not used
    /// here because the same name can occur in several containers and slot indices.
    /// </summary>
    public void FocusSlotKey(
        SlotKeyReference reference,
        string? destinationContainerId = null,
        OrganizerViewMode viewMode = OrganizerViewMode.Original,
        OrganizerMovementFilter? movementFilter = null,
        DateTimeOffset? nowUtc = null)
    {
        var slotKey = reference.ToSlotKey();
        var now = nowUtc ?? DateTimeOffset.UtcNow;

        Filters.Clear();
        ViewMode = viewMode;
        if (movementFilter.HasValue)
        {
            Filters.MovementFilter = movementFilter.Value;
        }

        CollapsedContainerIds.Remove(reference.ContainerId);
        PoppedOutContainerIds.Remove(reference.ContainerId);
        // Clear any drag/scroll capture from the previous window so the wheel works at once.
        DraggingSlotKeys = [];
        DragCandidateSlotKey = null;
        HoverDropContainerId = null;
        HoverDropLinearSlot = null;

        SelectedSlotKeys.Clear();
        SelectedSlotKeys.Add(slotKey);
        LastClickedSlotKey = slotKey;
        _navigation.FocusSlot(
            reference,
            destinationContainerId,
            viewMode switch
            {
                OrganizerViewMode.Planned => OrganizerNavigationView.Planned,
                OrganizerViewMode.Diff => OrganizerNavigationView.Diff,
                _ => OrganizerNavigationView.Original,
            },
            now);
        _focusCellMinY = null;
        _focusCellMaxY = null;
        _focusScrollFramesRemaining = 4;
        MarkDirty();
        SetFeedback("Showing the recommended item.", isError: false);
    }

    public void ClearPendingFocusSlotKey()
    {
        _navigation.CompletePendingFocus();
        _focusCellMinY = null;
        _focusCellMaxY = null;
        _focusScrollFramesRemaining = 0;
    }

    public void TickNavigationHighlight(DateTimeOffset? nowUtc = null)
    {
        _navigation.Tick(nowUtc ?? DateTimeOffset.UtcNow);
    }

    public bool IsNavigationTarget(string? slotKey, DateTimeOffset? nowUtc = null)
        => _navigation.IsTargetHighlighted(slotKey, nowUtc ?? DateTimeOffset.UtcNow);

    public bool IsNavigationContainerHighlighted(string? containerId, DateTimeOffset? nowUtc = null)
        => _navigation.IsContainerHighlighted(containerId, nowUtc ?? DateTimeOffset.UtcNow);

    public bool IsNavigationDestinationHighlighted(string? containerId, DateTimeOffset? nowUtc = null)
        => _navigation.IsDestinationHighlighted(containerId, nowUtc ?? DateTimeOffset.UtcNow);

    public void ReportFocusCellRect(string slotKey, float minY, float maxY)
    {
        if (!string.Equals(PendingFocusSlotKey, slotKey, StringComparison.Ordinal))
        {
            return;
        }

        _focusCellMinY = minY;
        _focusCellMaxY = maxY;
    }

    /// <summary>
    /// Scrolls only the current Organizer cabinet child so the target cell is visible.
    /// Returns true while navigation focus is still settling.
    /// </summary>
    public bool ApplyPendingScrollFocus(float viewportTopY, float viewportBottomY, float maxScrollY, float margin)
    {
        if (PendingFocusSlotKey is null)
        {
            return false;
        }

        if (_focusCellMinY.HasValue && _focusCellMaxY.HasValue)
        {
            var delta = NavigationScrollMath.ComputeScrollDelta(
                _focusCellMinY.Value,
                _focusCellMaxY.Value,
                viewportTopY,
                viewportBottomY,
                ImGui.GetScrollY(),
                maxScrollY,
                margin);
            if (MathF.Abs(delta) > 0.5f)
            {
                ImGui.SetScrollY(Math.Clamp(ImGui.GetScrollY() + delta, 0f, MathF.Max(0f, maxScrollY)));
            }

            // One precise adjustment keeps wheel scrolling free from the next frame on.
            ClearPendingFocusSlotKey();
            return false;
        }

        _focusScrollFramesRemaining--;
        if (_focusScrollFramesRemaining <= 0)
        {
            ClearPendingFocusSlotKey();
            return false;
        }

        return true;
    }

    public void SearchItem(uint itemId, bool isHq)
    {
        Filters.Clear();
        Filters.ExactSearch = new ExactItemSearch(itemId, isHq);
        Filters.SearchQuery = Filters.ExactSearch.DisplayText;
        _navigation.ClearHighlight();
        MarkDirty();
    }

    public int SelectAllMatchingCells(Func<InventoryCellViewModel, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        SelectedSlotKeys.Clear();
        PendingSingleSelectSlotKey = null;
        IsBoxSelectCandidate = false;
        IsBoxSelecting = false;
        BoxSelectBaseKeys.Clear();

        void CollectFromGrid(ContainerGridViewModel? grid)
        {
            if (grid is null)
            {
                return;
            }

            foreach (var cell in grid.Cells)
            {
                if (cell.VisualKind != InventoryCellVisualKind.Occupied
                    || cell.Stack is null
                    || string.IsNullOrWhiteSpace(cell.OriginSlotKey))
                {
                    continue;
                }

                if (predicate(cell))
                {
                    SelectedSlotKeys.Add(cell.OriginSlotKey);
                }
            }
        }

        foreach (var grid in GetContainers())
        {
            CollectFromGrid(grid);
        }

        if (_viewMode == OrganizerViewMode.Planned)
        {
            foreach (var grid in GetUnassignedContainers())
            {
                CollectFromGrid(grid);
            }

            CollectFromGrid(GetDecisionLimboContainer());
        }

        LastClickedSlotKey = SelectedSlotKeys.FirstOrDefault();
        _navigation.OnSelectionChanged(LastClickedSlotKey);
        return SelectedSlotKeys.Count;
    }

    public int SelectAllSameUiCategory(InventoryCellViewModel sourceCell)
    {
        ArgumentNullException.ThrowIfNull(sourceCell);
        var categoryId = sourceCell.Metadata?.UiCategoryId ?? 0;
        var categoryName = sourceCell.Metadata?.UiCategoryName ?? string.Empty;
        if (categoryId == 0 && string.IsNullOrWhiteSpace(categoryName))
        {
            return 0;
        }

        return SelectAllMatchingCells(cell =>
        {
            var meta = cell.Metadata;
            if (meta is null)
            {
                return false;
            }

            return categoryId != 0
                ? meta.UiCategoryId == categoryId
                : string.Equals(meta.UiCategoryName, categoryName, StringComparison.OrdinalIgnoreCase);
        });
    }

    public int SelectAllSameSupercategory(InventoryCellViewModel sourceCell)
    {
        ArgumentNullException.ThrowIfNull(sourceCell);
        var supercategory = sourceCell.Supercategory;
        if (supercategory == ItemSupercategory.None)
        {
            return 0;
        }

        return SelectAllMatchingCells(cell => cell.Supercategory == supercategory);
    }

    public int SelectAllSameItemOccurrences(InventoryCellViewModel sourceCell)
    {
        ArgumentNullException.ThrowIfNull(sourceCell);
        var itemId = sourceCell.Stack?.ItemId ?? 0;
        if (itemId == 0)
        {
            return 0;
        }

        return SelectAllMatchingCells(cell => cell.Stack?.ItemId == itemId);
    }

    /// <summary>
    /// Slot keys being dragged. Kept as a mutable list so every drag frame can refresh previews
    /// without losing multi-selection context between the source cell and drop targets.
    /// </summary>
    public List<string> DraggingSlotKeys { get; set; } = [];
    public string? HoverDropContainerId { get; set; }
    public int? HoverDropLinearSlot { get; set; }
    public bool IsDragActive => DraggingSlotKeys.Count > 0;
    public string? DragCandidateSlotKey { get; set; }
    public System.Numerics.Vector2 DragCandidateStartPos { get; set; }
    public string? PendingSingleSelectSlotKey { get; set; }
    public bool IsBoxSelectCandidate { get; set; }
    public bool IsBoxSelecting { get; set; }
    public System.Numerics.Vector2 BoxSelectStartPos { get; set; }
    public System.Numerics.Vector2 BoxSelectCurrentPos { get; set; }
    public bool BoxSelectAdditive { get; set; }
    public HashSet<string> BoxSelectBaseKeys { get; } = new(StringComparer.Ordinal);
    private readonly List<(string SlotKey, System.Numerics.Vector2 Min, System.Numerics.Vector2 Max)> _renderedSelectableCells = [];

    public void BeginBoxSelectFrame() => _renderedSelectableCells.Clear();

    public void RegisterRenderedSelectableCell(string slotKey, System.Numerics.Vector2 min, System.Numerics.Vector2 max)
        => _renderedSelectableCells.Add((slotKey, min, max));

    public void UpdateBoxSelect(System.Numerics.Vector2 mousePos)
    {
        BoxSelectCurrentPos = mousePos;
        var min = System.Numerics.Vector2.Min(BoxSelectStartPos, BoxSelectCurrentPos);
        var max = System.Numerics.Vector2.Max(BoxSelectStartPos, BoxSelectCurrentPos);
        SelectedSlotKeys.Clear();
        if (BoxSelectAdditive)
        {
            foreach (var key in BoxSelectBaseKeys)
            {
                SelectedSlotKeys.Add(key);
            }
        }
        foreach (var (slotKey, cellMin, cellMax) in _renderedSelectableCells)
        {
            if (cellMax.X >= min.X && cellMin.X <= max.X && cellMax.Y >= min.Y && cellMin.Y <= max.Y)
            {
                SelectedSlotKeys.Add(slotKey);
            }
        }
    }

    public HashSet<string> CollapsedContainerIds { get; } = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unavailableRetainers = new(StringComparer.Ordinal);
    public HashSet<string> PoppedOutContainerIds { get; } = new(StringComparer.Ordinal);

    public sealed record OrganizerToast(
        int Id,
        string Message,
        bool IsError,
        DateTimeOffset CreatedAtUtc,
        TimeSpan Duration);

    private readonly object _toastLock = new();
    private readonly List<OrganizerToast> _toasts = [];
    private int _nextToastId;

    public string? LastFeedbackMessage { get; private set; }
    public bool LastFeedbackIsError { get; private set; }

    public CharacterInventoryState? InventoryState => _state;
    public bool IsInvitationConfirmedExpired(string slotKey)
        => _state is not null && _planningSettings.Curated.IsExpired(_state.CharacterContentId, slotKey);
    public ReorganizationPlan? Plan => _plan;
    public CalculatedExecutionPlan? FreshExecutionPlan { get; private set; }
    public ExecutionPlanStatus ExecutionPlanStatus { get; private set; } = ExecutionPlanStatus.NotCalculated;
    public string? ExecutionPlanInvalidationReason { get; private set; }

    public void UpdateExecutionPlan(
        ExecutionPlanStatus status,
        CalculatedExecutionPlan? freshPlan,
        string? invalidationReason)
    {
        ExecutionPlanStatus = status;
        FreshExecutionPlan = status == ExecutionPlanStatus.Fresh ? freshPlan : null;
        ExecutionPlanInvalidationReason = status == ExecutionPlanStatus.Invalidated ? invalidationReason : null;
    }

    public string GetItemName(uint itemId) => _metadataService?.GetItemMetadata(itemId)?.Name ?? $"Item #{itemId}";
    public IReadOnlyDictionary<string, string> ContainerDisplayNames
    {
        get
        {
            EnsureRebuilt();
            return _containerDisplayNames;
        }
    }

    public event Action<string, bool>? PopOutRequested;

    public void SetFeedback(string? message, bool isError)
    {
        LastFeedbackMessage = message;
        LastFeedbackIsError = isError;

        lock (_toastLock)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                _toasts.Clear();
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var duration = isError ? TimeSpan.FromSeconds(6.5) : TimeSpan.FromSeconds(4.5);
            if (_toasts.Count > 0 && string.Equals(_toasts[^1].Message, message, StringComparison.Ordinal))
            {
                _toasts[^1] = _toasts[^1] with { IsError = isError, CreatedAtUtc = now, Duration = duration };
                return;
            }

            _toasts.Add(new OrganizerToast(++_nextToastId, message, isError, now, duration));
            while (_toasts.Count > 4)
            {
                _toasts.RemoveAt(0);
            }
        }
    }

    public IReadOnlyList<OrganizerToast> GetActiveToasts(DateTimeOffset nowUtc)
    {
        lock (_toastLock)
        {
            _toasts.RemoveAll(t => nowUtc - t.CreatedAtUtc >= t.Duration);
            return _toasts.ToList();
        }
    }

    public void DismissToast(int toastId)
    {
        lock (_toastLock)
        {
            _toasts.RemoveAll(t => t.Id == toastId);
        }
    }

    public void MarkDirty() { _dirty = true; _sourceContainers = null; _limboDirty = true; _limboContainer = null; }

    public void UpdateData(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        OwnershipAnalysisResult? ownership,
        IReadOnlyDictionary<uint, UserItemOverride> itemOverrides,
        IReadOnlyDictionary<string, StackLayoutOverride> stackOverrides,
        PlanningSettings planningSettings,
        IReadOnlyList<AdvisoryRecommendation>? advisories = null)
    {
        if (_state?.CharacterContentId != state?.CharacterContentId)
            _unavailableRetainers.Clear();

        _state = state;
        _plan = plan;
        _metadataService = metadataService;
        _prices = prices;
        _dispositions = dispositions;
        _containerTypes = (state?.Containers ?? []).ToDictionary(c => c.Snapshot.ContainerId,
            c => c.Snapshot.Type, StringComparer.Ordinal);
        _disposalSuggestionKeys = (advisories ?? [])
            .Where(a => !a.IsDeferred && (a.IsDisposalSuggestion || a.Category is AdvisoryCategory.NpcSale
                or AdvisoryCategory.GrandCompanyExpertDelivery or AdvisoryCategory.Desynthesis))
            .SelectMany(a => a.AffectedStacks.Select(s => s.SlotKey).Append(a.SlotKey))
            .ToHashSet(StringComparer.Ordinal);
        _ownership = ownership;
        _itemOverrides = itemOverrides;
        _stackOverrides = stackOverrides;
        _planningSettings = planningSettings;
        _dirty = true;
        _sourceContainers = null;
        _limboDirty = true;
        _limboContainer = null;

        if (state is not null)
        {
            // The client may not identify paid retainers explicitly. An unavailable
            // retainer with unknown payment status is also collapsed by default.
            var unavailable = state.Containers
                .Select(c => c.Snapshot)
                .Where(s => s.Type == ContainerType.Retainer && !s.IsAvailable && s.IsPaidRetainer != false)
                .Select(s => s.ContainerId)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var id in unavailable)
                if (!_unavailableRetainers.Contains(id))
                    CollapsedContainerIds.Add(id);
            _unavailableRetainers.Clear();
            _unavailableRetainers.UnionWith(unavailable);
        }

        // Prune any selected slot keys that vanished on snapshot refresh
        if (state is not null && SelectedSlotKeys.Count > 0)
        {
            var validKeys = state.Containers
                .SelectMany(c => c.Snapshot.Items)
                .Select(i => OwnershipAssessment.MakeSlotKey(i.ContainerId, i.SubContainerKey, i.SlotIndex))
                .ToHashSet(StringComparer.Ordinal);
            SelectedSlotKeys.RemoveWhere(k => !validKeys.Contains(k));
        }
    }

    public void SetPoppedOut(string containerId, bool poppedOut)
    {
        var changed = poppedOut
            ? PoppedOutContainerIds.Add(containerId)
            : PoppedOutContainerIds.Remove(containerId);
        if (changed)
        {
            PopOutRequested?.Invoke(containerId, poppedOut);
        }
    }

    public void HandleCellSelectionClick(ContainerGridViewModel container, InventoryCellViewModel cell, bool ctrlHeld, bool shiftHeld)
    {
        if (string.IsNullOrWhiteSpace(cell.OriginSlotKey))
        {
            if (!ctrlHeld && !shiftHeld)
            {
                SelectedSlotKeys.Clear();
                LastClickedSlotKey = null;
                _navigation.OnSelectionChanged(null);
            }
            return;
        }

        var key = cell.OriginSlotKey;
        _navigation.OnSelectionChanged(key);
        ClearPendingFocusSlotKey();
        if (shiftHeld && !string.IsNullOrWhiteSpace(LastClickedSlotKey))
        {
            var occupied = container.Cells
                .Where(c => !string.IsNullOrWhiteSpace(c.OriginSlotKey))
                .ToList();
            var idxA = occupied.FindIndex(c => string.Equals(c.OriginSlotKey, LastClickedSlotKey, StringComparison.Ordinal));
            var idxB = occupied.FindIndex(c => string.Equals(c.OriginSlotKey, key, StringComparison.Ordinal));
            if (idxA >= 0 && idxB >= 0)
            {
                if (!ctrlHeld)
                {
                    SelectedSlotKeys.Clear();
                }
                var lo = Math.Min(idxA, idxB);
                var hi = Math.Max(idxA, idxB);
                for (var i = lo; i <= hi; i++)
                {
                    SelectedSlotKeys.Add(occupied[i].OriginSlotKey!);
                }
                return;
            }
        }

        if (ctrlHeld)
        {
            if (!SelectedSlotKeys.Remove(key))
            {
                SelectedSlotKeys.Add(key);
            }
            LastClickedSlotKey = key;
            return;
        }

        SelectedSlotKeys.Clear();
        SelectedSlotKeys.Add(key);
        LastClickedSlotKey = key;
    }

    public IReadOnlyList<string> GetDragBatchForCell(InventoryCellViewModel cell)
    {
        if (string.IsNullOrWhiteSpace(cell.OriginSlotKey) || !cell.IsDraggable)
        {
            return [];
        }

        if (SelectedSlotKeys.Contains(cell.OriginSlotKey) && SelectedSlotKeys.Count > 1)
        {
            // Collect all currently selected draggable slot keys across containers
            EnsureRebuilt();
            var allSources = _cachedContainers.Concat(GetUnassignedContainers());
            var limbo = GetDecisionLimboContainer();
            if (limbo is not null) allSources = allSources.Append(limbo);
            var draggableSelected = allSources
                .SelectMany(c => c.Cells)
                .Where(c => c.IsDraggable && !string.IsNullOrWhiteSpace(c.OriginSlotKey) && SelectedSlotKeys.Contains(c.OriginSlotKey!))
                .Select(c => c.OriginSlotKey!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (draggableSelected.Count > 0)
            {
                return draggableSelected;
            }
        }

        return [cell.OriginSlotKey];
    }

    /// <summary>
    /// Returns all movable (unprotected, unlocked, writable-source) slot keys for a context-menu
    /// "Move to" action on <paramref name="cell"/>, respecting multi-selection across bags even
    /// if some selected stacks are locked or protected.
    /// </summary>
    public IReadOnlyList<string> GetMovableBatchForCell(InventoryCellViewModel cell)
    {
        if (string.IsNullOrWhiteSpace(cell.OriginSlotKey) || cell.Stack is null)
        {
            return [];
        }

        bool CanMoveCell(ContainerGridViewModel container, InventoryCellViewModel candidate)
            => !container.IsReadOnlyType
                && container.IsAvailable
                && candidate.VisualKind == InventoryCellVisualKind.Occupied
                && candidate.Stack is not null
                && !string.IsNullOrWhiteSpace(candidate.OriginSlotKey)
                && !candidate.IsProtected
                && !candidate.IsLocked;

        if (SelectedSlotKeys.Contains(cell.OriginSlotKey) && SelectedSlotKeys.Count > 1)
        {
            EnsureRebuilt();
            var allSources = _cachedContainers.Concat(GetUnassignedContainers());
            var limbo = GetDecisionLimboContainer();
            if (limbo is not null) allSources = allSources.Append(limbo);

            var movableSelected = allSources
                .SelectMany(container => container.Cells
                    .Where(c => CanMoveCell(container, c) && SelectedSlotKeys.Contains(c.OriginSlotKey!))
                    .Select(c => c.OriginSlotKey!))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (movableSelected.Count > 0)
            {
                return movableSelected;
            }
        }

        if (!cell.IsProtected && !cell.IsLocked)
        {
            if (!_containerTypes.TryGetValue(cell.Stack.ContainerId, out var srcType)
                || DesiredLayoutService.IsWritableStorageType(srcType))
            {
                return [cell.OriginSlotKey];
            }
        }

        return [];
    }

    /// <summary>
    /// Returns all planner-eligible writable destination compartments for context-menu "Move to",
    /// independent of active container filters or view mode.
    /// </summary>
    public IReadOnlyList<ContainerGridViewModel> GetMoveTargets()
    {
        if (_state is null)
        {
            return [];
        }

        EnsureRebuilt();
        var summariesById = _plan?.Layout.Containers.ToDictionary(c => c.ContainerId, c => c, StringComparer.Ordinal)
            ?? new Dictionary<string, PlannedContainerSummary>(StringComparer.Ordinal);

        var targets = new List<ContainerGridViewModel>();
        foreach (var entry in ContainerOrdering.OrderContainerEntries(_state.Containers))
        {
            var snap = entry.Snapshot;
            if (!DesiredLayoutService.IsPlannerInventory(snap, _planningSettings))
            {
                continue;
            }

            if (_cachedById.TryGetValue(snap.ContainerId, out var cached))
            {
                targets.Add(cached);
                continue;
            }

            summariesById.TryGetValue(snap.ContainerId, out var summary);
            _planningSettings.RetainerRoles.TryGetValue(snap.ContainerId, out var role);
            targets.Add(new ContainerGridViewModel
            {
                ContainerId = snap.ContainerId,
                DisplayName = snap.DisplayName,
                Type = snap.Type,
                Tier = summary?.Tier ?? default,
                RoleName = role?.RoleName,
                Freshness = entry.Freshness,
                IsAvailable = snap.IsAvailable,
                IsEditable = true,
                IsReadOnlyType = false,
                Capacity = snap.Capacity,
                EffectiveCapacity = summary?.EffectiveCapacity ?? snap.Capacity,
                OriginalOccupiedSlots = snap.Items.Count,
                PlannedOccupiedSlots = summary?.PlannedOccupiedSlots ?? snap.Items.Count,
                DisplayedOccupiedSlots = summary?.PlannedOccupiedSlots ?? snap.Items.Count,
                IncomingCount = summary?.IncomingCount ?? 0,
                OutgoingCount = summary?.OutgoingCount ?? 0,
                MatchingItemCount = 0,
                ProtectedItemCount = 0,
                PreferredBlocksPerRow = 1,
                Blocks = [],
                Cells = [],
            });
        }

        return targets;
    }

    /// <summary>
    /// Returns a representative cell for the current drag batch so the drag preview can be
    /// rendered independently of whichever grid cell happens to own the ImGui drag source.
    /// </summary>
    public InventoryCellViewModel? GetDraggedPreviewCell()
    {
        if (DraggingSlotKeys.Count == 0)
        {
            return null;
        }

        EnsureRebuilt();
        var firstKey = DraggingSlotKeys[0];
        var allSources = _cachedContainers.Concat(GetUnassignedContainers());
        var limbo = GetDecisionLimboContainer();
        if (limbo is not null) allSources = allSources.Append(limbo);
        return allSources
            .SelectMany(c => c.Cells)
            .FirstOrDefault(c => string.Equals(c.OriginSlotKey, firstKey, StringComparison.Ordinal));
    }

    public IReadOnlyList<ContainerGridViewModel> GetContainers(bool includeReadOnlyContainers = true)
    {
        EnsureRebuilt();
        return includeReadOnlyContainers
            ? _cachedContainers
            : _cachedContainers.Where(c => !c.IsReadOnlyType).ToList();
    }

    public IReadOnlyList<ContainerGridViewModel> GetUnassignedContainers()
    {
        if (_sourceContainers is not null) return _sourceContainers;
        _sourceContainers = [];
        if (_state is null || _metadataService is null) return _sourceContainers;
        var assigned = _plan?.Layout.Placements.Select(PlannedSlotLayout.KeyOf).ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var entry in ContainerOrdering.OrderContainerEntries(
            _state.Containers.Where(c => DesiredLayoutService.IsPlannerInventory(c.Snapshot, _planningSettings))))
        {
            var snap = entry.Snapshot;
            var (blocks, capacity, perRow) = ComputeContainerGeometry(snap);
            var cells = new InventoryCellViewModel[capacity];
            for (var i = 0; i < capacity; i++)
            {
                var (sub, slot) = MapLinearToSubSlot(snap.Type, i);
                cells[i] = new InventoryCellViewModel { LinearSlotIndex = i, SubContainerKey = sub, SubSlotIndex = slot, VisualKind = InventoryCellVisualKind.Empty };
            }
            var count = 0;
            foreach (var stack in snap.Items)
            {
                var key = OwnershipAssessment.MakeSlotKey(stack.ContainerId, stack.SubContainerKey, stack.SlotIndex);
                if (assigned.Contains(key)) continue;
                var linear = MapSubSlotToLinear(snap.Type, stack.SubContainerKey, stack.SlotIndex, 0, capacity);
                if (linear < 0 || linear >= capacity) continue;
                cells[linear] = BuildOccupiedCell(linear, stack.SubContainerKey, stack.SlotIndex, key, stack,
                    stack.Quantity, null, InventoryCellVisualKind.Occupied, isEditableContainer: true);
                count++;
            }
            if (count == 0) continue;
            _sourceContainers.Add(new ContainerGridViewModel
            {
                ContainerId = snap.ContainerId, DisplayName = snap.DisplayName, Type = snap.Type,
                Tier = StorageTier.Excluded, Freshness = entry.Freshness, IsAvailable = true,
                IsEditable = false, IsReadOnlyType = false, Capacity = capacity, EffectiveCapacity = capacity,
                OriginalOccupiedSlots = snap.Items.Count, PlannedOccupiedSlots = count, DisplayedOccupiedSlots = count,
                IncomingCount = 0, OutgoingCount = 0, MatchingItemCount = count, ProtectedItemCount = cells.Count(c => c.IsProtected),
                PreferredBlocksPerRow = perRow, Blocks = blocks, Cells = cells,
            });
        }
        return _sourceContainers;
    }

    public ContainerGridViewModel? GetDecisionLimboContainer()
    {
        if (!_limboDirty) return _limboContainer;
        _limboDirty = false;
        _limboContainer = null;

        if (_state is null || _metadataService is null || _plan is null || !_plan.HasUnresolvedLimbo)
            return null;

        var assigned = _plan.Layout.Placements.Select(PlannedSlotLayout.KeyOf).ToHashSet(StringComparer.Ordinal);
        var stacksByKey = new Dictionary<string, ItemStack>(StringComparer.Ordinal);
        foreach (var entry in _state.Containers)
        {
            foreach (var stack in entry.Snapshot.Items)
            {
                var key = OwnershipAssessment.MakeSlotKey(stack.ContainerId, stack.SubContainerKey, stack.SlotIndex);
                stacksByKey[key] = stack;
            }
        }

        // Preserve _plan.DecisionLimboSlotKeys order (most insignificant items first).
        var limboStacks = new List<(string Key, ItemStack Stack)>();
        foreach (var key in _plan.DecisionLimboSlotKeys)
        {
            if (!assigned.Contains(key) && stacksByKey.TryGetValue(key, out var stack))
            {
                limboStacks.Add((key, stack));
            }
        }

        if (limboStacks.Count == 0)
            return null;

        const int columns = 10;
        var rows = (limboStacks.Count + columns - 1) / columns;
        var cells = new List<InventoryCellViewModel>(limboStacks.Count);
        for (var i = 0; i < limboStacks.Count; i++)
        {
            var (key, stack) = limboStacks[i];
            cells.Add(BuildOccupiedCell(
                i,
                stack.SubContainerKey,
                stack.SlotIndex,
                key,
                stack,
                stack.Quantity,
                null,
                InventoryCellVisualKind.Occupied,
                isEditableContainer: true));
        }

        _limboContainer = new ContainerGridViewModel
        {
            ContainerId = DecisionLimboContainerId,
            DisplayName = "Decision Limbo Area",
            Type = ContainerType.Unknown,
            Tier = StorageTier.Excluded,
            Freshness = SnapshotFreshness.Fresh,
            IsAvailable = true,
            IsEditable = false,
            IsReadOnlyType = false,
            Capacity = cells.Count,
            EffectiveCapacity = cells.Count,
            OriginalOccupiedSlots = cells.Count,
            PlannedOccupiedSlots = cells.Count,
            DisplayedOccupiedSlots = cells.Count,
            IncomingCount = 0,
            OutgoingCount = 0,
            MatchingItemCount = cells.Count(c => c.MatchesActiveFilter),
            ProtectedItemCount = cells.Count(c => c.IsProtected),
            PreferredBlocksPerRow = 1,
            Blocks =
            [
                new ContainerSubBlockGeometry
                {
                    BlockLabel = $"Awaiting decision ({cells.Count})",
                    Columns = columns,
                    Rows = rows,
                    StartLinearSlot = 0,
                    SlotCount = cells.Count,
                },
            ],
            Cells = cells,
        };
        return _limboContainer;
    }

    public ContainerGridViewModel? GetContainer(string containerId)
    {
        EnsureRebuilt();
        return _cachedById.GetValueOrDefault(containerId);
    }

    private void EnsureRebuilt()
    {
        if (!_dirty)
        {
            return;
        }

        _dirty = false;
        _cachedContainers = BuildContainerModels();
        _cachedById = _cachedContainers.ToDictionary(c => c.ContainerId, c => c, StringComparer.Ordinal);
    }

    private List<ContainerGridViewModel> BuildContainerModels()
    {
        _containerDisplayNames.Clear();
        if (_state is null || _metadataService is null)
        {
            return [];
        }

        foreach (var c in ContainerOrdering.OrderContainerEntries(_state.Containers))
        {
            _containerDisplayNames[c.Snapshot.ContainerId] = c.Snapshot.DisplayName;
        }

        var summariesById = _plan?.Layout.Containers.ToDictionary(c => c.ContainerId, c => c, StringComparer.Ordinal)
            ?? new Dictionary<string, PlannedContainerSummary>(StringComparer.Ordinal);

        var placementsByOriginKey = new Dictionary<string, PlannedItemPlacement>(StringComparer.Ordinal);
        if (_plan is not null)
        {
            foreach (var p in _plan.Layout.Placements)
            {
                var key = OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex);
                placementsByOriginKey[key] = p;
            }
        }

        var supportedEntries = ContainerOrdering.OrderContainerEntries(
            _state.Containers
                .Where(c => IsSupportedCabinetContainer(c.Snapshot))
                .Where(c => _viewMode == OrganizerViewMode.Original || DesiredLayoutService.IsPlannerInventory(c.Snapshot, _planningSettings)));

        var result = new List<ContainerGridViewModel>(supportedEntries.Count);
        foreach (var entry in supportedEntries)
        {
            var snap = entry.Snapshot;
            if (!string.IsNullOrWhiteSpace(Filters.ContainerFilter)
                && !string.Equals(Filters.ContainerFilter, snap.ContainerId, StringComparison.Ordinal))
            {
                continue;
            }

            summariesById.TryGetValue(snap.ContainerId, out var summary);
            _planningSettings.RetainerRoles.TryGetValue(snap.ContainerId, out var role);

            var isReadOnlyType = !DesiredLayoutService.IsWritableStorageType(snap.Type);
            var isExcludedByRole = role?.ExcludedFromPlanning == true;
            var hasValidSnapshot = snap.CapturedAtUtc.HasValue || snap.Type == ContainerType.PlayerInventory;
            var isEditable = _viewMode == OrganizerViewMode.Planned
                && snap.IsAvailable
                && !isReadOnlyType
                && !isExcludedByRole
                && hasValidSnapshot;

            var (blocks, totalSlots, preferredBlocksPerRow) = ComputeContainerGeometry(snap);

            var cells = BuildCellsForContainer(
                snap,
                blocks,
                totalSlots,
                isEditable,
                placementsByOriginKey);

            if (_viewMode == OrganizerViewMode.Diff)
            {
                var hasAnyChange = (summary?.IncomingCount ?? 0) > 0
                    || (summary?.OutgoingCount ?? 0) > 0
                    || cells.Any(c => c.VisualKind == InventoryCellVisualKind.OutgoingGhost
                                   || c.IsNewlyAssigned
                                   || c.IsConsolidated
                                   || c.IsMovingOut
                                   || c.IsProposedNpcSale
                                   || c.IsDisposalSuggested
                                   || c.IsUserPinned);
                if (!hasAnyChange && string.IsNullOrWhiteSpace(Filters.ContainerFilter))
                {
                    continue;
                }
            }

            var matchingCount = cells.Count(c => c.VisualKind != InventoryCellVisualKind.Empty && c.MatchesActiveFilter);
            var protectedCount = cells.Count(c => c.VisualKind != InventoryCellVisualKind.Empty && c.IsProtected);
            var displayedOccupied = cells.Count(c => c.VisualKind == InventoryCellVisualKind.Occupied);

            string? displayRole = null;
            if (role is not null && !RetainerDescriptorService.IsGenericPlaceholderRoleName(role.RoleName, snap.DisplayName))
            {
                displayRole = role.RoleName;
            }
            else if (snap.Type == ContainerType.Retainer)
            {
                displayRole = summary?.SuggestedDescriptor
                    ?? RetainerDescriptorService.ComputeDescriptor(
                        snap.ContainerId,
                        snap.Items.Select(i => _metadataService?.GetItemMetadata(i.ItemId)),
                        role,
                        _planningSettings);
            }

            result.Add(new ContainerGridViewModel
            {
                ContainerId = snap.ContainerId,
                DisplayName = snap.DisplayName,
                RoleName = displayRole,
                Type = snap.Type,
                Tier = summary?.Tier ?? (isReadOnlyType ? StorageTier.Excluded : StorageTier.Tier1_FreeRetainer),
                Freshness = entry.Freshness,
                IsAvailable = snap.IsAvailable,
                IsEditable = isEditable,
                IsReadOnlyType = isReadOnlyType,
                IsDimmedNonMain = IsNonMainAvailabilityContainer(snap.ContainerId),
                Capacity = snap.Type == ContainerType.ArmouryChest ? totalSlots : snap.Capacity,
                EffectiveCapacity = snap.Type == ContainerType.ArmouryChest ? totalSlots : (summary?.EffectiveCapacity ?? snap.Capacity),
                OriginalOccupiedSlots = summary?.OriginalOccupiedSlots ?? snap.Items.Count,
                PlannedOccupiedSlots = snap.Type == ContainerType.ArmouryChest ? displayedOccupied : (summary?.PlannedOccupiedSlots ?? snap.Items.Count),
                DisplayedOccupiedSlots = snap.Type == ContainerType.ArmouryChest
                    ? displayedOccupied
                    : _viewMode == OrganizerViewMode.Original
                        ? snap.Items.Count
                        : (summary?.PlannedOccupiedSlots ?? displayedOccupied),
                IncomingCount = summary?.IncomingCount ?? 0,
                OutgoingCount = summary?.OutgoingCount ?? 0,
                MatchingItemCount = matchingCount,
                ProtectedItemCount = protectedCount,
                PreferredBlocksPerRow = preferredBlocksPerRow,
                Blocks = blocks,
                Cells = cells,
            });
        }

        return result;
    }

    private List<InventoryCellViewModel> BuildCellsForContainer(
        ContainerSnapshot snap,
        IReadOnlyList<ContainerSubBlockGeometry> blocks,
        int totalSlots,
        bool containerIsEditable,
        Dictionary<string, PlannedItemPlacement> placementsByOriginKey)
    {
        var cells = new InventoryCellViewModel?[totalSlots];

        // Helper to create an empty slot cell
        InventoryCellViewModel CreateEmpty(int linear)
        {
            var (subKey, subSlot) = MapLinearToSubSlot(snap.Type, linear);
            return new InventoryCellViewModel
            {
                LinearSlotIndex = linear,
                SubContainerKey = subKey,
                SubSlotIndex = subSlot,
                VisualKind = InventoryCellVisualKind.Empty,
                MatchesActiveFilter = !Filters.HasAnyActiveFilter,
            };
        }

        if (_viewMode == OrganizerViewMode.Original || _plan is null || !DesiredLayoutService.IsWritableStorageType(snap.Type))
        {
            var items = FilterArmouryItems(snap);
            for (var idx = 0; idx < items.Count; idx++)
            {
                var stack = items[idx];
                var linear = MapSubSlotToLinear(snap.Type, stack.SubContainerKey, stack.SlotIndex, idx, totalSlots);
                if (linear < 0 || linear >= totalSlots)
                {
                    continue;
                }

                var originKey = OwnershipAssessment.MakeSlotKey(stack.ContainerId, stack.SubContainerKey, stack.SlotIndex);
                placementsByOriginKey.TryGetValue(originKey, out var placement);
                cells[linear] = BuildOccupiedCell(
                    linear,
                    stack.SubContainerKey,
                    stack.SlotIndex,
                    originKey,
                    stack,
                    stack.Quantity,
                    placement,
                    InventoryCellVisualKind.Occupied,
                    isEditableContainer: false);
            }
        }
        else
        {
            // Planned or Diff mode for writable containers. Placement order is already final:
            // no sorting happens here, only slot lookup from the shared planned slot layout.
            var targetPlacements = _plan.Layout.Placements
                .Where(p => string.Equals(p.TargetContainerId, snap.ContainerId, StringComparison.Ordinal))
                .ToList();
            var mergedExtraByAnchor = new Dictionary<string, int>(StringComparer.Ordinal);
            var absorbedIntoAnchor = new HashSet<string>(StringComparer.Ordinal);

            foreach (var p in targetPlacements)
            {
                var key = OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex);
                if (!string.IsNullOrWhiteSpace(p.ConsolidateIntoSlotKey) && !string.Equals(p.ConsolidateIntoSlotKey, key, StringComparison.Ordinal))
                {
                    mergedExtraByAnchor[p.ConsolidateIntoSlotKey] = mergedExtraByAnchor.GetValueOrDefault(p.ConsolidateIntoSlotKey) + p.PlannedQuantity;
                    absorbedIntoAnchor.Add(key);
                }
            }

            var slotMap = PlannedSlotLayout.ComputeOrganizerVisual(_plan.Layout, _state!, _metadataService);
            var overflowItems = new List<(string OriginKey, PlannedItemPlacement Placement, int DisplayQty)>();

            foreach (var p in targetPlacements)
            {
                var originKey = OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex);
                if (absorbedIntoAnchor.Contains(originKey))
                {
                    continue;
                }

                var meta = _metadataService!.GetItemMetadata(p.OriginalStack.ItemId);
                var maxStack = Math.Max(1, meta?.StackSize ?? 999);
                var totalQty = p.PlannedQuantity + mergedExtraByAnchor.GetValueOrDefault(originKey);
                var primaryQty = Math.Min(maxStack, totalQty);
                var overflowQty = totalQty - primaryQty;

                // Use the shared planned slot map for every stack. Explicit pins and
                // protected stacks keep their slot; all other stacks fill from the first
                // free slot so the visible planned grid has no unnecessary gaps.
                var targetSlot = slotMap.TryGetValue(originKey, out var mapped) ? mapped : -1;
                if (targetSlot >= 0 && targetSlot < totalSlots && cells[targetSlot] is null)
                {
                    var (subKey, subSlot) = MapLinearToSubSlot(snap.Type, targetSlot);
                    cells[targetSlot] = BuildOccupiedCell(
                        targetSlot,
                        subKey,
                        subSlot,
                        originKey,
                        p.OriginalStack,
                        primaryQty,
                        p,
                        InventoryCellVisualKind.Occupied,
                        containerIsEditable);
                }

                while (overflowQty > 0)
                {
                    var chunk = Math.Min(maxStack, overflowQty);
                    overflowQty -= chunk;
                    overflowItems.Add((originKey, p, chunk));
                }
            }

            // Place overflow chunks of consolidated stacks into the next free slots without sorting.
            foreach (var overflow in overflowItems)
            {
                var freeStart = 0;
                var freeLimit = totalSlots;
                if (snap.Type == ContainerType.ArmouryChest)
                {
                    var armSubKey = SlotLinearMapper.ArmourySubKeyForItem(_metadataService!.GetItemMetadata(overflow.Placement.OriginalStack.ItemId));
                    if (armSubKey is null)
                    {
                        continue;
                    }

                    freeStart = SlotLinearMapper.ArmouryOffset(armSubKey);
                    freeLimit = freeStart + SlotLinearMapper.ArmouryCapacity(armSubKey);
                }

                var freeSlot = freeStart;
                while (freeSlot < freeLimit && cells[freeSlot] is not null)
                {
                    freeSlot++;
                }

                if (freeSlot >= freeLimit)
                {
                    continue;
                }

                var (subKey, subSlot) = MapLinearToSubSlot(snap.Type, freeSlot);
                cells[freeSlot] = BuildOccupiedCell(
                    freeSlot,
                    subKey,
                    subSlot,
                    overflow.OriginKey,
                    overflow.Placement.OriginalStack,
                    overflow.DisplayQty,
                    overflow.Placement,
                    InventoryCellVisualKind.Occupied,
                    containerIsEditable);
            }

            // In Diff mode, render outgoing/absorbed items in their vacated original slots as OutgoingGhost cells.
            if (_viewMode == OrganizerViewMode.Diff)
            {
                var outgoing = _plan.Layout.Placements
                    .Where(p => string.Equals(p.SourceContainerId, snap.ContainerId, StringComparison.Ordinal)
                             && (!string.Equals(p.TargetContainerId, snap.ContainerId, StringComparison.Ordinal)
                                 || !string.IsNullOrWhiteSpace(p.ConsolidateIntoSlotKey)))
                    .ToList();

                foreach (var outP in outgoing)
                {
                    var origLinear = MapSubSlotToLinear(snap.Type, outP.OriginalStack.SubContainerKey, outP.OriginalStack.SlotIndex, 0, totalSlots);
                    if (origLinear >= 0 && origLinear < totalSlots && cells[origLinear] is null)
                    {
                        var originKey = OwnershipAssessment.MakeSlotKey(outP.OriginalStack.ContainerId, outP.OriginalStack.SubContainerKey, outP.OriginalStack.SlotIndex);
                        cells[origLinear] = BuildOccupiedCell(
                            origLinear,
                            outP.OriginalStack.SubContainerKey,
                            outP.OriginalStack.SlotIndex,
                            originKey,
                            outP.OriginalStack,
                            outP.OriginalStack.Quantity,
                            outP,
                            InventoryCellVisualKind.OutgoingGhost,
                            isEditableContainer: false);
                    }
                }
            }
        }

        var finalCells = new List<InventoryCellViewModel>(totalSlots);
        for (var i = 0; i < totalSlots; i++)
        {
            finalCells.Add(cells[i] ?? CreateEmpty(i));
        }

        _ = blocks;
        return finalCells;
    }

    private InventoryCellViewModel BuildOccupiedCell(
        int linear,
        string subKey,
        int subSlot,
        string originKey,
        ItemStack stack,
        int displayQty,
        PlannedItemPlacement? placement,
        InventoryCellVisualKind visualKind,
        bool isEditableContainer)
    {
        var meta = _metadataService!.GetItemMetadata(stack.ItemId);
        _dispositions.TryGetValue(originKey, out var disposition);
        _prices.TryGetValue(stack.ItemId, out var priceEval);
        if (!ItemTradeability.CanSellOnMarket(stack, meta))
            priceEval = null;
        OwnershipAssessment? ownership = null;
        _ownership?.AssessmentsBySlotKey.TryGetValue(originKey, out ownership);
        _stackOverrides.TryGetValue(originKey, out var stackOv);
        _itemOverrides.TryGetValue(stack.ItemId, out var itemOv);

        var isInArmouryChest = _containerTypes.TryGetValue(stack.ContainerId, out var stackContainerType)
            && stackContainerType == ContainerType.ArmouryChest;
        var inGearset = ownership?.Evidences.Any(e => e.Source == OwnershipSource.Gearset && e.Status == OwnershipStatus.Owned) == true;
        var isGearsetLocked = isInArmouryChest && inGearset;

        // User protection is explicit stack protection. System safety classifications and gearset locks do not use the blue user-protection highlight.
        var isProtected = !isGearsetLocked
            && ((placement?.IsProtected == true)
                || (stackOv?.IsProtectedOverride == true && !stackOv.IsAmbiguous));
        var isSystemProtected = itemOv?.IsOffLimits == true
            || disposition?.Action == ItemDisposition.OffLimits
            || disposition?.Classification.HasTag(ClassificationTags.Protected) == true;

        var isUserPinned = (placement?.IsUserPinned == true)
            || (!string.IsNullOrWhiteSpace(stackOv?.TargetContainerId) && stackOv?.IsAmbiguous != true)
            || !string.IsNullOrWhiteSpace(itemOv?.PinnedContainerId);

        var isNewlyAssigned = visualKind == InventoryCellVisualKind.Occupied
            && placement is not null
            && !string.Equals(placement.SourceContainerId, placement.TargetContainerId, StringComparison.Ordinal);

        var isConsolidated = (placement?.ChangeKind == PlannedChangeKind.Consolidated)
            || displayQty != stack.Quantity;

        var isMovingOut = visualKind == InventoryCellVisualKind.OutgoingGhost
            || (_viewMode == OrganizerViewMode.Original
                && placement is not null
                && !string.Equals(placement.SourceContainerId, placement.TargetContainerId, StringComparison.Ordinal));

        var isNpcSale = placement?.ChangeKind == PlannedChangeKind.PlannedNpcSale
            || disposition?.Action == ItemDisposition.PrepareForNpcSale;
        var isDisposalSuggested = isNpcSale || disposition?.Action == ItemDisposition.PrepareForMarketBoard
            || _disposalSuggestionKeys.Contains(originKey);
        var isDiffMoved = placement is not null
            && !SameBroadInventory(placement.SourceContainerId, placement.TargetContainerId);

        var matchesFilter = EvaluateFilterMatch(
            stack,
            meta,
            disposition,
            isProtected,
            isUserPinned,
            isNewlyAssigned,
            isConsolidated,
            isMovingOut,
            isNpcSale,
            isDisposalSuggested,
            out var isSearchMatch);

        return new InventoryCellViewModel
        {
            LinearSlotIndex = linear,
            SubContainerKey = subKey,
            SubSlotIndex = subSlot,
            VisualKind = visualKind,
            OriginSlotKey = originKey,
            Stack = stack,
            Metadata = meta,
            DisplayQuantity = displayQty,
            Placement = placement,
            Disposition = disposition,
            PriceEvaluation = priceEval,
            Ownership = ownership,
            StackOverride = stackOv,
            ItemOverride = itemOv,
            IsProtected = isProtected,
            IsLocked = isGearsetLocked,
            IsSystemProtected = isSystemProtected,
            IsUserPinned = isUserPinned,
            IsNewlyAssigned = isNewlyAssigned,
            IsConsolidated = isConsolidated,
            IsMovingOut = isMovingOut,
            IsProposedNpcSale = isNpcSale,
            IsDisposalSuggested = isDisposalSuggested,
            IsDiffMoved = isDiffMoved,
            IsDraggable = isEditableContainer && visualKind == InventoryCellVisualKind.Occupied && !isProtected && !isGearsetLocked,
            MatchesActiveFilter = matchesFilter,
            IsSearchHighlight = isSearchMatch,
            Supercategory = ItemSupercategoryResolver.Resolve(stack, meta, _planningSettings.StorageGroups),
        };
    }

    private bool SameBroadInventory(string source, string target)
    {
        if (string.Equals(source, target, StringComparison.Ordinal)) return true;
        return _containerTypes.TryGetValue(source, out var sourceType)
            && _containerTypes.TryGetValue(target, out var targetType)
            && sourceType is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag
            && targetType is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag;
    }

    private bool EvaluateFilterMatch(
        ItemStack stack,
        ItemMetadata? meta,
        DispositionDecision? disposition,
        bool isProtected,
        bool isUserPinned,
        bool isNewlyAssigned,
        bool isConsolidated,
        bool isMovingOut,
        bool isNpcSale,
        bool isDisposalSuggested,
        out bool isSearchMatch)
    {
        isSearchMatch = false;
        if (Filters.ExactSearch is not null)
        {
            // Search Item uses exact ItemId and HQ identity, never an ambiguous display-name match.
            if (!Filters.ExactSearch.Matches(stack))
            {
                return false;
            }
            isSearchMatch = true;
        }
        else
        {
            var query = Filters.SearchQuery.Trim();
            if (query.Length > 0)
            {
                var name = meta?.Name ?? $"Item #{stack.ItemId}";
                var cat = meta?.UiCategoryName ?? string.Empty;
                var hit = name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || cat.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || stack.ItemId.ToString().Contains(query, StringComparison.Ordinal)
                    || (disposition?.Classification.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)) == true);
                if (!hit)
                {
                    return false;
                }
                isSearchMatch = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(Filters.CategoryFilter)
            && !string.Equals(meta?.UiCategoryName, Filters.CategoryFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Filters.RarityFilter.HasValue && (meta?.Rarity ?? 1) != Filters.RarityFilter.Value)
        {
            return false;
        }

        if (Filters.QualityFilter == OrganizerQualityFilter.HqOnly && !stack.IsHq)
        {
            return false;
        }

        if (Filters.QualityFilter == OrganizerQualityFilter.NqOnly && stack.IsHq)
        {
            return false;
        }

        if (Filters.ProtectionFilter == OrganizerProtectionFilter.ProtectedOnly && !isProtected)
        {
            return false;
        }

        if (Filters.ProtectionFilter == OrganizerProtectionFilter.UnlockedOnly && isProtected)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(Filters.ClassificationTagFilter)
            && (disposition is null || !disposition.Classification.HasTag(Filters.ClassificationTagFilter)))
        {
            return false;
        }

        if (Filters.DispositionFilter.HasValue && disposition?.Action != Filters.DispositionFilter.Value)
        {
            return false;
        }

        var changed = isNewlyAssigned || isConsolidated || isMovingOut || isDisposalSuggested;
        return Filters.MovementFilter switch
        {
            OrganizerMovementFilter.ChangedOnly => changed || isUserPinned,
            OrganizerMovementFilter.MovingOnly => isNewlyAssigned || isMovingOut,
            OrganizerMovementFilter.ConsolidatingOnly => isConsolidated,
            OrganizerMovementFilter.UserPinnedOnly => isUserPinned,
            OrganizerMovementFilter.NpcSaleOnly => isNpcSale,
            OrganizerMovementFilter.UnchangedOnly => !changed,
            _ => true,
        };
    }

    public static (IReadOnlyList<ContainerSubBlockGeometry> Blocks, int TotalSlots, int PreferredBlocksPerRow) ComputeContainerGeometry(
        ContainerSnapshot snap)
    {
        switch (snap.Type)
        {
            case ContainerType.PlayerInventory:
            {
                // FFXIV 4 bag pages of 35 slots (5 cols x 7 rows).
                var cap = snap.Capacity > 0 ? snap.Capacity : 140;
                var blockCount = Math.Max(1, (cap + 34) / 35);
                var blocks = new List<ContainerSubBlockGeometry>(blockCount);
                for (var b = 0; b < blockCount; b++)
                {
                    var start = b * 35;
                    var count = Math.Min(35, cap - start);
                    blocks.Add(new ContainerSubBlockGeometry
                    {
                        BlockLabel = $"Bag {b + 1}",
                        Columns = 5,
                        Rows = (count + 4) / 5,
                        StartLinearSlot = start,
                        SlotCount = count,
                    });
                }
                return (blocks, cap, 4);
            }

            case ContainerType.Saddlebag:
            case ContainerType.PremiumSaddlebag:
            {
                // FFXIV Chocobo Saddlebag: Left & Right pockets of 35 slots (5 cols x 7 rows)
                var cap = snap.Capacity > 0 ? snap.Capacity : 70;
                var blockCount = Math.Max(1, (cap + 34) / 35);
                var blocks = new List<ContainerSubBlockGeometry>(blockCount);
                for (var b = 0; b < blockCount; b++)
                {
                    var start = b * 35;
                    var count = Math.Min(35, cap - start);
                    blocks.Add(new ContainerSubBlockGeometry
                    {
                        BlockLabel = b == 0 ? "Left Pocket" : $"Pocket {b + 1}",
                        Columns = 5,
                        Rows = (count + 4) / 5,
                        StartLinearSlot = start,
                        SlotCount = count,
                    });
                }
                return (blocks, cap, 2);
            }

            case ContainerType.Retainer:
            {
                // The game displays five 35-slot bags, even though its internal pages hold 25 slots.
                var cap = snap.Capacity > 0 ? snap.Capacity : 175;
                var blockCount = Math.Max(1, (cap + 34) / 35);
                var blocks = new List<ContainerSubBlockGeometry>(blockCount);
                for (var b = 0; b < blockCount; b++)
                {
                    var start = b * 35;
                    var count = Math.Min(35, cap - start);
                    blocks.Add(new ContainerSubBlockGeometry
                    {
                        BlockLabel = $"Compartment {b + 1}",
                        Columns = 5,
                        Rows = (count + 4) / 5,
                        StartLinearSlot = start,
                        SlotCount = count,
                    });
                }
                return (blocks, cap, 5);
            }

            case ContainerType.RetainerMarket:
            {
                var cap = Math.Max(20, snap.Items.Count);
                return ([new ContainerSubBlockGeometry
                {
                    BlockLabel = "Market Listings (Read-Only)",
                    Columns = 5,
                    Rows = (cap + 4) / 5,
                    StartLinearSlot = 0,
                    SlotCount = cap,
                }], cap, 1);
            }

            case ContainerType.Equipped:
            {
                var cap = Math.Max(14, snap.Items.Count);
                return ([new ContainerSubBlockGeometry
                {
                    BlockLabel = "Equipped Gear (Read-Only)",
                    Columns = 7,
                    Rows = (cap + 6) / 7,
                    StartLinearSlot = 0,
                    SlotCount = cap,
                }], cap, 1);
            }

            case ContainerType.ArmouryChest:
            {
                // Show every armoury section on its own row group, in this order:
                // Row 0: Weapon, Secondary
                // Row 1: Head, Body, Hands, Legs, Feet
                // Row 2: Earrings, Necklace, Bracelets, Rings
                // Soul crystals and the old "Occupied" view are not shown.
                var blocks = new List<ContainerSubBlockGeometry>(SlotLinearMapper.ArmouryCategories.Count);
                var start = 0;
                foreach (var category in SlotLinearMapper.ArmouryCategories)
                {
                    var columns = category.Capacity >= 50 ? 10 : 5;
                    blocks.Add(new ContainerSubBlockGeometry
                    {
                        BlockLabel = category.DisplayName,
                        Columns = columns,
                        Rows = (category.Capacity + columns - 1) / columns,
                        StartLinearSlot = start,
                        SlotCount = category.Capacity,
                        RowIndex = category.RowIndex,
                    });
                    start += category.Capacity;
                }

                return (blocks, SlotLinearMapper.ArmouryTotalSlots, 1);
            }

            default:
            {
                var cap = Math.Max(10, snap.Items.Count);
                return ([new ContainerSubBlockGeometry
                {
                    BlockLabel = snap.DisplayName,
                    Columns = 10,
                    Rows = (cap + 9) / 10,
                    StartLinearSlot = 0,
                    SlotCount = cap,
                }], cap, 1);
            }
        }
    }

    public static int MapSubSlotToLinear(ContainerType type, string subKey, int slotIndex, int sequentialIndex, int totalSlots)
        => SlotLinearMapper.ToLinear(type, subKey, slotIndex, sequentialIndex, totalSlots);

    public static (string SubContainerKey, int SlotIndex) MapLinearToSubSlot(ContainerType type, int linearSlot)
        => SlotLinearMapper.FromLinear(type, linearSlot);

    private static IReadOnlyList<ItemStack> FilterArmouryItems(ContainerSnapshot snap)
    {
        if (snap.Type != ContainerType.ArmouryChest)
        {
            return snap.Items;
        }

        return snap.Items.Where(i => !string.Equals(i.SubContainerKey, SlotLinearMapper.ArmourySoulCrystalKey, StringComparison.Ordinal)).ToList();
    }

    private static bool IsSupportedCabinetContainer(ContainerSnapshot snap)
    {
        // Hide unowned/empty Premium Saddlebag if never loaded or captured
        if (snap.Type == ContainerType.PremiumSaddlebag && !snap.CapturedAtUtc.HasValue && snap.Items.Count == 0 && snap.Access != ContainerAccess.Live)
        {
            return false;
        }

        // Hide empty RetainerMarket compartments unless items are listed
        if (snap.Type == ContainerType.RetainerMarket && snap.Items.Count == 0)
        {
            return false;
        }

        return snap.Type is ContainerType.PlayerInventory
            or ContainerType.Saddlebag
            or ContainerType.PremiumSaddlebag
            or ContainerType.Retainer
            or ContainerType.ArmouryChest
            or ContainerType.Equipped
            or ContainerType.RetainerMarket;
    }

    private static int ParseTrailingPageNumber(string subKey, int fallback)
    {
        if (string.IsNullOrEmpty(subKey))
        {
            return fallback;
        }

        var end = subKey.Length - 1;
        while (end >= 0 && char.IsDigit(subKey[end]))
        {
            end--;
        }

        if (end < subKey.Length - 1 && int.TryParse(subKey.AsSpan(end + 1), out var num) && num >= 1)
        {
            return num;
        }

        return fallback;
    }
}
