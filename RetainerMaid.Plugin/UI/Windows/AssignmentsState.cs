using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.UI.Windows;

internal sealed record ReceiverView(string Key, string DisplayName, ContainerSnapshot? Snapshot);

internal sealed record CategoryCountEntry(string Name, int CurrentCount, int PlannedCount);

internal sealed record SummaryWarning(string Message, bool IsCaution);

internal sealed class LivePlanSummary
{
    public bool HasSnapshot { get; init; }
    public bool HasPlan { get; init; }

    public int CurrentOccupiedSlots { get; init; }
    public int CurrentCapacity { get; init; }
    public int CurrentFreeSlots => Math.Max(0, CurrentCapacity - CurrentOccupiedSlots);
    public float CurrentOccupancyFraction => CurrentCapacity > 0 ? Math.Clamp((float)CurrentOccupiedSlots / CurrentCapacity, 0f, 1f) : 0f;

    public int PlannedOccupiedSlots { get; init; }
    public int EffectiveCapacity { get; init; }
    public int PlannedFreeSlots => Math.Max(0, EffectiveCapacity - PlannedOccupiedSlots);
    public float PlannedOccupancyFraction => EffectiveCapacity > 0 ? Math.Clamp((float)PlannedOccupiedSlots / EffectiveCapacity, 0f, 1f) : 0f;
    public int PlannedDelta => PlannedOccupiedSlots - CurrentOccupiedSlots;

    public int IncomingCount { get; init; }
    public int OutgoingCount { get; init; }

    public int MainStorageGroupCount { get; init; }
    public int SecondaryStorageGroupCount { get; init; }
    public int MainUiCategoryCount { get; init; }
    public int SecondaryUiCategoryCount { get; init; }
    public int MainHeuristicCount { get; init; }
    public int SecondaryHeuristicCount { get; init; }
    public int TotalAssignedCategories =>
        MainStorageGroupCount + SecondaryStorageGroupCount +
        MainUiCategoryCount + SecondaryUiCategoryCount +
        MainHeuristicCount + SecondaryHeuristicCount;

    public int EstimatedMainMatchingStacks { get; init; }
    public int EstimatedSecondaryMatchingStacks { get; init; }
    public bool IsExcluded { get; init; }
    public string RoleLabel { get; init; } = string.Empty;
    public double MaxCategoryShare { get; init; } = 0.60;

    public IReadOnlyList<CategoryCountEntry> TopCategories { get; init; } = [];
    public IReadOnlyList<SummaryWarning> Warnings { get; init; } = [];
}

/// <summary>
/// Manages local draft edits, unsaved-change tracking, template-diff reporting,
/// and live planning summary calculation for <see cref="AssignmentsWindow"/>.
/// </summary>
internal sealed class AssignmentsDraftState
{
    private readonly Dictionary<string, RetainerRoleConfig> _draftRoles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeuristicCategoryPriorities> _draftHeuristics = new(StringComparer.Ordinal);
    private bool _initialized;

    private CharacterInventoryState? _cachedCountsState;
    private Dictionary<StorageGroup, int> _totalStacksByStorageGroup = [];
    private Dictionary<string, int> _totalStacksByUiCategory = new(StringComparer.OrdinalIgnoreCase);

    public bool HasUnsavedChanges(PlanningSettings saved)
        => CountModifiedAssignments(saved) > 0;

    public void EnsureSynced(PlanningSettings saved)
    {
        if (!_initialized || !HasUnsavedChanges(saved))
        {
            SyncFromSettings(saved);
        }
    }

    public void SyncFromSettings(PlanningSettings saved)
    {
        _draftRoles.Clear();
        foreach (var (containerId, role) in saved.RetainerRoles)
        {
            _draftRoles[containerId] = CloneRole(role);
        }

        _draftHeuristics.Clear();
        foreach (var (receiverKey, priorities) in saved.HeuristicCategoryPrioritiesByReceiver)
        {
            _draftHeuristics[receiverKey] = ClonePriorities(priorities);
        }

        _initialized = true;
    }

    public RetainerRoleConfig GetOrCreateDraftRole(ContainerSnapshot snapshot)
    {
        if (_draftRoles.TryGetValue(snapshot.ContainerId, out var role))
        {
            return role;
        }

        role = CreateDefaultRole(snapshot);
        _draftRoles[snapshot.ContainerId] = role;
        return role;
    }

    public HeuristicCategoryPriorities GetOrCreateDraftHeuristic(ReceiverView receiver)
    {
        if (_draftHeuristics.TryGetValue(receiver.Key, out var priorities))
        {
            return priorities;
        }

        if (receiver.Snapshot is not null && _draftRoles.TryGetValue(receiver.Snapshot.ContainerId, out var role))
        {
            priorities = new HeuristicCategoryPriorities
            {
                PreferredRuleIds = new HashSet<string>(role.PreferredHeuristicCategories, StringComparer.Ordinal),
                SecondaryRuleIds = new HashSet<string>(role.SecondaryHeuristicCategories, StringComparer.Ordinal),
            };
        }
        else
        {
            priorities = new HeuristicCategoryPriorities();
        }

        _draftHeuristics[receiver.Key] = priorities;
        return priorities;
    }

    public void SyncHeuristicToRole(ReceiverView receiver, HeuristicCategoryPriorities priorities)
    {
        if (receiver.Snapshot is null)
        {
            return;
        }

        var role = GetOrCreateDraftRole(receiver.Snapshot);
        role.PreferredHeuristicCategories.Clear();
        role.PreferredHeuristicCategories.UnionWith(priorities.PreferredRuleIds);
        role.SecondaryHeuristicCategories.Clear();
        role.SecondaryHeuristicCategories.UnionWith(priorities.SecondaryRuleIds);
    }

    public void CommitToSettings(PlanningSettings saved, IReadOnlyList<ReceiverView> receivers)
    {
        foreach (var receiver in receivers)
        {
            if (_draftHeuristics.TryGetValue(receiver.Key, out var draftHeuristic))
            {
                saved.HeuristicCategoryPrioritiesByReceiver[receiver.Key] = ClonePriorities(draftHeuristic);
                if (receiver.Snapshot is not null)
                {
                    SyncHeuristicToRole(receiver, draftHeuristic);
                }
            }

            if (receiver.Snapshot is not null && _draftRoles.TryGetValue(receiver.Snapshot.ContainerId, out var draftRole))
            {
                saved.RetainerRoles[receiver.Snapshot.ContainerId] = CloneRole(draftRole);
            }
        }

        // Also persist any other roles in draft that might not be in the current receiver list.
        foreach (var (containerId, draftRole) in _draftRoles)
        {
            if (!saved.RetainerRoles.ContainsKey(containerId) && IsDefaultRole(draftRole))
            {
                continue;
            }

            saved.RetainerRoles[containerId] = CloneRole(draftRole);
        }

        SyncFromSettings(saved);
    }

    public int CountModifiedAssignments(PlanningSettings saved)
    {
        if (!_initialized)
        {
            return 0;
        }

        var count = 0;

        foreach (var (containerId, draftRole) in _draftRoles)
        {
            saved.RetainerRoles.TryGetValue(containerId, out var savedRole);
            count += DiffRole(savedRole, draftRole);
        }

        foreach (var (receiverKey, draftHeuristic) in _draftHeuristics)
        {
            saved.HeuristicCategoryPrioritiesByReceiver.TryGetValue(receiverKey, out var savedHeuristic);
            count += DiffPriorities(savedHeuristic, draftHeuristic);
        }

        return count;
    }

    public bool IsReceiverModified(ReceiverView receiver, PlanningSettings saved)
    {
        if (!_initialized)
        {
            return false;
        }

        if (_draftHeuristics.TryGetValue(receiver.Key, out var draftHeuristic))
        {
            saved.HeuristicCategoryPrioritiesByReceiver.TryGetValue(receiver.Key, out var savedHeuristic);
            if (DiffPriorities(savedHeuristic, draftHeuristic) > 0)
            {
                return true;
            }
        }

        if (receiver.Snapshot is not null && _draftRoles.TryGetValue(receiver.Snapshot.ContainerId, out var draftRole))
        {
            saved.RetainerRoles.TryGetValue(receiver.Snapshot.ContainerId, out var savedRole);
            if (DiffRole(savedRole, draftRole) > 0)
            {
                return true;
            }
        }

        return false;
    }

    public Dictionary<string, RetainerRoleConfig> CaptureRoleSnapshot(PlanningSettings settings)
    {
        var copy = new Dictionary<string, RetainerRoleConfig>(StringComparer.Ordinal);
        foreach (var (id, role) in settings.RetainerRoles)
        {
            copy[id] = CloneRole(role);
        }
        return copy;
    }

    public string SummarizeTemplateDiff(
        string presetName,
        Dictionary<string, RetainerRoleConfig> beforeRoles,
        PlanningSettings afterSettings)
    {
        var changedContainers = 0;
        var changedAssignments = 0;
        var allIds = new HashSet<string>(beforeRoles.Keys, StringComparer.Ordinal);
        allIds.UnionWith(afterSettings.RetainerRoles.Keys);

        foreach (var id in allIds)
        {
            beforeRoles.TryGetValue(id, out var before);
            afterSettings.RetainerRoles.TryGetValue(id, out var after);
            if (after is null)
            {
                continue;
            }

            var diff = DiffRole(before, after);
            if (diff > 0)
            {
                changedContainers++;
                changedAssignments += diff;
            }
        }

        if (changedContainers == 0)
        {
            return $"Applied '{presetName}' template — assignments already matched.";
        }

        var invLabel = changedContainers == 1 ? "inventory" : "inventories";
        var changeLabel = changedAssignments == 1 ? "assignment" : "assignments";
        return $"Applied '{presetName}' template — {changedContainers} {invLabel} updated ({changedAssignments} {changeLabel} changed).";
    }

    public void EnsureInventoryCounts(CharacterInventoryState? state, IMetadataService metadata, PlanningSettings settings)
    {
        if (ReferenceEquals(state, _cachedCountsState))
        {
            return;
        }

        _totalStacksByStorageGroup = [];
        _totalStacksByUiCategory = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (state is not null)
        {
            foreach (var entry in state.Containers)
            {
                foreach (var stack in entry.Snapshot.Items)
                {
                    var meta = metadata.GetItemMetadata(stack.ItemId);
                    var group = StorageGroupResolver.Resolve(
                        stack.ItemId,
                        meta?.Name,
                        meta?.UiCategoryName,
                        meta?.IsEquippable == true,
                        settings.StorageGroups,
                        meta?.SearchCategoryName);
                    _totalStacksByStorageGroup[group] = _totalStacksByStorageGroup.GetValueOrDefault(group) + 1;

                    var uiCat = meta?.UiCategoryName;
                    if (!string.IsNullOrWhiteSpace(uiCat))
                    {
                        _totalStacksByUiCategory[uiCat] = _totalStacksByUiCategory.GetValueOrDefault(uiCat) + 1;
                    }
                }
            }
        }

        _cachedCountsState = state;
    }

    public int GetTotalStacksForStorageGroup(StorageGroup group)
        => _totalStacksByStorageGroup.GetValueOrDefault(group);

    public int GetTotalStacksForUiCategory(string uiCategory)
        => _totalStacksByUiCategory.GetValueOrDefault(uiCategory);

    public LivePlanSummary BuildLiveSummary(
        ReceiverView selected,
        RetainerRoleConfig? draftRole,
        HeuristicCategoryPriorities draftHeuristic,
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        IMetadataService metadata,
        PlanningSettings savedSettings)
    {
        EnsureInventoryCounts(state, metadata, savedSettings);

        var snap = selected.Snapshot;
        var containerPlan = snap is not null
            ? plan?.Layout.Containers.FirstOrDefault(c => string.Equals(c.ContainerId, snap.ContainerId, StringComparison.Ordinal))
            : null;

        var currentOccupied = snap?.Items.Count ?? 0;
        var currentCapacity = snap?.Capacity ?? 0;
        var hasPlan = plan is not null && containerPlan is not null;
        var plannedOccupied = containerPlan?.PlannedOccupiedSlots ?? currentOccupied;
        var effectiveCap = containerPlan?.EffectiveCapacity ?? currentCapacity;

        var topCategories = new List<CategoryCountEntry>();
        if (snap is not null)
        {
            var currentCounts = snap.Items
                .GroupBy(item => metadata.GetItemMetadata(item.ItemId)?.UiCategoryName ?? "Uncategorized", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var plannedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (hasPlan)
            {
                foreach (var pl in plan!.Layout.Placements)
                {
                    if (!string.Equals(pl.TargetContainerId, snap.ContainerId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var catName = metadata.GetItemMetadata(pl.OriginalStack.ItemId)?.UiCategoryName ?? "Uncategorized";
                    plannedCounts[catName] = plannedCounts.GetValueOrDefault(catName) + 1;
                }
            }

            var allNames = new HashSet<string>(currentCounts.Keys, StringComparer.OrdinalIgnoreCase);
            allNames.UnionWith(plannedCounts.Keys);

            topCategories.AddRange(
                allNames
                    .Select(name => new CategoryCountEntry(
                        name,
                        currentCounts.GetValueOrDefault(name),
                        hasPlan ? plannedCounts.GetValueOrDefault(name) : currentCounts.GetValueOrDefault(name)))
                    .OrderByDescending(e => hasPlan ? Math.Max(e.PlannedCount, e.CurrentCount) : e.CurrentCount)
                    .ThenByDescending(e => e.PlannedCount)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(8));
        }

        var estMain = 0;
        var estSec = 0;
        if (draftRole is not null && state is not null)
        {
            foreach (var group in draftRole.PreferredStorageGroups)
            {
                estMain += _totalStacksByStorageGroup.GetValueOrDefault(group);
            }
            foreach (var group in draftRole.SecondaryStorageGroups)
            {
                estSec += _totalStacksByStorageGroup.GetValueOrDefault(group);
            }
            foreach (var uiCat in draftRole.PreferredUiCategories)
            {
                estMain += _totalStacksByUiCategory.GetValueOrDefault(uiCat);
            }
            foreach (var uiCat in draftRole.SecondaryCategories)
            {
                estSec += _totalStacksByUiCategory.GetValueOrDefault(uiCat);
            }
        }

        var warnings = new List<SummaryWarning>();
        var isExcluded = draftRole?.ExcludedFromPlanning == true;
        if (snap is null)
        {
            warnings.Add(new SummaryWarning("Not scanned yet — scan containers to view live capacity and placements.", false));
        }
        else if (isExcluded)
        {
            warnings.Add(new SummaryWarning("Excluded from planning — the Maid will not move items here.", true));
        }
        else if (effectiveCap > 0 && (float)plannedOccupied / effectiveCap >= 0.90f)
        {
            warnings.Add(new SummaryWarning($"Near capacity ({plannedOccupied}/{effectiveCap} slots). Consider widening secondary rules or freeing slots.", true));
        }

        var totalAssigned = (draftRole?.PreferredStorageGroups.Count ?? 0)
            + (draftRole?.SecondaryStorageGroups.Count ?? 0)
            + (draftRole?.PreferredUiCategories.Count ?? 0)
            + (draftRole?.SecondaryCategories.Count ?? 0)
            + draftHeuristic.PreferredRuleIds.Count
            + draftHeuristic.SecondaryRuleIds.Count;

        if (!isExcluded && totalAssigned == 0 && savedSettings.OrganizationMode == OrganizationMode.UserDefined)
        {
            warnings.Add(new SummaryWarning("No categories assigned yet. Assign Main/Secondary roles or enable Auto-fill.", false));
        }

        if (IsReceiverModified(selected, savedSettings))
        {
            warnings.Add(new SummaryWarning("Unsaved edits on this inventory — save to recalculate exact placements.", false));
        }

        return new LivePlanSummary
        {
            HasSnapshot = snap is not null,
            HasPlan = hasPlan,
            CurrentOccupiedSlots = currentOccupied,
            CurrentCapacity = currentCapacity,
            PlannedOccupiedSlots = plannedOccupied,
            EffectiveCapacity = effectiveCap,
            IncomingCount = containerPlan?.IncomingCount ?? 0,
            OutgoingCount = containerPlan?.OutgoingCount ?? 0,
            MainStorageGroupCount = draftRole?.PreferredStorageGroups.Count ?? 0,
            SecondaryStorageGroupCount = draftRole?.SecondaryStorageGroups.Count ?? 0,
            MainUiCategoryCount = draftRole?.PreferredUiCategories.Count ?? 0,
            SecondaryUiCategoryCount = draftRole?.SecondaryCategories.Count ?? 0,
            MainHeuristicCount = draftHeuristic.PreferredRuleIds.Count,
            SecondaryHeuristicCount = draftHeuristic.SecondaryRuleIds.Count,
            EstimatedMainMatchingStacks = estMain,
            EstimatedSecondaryMatchingStacks = estSec,
            IsExcluded = isExcluded,
            RoleLabel = draftRole?.RoleName ?? selected.DisplayName,
            MaxCategoryShare = draftRole?.MaxCategoryShare ?? 0.60,
            TopCategories = topCategories,
            Warnings = warnings,
        };
    }

    private static RetainerRoleConfig CreateDefaultRole(ContainerSnapshot snapshot) => new()
    {
        ContainerId = snapshot.ContainerId,
        RoleName = snapshot.DisplayName,
        Tier = snapshot.Type switch
        {
            ContainerType.PlayerInventory => StorageTier.Tier0_PlayerInventory,
            ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => StorageTier.Tier0_5_Saddlebag,
            _ => snapshot.IsPaidRetainer == true ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
        },
    };

    private static bool IsDefaultRole(RetainerRoleConfig role)
        => !role.ExcludedFromPlanning
           && Math.Abs(role.MaxCategoryShare - 0.60) < 0.001
           && role.PreferredStorageGroups.Count == 0
           && role.SecondaryStorageGroups.Count == 0
           && role.PreferredUiCategories.Count == 0
           && role.SecondaryCategories.Count == 0
           && role.PreferredHeuristicCategories.Count == 0
           && role.SecondaryHeuristicCategories.Count == 0
           && role.PreferredDispositions.Count == 0;

    private static RetainerRoleConfig CloneRole(RetainerRoleConfig source) => new()
    {
        ContainerId = source.ContainerId,
        RoleName = source.RoleName,
        Tier = source.Tier,
        Priority = source.Priority,
        ExcludedFromPlanning = source.ExcludedFromPlanning,
        MaxUtilization = source.MaxUtilization,
        MaxCategoryShare = source.MaxCategoryShare,
        MinSecondaryShare = source.MinSecondaryShare,
        PreferredHeuristicCategories = new HashSet<string>(source.PreferredHeuristicCategories, StringComparer.Ordinal),
        SecondaryHeuristicCategories = new HashSet<string>(source.SecondaryHeuristicCategories, StringComparer.Ordinal),
        PreferredDispositions = new HashSet<ItemDisposition>(source.PreferredDispositions),
        PreferredUiCategories = new HashSet<string>(source.PreferredUiCategories, StringComparer.OrdinalIgnoreCase),
        SecondaryCategories = new HashSet<string>(source.SecondaryCategories, StringComparer.OrdinalIgnoreCase),
        PreferredStorageGroups = new HashSet<StorageGroup>(source.PreferredStorageGroups),
        SecondaryStorageGroups = new HashSet<StorageGroup>(source.SecondaryStorageGroups),
    };

    private static HeuristicCategoryPriorities ClonePriorities(HeuristicCategoryPriorities source) => new()
    {
        PreferredRuleIds = new HashSet<string>(source.PreferredRuleIds, StringComparer.Ordinal),
        SecondaryRuleIds = new HashSet<string>(source.SecondaryRuleIds, StringComparer.Ordinal),
    };

    private static int DiffRole(RetainerRoleConfig? saved, RetainerRoleConfig draft)
    {
        var diff = 0;

        if (saved is null)
        {
            if (draft.ExcludedFromPlanning) diff++;
            if (Math.Abs(draft.MaxCategoryShare - 0.60) >= 0.005) diff++;
            diff += draft.PreferredStorageGroups.Count + draft.SecondaryStorageGroups.Count;
            diff += draft.PreferredUiCategories.Count + draft.SecondaryCategories.Count;
            return diff;
        }

        if (!string.Equals(saved.RoleName, draft.RoleName, StringComparison.Ordinal)) diff++;
        if (saved.ExcludedFromPlanning != draft.ExcludedFromPlanning) diff++;
        if (Math.Abs(saved.MaxCategoryShare - draft.MaxCategoryShare) >= 0.005) diff++;

        diff += SymmetricDiffCount(saved.PreferredStorageGroups, draft.PreferredStorageGroups);
        diff += SymmetricDiffCount(saved.SecondaryStorageGroups, draft.SecondaryStorageGroups);
        diff += SymmetricDiffCount(saved.PreferredUiCategories, draft.PreferredUiCategories);
        diff += SymmetricDiffCount(saved.SecondaryCategories, draft.SecondaryCategories);

        return diff;
    }

    private static int DiffPriorities(HeuristicCategoryPriorities? saved, HeuristicCategoryPriorities draft)
    {
        if (saved is null)
        {
            return draft.PreferredRuleIds.Count + draft.SecondaryRuleIds.Count;
        }

        return SymmetricDiffCount(saved.PreferredRuleIds, draft.PreferredRuleIds)
             + SymmetricDiffCount(saved.SecondaryRuleIds, draft.SecondaryRuleIds);
    }

    private static int SymmetricDiffCount<T>(HashSet<T> a, HashSet<T> b)
    {
        var count = 0;
        foreach (var item in a)
        {
            if (!b.Contains(item)) count++;
        }
        foreach (var item in b)
        {
            if (!a.Contains(item)) count++;
        }
        return count;
    }
}
