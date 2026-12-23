using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Validation;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Manages the user's desired storage layout via stack/identity-based overrides,
/// immediate drag-and-drop validation, Undo/Redo edit history, reset to inventory,
/// snapshot-refresh ambiguity detection, and live MoveGraph + PlanValidation recomputation.
/// </summary>
public sealed class DesiredLayoutService
{
    private readonly ILayoutOptimizationService _layoutOptimizer;
    private readonly IStackLayoutOverrideRepository? _repository;

    private readonly Dictionary<string, StackLayoutOverride> _activeOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _manualOrder = new(StringComparer.Ordinal);
    private readonly Stack<LayoutEditSnapshot> _undoStack = new();
    private readonly Stack<LayoutEditSnapshot> _redoStack = new();
    private bool _intelligentOrganizationEnabled;

    private CharacterInventoryState? _state;
    private IMetadataService? _metadataService;
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();
    private IReadOnlyDictionary<uint, UserItemOverride> _itemOverrides = new Dictionary<uint, UserItemOverride>();
    private PlanningSettings _planningSettings = new();
    private IReadOnlyDictionary<uint, ItemUsageProfile>? _usageProfiles;
    private HashSet<string> _gearsetLockedKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _limboSlotKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nonMainContainerIds = new(StringComparer.Ordinal);
    private ReorganizationPlan? _currentPlan;

    public DesiredLayoutService(
        ILayoutOptimizationService? layoutOptimizer = null,
        IStackLayoutOverrideRepository? repository = null)
    {
        _layoutOptimizer = layoutOptimizer ?? new LayoutOptimizationService();
        _repository = repository;
    }

    public ReorganizationPlan? CurrentPlan => _currentPlan;
    public IReadOnlyDictionary<string, StackLayoutOverride> Overrides => _activeOverrides;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;
    public int AmbiguousOverrideCount => _activeOverrides.Values.Count(o => o.IsAmbiguous);
    public IReadOnlyDictionary<string, List<string>> ManualOrder => _manualOrder;
    public IReadOnlyList<ContainerSnapshot> PlannerInventories => _state is null
        ? []
        : ContainerOrdering.OrderContainers(
            _state.Containers.Select(c => c.Snapshot).Where(c => IsPlannerInventory(c, _planningSettings)));

    public PlannerWizardSuggestion? SuggestWizardPlan(PlannerWizardGoal goal,
        IReadOnlyDictionary<string, HashSet<StorageGroup>> groups, ReduceRetainersOptions? reduceOptions = null)
        => _state is null || _metadataService is null ? null : PlannerWizard.Suggest(
            _state, _metadataService, _planningSettings, _dispositions, _activeOverrides, goal, groups, _gearsetLockedKeys, reduceOptions);

    public static bool IsPlannerInventory(ContainerSnapshot container, PlanningSettings settings)
        => container.IsAvailable && IsWritableStorageType(container.Type)
           && (container.CapturedAtUtc.HasValue || container.Type == ContainerType.PlayerInventory)
           && settings.RetainerRoles.GetValueOrDefault(container.ContainerId)?.ExcludedFromPlanning != true;

    /// <summary>
    /// Reconciles the current destination plan against a new inventory state. Preserves the
    /// planned destination container targets by item contents and recalculates the layout
    /// required to reach that destination.
    /// </summary>
    public ReorganizationPlan SynchronizePreservingDestinations(
        CharacterInventoryState newState,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> itemOverrides,
        PlanningSettings planningSettings,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles = null,
        OwnershipAnalysisResult? ownership = null)
    {
        ArgumentNullException.ThrowIfNull(newState);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(itemOverrides);
        ArgumentNullException.ThrowIfNull(planningSettings);

        var destinationPlan = _currentPlan;

        _state = newState;
        _metadataService = metadataService;
        _dispositions = dispositions;
        _itemOverrides = itemOverrides;
        _planningSettings = planningSettings;
        _usageProfiles = usageProfiles;
        _gearsetLockedKeys = BuildGearsetLockedKeys(newState, ownership);

        if (destinationPlan is null || destinationPlan.Layout.Placements.Count == 0)
        {
            return SynchronizeState(
                newState,
                metadataService,
                dispositions,
                itemOverrides,
                planningSettings,
                nowUtc,
                usageProfiles,
                ownership: ownership);
        }

        // Preserve the destination as a fixed destination layout (decoupled from optimizer regeneration)
        // and remap each current physical stack to its planned destination container by item identity/contents.
        _intelligentOrganizationEnabled = false;
        _limboSlotKeys.Clear();
        _manualOrder.Clear();

        var desiredQuotas = new Dictionary<(string TargetContainerId, uint ItemId, string IdentityKey), int>();
        var protectedOriginKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in destinationPlan.Layout.Placements)
        {
            var meta = metadataService.GetItemMetadata(p.OriginalStack.ItemId);
            var idKey = ComputeCanonicalIdentity(p.OriginalStack, meta);
            var quotaKey = (p.TargetContainerId, p.OriginalStack.ItemId, idKey);
            desiredQuotas[quotaKey] = desiredQuotas.GetValueOrDefault(quotaKey) + p.PlannedQuantity;

            if (p.IsProtected)
            {
                protectedOriginKeys.Add(OwnershipAssessment.MakeSlotKey(
                    p.OriginalStack.ContainerId,
                    p.OriginalStack.SubContainerKey,
                    p.OriginalStack.SlotIndex));
            }
        }

        var oldMarksByKey = _activeOverrides
            .Where(kvp => kvp.Value.HasAnyMark)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);

        _activeOverrides.Clear();

        var plannerContainerIds = newState.Containers
            .Select(c => c.Snapshot)
            .Where(c => IsPlannerInventory(c, planningSettings))
            .Select(c => c.ContainerId)
            .ToHashSet(StringComparer.Ordinal);

        var unmatchedStacks = new List<(ContainerSnapshot Container, ItemStack Stack, string SlotKey, string IdentityKey)>();

        // Pass 1: Stacks already sitting in a container that wants that (ItemId, IdentityKey) stay put first
        // (items already in their destination never need to move again).
        foreach (var c in newState.Containers)
        {
            var snap = c.Snapshot;
            if (!plannerContainerIds.Contains(snap.ContainerId))
            {
                continue;
            }

            foreach (var stack in snap.Items)
            {
                if (snap.Type == ContainerType.ArmouryChest && IsArmourySoulCrystalKey(stack.SubContainerKey))
                {
                    continue;
                }

                var slotKey = OwnershipAssessment.MakeSlotKey(snap.ContainerId, stack.SubContainerKey, stack.SlotIndex);
                var meta = metadataService.GetItemMetadata(stack.ItemId);
                var idKey = ComputeCanonicalIdentity(stack, meta);
                var isProtected = protectedOriginKeys.Contains(slotKey);
                var selfKey = (snap.ContainerId, stack.ItemId, idKey);
                var selfQuota = desiredQuotas.GetValueOrDefault(selfKey);

                if (isProtected || selfQuota >= stack.Quantity)
                {
                    if (selfQuota >= stack.Quantity)
                    {
                        desiredQuotas[selfKey] = selfQuota - stack.Quantity;
                    }

                    oldMarksByKey.TryGetValue(slotKey, out var prevMark);
                    if (isProtected || prevMark is not null)
                    {
                        _activeOverrides[slotKey] = new StackLayoutOverride
                        {
                            OriginSlotKey = slotKey,
                            IdentityKey = idKey,
                            ItemId = stack.ItemId,
                            IsHq = stack.IsHq,
                            LastKnownQuantity = stack.Quantity,
                            TargetContainerId = snap.ContainerId,
                            IsProtectedOverride = isProtected ? true : null,
                            MarkedForGcTurnIn = prevMark?.MarkedForGcTurnIn == true,
                            MarkedForNpcSale = prevMark?.MarkedForNpcSale == true,
                            MarkedForDesynth = prevMark?.MarkedForDesynth == true,
                            UpdatedAtUtc = nowUtc,
                        };
                    }
                }
                else
                {
                    unmatchedStacks.Add((snap, stack, slotKey, idKey));
                }
            }
        }

        // Pass 2: Assign remaining stacks to their planned destination containers that still have
        // unfulfilled quota.
        foreach (var item in unmatchedStacks)
        {
            string targetContainerId = item.Container.ContainerId;
            foreach (var kvp in desiredQuotas.ToList())
            {
                if (kvp.Value >= item.Stack.Quantity
                    && kvp.Key.ItemId == item.Stack.ItemId
                    && string.Equals(kvp.Key.IdentityKey, item.IdentityKey, StringComparison.Ordinal)
                    && plannerContainerIds.Contains(kvp.Key.TargetContainerId))
                {
                    targetContainerId = kvp.Key.TargetContainerId;
                    desiredQuotas[kvp.Key] = kvp.Value - item.Stack.Quantity;
                    break;
                }
            }

            oldMarksByKey.TryGetValue(item.SlotKey, out var prevMark);
            if (!string.Equals(targetContainerId, item.Container.ContainerId, StringComparison.Ordinal) || prevMark is not null)
            {
                _activeOverrides[item.SlotKey] = new StackLayoutOverride
                {
                    OriginSlotKey = item.SlotKey,
                    IdentityKey = item.IdentityKey,
                    ItemId = item.Stack.ItemId,
                    IsHq = item.Stack.IsHq,
                    LastKnownQuantity = item.Stack.Quantity,
                    TargetContainerId = targetContainerId,
                    MarkedForGcTurnIn = prevMark?.MarkedForGcTurnIn == true,
                    MarkedForNpcSale = prevMark?.MarkedForNpcSale == true,
                    MarkedForDesynth = prevMark?.MarkedForDesynth == true,
                    UpdatedAtUtc = nowUtc,
                };
            }
        }

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        return RecomputePlan(nowUtc, sortPlacements: false);
    }

    /// <summary>Replaces the draft with explicit assignments after validating the whole selection.</summary>
    public DesiredLayoutEditResult ApplyPlannerAssignments(IReadOnlyDictionary<string, string> destinations, DateTimeOffset nowUtc,
        IReadOnlyDictionary<string, int>? preferredSlots = null,
        IReadOnlyCollection<string>? limboSlotKeys = null,
        IReadOnlyCollection<string>? nonMainContainerIds = null)
    {
        if (_state is null || _metadataService is null || _currentPlan is null)
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No inventory snapshot loaded.");

        var containers = _state.Containers.Select(c => c.Snapshot).Where(c => IsPlannerInventory(c, _planningSettings))
            .ToDictionary(c => c.ContainerId, StringComparer.Ordinal);
        var stacks = containers.Values.SelectMany(c => c.Items).ToDictionary(
            s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex), StringComparer.Ordinal);
        var used = containers.Keys.ToDictionary(id => id, _ => new HashSet<int>(), StringComparer.Ordinal);
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        var unique = containers.Keys.ToDictionary(id => id, _ => new HashSet<uint>(), StringComparer.Ordinal);
        foreach (var (key, target) in destinations)
        {
            if (!stacks.TryGetValue(key, out var stack) || !containers.TryGetValue(target, out var dest))
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.DestinationUnavailable, "A source or destination is unavailable.");
            if ((IsStackProtected(key) || IsGearsetLocked(key)) && target != stack.ContainerId)
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.ProtectedItem,
                    IsGearsetLocked(key) ? "Gearset items are locked and must stay in their original inventory." : "Protected stacks must stay in their original inventory.");
            if (dest.Type == ContainerType.ArmouryChest && IsArmourySoulCrystalKey(stack.SubContainerKey))
                continue;
            if (dest.Type == ContainerType.ArmouryChest && SlotLinearMapper.ArmourySubKeyForItem(_metadataService.GetItemMetadata(stack.ItemId)) is null)
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.DestinationReadOnly, "Only equipment can be placed in the Armoury Chest.");
            if (_metadataService.GetItemMetadata(stack.ItemId)?.IsUnique == true && !unique[target].Add(stack.ItemId))
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.UniqueItemConflict, "A unique item is assigned twice to one inventory.");
        }
        if (preferredSlots is not null)
            foreach (var (key, target) in destinations)
                if (preferredSlots.TryGetValue(key, out var slot) && slot >= 0 && slot < containers[target].Capacity
                    && (containers[target].Type != ContainerType.ArmouryChest
                        || IsArmourySlotForStack(containers[target], stacks[key], slot))
                    && used[target].Add(slot)) slots[key] = slot;
        // Reserve original positions first, including protected stacks.
        foreach (var (key, target) in destinations.Where(d => stacks[d.Key].ContainerId == d.Value)
                     .OrderByDescending(d => IsStackProtected(d.Key)))
        {
            if (slots.ContainsKey(key)) continue;
            var stack = stacks[key];
            var slot = SlotLinearMapper.ToLinear(containers[target].Type, stack.SubContainerKey, stack.SlotIndex, 0, containers[target].Capacity);
            if (slot >= 0 && slot < containers[target].Capacity && used[target].Add(slot)) slots[key] = slot;
        }
        foreach (var (key, target) in destinations)
        {
            if (slots.ContainsKey(key)) continue;
            var stack = stacks[key];
            int slot;
            if (containers[target].Type == ContainerType.ArmouryChest)
            {
                if (IsArmourySoulCrystalKey(stack.SubContainerKey)) continue;
                slot = FindArmouryFreeSlot(containers[target], stack, used[target]);
            }
            else
            {
                var startSlot = containers[target].Type == ContainerType.PlayerInventory
                    && containers[target].Capacity >= PlayerInventoryPolicy.MinimumVacantSlots
                    && PlayerInventoryPolicy.IsImmediateSaleDisposition(_dispositions.GetValueOrDefault(key))
                    ? containers[target].Capacity - PlayerInventoryPolicy.MinimumVacantSlots
                    : 0;
                slot = Enumerable.Range(startSlot, containers[target].Capacity - startSlot).FirstOrDefault(i => !used[target].Contains(i), -1);
                if (slot < 0 && startSlot > 0)
                {
                    slot = Enumerable.Range(0, startSlot).FirstOrDefault(i => !used[target].Contains(i), -1);
                }
            }
            if (slot < 0)
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.DestinationCapacityExceeded, $"{containers[target].DisplayName} has insufficient space.");
            used[target].Add(slot);
            slots[key] = slot;
        }

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();
        _intelligentOrganizationEnabled = false;
        _manualOrder.Clear();
        var protection = _activeOverrides.Where(kv => kv.Value.IsProtectedOverride == true).ToList();
        _activeOverrides.Clear();
        foreach (var (key, ov) in protection)
            _activeOverrides[key] = ov with { TargetContainerId = null, PreferredTargetLinearSlot = null };
        foreach (var (key, target) in destinations)
            SetManualOverride(key, stacks[key], _metadataService.GetItemMetadata(stacks[key].ItemId), target, slots[key], nowUtc);
        _limboSlotKeys.Clear();
        if (limboSlotKeys is not null)
        {
            foreach (var key in limboSlotKeys)
            {
                if (stacks.ContainsKey(key) && !destinations.ContainsKey(key))
                {
                    _limboSlotKeys.Add(key);
                }
            }
        }
        _nonMainContainerIds.Clear();
        if (nonMainContainerIds is not null)
        {
            foreach (var id in nonMainContainerIds)
            {
                if (containers.ContainsKey(id))
                {
                    _nonMainContainerIds.Add(id);
                }
            }
        }
        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var updatedPlan = RecomputePlan(nowUtc, sortPlacements: false);
        // Auto-sort all containers when finishing the planner draft.
        var sortedPlan = ReSort(nowUtc).UpdatedPlan ?? updatedPlan;
        var message = sortedPlan.HasUnresolvedLimbo
            ? $"Updated the planner draft. {sortedPlan.DecisionLimboSlotKeys.Count} leftover stack(s) placed in the Decision Limbo Area to resolve."
            : "Updated the planner draft.";
        return DesiredLayoutEditResult.Ok(message, sortedPlan);
    }

    public DesiredLayoutEditResult KeepRemainingInPlace(DateTimeOffset nowUtc)
    {
        if (_state is null || _currentPlan is null)
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No inventory snapshot loaded.");
        var eligible = _state.Containers.Where(c => IsPlannerInventory(c.Snapshot, _planningSettings))
            .Select(c => c.Snapshot.ContainerId).ToHashSet(StringComparer.Ordinal);
        var destinations = _currentPlan.Layout.Placements.Where(p => eligible.Contains(p.SourceContainerId) && eligible.Contains(p.TargetContainerId))
            .ToDictionary(PlannedSlotLayout.KeyOf, p => p.TargetContainerId, StringComparer.Ordinal);
        var slots = PlannedSlotLayout.Compute(_currentPlan.Layout, _state, _metadataService);
        foreach (var c in _state.Containers.Where(c => IsPlannerInventory(c.Snapshot, _planningSettings)))
            foreach (var stack in c.Snapshot.Items)
            {
                if (c.Snapshot.Type == ContainerType.ArmouryChest && IsArmourySoulCrystalKey(stack.SubContainerKey)) continue;
                destinations.TryAdd(OwnershipAssessment.MakeSlotKey(stack.ContainerId, stack.SubContainerKey, stack.SlotIndex), stack.ContainerId);
            }
        return ApplyPlannerAssignments(
            destinations,
            nowUtc,
            slots,
            nonMainContainerIds: _nonMainContainerIds.Count > 0 ? _nonMainContainerIds.ToList() : null);
    }

    /// <summary>
    /// Synchronizes desired-layout context on initial load or snapshot refresh, reconciling
    /// existing stack overrides against the observed snapshot and surfacing any identity ambiguity.
    /// </summary>
    public ReorganizationPlan SynchronizeState(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> itemOverrides,
        PlanningSettings planningSettings,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles = null,
        IReadOnlyDictionary<string, StackLayoutOverride>? loadedOverrides = null,
        IReadOnlyDictionary<string, List<string>>? loadedLayoutOrder = null,
        OwnershipAnalysisResult? ownership = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(itemOverrides);
        ArgumentNullException.ThrowIfNull(planningSettings);

        var characterChanged = _state is not null && _state.CharacterContentId != state.CharacterContentId;
        if (characterChanged)
        {
            _undoStack.Clear();
            _redoStack.Clear();
            _activeOverrides.Clear();
            _manualOrder.Clear();
            _limboSlotKeys.Clear();
            _nonMainContainerIds.Clear();
            _intelligentOrganizationEnabled = false;
        }

        if (loadedOverrides is not null)
        {
            _activeOverrides.Clear();
            foreach (var kvp in loadedOverrides)
            {
                _activeOverrides[kvp.Key] = kvp.Value;
            }
        }

        if (loadedLayoutOrder is not null)
        {
            _manualOrder.Clear();
            foreach (var kvp in loadedLayoutOrder)
            {
                _manualOrder[kvp.Key] = kvp.Value.ToList();
            }

        }

        _state = state;
        _metadataService = metadataService;
        _dispositions = dispositions;
        _itemOverrides = itemOverrides;
        _planningSettings = planningSettings;
        _usageProfiles = usageProfiles;
        _gearsetLockedKeys = BuildGearsetLockedKeys(state, ownership);

        if (_activeOverrides.Count > 0)
        {
            ReconcileOverridesWithSnapshot(state, nowUtc);
        }

        return RecomputePlan(nowUtc, sortPlacements: false);
    }

    /// <summary>
    /// Validates and applies a drag-and-drop move or pin of one or more physical item stacks
    /// to a destination container (and optional preferred linear slot).
    /// </summary>
    public DesiredLayoutEditResult TryMoveStacks(
        IReadOnlyList<string> sourceSlotKeys,
        string targetContainerId,
        int? preferredTargetLinearSlot,
        DateTimeOffset nowUtc)
    {
        if (_state is null || _metadataService is null || _currentPlan is null)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No active inventory snapshot loaded.");
        }

        if (sourceSlotKeys is null || sourceSlotKeys.Count == 0)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.NoSelection, "No item stacks selected.");
        }

        var distinctKeys = sourceSlotKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal).ToList();
        if (distinctKeys.Count == 0)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.NoSelection, "No item stacks selected.");
        }

        var targetContainer = _state.Containers.FirstOrDefault(c => string.Equals(c.Snapshot.ContainerId, targetContainerId, StringComparison.Ordinal));
        if (targetContainer is null)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.DestinationNotFound, $"Destination container '{targetContainerId}' does not exist.");
        }

        var targetSnap = targetContainer.Snapshot;
        if (!targetSnap.IsAvailable)
        {
            return DesiredLayoutEditResult.Rejected(
                DesiredLayoutRejectionCode.DestinationUnavailable,
                $"Cannot move items to '{targetSnap.DisplayName}': container is currently unavailable.");
        }

        if (!IsWritableStorageType(targetSnap.Type))
        {
            return DesiredLayoutEditResult.Rejected(
                DesiredLayoutRejectionCode.DestinationReadOnly,
                $"Cannot move items to '{targetSnap.DisplayName}': {targetSnap.Type} is read-only.");
        }

        if (!targetSnap.CapturedAtUtc.HasValue && targetSnap.Type != ContainerType.PlayerInventory)
        {
            return DesiredLayoutEditResult.Rejected(
                DesiredLayoutRejectionCode.DestinationUnavailable,
                $"Cannot move items to '{targetSnap.DisplayName}': container has never been scanned.");
        }

        if (_planningSettings.RetainerRoles.TryGetValue(targetContainerId, out var targetRole) && targetRole.ExcludedFromPlanning)
        {
            return DesiredLayoutEditResult.Rejected(
                DesiredLayoutRejectionCode.DestinationReadOnly,
                $"Cannot move items to '{targetSnap.DisplayName}': container is excluded from planning in settings.");
        }

        if (preferredTargetLinearSlot.HasValue && (preferredTargetLinearSlot.Value < 0 || (targetSnap.Capacity > 0 && preferredTargetLinearSlot.Value >= targetSnap.Capacity)))
        {
            return DesiredLayoutEditResult.Rejected(
                DesiredLayoutRejectionCode.InvalidSlotIndex,
                $"Invalid destination slot index {preferredTargetLinearSlot.Value + 1} for '{targetSnap.DisplayName}'.");
        }

        var slotsByKey = BuildSlotLookup(_state);
        var placementsByKey = _currentPlan.Layout.Placements.ToDictionary(
            p => OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex),
            p => p,
            StringComparer.Ordinal);

        var movingStacks = new List<(string SlotKey, ContainerSnapshot SourceContainer, ItemStack Stack, ItemMetadata? Meta)>(distinctKeys.Count);

        foreach (var key in distinctKeys)
        {
            if (!slotsByKey.TryGetValue(key, out var found))
            {
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, $"Source stack '{key}' is no longer present in the snapshot.");
            }

            if (!found.Container.IsAvailable || !IsWritableStorageType(found.Container.Type))
            {
                return DesiredLayoutEditResult.Rejected(
                    DesiredLayoutRejectionCode.SourceReadOnly,
                    $"Cannot move item from '{found.Container.DisplayName}': container is read-only or unavailable.");
            }

            var meta = _metadataService.GetItemMetadata(found.Stack.ItemId);
            if (IsStackProtected(key)
                && !(_limboSlotKeys.Contains(key) && string.Equals(targetContainerId, found.Container.ContainerId, StringComparison.Ordinal)))
            {
                var name = meta?.Name ?? $"Item #{found.Stack.ItemId}";
                return DesiredLayoutEditResult.Rejected(
                    DesiredLayoutRejectionCode.ProtectedItem,
                    $"Cannot move '{name}': remove its protection first.");
            }

            if (IsGearsetLocked(key))
            {
                var name = meta?.Name ?? $"Item #{found.Stack.ItemId}";
                return DesiredLayoutEditResult.Rejected(
                    DesiredLayoutRejectionCode.ProtectedItem,
                    $"Cannot move '{name}': it belongs to a gearset and is locked.");
            }

            if (targetSnap.Type == ContainerType.ArmouryChest && found.Container.Type == ContainerType.ArmouryChest
                && IsArmourySoulCrystalKey(found.Stack.SubContainerKey))
            {
                return DesiredLayoutEditResult.Rejected(
                    DesiredLayoutRejectionCode.SourceReadOnly,
                    "Soul crystals stay in the Armoury Chest.");
            }

            movingStacks.Add((key, found.Container, found.Stack, meta));
        }

        if (targetSnap.Type == ContainerType.ArmouryChest)
        {
            foreach (var m in movingStacks)
            {
                if (SlotLinearMapper.ArmourySubKeyForItem(m.Meta) is null)
                {
                    var name = m.Meta?.Name ?? $"Item #{m.Stack.ItemId}";
                    return DesiredLayoutEditResult.Rejected(
                        DesiredLayoutRejectionCode.DestinationReadOnly,
                        $"Cannot place '{name}' in the Armoury Chest: only equipment can go there.");
                }
            }

            if (preferredTargetLinearSlot is { } armSlot && movingStacks.Count == 1
                && !IsArmourySlotForStack(targetSnap, movingStacks[0].Stack, armSlot))
            {
                return DesiredLayoutEditResult.Rejected(
                    DesiredLayoutRejectionCode.InvalidSlotIndex,
                    "Choose a slot in the Armoury Chest section for this item.");
            }
        }

        // Resolve occupied-slot drops against the current visual layout before capacity or
        // unique-item checks. A one-stack drop is either a valid stack merge or a position swap.
        var previousSlots = PlannedSlotLayout.ComputeOrganizerVisual(_currentPlan.Layout, _state, _metadataService);
        if (preferredTargetLinearSlot.HasValue && movingStacks.Count == 1)
        {
            if (!placementsByKey.ContainsKey(movingStacks[0].SlotKey)
                && placementsByKey.Any(p => p.Value.TargetContainerId == targetContainerId
                    && p.Value.ConsolidateIntoSlotKey is null
                    && previousSlots.GetValueOrDefault(p.Key, -1) == preferredTargetLinearSlot.Value))
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.InvalidSlotIndex,
                    "Choose an empty draft slot for a stack from the original inventory.");

            var occupiedDrop = TryHandleOccupiedSlotDrop(
                movingStacks[0].SlotKey,
                movingStacks[0].Stack,
                movingStacks[0].Meta,
                targetContainerId,
                preferredTargetLinearSlot.Value,
                placementsByKey,
                previousSlots,
                nowUtc);
            if (occupiedDrop is not null)
                return occupiedDrop;
        }

        var distinctKeySet = distinctKeys.ToHashSet(StringComparer.Ordinal);
        var assignedTargets = new Dictionary<string, string>(StringComparer.Ordinal);
        var containerDisplayNames = _state.Containers.ToDictionary(
            c => c.Snapshot.ContainerId,
            c => c.Snapshot.DisplayName,
            StringComparer.Ordinal);

        if (targetSnap.Type == ContainerType.ArmouryChest)
        {
            // Check FFXIV Unique-item constraint within Armoury Chest
            var plannedItemsInTarget = _currentPlan.Layout.Placements
                .Where(p => string.Equals(p.TargetContainerId, targetContainerId, StringComparison.Ordinal))
                .Where(p => !distinctKeySet.Contains(OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex)))
                .Select(p => p.OriginalStack.ItemId)
                .ToHashSet();

            var batchUniqueIds = new HashSet<uint>();
            foreach (var m in movingStacks)
            {
                if (m.Meta?.IsUnique == true
                    && (plannedItemsInTarget.Contains(m.Stack.ItemId) || !batchUniqueIds.Add(m.Stack.ItemId)))
                {
                    return DesiredLayoutEditResult.Rejected(
                        DesiredLayoutRejectionCode.UniqueItemConflict,
                        $"Cannot place another copy of unique item '{m.Meta.Name}' into '{targetSnap.DisplayName}'.");
                }
            }

            foreach (var group in movingStacks.GroupBy(m => SlotLinearMapper.ArmourySubKeyForItem(m.Meta)!))
            {
                var section = group.Key;
                var capacity = SlotLinearMapper.ArmouryCapacity(section);
                var offset = SlotLinearMapper.ArmouryOffset(section);
                var already = _currentPlan.Layout.Placements.Count(p =>
                    string.Equals(p.TargetContainerId, targetContainerId, StringComparison.Ordinal)
                    && !distinctKeySet.Contains(OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex))
                    && string.Equals(ArmouryCategoryOfPlacement(p, targetSnap, offset, capacity), section, StringComparison.Ordinal));
                var incoming = group.Count(m => !(placementsByKey.TryGetValue(m.SlotKey, out var existing)
                    && string.Equals(existing.TargetContainerId, targetContainerId, StringComparison.Ordinal)));
                if (already + incoming > capacity)
                {
                    return DesiredLayoutEditResult.Rejected(
                        DesiredLayoutRejectionCode.DestinationCapacityExceeded,
                        $"Cannot move to '{targetSnap.DisplayName}': the {SlotLinearMapper.ArmouryDisplayName(section)} section is full ({already + incoming} / {capacity} slots).");
                }
            }

            foreach (var m in movingStacks)
            {
                assignedTargets[m.SlotKey] = targetContainerId;
            }
        }
        else
        {
            // Spill order: PlayerInventory > Saddlebag > PremiumSaddlebag > Retainers (in registration order),
            // starting at the dropped target container and continuing to the next containers in order.
            var orderedContainers = ContainerOrdering.OrderContainers(
                _state.Containers
                    .Select(c => c.Snapshot)
                    .Where(s => IsSpillEligibleContainer(s, _planningSettings)));

            var spillSequence = new List<ContainerSnapshot>(orderedContainers.Count);
            var targetIdx = -1;
            for (var i = 0; i < orderedContainers.Count; i++)
            {
                if (string.Equals(orderedContainers[i].ContainerId, targetContainerId, StringComparison.Ordinal))
                {
                    targetIdx = i;
                    break;
                }
            }

            if (targetIdx >= 0)
            {
                for (var i = targetIdx; i < orderedContainers.Count; i++)
                {
                    spillSequence.Add(orderedContainers[i]);
                }

                for (var i = 0; i < targetIdx; i++)
                {
                    spillSequence.Add(orderedContainers[i]);
                }
            }
            else
            {
                spillSequence.Add(targetSnap);
            }

            var usedSlotsByContainer = new Dictionary<string, int>(StringComparer.Ordinal);
            var uniqueIdsByContainer = new Dictionary<string, HashSet<uint>>(StringComparer.Ordinal);
            var partialRoomByContainer = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            foreach (var c in spillSequence)
            {
                usedSlotsByContainer[c.ContainerId] = 0;
                uniqueIdsByContainer[c.ContainerId] = [];
                partialRoomByContainer[c.ContainerId] = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            foreach (var p in _currentPlan.Layout.Placements)
            {
                if (!usedSlotsByContainer.ContainsKey(p.TargetContainerId))
                {
                    continue;
                }

                var key = OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex);
                if (distinctKeySet.Contains(key))
                {
                    continue;
                }

                if (p.ConsolidateIntoSlotKey is null)
                {
                    usedSlotsByContainer[p.TargetContainerId]++;
                }

                if (_metadataService.GetItemMetadata(p.OriginalStack.ItemId)?.IsUnique == true)
                {
                    uniqueIdsByContainer[p.TargetContainerId].Add(p.OriginalStack.ItemId);
                }
            }

            // Keep stacks already targeting targetContainerId in place first so incoming stacks
            // never displace them into a spill container.
            var allocationOrder = movingStacks
                .OrderBy(m => placementsByKey.TryGetValue(m.SlotKey, out var ep)
                              && string.Equals(ep.TargetContainerId, targetContainerId, StringComparison.Ordinal)
                    ? 0
                    : 1)
                .ToList();

            var allowBatchConsolidation = !(preferredTargetLinearSlot.HasValue && movingStacks.Count == 1);
            foreach (var m in allocationOrder)
            {
                var isUnique = m.Meta?.IsUnique == true;
                var maxStack = m.Meta?.StackSize ?? 1;
                var canConsolidate = allowBatchConsolidation
                    && maxStack > 1
                    && m.Stack.IdentityKey.StartsWith("stack:", StringComparison.Ordinal);

                string? chosenContainerId = null;
                var hadCapacityAnywhere = false;
                var blockedByUnique = false;

                foreach (var c in spillSequence)
                {
                    if (isUnique && uniqueIdsByContainer[c.ContainerId].Contains(m.Stack.ItemId))
                    {
                        blockedByUnique = true;
                        continue;
                    }

                    if (canConsolidate
                        && partialRoomByContainer[c.ContainerId].TryGetValue(m.Stack.IdentityKey, out var room)
                        && room >= m.Stack.Quantity)
                    {
                        partialRoomByContainer[c.ContainerId][m.Stack.IdentityKey] = room - m.Stack.Quantity;
                        chosenContainerId = c.ContainerId;
                        break;
                    }

                    if (c.Capacity > 0 && usedSlotsByContainer[c.ContainerId] >= c.Capacity)
                    {
                        continue;
                    }

                    hadCapacityAnywhere = true;
                    usedSlotsByContainer[c.ContainerId]++;
                    if (isUnique)
                    {
                        uniqueIdsByContainer[c.ContainerId].Add(m.Stack.ItemId);
                    }

                    if (canConsolidate && m.Stack.Quantity < maxStack)
                    {
                        partialRoomByContainer[c.ContainerId].TryGetValue(m.Stack.IdentityKey, out var existingRoom);
                        partialRoomByContainer[c.ContainerId][m.Stack.IdentityKey] = existingRoom + (maxStack - m.Stack.Quantity);
                    }

                    chosenContainerId = c.ContainerId;
                    break;
                }

                if (chosenContainerId is null)
                {
                    if (blockedByUnique && !hadCapacityAnywhere && isUnique)
                    {
                        var name = m.Meta?.Name ?? $"Item #{m.Stack.ItemId}";
                        return DesiredLayoutEditResult.Rejected(
                            DesiredLayoutRejectionCode.UniqueItemConflict,
                            $"Cannot place another copy of unique item '{name}' into '{targetSnap.DisplayName}' or any spillover container.");
                    }

                    return DesiredLayoutEditResult.Rejected(
                        DesiredLayoutRejectionCode.DestinationCapacityExceeded,
                        $"Cannot move all selected stacks: '{targetSnap.DisplayName}' and all spillover containers are full.");
                }

                assignedTargets[m.SlotKey] = chosenContainerId;
            }
        }

        // Commit edit to desired layout with Undo recording. Preserve the current visual order
        // before the move so the recompute never sorts the layout.
        CaptureManualOrderFromPlan(previousSlots);
        RecordUndoSnapshot();
        PinUnchangedPlacements(previousSlots, distinctKeySet, nowUtc);

        var assignedGroups = movingStacks
            .GroupBy(m => assignedTargets[m.SlotKey], StringComparer.Ordinal)
            .ToList();

        foreach (var group in assignedGroups)
        {
            var destId = group.Key;
            var destPreferredSlot = string.Equals(destId, targetContainerId, StringComparison.Ordinal)
                ? preferredTargetLinearSlot
                : null;
            UpdateManualOrderForMove(
                group.Select(m => m.SlotKey).ToList(),
                destId,
                destPreferredSlot,
                previousSlots);
        }

        // If dropping a single stack onto a specific linear slot already claimed by another stack's pin in this container,
        // swap or clear the other stack's slot pin so explicit slot placement always takes effect.
        if (preferredTargetLinearSlot.HasValue
            && movingStacks.Count == 1
            && string.Equals(assignedTargets[movingStacks[0].SlotKey], targetContainerId, StringComparison.Ordinal))
        {
            var movingKey = movingStacks[0].SlotKey;
            _activeOverrides.TryGetValue(movingKey, out var movingPrev);
            var previousSlotOfMoving = movingPrev?.PreferredTargetLinearSlot;

            var conflictingKeys = _activeOverrides
                .Where(kvp => !string.Equals(kvp.Key, movingKey, StringComparison.Ordinal)
                           && string.Equals(kvp.Value.TargetContainerId, targetContainerId, StringComparison.Ordinal)
                           && kvp.Value.PreferredTargetLinearSlot == preferredTargetLinearSlot.Value)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var cKey in conflictingKeys)
            {
                _activeOverrides[cKey] = _activeOverrides[cKey] with
                {
                    PreferredTargetLinearSlot = previousSlotOfMoving,
                    UpdatedAtUtc = nowUtc,
                };
            }
        }

        var usedPreferredSlot = false;
        for (var i = 0; i < movingStacks.Count; i++)
        {
            var m = movingStacks[i];
            var destId = assignedTargets[m.SlotKey];
            _activeOverrides.TryGetValue(m.SlotKey, out var prev);
            int? assignedSlot = null;
            if (preferredTargetLinearSlot.HasValue
                && !usedPreferredSlot
                && string.Equals(destId, targetContainerId, StringComparison.Ordinal))
            {
                assignedSlot = preferredTargetLinearSlot;
                usedPreferredSlot = true;
            }

            _activeOverrides[m.SlotKey] = new StackLayoutOverride
            {
                OriginSlotKey = m.SlotKey,
                IdentityKey = ComputeCanonicalIdentity(m.Stack, m.Meta),
                ItemId = m.Stack.ItemId,
                IsHq = m.Stack.IsHq,
                LastKnownQuantity = m.Stack.Quantity,
                TargetContainerId = destId,
                PreferredTargetLinearSlot = assignedSlot,
                IsProtectedOverride = prev?.IsProtectedOverride,
                MarkedForGcTurnIn = prev?.MarkedForGcTurnIn == true,
                MarkedForNpcSale = prev?.MarkedForNpcSale == true,
                MarkedForDesynth = prev?.MarkedForDesynth == true,
                IsAmbiguous = false,
                AmbiguityReason = null,
                UpdatedAtUtc = nowUtc,
            };
        }

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var updatedPlan = RecomputePlan(nowUtc, sortPlacements: false);
        var countLabel = movingStacks.Count == 1
            ? (movingStacks[0].Meta?.Name ?? $"Item #{movingStacks[0].Stack.ItemId}")
            : $"{movingStacks.Count} stacks";

        string message;
        if (assignedGroups.Count == 1 && string.Equals(assignedGroups[0].Key, targetContainerId, StringComparison.Ordinal))
        {
            message = $"Moved {countLabel} to {targetSnap.DisplayName}.";
        }
        else if (assignedGroups.Count == 1)
        {
            var onlyDestName = containerDisplayNames.GetValueOrDefault(assignedGroups[0].Key, assignedGroups[0].Key);
            message = $"'{targetSnap.DisplayName}' is full; spilled {countLabel} to {onlyDestName}.";
        }
        else
        {
            var summary = string.Join(", ", assignedGroups.Select(g =>
                $"{containerDisplayNames.GetValueOrDefault(g.Key, g.Key)} ({g.Count()})"));
            message = $"Moved {countLabel} across {summary}.";
        }

        return DesiredLayoutEditResult.Ok(message, updatedPlan);
    }

    private static bool IsSpillEligibleContainer(ContainerSnapshot container, PlanningSettings settings)
        => IsPlannerInventory(container, settings)
            && container.Type is ContainerType.PlayerInventory
                or ContainerType.Saddlebag
                or ContainerType.PremiumSaddlebag
                or ContainerType.Retainer;

    private DesiredLayoutEditResult? TryHandleOccupiedSlotDrop(
        string movingKey,
        ItemStack movingStack,
        ItemMetadata? movingMeta,
        string targetContainerId,
        int targetSlot,
        IReadOnlyDictionary<string, PlannedItemPlacement> placementsByKey,
        IReadOnlyDictionary<string, int> previousSlots,
        DateTimeOffset nowUtc)
    {
        if (!placementsByKey.TryGetValue(movingKey, out var movingPlacement)
            || movingPlacement.ConsolidateIntoSlotKey is not null
            || !previousSlots.TryGetValue(movingKey, out var movingCurrentSlot))
            return null;

        var occupied = _currentPlan!.Layout.Placements
            .Where(p => string.Equals(p.TargetContainerId, targetContainerId, StringComparison.Ordinal)
                && p.ConsolidateIntoSlotKey is null)
            .Select(p => (Placement: p, Key: PlannedSlotLayout.KeyOf(p)))
            .FirstOrDefault(x => x.Key != movingKey && previousSlots.GetValueOrDefault(x.Key, -1) == targetSlot);

        if (occupied.Placement is null)
            return null;

        var occupiedKey = occupied.Key;
        if (IsStackProtected(occupiedKey) || occupied.Placement.IsProtected || IsGearsetLocked(occupiedKey))
        {
            return DesiredLayoutEditResult.Rejected(
                DesiredLayoutRejectionCode.ProtectedItem,
                IsGearsetLocked(occupiedKey)
                    ? "Cannot drop onto a gearset item."
                    : "Cannot drop onto a protected stack. Unlock it before swapping or combining items.");
        }

        var occupiedStack = occupied.Placement.OriginalStack;
        var occupiedMeta = _metadataService!.GetItemMetadata(occupiedStack.ItemId);
        var maxStack = Math.Max(1, movingMeta?.StackSize ?? 1);
        var identity = new InventoryIdentityService();
        var canStack = movingMeta?.IsUnique != true
            && occupiedMeta?.IsUnique != true
            && identity.CanStackTogether(movingStack, occupiedStack, maxStack);

        if (canStack)
        {
            if (movingStack.Quantity + occupiedStack.Quantity > maxStack)
            {
                return DesiredLayoutEditResult.Rejected(
                    DesiredLayoutRejectionCode.InvalidSlotIndex,
                    $"These stacks exceed the maximum stack size of {maxStack}; no items were moved.");
            }

            CaptureManualOrderFromPlan(previousSlots);
            RecordUndoSnapshot();
            SetManualOverride(movingKey, movingStack, movingMeta, targetContainerId, targetSlot, nowUtc);
            SetManualOverride(occupiedKey, occupiedStack, occupiedMeta, targetContainerId, targetSlot, nowUtc);
            UpdateManualOrderForMove([movingKey], targetContainerId, targetSlot, previousSlots);
            PersistOverrides(nowUtc);
            PersistManualOrder(nowUtc);
            var mergedPlan = RecomputePlan(nowUtc, sortPlacements: false);
            return DesiredLayoutEditResult.Ok(
                $"Combined {movingMeta?.Name ?? $"Item #{movingStack.ItemId}"} into the occupied stack.",
                mergedPlan);
        }

        // Swap the two displayed positions. Pin both sides so a planner recompute cannot
        // compact or reorder the rest of either container.
        CaptureManualOrderFromPlan(previousSlots);
        RecordUndoSnapshot();
        SetManualOverride(movingKey, movingStack, movingMeta, targetContainerId, targetSlot, nowUtc);
        SetManualOverride(
            occupiedKey,
            occupiedStack,
            occupiedMeta,
            movingPlacement.TargetContainerId,
            movingCurrentSlot,
            nowUtc);

        foreach (var order in _manualOrder.Values)
        {
            order.RemoveAll(k => k == movingKey || k == occupiedKey);
        }
        InsertManualOrderAtSlot(targetContainerId, movingKey, targetSlot, previousSlots);
        InsertManualOrderAtSlot(movingPlacement.TargetContainerId, occupiedKey, movingCurrentSlot, previousSlots);

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var swappedPlan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok(
            $"Swapped {movingMeta?.Name ?? $"Item #{movingStack.ItemId}"} with {occupiedMeta?.Name ?? $"Item #{occupiedStack.ItemId}"}.",
            swappedPlan);
    }

    private void SetManualOverride(
        string key,
        ItemStack stack,
        ItemMetadata? meta,
        string targetContainerId,
        int targetSlot,
        DateTimeOffset nowUtc)
    {
        _activeOverrides.TryGetValue(key, out var previous);
        _activeOverrides[key] = new StackLayoutOverride
        {
            OriginSlotKey = key,
            IdentityKey = ComputeCanonicalIdentity(stack, meta),
            ItemId = stack.ItemId,
            IsHq = stack.IsHq,
            LastKnownQuantity = stack.Quantity,
            TargetContainerId = targetContainerId,
            PreferredTargetLinearSlot = targetSlot,
            IsProtectedOverride = previous?.IsProtectedOverride,
            MarkedForGcTurnIn = previous?.MarkedForGcTurnIn == true,
            MarkedForNpcSale = previous?.MarkedForNpcSale == true,
            MarkedForDesynth = previous?.MarkedForDesynth == true,
            IsAmbiguous = false,
            AmbiguityReason = null,
            UpdatedAtUtc = nowUtc,
        };
    }

    private void PinUnchangedPlacements(
        IReadOnlyDictionary<string, int> visualSlots,
        IReadOnlySet<string> movingKeys,
        DateTimeOffset nowUtc)
    {
        if (_currentPlan is null || _metadataService is null)
        {
            return;
        }

        foreach (var placement in _currentPlan.Layout.Placements)
        {
            var key = PlannedSlotLayout.KeyOf(placement);
            if (movingKeys.Contains(key)
                || placement.ConsolidateIntoSlotKey is not null
                || !visualSlots.TryGetValue(key, out var slot))
            {
                continue;
            }

            SetManualOverride(
                key,
                placement.OriginalStack,
                _metadataService.GetItemMetadata(placement.OriginalStack.ItemId),
                placement.TargetContainerId,
                slot,
                nowUtc);
        }
    }

    private void InsertManualOrderAtSlot(
        string containerId,
        string slotKey,
        int targetSlot,
        IReadOnlyDictionary<string, int> previousSlots)
    {
        if (!_manualOrder.TryGetValue(containerId, out var order))
        {
            order = [];
            _manualOrder[containerId] = order;
        }

        var index = order.FindIndex(key => previousSlots.TryGetValue(key, out var slot) && slot > targetSlot);
        order.Insert(index < 0 ? order.Count : index, slotKey);
    }

    /// <summary>
    /// Protects or unprotects specific physical item stacks (stack-level user protection).
    /// </summary>
    public DesiredLayoutEditResult SetStacksProtected(IReadOnlyList<string> slotKeys, bool isProtected, DateTimeOffset nowUtc)
    {
        if (_state is null || _metadataService is null)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No active inventory snapshot loaded.");
        }

        var slotsByKey = BuildSlotLookup(_state);
        var valid = slotKeys.Where(slotsByKey.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
        if (valid.Count == 0)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.NoSelection, "No valid item stacks selected.");
        }

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();

        foreach (var key in valid)
        {
            var found = slotsByKey[key];
            var meta = _metadataService.GetItemMetadata(found.Stack.ItemId);
            _activeOverrides.TryGetValue(key, out var prev);

            if (!isProtected && string.IsNullOrWhiteSpace(prev?.TargetContainerId) && prev?.HasAnyMark != true)
            {
                _activeOverrides.Remove(key);
            }
            else
            {
                _activeOverrides[key] = new StackLayoutOverride
                {
                    OriginSlotKey = key,
                    IdentityKey = ComputeCanonicalIdentity(found.Stack, meta),
                    ItemId = found.Stack.ItemId,
                    IsHq = found.Stack.IsHq,
                    LastKnownQuantity = found.Stack.Quantity,
                    TargetContainerId = isProtected ? found.Container.ContainerId : prev?.TargetContainerId,
                    PreferredTargetLinearSlot = isProtected
                        ? SlotLinearMapper.ToLinear(found.Container.Type, found.Stack.SubContainerKey, found.Stack.SlotIndex, 0, found.Container.Capacity)
                        : prev?.PreferredTargetLinearSlot,
                    IsProtectedOverride = isProtected ? true : null,
                    MarkedForGcTurnIn = prev?.MarkedForGcTurnIn == true,
                    MarkedForNpcSale = prev?.MarkedForNpcSale == true,
                    MarkedForDesynth = prev?.MarkedForDesynth == true,
                    IsAmbiguous = false,
                    AmbiguityReason = null,
                    UpdatedAtUtc = nowUtc,
                };
            }
        }

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var plan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok(
            isProtected ? $"Protected {valid.Count} stack(s) from movement." : $"Removed protection from {valid.Count} stack(s).",
            plan);
    }

    /// <summary>
    /// Marks or unmarks specific physical item stacks for GC turn-in, NPC sale, or desynthesis
    /// (per-stack, never affecting other stacks of the same ItemId).
    /// </summary>
    public DesiredLayoutEditResult SetStacksMarked(
        IReadOnlyList<string> slotKeys,
        ItemMarkKind kind,
        bool marked,
        DateTimeOffset nowUtc)
    {
        if (_state is null || _metadataService is null)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No active inventory snapshot loaded.");
        }

        var slotsByKey = BuildSlotLookup(_state);
        var valid = slotKeys.Where(slotsByKey.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
        if (valid.Count == 0)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.NoSelection, "No valid item stacks selected.");
        }

        foreach (var key in valid)
        {
            var found = slotsByKey[key];
            var meta = _metadataService.GetItemMetadata(found.Stack.ItemId);
            _activeOverrides.TryGetValue(key, out var prev);

            if (prev is null)
            {
                if (!marked)
                {
                    continue;
                }

                _activeOverrides[key] = new StackLayoutOverride
                {
                    OriginSlotKey = key,
                    IdentityKey = ComputeCanonicalIdentity(found.Stack, meta),
                    ItemId = found.Stack.ItemId,
                    IsHq = found.Stack.IsHq,
                    LastKnownQuantity = found.Stack.Quantity,
                    UpdatedAtUtc = nowUtc,
                }.WithMark(kind, true, nowUtc);
            }
            else
            {
                var updated = prev.WithMark(kind, marked, nowUtc);
                if (!updated.HasAnyMark
                    && string.IsNullOrWhiteSpace(updated.TargetContainerId)
                    && updated.IsProtectedOverride != true
                    && !updated.IsAmbiguous)
                {
                    _activeOverrides.Remove(key);
                }
                else
                {
                    _activeOverrides[key] = updated;
                }
            }
        }

        PersistOverrides(nowUtc);
        var markLabel = kind switch
        {
            ItemMarkKind.GcTurnIn => "GC Turn in",
            ItemMarkKind.NpcSale => "NPC sale",
            ItemMarkKind.Desynth => "Desynth",
            _ => kind.ToString(),
        };
        return DesiredLayoutEditResult.Ok(
            marked ? $"Marked {valid.Count} stack(s) for {markLabel}." : $"Removed {markLabel} mark from {valid.Count} stack(s).",
            _currentPlan);
    }

    /// <summary>
    /// Reverts individual stack overrides back to the optimizer's proposal.
    /// </summary>
    public DesiredLayoutEditResult RevertStacks(IReadOnlyList<string> slotKeys, DateTimeOffset nowUtc)
    {
        if (_state is null)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No active inventory snapshot loaded.");
        }

        var affected = slotKeys.Where(_activeOverrides.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
        if (affected.Count == 0)
        {
            return DesiredLayoutEditResult.Ok("Selected stack(s) already follow the proposal.", _currentPlan);
        }

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();
        foreach (var key in affected)
        {
            var ov = _activeOverrides[key];
            if (ov.HasAnyMark)
            {
                _activeOverrides[key] = ov with
                {
                    TargetContainerId = null,
                    PreferredTargetLinearSlot = null,
                    IsProtectedOverride = null,
                    IsAmbiguous = false,
                    AmbiguityReason = null,
                    UpdatedAtUtc = nowUtc,
                };
            }
            else
            {
                _activeOverrides.Remove(key);
            }
        }

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var plan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok($"Reverted {affected.Count} stack override(s) to proposal.", plan);
    }

    /// <summary>
    /// Resolves an ambiguous override after a snapshot refresh by either dismissing it (newSlotKey == null)
    /// or explicitly binding it to a user-confirmed stack slot.
    /// </summary>
    public DesiredLayoutEditResult ResolveAmbiguousOverride(string ambiguousOriginKey, string? newSlotKey, DateTimeOffset nowUtc)
    {
        if (_state is null || _metadataService is null || !_activeOverrides.TryGetValue(ambiguousOriginKey, out var existing))
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "Ambiguous override not found.");
        }

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();
        _activeOverrides.Remove(ambiguousOriginKey);

        if (!string.IsNullOrWhiteSpace(newSlotKey))
        {
            var slotsByKey = BuildSlotLookup(_state);
            if (!slotsByKey.TryGetValue(newSlotKey, out var target))
            {
                return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "Chosen stack slot not found.");
            }

            var meta = _metadataService.GetItemMetadata(target.Stack.ItemId);
            _activeOverrides[newSlotKey] = existing with
            {
                OriginSlotKey = newSlotKey,
                IdentityKey = ComputeCanonicalIdentity(target.Stack, meta),
                ItemId = target.Stack.ItemId,
                IsHq = target.Stack.IsHq,
                LastKnownQuantity = target.Stack.Quantity,
                IsAmbiguous = false,
                AmbiguityReason = null,
                UpdatedAtUtc = nowUtc,
            };
        }

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var plan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok(
            string.IsNullOrWhiteSpace(newSlotKey) ? "Dismissed ambiguous stack override." : "Rebound stack override.",
            plan);
    }

    /// <summary>
    /// Undoes the latest desired-layout edit without mutating the original snapshot or issuing physical moves.
    /// </summary>
    public DesiredLayoutEditResult Undo(DateTimeOffset nowUtc)
    {
        if (!CanUndo)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.NoSelection, "Nothing to undo.");
        }

        _redoStack.Push(CaptureSnapshot());
        var previous = _undoStack.Pop();
        RestoreSnapshot(previous);
        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var plan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok("Undid last layout edit.", plan);
    }

    /// <summary>
    /// Redoes the most recently undone desired-layout edit.
    /// </summary>
    public DesiredLayoutEditResult Redo(DateTimeOffset nowUtc)
    {
        if (!CanRedo)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.NoSelection, "Nothing to redo.");
        }

        _undoStack.Push(CaptureSnapshot());
        var next = _redoStack.Pop();
        RestoreSnapshot(next);
        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var plan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok("Redid layout edit.", plan);
    }

    /// <summary>
    /// Restores the current inventory by clearing destination overrides and manual order,
    /// preserving explicit user protection unless requested otherwise.
    /// </summary>
    public DesiredLayoutEditResult ResetToCurrentInventory(DateTimeOffset nowUtc, bool clearProtectionLocks = false)
    {
        var hasChanges = clearProtectionLocks
            ? _activeOverrides.Count > 0 || _manualOrder.Count > 0 || _limboSlotKeys.Count > 0
            : _activeOverrides.Values.Any(o => !string.IsNullOrWhiteSpace(o.TargetContainerId) || o.IsAmbiguous)
              || _manualOrder.Values.Any(list => list.Count > 0)
              || _limboSlotKeys.Count > 0;

        if (!hasChanges && !_intelligentOrganizationEnabled)
        {
            return DesiredLayoutEditResult.Ok("Layout already matches the current inventory.", _currentPlan);
        }

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();
        ClearManualOverrides(clearProtectionLocks, nowUtc);
        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        _intelligentOrganizationEnabled = false;
        var plan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok("Reset desired layout to the current inventory.", plan);
    }

    /// <summary>
    /// Immutable input snapshot for computing a fresh proposal layout off the framework thread
    /// without mutating <see cref="DesiredLayoutService"/> state.
    /// </summary>
    public sealed class ProposalRecalculationRequest
    {
        internal ProposalRecalculationRequest(
            CharacterInventoryState state,
            IMetadataService metadataService,
            IReadOnlyDictionary<string, DispositionDecision> dispositions,
            IReadOnlyDictionary<uint, UserItemOverride> itemOverrides,
            PlanningSettings planningSettings,
            IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles,
            IReadOnlySet<string> gearsetLockedKeys,
            IReadOnlyDictionary<string, StackLayoutOverride> preservedOverrides,
            DateTimeOffset requestedAtUtc)
        {
            State = state;
            MetadataService = metadataService;
            Dispositions = dispositions;
            ItemOverrides = itemOverrides;
            PlanningSettings = planningSettings;
            UsageProfiles = usageProfiles;
            GearsetLockedKeys = gearsetLockedKeys;
            PreservedOverrides = preservedOverrides;
            RequestedAtUtc = requestedAtUtc;
        }

        internal CharacterInventoryState State { get; }
        internal IMetadataService MetadataService { get; }
        internal IReadOnlyDictionary<string, DispositionDecision> Dispositions { get; }
        internal IReadOnlyDictionary<uint, UserItemOverride> ItemOverrides { get; }
        internal PlanningSettings PlanningSettings { get; }
        internal IReadOnlyDictionary<uint, ItemUsageProfile>? UsageProfiles { get; }
        internal IReadOnlySet<string> GearsetLockedKeys { get; }
        internal IReadOnlyDictionary<string, StackLayoutOverride> PreservedOverrides { get; }
        internal DateTimeOffset RequestedAtUtc { get; }
    }

    /// <summary>
    /// Captures an immutable snapshot of inputs on the framework thread so the layout optimizer
    /// can run on a background thread without touching <see cref="DesiredLayoutService"/> state.
    /// </summary>
    public ProposalRecalculationRequest? PrepareProposalRecalculation(DateTimeOffset nowUtc)
    {
        if (_state is null || _metadataService is null)
        {
            return null;
        }

        var preserved = new Dictionary<string, StackLayoutOverride>(StringComparer.Ordinal);
        foreach (var (key, ov) in _activeOverrides)
        {
            if ((ov.IsProtectedOverride == true || ov.HasAnyMark) && !ov.IsAmbiguous)
            {
                preserved[key] = ov with
                {
                    TargetContainerId = null,
                    PreferredTargetLinearSlot = null,
                    UpdatedAtUtc = nowUtc,
                };
            }
        }

        return new ProposalRecalculationRequest(
            _state,
            _metadataService,
            new Dictionary<string, DispositionDecision>(_dispositions, StringComparer.Ordinal),
            new Dictionary<uint, UserItemOverride>(_itemOverrides),
            _planningSettings,
            _usageProfiles is null ? null : new Dictionary<uint, ItemUsageProfile>(_usageProfiles),
            new HashSet<string>(_gearsetLockedKeys, StringComparer.Ordinal),
            preserved,
            nowUtc);
    }

    /// <summary>
    /// Pure off-thread layout computation using a captured <see cref="ProposalRecalculationRequest"/>.
    /// Does not read or mutate any mutable fields on <see cref="DesiredLayoutService"/>.
    /// </summary>
    public ProposedLayout ComputeProposalLayout(
        ProposalRecalculationRequest request,
        Action<OrganizationPassSummary>? onPassProgress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _layoutOptimizer.GenerateLayout(
            request.State,
            request.MetadataService,
            request.Dispositions,
            request.ItemOverrides,
            request.PlanningSettings,
            request.RequestedAtUtc,
            request.UsageProfiles,
            request.PreservedOverrides,
            sortPlacements: true,
            request.GearsetLockedKeys,
            onPassProgress);
    }

    /// <summary>
    /// Commits a background-computed proposal back on the framework thread.
    /// If inventory state changed while the background calculation was running, recalculates
    /// synchronously against the latest state so no stale layout is applied.
    /// </summary>
    public DesiredLayoutEditResult CommitRecalculatedProposal(
        ProposalRecalculationRequest request,
        ProposedLayout computedLayout,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(computedLayout);

        if (_state is null || _metadataService is null)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No active inventory snapshot loaded.");
        }

        if (!ReferenceEquals(_state, request.State))
        {
            return RecalculateProposal(nowUtc);
        }

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();
        ClearManualOverrides(clearProtectionLocks: false, nowUtc);
        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        _intelligentOrganizationEnabled = true;
        var plan = FinalizePlan(computedLayout, sortPlacements: true);
        return DesiredLayoutEditResult.Ok("Recalculated layout proposal.", plan);
    }

    /// <summary>
    /// Explicit Recalculate: builds a fresh proposal from current rules and sorts it once,
    /// preserving only explicit user protection.
    /// </summary>
    public DesiredLayoutEditResult RecalculateProposal(DateTimeOffset nowUtc, Action<OrganizationPassSummary>? onPassProgress = null)
    {
        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();
        ClearManualOverrides(clearProtectionLocks: false, nowUtc);
        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        _intelligentOrganizationEnabled = true;
        var plan = RecomputePlan(nowUtc, sortPlacements: true, onPassProgress: onPassProgress);
        return DesiredLayoutEditResult.Ok("Recalculated layout proposal.", plan);
    }

    /// <summary>
    /// Explicit Re-sort: reapplies sorting/grouping rules to the current planned layout only.
    /// User-protected placements keep their positions and target containers.
    /// </summary>
    public DesiredLayoutEditResult ReSort(DateTimeOffset nowUtc)
    {
        if (_state is null || _metadataService is null || _currentPlan is null)
        {
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No active inventory snapshot loaded.");
        }

        var placements = _currentPlan.Layout.Placements;
        var distinctIds = placements.Select(p => p.OriginalStack.ItemId).Distinct().ToList();
        var metadataById = _metadataService.GetItemMetadataBatch(distinctIds);

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();

        // Non-protected placements (and all Armoury Chest placements) lose explicit slot pins so sorting can reorder them.
        foreach (var p in placements)
        {
            var isArmoury = IsArmouryContainer(p.TargetContainerId);
            if (!isArmoury && IsPlacementUserProtected(p))
            {
                continue;
            }

            ClearPreferredSlotForSort(p, p.TargetContainerId, nowUtc);
        }

        var newOrder = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var group in placements.GroupBy(p => p.TargetContainerId, StringComparer.Ordinal))
        {
            var isArmoury = IsArmouryContainer(group.Key);
            var list = group.ToList();
            var protectedKeys = list
                .Where(p => (!isArmoury && IsPlacementUserProtected(p)) || p.ConsolidateIntoSlotKey is not null)
                .Select(PlannedSlotLayout.KeyOf)
                .ToList();
            var sortable = list
                .Where(p => (isArmoury || !IsPlacementUserProtected(p)) && p.ConsolidateIntoSlotKey is null)
                .ToList();
            sortable.Sort((a, b) => LayoutOptimizationService.CompareForGrouping(a, b, metadataById));
            newOrder[group.Key] = [.. protectedKeys, .. sortable.Select(PlannedSlotLayout.KeyOf)];
        }

        _manualOrder.Clear();
        foreach (var (containerId, keys) in newOrder)
        {
            _manualOrder[containerId] = keys;
        }

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        var plan = RecomputePlan(nowUtc, sortPlacements: false);
        return DesiredLayoutEditResult.Ok("Re-sorted the current planned layout.", plan);
    }

    public DesiredLayoutEditResult SortContainerByGameOrder(string containerId, DateTimeOffset nowUtc)
    {
        if (_state is null || _metadataService is null || _currentPlan is null)
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.SourceNotFound, "No active inventory snapshot loaded.");

        var placements = _currentPlan.Layout.Placements
            .Where(p => string.Equals(p.TargetContainerId, containerId, StringComparison.Ordinal))
            .ToList();
        if (placements.Count == 0)
            return DesiredLayoutEditResult.Rejected(DesiredLayoutRejectionCode.NoSelection, "This container has no planned items to sort.");

        var isArmoury = IsArmouryContainer(containerId);

        CaptureCurrentVisualOrderForUndo();
        RecordUndoSnapshot();
        var metadataById = _metadataService.GetItemMetadataBatch(
            placements.Select(p => p.OriginalStack.ItemId).Distinct().ToList());
        var anchored = placements.Where(p => (!isArmoury && IsPlacementUserProtected(p)) || p.ConsolidateIntoSlotKey is not null).ToList();
        var sortable = placements.Where(p => (isArmoury || !IsPlacementUserProtected(p)) && p.ConsolidateIntoSlotKey is null).ToList();
        sortable.Sort((a, b) => LayoutOptimizationService.CompareForGrouping(a, b, metadataById));
        var keys = anchored.Concat(sortable).Select(PlannedSlotLayout.KeyOf).ToList();
        _manualOrder[containerId] = keys;

        foreach (var placement in sortable)
        {
            ClearPreferredSlotForSort(placement, containerId, nowUtc);
        }

        PersistOverrides(nowUtc);
        PersistManualOrder(nowUtc);
        return DesiredLayoutEditResult.Ok($"Sorted {placements.Count} items by game sort category and subcategory.", RecomputePlan(nowUtc, sortPlacements: false));
    }

    public static bool IsWritableStorageType(ContainerType type) => type is
        ContainerType.PlayerInventory
        or ContainerType.Saddlebag
        or ContainerType.PremiumSaddlebag
        or ContainerType.Retainer
        or ContainerType.ArmouryChest;

    private static HashSet<string> BuildGearsetLockedKeys(CharacterInventoryState state, OwnershipAnalysisResult? ownership)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (ownership is null)
        {
            return keys;
        }

        // Only gearset items currently inside the Armoury Chest are locked.
        // Gearset items located outside the Armoury Chest are exempt so they do not impede planning.
        var armourySlotKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in state.Containers)
        {
            if (entry.Snapshot.Type != ContainerType.ArmouryChest)
            {
                continue;
            }

            foreach (var item in entry.Snapshot.Items)
            {
                armourySlotKeys.Add(OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex));
            }
        }

        foreach (var (key, assessment) in ownership.AssessmentsBySlotKey)
        {
            if (armourySlotKeys.Contains(key)
                && assessment.Evidences.Any(e => e.Source == OwnershipSource.Gearset && e.Status == OwnershipStatus.Owned))
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    private bool IsGearsetLocked(string slotKey) => _gearsetLockedKeys.Contains(slotKey);

    private bool IsArmouryContainer(string containerId)
        => _state?.Containers.Any(c =>
            string.Equals(c.Snapshot.ContainerId, containerId, StringComparison.Ordinal)
            && c.Snapshot.Type == ContainerType.ArmouryChest) == true;

    private void ClearPreferredSlotForSort(PlannedItemPlacement placement, string containerId, DateTimeOffset nowUtc)
    {
        var key = PlannedSlotLayout.KeyOf(placement);
        if (_activeOverrides.TryGetValue(key, out var ov))
        {
            if (ov.PreferredTargetLinearSlot.HasValue)
            {
                _activeOverrides[key] = ov with
                {
                    PreferredTargetLinearSlot = null,
                    UpdatedAtUtc = nowUtc,
                };
            }
        }
        else if (IsGearsetLocked(key))
        {
            var stack = placement.OriginalStack;
            var meta = _metadataService?.GetItemMetadata(stack.ItemId);
            _activeOverrides[key] = new StackLayoutOverride
            {
                OriginSlotKey = key,
                IdentityKey = ComputeCanonicalIdentity(stack, meta),
                ItemId = stack.ItemId,
                IsHq = stack.IsHq,
                LastKnownQuantity = stack.Quantity,
                TargetContainerId = containerId,
                PreferredTargetLinearSlot = null,
                UpdatedAtUtc = nowUtc,
            };
        }
    }

    private static bool IsArmourySoulCrystalKey(string? subContainerKey)
        => string.Equals(subContainerKey, SlotLinearMapper.ArmourySoulCrystalKey, StringComparison.Ordinal);

    private bool IsArmourySlotForStack(ContainerSnapshot target, ItemStack stack, int slot)
    {
        var subKey = SlotLinearMapper.ArmourySubKeyForItem(_metadataService?.GetItemMetadata(stack.ItemId));
        if (subKey is null)
        {
            return false;
        }

        var offset = SlotLinearMapper.ArmouryOffset(subKey);
        return slot >= offset && slot < offset + SlotLinearMapper.ArmouryCapacity(subKey);
    }

    private int FindArmouryFreeSlot(ContainerSnapshot target, ItemStack stack, HashSet<int> used)
    {
        var subKey = SlotLinearMapper.ArmourySubKeyForItem(_metadataService?.GetItemMetadata(stack.ItemId));
        if (subKey is null)
        {
            return -1;
        }

        var offset = SlotLinearMapper.ArmouryOffset(subKey);
        var capacity = SlotLinearMapper.ArmouryCapacity(subKey);
        for (var i = offset; i < offset + capacity; i++)
        {
            if (!used.Contains(i))
            {
                return i;
            }
        }

        return -1;
    }

    private string? ArmouryCategoryOfPlacement(PlannedItemPlacement placement, ContainerSnapshot target, int offset, int capacity)
    {
        if (placement.PreferredTargetLinearSlot is { } slot && slot >= offset && slot < offset + capacity)
        {
            return SlotLinearMapper.TryGetArmouryCategoryAt(slot, out var category, out _)
                ? category.SubContainerKey
                : null;
        }

        if (string.Equals(placement.OriginalStack.ContainerId, target.ContainerId, StringComparison.Ordinal)
            && SlotLinearMapper.ArmouryOffset(placement.OriginalStack.SubContainerKey) >= 0)
        {
            return placement.OriginalStack.SubContainerKey;
        }

        return SlotLinearMapper.ArmourySubKeyForItem(_metadataService?.GetItemMetadata(placement.OriginalStack.ItemId));
    }

    private bool IsStackProtected(string slotKey)
        => _activeOverrides.TryGetValue(slotKey, out var stackOv)
           && stackOv.IsProtectedOverride == true
           && !stackOv.IsAmbiguous;

    private bool IsPlacementUserProtected(PlannedItemPlacement placement)
        => placement.IsProtected
           || IsStackProtected(PlannedSlotLayout.KeyOf(placement));

    private void ReconcileOverridesWithSnapshot(CharacterInventoryState state, DateTimeOffset nowUtc)
    {
        var slotsByKey = BuildSlotLookup(state);
        var claimedKeys = new HashSet<string>(StringComparer.Ordinal);
        var reconciled = new Dictionary<string, StackLayoutOverride>(StringComparer.Ordinal);
        var mutated = false;

        // Pass 1: Verify exact OriginSlotKey + IdentityKey matches first
        var unresolved = new List<StackLayoutOverride>();
        foreach (var ov in _activeOverrides.Values)
        {
            if (!ov.IsAmbiguous && slotsByKey.TryGetValue(ov.OriginSlotKey, out var exact))
            {
                var meta = _metadataService?.GetItemMetadata(exact.Stack.ItemId);
                var currentIdentity = ComputeCanonicalIdentity(exact.Stack, meta);
                if (string.Equals(currentIdentity, ov.IdentityKey, StringComparison.Ordinal))
                {
                    claimedKeys.Add(ov.OriginSlotKey);
                    if (exact.Stack.Quantity != ov.LastKnownQuantity)
                    {
                        mutated = true;
                        reconciled[ov.OriginSlotKey] = ov with
                        {
                            LastKnownQuantity = exact.Stack.Quantity,
                            UpdatedAtUtc = nowUtc,
                        };
                    }
                    else
                    {
                        reconciled[ov.OriginSlotKey] = ov;
                    }
                    continue;
                }
            }

            unresolved.Add(ov);
        }

        // Count total stacks per IdentityKey across the snapshot so we never guess among duplicate stackable items
        var allStacksWithIdentity = slotsByKey
            .Select(kvp =>
            {
                var meta = _metadataService?.GetItemMetadata(kvp.Value.Stack.ItemId);
                return (SlotKey: kvp.Key, Entry: kvp.Value, Identity: ComputeCanonicalIdentity(kvp.Value.Stack, meta));
            })
            .ToList();

        var totalCountByIdentity = allStacksWithIdentity
            .GroupBy(x => x.Identity, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        // Pass 2: Reconcile relocated items or flag ambiguity
        foreach (var ov in unresolved)
        {
            if (ov.IsAmbiguous)
            {
                reconciled[ov.OriginSlotKey] = ov;
                continue;
            }

            var candidates = allStacksWithIdentity
                .Where(x => !claimedKeys.Contains(x.SlotKey) && string.Equals(x.Identity, ov.IdentityKey, StringComparison.Ordinal))
                .ToList();

            var totalWithSameIdentity = totalCountByIdentity.GetValueOrDefault(ov.IdentityKey);

            // Only auto-rebind if there is strictly ONE stack of this identity in the entire snapshot (zero risk of picking the wrong stack)
            if (candidates.Count == 1 && totalWithSameIdentity == 1)
            {
                var match = candidates[0];
                claimedKeys.Add(match.SlotKey);
                mutated = true;
                reconciled[match.SlotKey] = ov with
                {
                    OriginSlotKey = match.SlotKey,
                    LastKnownQuantity = match.Entry.Stack.Quantity,
                    IsAmbiguous = false,
                    AmbiguityReason = null,
                    UpdatedAtUtc = nowUtc,
                };
            }
            else
            {
                mutated = true;
                var reason = candidates.Count == 0 && totalWithSameIdentity == 0
                    ? $"Item #{ov.ItemId} is no longer present at '{ov.OriginSlotKey}' after snapshot refresh."
                    : $"Multiple stacks ({totalWithSameIdentity}) share identity '{ov.IdentityKey}' after '{ov.OriginSlotKey}' changed; manual confirmation required.";

                var ambKey = reconciled.ContainsKey(ov.OriginSlotKey)
                    ? $"ambiguous:{ov.OriginSlotKey}:{ov.ItemId}"
                    : ov.OriginSlotKey;

                reconciled[ambKey] = ov with
                {
                    OriginSlotKey = ambKey,
                    IsAmbiguous = true,
                    AmbiguityReason = reason,
                    UpdatedAtUtc = nowUtc,
                };
            }
        }

        _activeOverrides.Clear();
        foreach (var (k, v) in reconciled)
        {
            _activeOverrides[k] = v;
        }

        if (mutated)
        {
            PersistOverrides(nowUtc);
        }
    }

    private ProposedLayout BuildManualLayout(DateTimeOffset nowUtc)
    {
        var state = _state!;
        var containers = state.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);
        var placements = new List<PlannedItemPlacement>();
        foreach (var container in containers.Values)
        {
            foreach (var stack in container.Items)
            {
                var key = Ownership.OwnershipAssessment.MakeSlotKey(stack.ContainerId, stack.SubContainerKey, stack.SlotIndex);
                _activeOverrides.TryGetValue(key, out var ov);
                if (ov?.IsAmbiguous == true)
                    ov = null;
                var isProtected = ov?.IsProtectedOverride == true;
                if (IsGearsetLocked(key))
                {
                    var lockedSlot = ov is not null
                        ? ov.PreferredTargetLinearSlot
                        : SlotLinearMapper.ToLinear(container.Type, stack.SubContainerKey, stack.SlotIndex, 0, container.Capacity);
                    placements.Add(new PlannedItemPlacement
                    {
                        OriginalStack = stack,
                        SourceContainerId = container.ContainerId,
                        TargetContainerId = container.ContainerId,
                        PlannedQuantity = stack.Quantity,
                        ChangeKind = PlannedChangeKind.Unchanged,
                        Disposition = _dispositions.GetValueOrDefault(key)?.Action ?? Disposition.ItemDisposition.Keep,
                        Reason = "Assigned to a gearset.",
                        IsProtected = false,
                        PreferredTargetLinearSlot = lockedSlot is >= 0 ? lockedSlot : null,
                    });
                    continue;
                }

                if (container.Type == ContainerType.ArmouryChest && IsArmourySoulCrystalKey(stack.SubContainerKey))
                    continue;

                var target = container.ContainerId;
                var validAssignment = false;
                if (!isProtected && ov?.TargetContainerId is { } requested
                    && containers.TryGetValue(requested, out var destination)
                    && destination.IsAvailable && IsWritableStorageType(destination.Type)
                    && _planningSettings.RetainerRoles.GetValueOrDefault(requested)?.ExcludedFromPlanning != true
                    && (destination.Type != ContainerType.ArmouryChest
                        || SlotLinearMapper.ArmourySubKeyForItem(_metadataService!.GetItemMetadata(stack.ItemId)) is not null))
                {
                    target = requested;
                    validAssignment = true;
                }
                else if (isProtected && ov?.TargetContainerId == container.ContainerId)
                    validAssignment = true;

                // A stack enters the draft only after the user assigns it.
                if (!validAssignment)
                    continue;

                var same = string.Equals(target, container.ContainerId, StringComparison.Ordinal);
                var originalSlot = SlotLinearMapper.ToLinear(container.Type, stack.SubContainerKey, stack.SlotIndex, 0, container.Capacity);
                // Manual ordering fills free slots in list order. Untouched inventories keep
                // their physical slots, including gaps between stacks.
                int? slot = isProtected && container.Type != ContainerType.ArmouryChest
                    ? originalSlot
                    : ov?.PreferredTargetLinearSlot is { } preferred && !string.IsNullOrWhiteSpace(ov.TargetContainerId)
                        && (containers[target].Type != ContainerType.ArmouryChest || IsArmourySlotForStack(containers[target], stack, preferred)) ? preferred
                    : null;
                placements.Add(new PlannedItemPlacement
                {
                    OriginalStack = stack,
                    SourceContainerId = container.ContainerId,
                    TargetContainerId = target,
                    PlannedQuantity = stack.Quantity,
                    ChangeKind = isProtected ? PlannedChangeKind.Protected : same ? PlannedChangeKind.Unchanged : PlannedChangeKind.Moved,
                    Disposition = _dispositions.GetValueOrDefault(key)?.Action ?? Disposition.ItemDisposition.Keep,
                    Reason = isProtected ? "User-protected stack." : same ? "Current inventory location." : "User-selected destination.",
                    IsProtected = isProtected,
                    IsUserPinned = !same,
                    PreferredTargetLinearSlot = slot,
                });
            }
        }

        // An explicit drop onto a compatible occupied stack pins both stacks to
        // the same slot. Preserve that merge in manual mode as well.
        var merges = placements.Where(p => p.PreferredTargetLinearSlot.HasValue && !p.IsProtected)
            .GroupBy(p => (p.TargetContainerId, Slot: p.PreferredTargetLinearSlot!.Value, p.OriginalStack.IdentityKey))
            .Where(g => g.Count() > 1 && g.Key.IdentityKey.StartsWith("stack:", StringComparison.Ordinal))
            .ToList();
        foreach (var group in merges)
        {
            var anchor = group.FirstOrDefault(p => p.SourceContainerId == p.TargetContainerId
                && SlotLinearMapper.ToLinear(containers[p.SourceContainerId].Type, p.OriginalStack.SubContainerKey,
                    p.OriginalStack.SlotIndex, 0, containers[p.SourceContainerId].Capacity) == group.Key.Slot) ?? group.First();
            foreach (var member in group.Where(p => p != anchor))
            {
                var index = placements.IndexOf(member);
                placements[index] = new PlannedItemPlacement
                {
                    OriginalStack = member.OriginalStack, SourceContainerId = member.SourceContainerId,
                    TargetContainerId = member.TargetContainerId, PlannedQuantity = member.PlannedQuantity,
                    ChangeKind = PlannedChangeKind.Consolidated, Disposition = member.Disposition,
                    Reason = "User-selected stack merge.", IsUserPinned = member.IsUserPinned,
                    PreferredTargetLinearSlot = member.PreferredTargetLinearSlot,
                    ConsolidateIntoSlotKey = PlannedSlotLayout.KeyOf(anchor),
                };
            }
        }

        var summaries = state.Containers.Select(entry =>
        {
            var c = entry.Snapshot;
            var tier = !c.IsAvailable ? StorageTier.Excluded : c.Type switch
            {
                ContainerType.PlayerInventory => StorageTier.Tier0_PlayerInventory,
                ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => StorageTier.Tier0_5_Saddlebag,
                ContainerType.ArmouryChest => StorageTier.Tier0_2_ArmouryChest,
                ContainerType.Retainer => _planningSettings.RetainerRoles.GetValueOrDefault(c.ContainerId)?.Tier
                    ?? (c.IsPaidRetainer == true ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer),
                _ => StorageTier.Excluded,
            };
            var effectiveCapacity = c.Type == ContainerType.ArmouryChest ? SlotLinearMapper.ArmouryTotalSlots : c.Capacity;
            var incoming = placements.Count(p => p.TargetContainerId == c.ContainerId && p.SourceContainerId != c.ContainerId);
            var outgoing = placements.Count(p => p.SourceContainerId == c.ContainerId && p.TargetContainerId != c.ContainerId);
            var absorbed = placements.Count(p => p.TargetContainerId == c.ContainerId && p.ConsolidateIntoSlotKey is not null);
            var descriptor = c.Type == ContainerType.Retainer
                ? RetainerDescriptorService.ComputeDescriptor(
                    c.ContainerId,
                    placements
                        .Where(p => string.Equals(p.TargetContainerId, c.ContainerId, StringComparison.Ordinal))
                        .Select(p => _metadataService?.GetItemMetadata(p.OriginalStack.ItemId)),
                    _planningSettings.RetainerRoles.GetValueOrDefault(c.ContainerId),
                    _planningSettings)
                : null;
            return new PlannedContainerSummary
            {
                ContainerId = c.ContainerId, DisplayName = c.DisplayName, Type = c.Type, Tier = tier,
                IsAvailable = c.IsAvailable, Capacity = c.Capacity, EffectiveCapacity = effectiveCapacity,
                OriginalOccupiedSlots = c.Items.Count, PlannedOccupiedSlots = placements.Count(p => p.TargetContainerId == c.ContainerId) - absorbed,
                IncomingCount = incoming, OutgoingCount = outgoing, Freshness = entry.Freshness,
                SuggestedDescriptor = descriptor,
            };
        }).ToList();
        var moved = placements.Where(p => p.SourceContainerId != p.TargetContainerId).ToList();
        return new ProposedLayout
        {
            CharacterContentId = state.CharacterContentId, GeneratedAtUtc = nowUtc,
            Containers = summaries, Placements = placements, PhysicalMoveCount = moved.Count,
            ConsolidationCount = placements.Count(p => p.ConsolidateIntoSlotKey is not null),
            SlotsFreedByConsolidation = placements.Count(p => p.ConsolidateIntoSlotKey is not null),
            RetainerVisitCount = moved.SelectMany(p => new[] { p.SourceContainerId, p.TargetContainerId })
                .Distinct(StringComparer.Ordinal).Count(id => containers[id].Type == ContainerType.Retainer),
        };
    }

    private ReorganizationPlan RecomputePlan(DateTimeOffset nowUtc, bool sortPlacements, Action<OrganizationPassSummary>? onPassProgress = null)
    {
        if (_state is null || _metadataService is null)
        {
            throw new InvalidOperationException("Cannot recompute plan before SynchronizeState is called.");
        }

        var layout = _intelligentOrganizationEnabled ? _layoutOptimizer.GenerateLayout(
            _state,
            _metadataService,
            _dispositions,
            _itemOverrides,
            _planningSettings,
            nowUtc,
            _usageProfiles,
            _activeOverrides,
            sortPlacements,
            _gearsetLockedKeys,
            onPassProgress) : BuildManualLayout(nowUtc);

        return FinalizePlan(layout, sortPlacements);
    }

    private ReorganizationPlan FinalizePlan(ProposedLayout layout, bool sortPlacements)
    {
        if (_state is null || _metadataService is null)
        {
            throw new InvalidOperationException("Cannot finalize plan before SynchronizeState is called.");
        }

        if (!sortPlacements && _manualOrder.Count > 0)
        {
            layout = ApplyManualOrder(layout);
        }

        var assigned = layout.Placements.Select(PlannedSlotLayout.KeyOf).ToHashSet(StringComparer.Ordinal);
        var eligibleKeys = _state.Containers.Where(c => c.Snapshot.IsAvailable
                && IsWritableStorageType(c.Snapshot.Type)
                && (c.Snapshot.CapturedAtUtc.HasValue || c.Snapshot.Type == ContainerType.PlayerInventory)
                && _planningSettings.RetainerRoles.GetValueOrDefault(c.Snapshot.ContainerId)?.ExcludedFromPlanning != true)
            .SelectMany(c => c.Snapshot.Items.Select(s => (Container: c.Snapshot, Stack: s)))
            .Where(x => !(x.Container.Type == ContainerType.ArmouryChest && IsArmourySoulCrystalKey(x.Stack.SubContainerKey)))
            .Select(x => OwnershipAssessment.MakeSlotKey(x.Stack.ContainerId, x.Stack.SubContainerKey, x.Stack.SlotIndex))
            .ToHashSet(StringComparer.Ordinal);
        _limboSlotKeys.RemoveWhere(k => !eligibleKeys.Contains(k) || assigned.Contains(k));
        var unassigned = eligibleKeys.Count(k => !assigned.Contains(k));
        var limboItemByKey = _state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .ToDictionary(
                s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
                s => s.ItemId,
                StringComparer.Ordinal);
        var limboKeys = _limboSlotKeys
            .OrderBy(k => limboItemByKey.TryGetValue(k, out var itemId)
                ? SpaceAllocationImportance.Evaluate(_metadataService.GetItemMetadata(itemId), _planningSettings.CurrentItemLevel, _planningSettings.StorageGroups)
                : new SpaceAllocationRank(SpaceInsignificanceTier.Normal),
                SpaceAllocationImportance.DecisionLimboComparer)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();
        if (unassigned == 0)
        {
            var guardWarnings = layout.Warnings.ToList();
            var capacityChecked = PlanSpaceGuard.EnforceLayoutCapacity(layout, _state, guardWarnings);
            layout = guardWarnings.Count > layout.Warnings.Count
                ? PlanSpaceGuard.CopyWith(capacityChecked, capacityChecked.Placements, guardWarnings.Distinct(StringComparer.Ordinal).ToList())
                : capacityChecked;
        }

        // The planner only produces the destination layout and exact slot accounting.
        var moveGraph = new MoveGraph { IsFeasible = true };
        var validation = new PlanValidationResult { Warnings = layout.Warnings };
        var spaceBudget = PlanSpaceGuard.BuildSpaceBudget(_state, layout);

        _currentPlan = new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = moveGraph,
            Validation = validation,
            UnassignedStackCount = unassigned,
            DecisionLimboSlotKeys = limboKeys,
            NonMainContainerIds = new HashSet<string>(_nonMainContainerIds, StringComparer.Ordinal),
            SpaceBudget = spaceBudget,
        };
        return _currentPlan;
    }

    private ProposedLayout ApplyManualOrder(ProposedLayout layout)
    {
        var ordered = new List<PlannedItemPlacement>(layout.Placements.Count);
        foreach (var group in layout.Placements.GroupBy(p => p.TargetContainerId, StringComparer.Ordinal))
        {
            if (!_manualOrder.TryGetValue(group.Key, out var order) || order.Count == 0)
            {
                ordered.AddRange(group);
                continue;
            }

            var byKey = group.ToDictionary(PlannedSlotLayout.KeyOf, p => p, StringComparer.Ordinal);
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in order)
            {
                if (byKey.TryGetValue(key, out var placement) && emitted.Add(key))
                {
                    ordered.Add(placement);
                }
            }

            foreach (var placement in group)
            {
                if (emitted.Add(PlannedSlotLayout.KeyOf(placement)))
                {
                    ordered.Add(placement);
                }
            }
        }

        return new ProposedLayout
        {
            CharacterContentId = layout.CharacterContentId,
            GeneratedAtUtc = layout.GeneratedAtUtc,
            Containers = layout.Containers,
            Placements = ordered,
            Warnings = layout.Warnings,
            PhysicalMoveCount = layout.PhysicalMoveCount,
            ConsolidationCount = layout.ConsolidationCount,
            SlotsFreedByConsolidation = layout.SlotsFreedByConsolidation,
            PlannedNpcSaleCount = layout.PlannedNpcSaleCount,
            RetainerVisitCount = layout.RetainerVisitCount,
        };
    }

    private void CaptureCurrentVisualOrderForUndo()
    {
        if (_currentPlan is null || _state is null)
        {
            return;
        }

        CaptureManualOrderFromPlan(PlannedSlotLayout.Compute(_currentPlan.Layout, _state, _metadataService));
    }

    private void CaptureManualOrderFromPlan(IReadOnlyDictionary<string, int> slots)
    {
        if (_currentPlan is null)
        {
            return;
        }

        _manualOrder.Clear();
        foreach (var group in _currentPlan.Layout.Placements.GroupBy(p => p.TargetContainerId, StringComparer.Ordinal))
        {
            var keys = group
                .Select(p => (Key: PlannedSlotLayout.KeyOf(p), Slot: slots.GetValueOrDefault(PlannedSlotLayout.KeyOf(p), int.MaxValue)))
                .OrderBy(x => x.Slot)
                .Select(x => x.Key)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            _manualOrder[group.Key] = keys;
        }
    }

    private void UpdateManualOrderForMove(
        IReadOnlyList<string> movingKeys,
        string targetContainerId,
        int? preferredTargetLinearSlot,
        IReadOnlyDictionary<string, int> previousSlots)
    {
        foreach (var list in _manualOrder.Values)
        {
            list.RemoveAll(k => movingKeys.Contains(k, StringComparer.Ordinal));
        }

        if (!_manualOrder.TryGetValue(targetContainerId, out var targetList))
        {
            targetList = [];
            _manualOrder[targetContainerId] = targetList;
        }

        var insertIndex = targetList.Count;
        if (preferredTargetLinearSlot.HasValue)
        {
            for (var i = 0; i < targetList.Count; i++)
            {
                if (previousSlots.TryGetValue(targetList[i], out var slot) && slot > preferredTargetLinearSlot.Value)
                {
                    insertIndex = i;
                    break;
                }
            }
        }

        targetList.InsertRange(insertIndex, movingKeys);
    }

    private void ClearManualOverrides(bool clearProtectionLocks, DateTimeOffset nowUtc)
    {
        _manualOrder.Clear();
        _limboSlotKeys.Clear();
        _nonMainContainerIds.Clear();
        if (clearProtectionLocks)
        {
            _activeOverrides.Clear();
            return;
        }

        var keysToRemove = new List<string>();
        foreach (var (key, ov) in _activeOverrides)
        {
            if ((ov.IsProtectedOverride == true || ov.HasAnyMark) && !ov.IsAmbiguous)
            {
                _activeOverrides[key] = ov with
                {
                    TargetContainerId = null,
                    PreferredTargetLinearSlot = null,
                    UpdatedAtUtc = nowUtc,
                };
            }
            else
            {
                keysToRemove.Add(key);
            }
        }

        foreach (var key in keysToRemove)
        {
            _activeOverrides.Remove(key);
        }
    }

    private LayoutEditSnapshot CaptureSnapshot()
    {
        var overrides = CloneOverrides(_activeOverrides);
        if (!_intelligentOrganizationEnabled && _currentPlan is not null && _state is not null && _metadataService is not null)
        {
            var slots = PlannedSlotLayout.Compute(_currentPlan.Layout, _state, _metadataService);
            var writable = _state.Containers.Where(c => IsWritableStorageType(c.Snapshot.Type))
                .Select(c => c.Snapshot.ContainerId).ToHashSet(StringComparer.Ordinal);
            foreach (var placement in _currentPlan.Layout.Placements)
            {
                var key = PlannedSlotLayout.KeyOf(placement);
                if (!writable.Contains(placement.TargetContainerId) || !slots.TryGetValue(key, out var slot))
                    continue;
                var stack = placement.OriginalStack;
                overrides.TryGetValue(key, out var previous);
                overrides[key] = new StackLayoutOverride
                {
                    OriginSlotKey = key, IdentityKey = ComputeCanonicalIdentity(stack, _metadataService.GetItemMetadata(stack.ItemId)),
                    ItemId = stack.ItemId, IsHq = stack.IsHq, LastKnownQuantity = stack.Quantity,
                    TargetContainerId = placement.TargetContainerId, PreferredTargetLinearSlot = slot,
                    IsProtectedOverride = previous?.IsProtectedOverride,
                    MarkedForGcTurnIn = previous?.MarkedForGcTurnIn == true,
                    MarkedForNpcSale = previous?.MarkedForNpcSale == true,
                    MarkedForDesynth = previous?.MarkedForDesynth == true,
                    UpdatedAtUtc = _currentPlan.Layout.GeneratedAtUtc,
                };
            }
        }
        return new(
            overrides,
            CloneOrder(_manualOrder),
            _intelligentOrganizationEnabled,
            new HashSet<string>(_limboSlotKeys, StringComparer.Ordinal),
            new HashSet<string>(_nonMainContainerIds, StringComparer.Ordinal));
    }

    private void RecordUndoSnapshot()
    {
        _undoStack.Push(CaptureSnapshot());
        _redoStack.Clear();
    }

    private void RestoreSnapshot(LayoutEditSnapshot snapshot)
    {
        _intelligentOrganizationEnabled = snapshot.IntelligentOrganizationEnabled;
        _activeOverrides.Clear();
        foreach (var (k, v) in snapshot.Overrides)
        {
            _activeOverrides[k] = v;
        }

        _manualOrder.Clear();
        foreach (var (k, v) in snapshot.Order)
        {
            _manualOrder[k] = v.ToList();
        }

        _limboSlotKeys.Clear();
        _limboSlotKeys.UnionWith(snapshot.LimboSlotKeys);

        _nonMainContainerIds.Clear();
        if (snapshot.NonMainContainerIds is not null)
        {
            _nonMainContainerIds.UnionWith(snapshot.NonMainContainerIds);
        }
    }

    private static Dictionary<string, StackLayoutOverride> CloneOverrides(IReadOnlyDictionary<string, StackLayoutOverride> source)
    {
        var copy = new Dictionary<string, StackLayoutOverride>(source.Count, StringComparer.Ordinal);
        foreach (var (k, v) in source)
        {
            copy[k] = v;
        }
        return copy;
    }

    private static Dictionary<string, List<string>> CloneOrder(IReadOnlyDictionary<string, List<string>> source)
    {
        var copy = new Dictionary<string, List<string>>(source.Count, StringComparer.Ordinal);
        foreach (var (k, v) in source)
        {
            copy[k] = v.ToList();
        }
        return copy;
    }

    private void PersistOverrides(DateTimeOffset nowUtc)
    {
        if (_repository is not null && _state is not null && _state.CharacterContentId != 0)
        {
            _repository.ReplaceStackLayoutOverrides(_state.CharacterContentId, _activeOverrides.Values, nowUtc);
        }
    }

    private void PersistManualOrder(DateTimeOffset nowUtc)
    {
        if (_repository is not null && _state is not null && _state.CharacterContentId != 0)
        {
            _repository.SaveLayoutOrder(_state.CharacterContentId, _manualOrder, nowUtc);
        }
    }

    private sealed record LayoutEditSnapshot(
        Dictionary<string, StackLayoutOverride> Overrides,
        Dictionary<string, List<string>> Order,
        bool IntelligentOrganizationEnabled,
        HashSet<string> LimboSlotKeys,
        HashSet<string>? NonMainContainerIds = null);

    private static Dictionary<string, (ContainerSnapshot Container, ItemStack Stack)> BuildSlotLookup(CharacterInventoryState state)
    {
        var dict = new Dictionary<string, (ContainerSnapshot, ItemStack)>(StringComparer.Ordinal);
        foreach (var entry in state.Containers)
        {
            foreach (var item in entry.Snapshot.Items)
            {
                var key = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                dict[key] = (entry.Snapshot, item);
            }
        }
        return dict;
    }

    private static string ComputeCanonicalIdentity(ItemStack stack, ItemMetadata? meta)
    {
        if (!string.IsNullOrWhiteSpace(stack.IdentityKey))
        {
            return stack.IdentityKey;
        }

        return new InventoryIdentityService().ComputeIdentityKey(stack, meta?.StackSize ?? 1);
    }
}
