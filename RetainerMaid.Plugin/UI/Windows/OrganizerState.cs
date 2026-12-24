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

/// <summary>
/// Shared presentation state synchronized across OrganizerWindow and all detached ContainerWindows.
/// Caches computed ContainerGridViewModels to avoid per-frame allocations and Lumina lookups.
/// </summary>
public sealed partial class OrganizerState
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
}
