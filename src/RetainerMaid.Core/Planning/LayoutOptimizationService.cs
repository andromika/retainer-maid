using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Heuristics;
using RetainerMaid.Core.Metadata;
using ItemMetadata = RetainerMaid.Core.Metadata.ItemMetadata;

namespace RetainerMaid.Core.Planning;

public interface ILayoutOptimizationService
{
    ProposedLayout GenerateLayout(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        PlanningSettings settings,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles = null,
        IReadOnlyDictionary<string, StackLayoutOverride>? stackOverrides = null,
        bool sortPlacements = true,
        IReadOnlySet<string>? gearsetLockedSlotKeys = null,
        Action<OrganizationPassSummary>? onPassProgress = null);
}

public sealed class LayoutOptimizationService : ILayoutOptimizationService
{
    private static readonly InventoryHeuristicEngine HeuristicEngine = InventoryHeuristicEngine.CreateDefault();
    public const int TotalOrganizationPasses = 8;

    /// <summary>Maximum number of extra planning rounds used to reach a stable (idempotent) layout.</summary>
    private const int MaxStabilizationRounds = 4;

    /// <summary>
    /// Generates the proposed layout. The result is deterministic and idempotent: the planner is re-run
    /// over the simulated outcome of its own plan until no further cross-container moves are proposed,
    /// and the rounds are composed into a single plan. Running the planner again on an executed plan
    /// therefore proposes no additional moves.
    /// </summary>
    public ProposedLayout GenerateLayout(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        PlanningSettings settings,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles = null,
        IReadOnlyDictionary<string, StackLayoutOverride>? stackOverrides = null,
        bool sortPlacements = true,
        IReadOnlySet<string>? gearsetLockedSlotKeys = null,
        Action<OrganizationPassSummary>? onPassProgress = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(settings);

        var first = GenerateLayoutCore(state, metadataService, dispositions, overrides, settings, nowUtc,
            usageProfiles, stackOverrides, gearsetLockedSlotKeys, onPassProgress);

        // Composite plan, keyed by the ORIGINAL slot key.
        var composite = first.Placements.ToDictionary(KeyOfPlacement, p => p, StringComparer.Ordinal);
        var order = first.Placements.Select(KeyOfPlacement).ToList();

        var roundState = state;
        var roundPlacements = first.Placements;
        var roundDispositions = dispositions;
        var roundStackOverrides = stackOverrides;
        var roundGearset = gearsetLockedSlotKeys;
        // Current slot key (in roundState) -> original slot key, for stacks that still exist as a stack.
        var currentToOriginal = order.ToDictionary(k => k, k => k, StringComparer.Ordinal);

        for (var round = 0; round < MaxStabilizationRounds; round++)
        {
            var sim = SimulateApplied(roundState, roundPlacements, metadataService, first.MetadataById, first.ContainerMeta, sortPlacements, nowUtc);
            var nextCurrentToOriginal = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (oldKey, newKey) in sim.KeyMap)
            {
                if (currentToOriginal.TryGetValue(oldKey, out var orig))
                {
                    nextCurrentToOriginal[newKey] = orig;
                }
            }

            roundDispositions = RemapKeys(roundDispositions, sim.KeyMap, sim.OverflowSourceKeys);
            roundStackOverrides = roundStackOverrides is null
                ? null
                : RemapKeys(roundStackOverrides, sim.KeyMap, rewrite: (o, k) => o with { OriginSlotKey = k });
            roundGearset = roundGearset is null
                ? null
                : roundGearset.Where(sim.KeyMap.ContainsKey).Select(k => sim.KeyMap[k]).ToHashSet(StringComparer.Ordinal);

            var next = GenerateLayoutCore(sim.State, metadataService, roundDispositions, overrides, settings, nowUtc,
                usageProfiles, roundStackOverrides, roundGearset, onPassProgress: null);

            var changed = false;
            foreach (var p in next.Placements)
            {
                var isMove = !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal);
                if (!isMove && p.ConsolidateIntoSlotKey is null)
                {
                    continue;
                }

                if (!nextCurrentToOriginal.TryGetValue(KeyOfPlacement(p), out var origKey)
                    || !composite.TryGetValue(origKey, out var prior))
                {
                    continue;
                }

                string? anchorOrig = null;
                if (p.ConsolidateIntoSlotKey is not null
                    && !nextCurrentToOriginal.TryGetValue(p.ConsolidateIntoSlotKey, out anchorOrig))
                {
                    continue;
                }

                changed = true;
                var backHome = string.Equals(prior.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal);
                composite[origKey] = new PlannedItemPlacement
                {
                    OriginalStack = prior.OriginalStack,
                    SourceContainerId = prior.SourceContainerId,
                    TargetContainerId = p.TargetContainerId,
                    PlannedQuantity = prior.PlannedQuantity,
                    ChangeKind = anchorOrig is not null
                        ? PlannedChangeKind.Consolidated
                        : backHome ? PlannedChangeKind.Unchanged : PlannedChangeKind.Moved,
                    Disposition = p.Disposition,
                    Reason = backHome && anchorOrig is null
                        ? "Already in a suitable place; kept there to avoid an unnecessary move."
                        : RewriteSourceName(p.Reason, roundContainerName(p.SourceContainerId), roundContainerName(prior.SourceContainerId)),
                    IsProtected = p.IsProtected,
                    IsUserPinned = p.IsUserPinned,
                    StageInInventory3Plus = p.StageInInventory3Plus,
                    PreferredTargetLinearSlot = p.PreferredTargetLinearSlot,
                    ConsolidateIntoSlotKey = anchorOrig ?? prior.ConsolidateIntoSlotKey,
                };
            }

            if (!changed)
            {
                break;
            }

            ResolveConsolidationChains(composite);
            roundState = sim.State;
            roundPlacements = next.Placements;
            currentToOriginal = nextCurrentToOriginal;
        }

        string roundContainerName(string containerId)
            => first.ContainerMeta.TryGetValue(containerId, out var cm) ? cm.DisplayName : containerId;

        var final = order.Select(k => composite[k]).ToList();
        return BuildLayout(state, first, final, settings, nowUtc, sortPlacements, onPassProgress);
    }

    private static string KeyOfPlacement(PlannedItemPlacement p) => PlannedSlotLayout.KeyOf(p);

    private static string RewriteSourceName(string reason, string roundSource, string originalSource)
        => string.IsNullOrEmpty(roundSource) || string.Equals(roundSource, originalSource, StringComparison.Ordinal)
            ? reason
            : reason.Replace($"from {roundSource}", $"from {originalSource}", StringComparison.Ordinal);

    /// <summary>Absorbed stacks always follow the final container of the stack they merge into.</summary>
    private static void ResolveConsolidationChains(Dictionary<string, PlannedItemPlacement> composite)
    {
        foreach (var key in composite.Keys.ToList())
        {
            var p = composite[key];
            if (p.ConsolidateIntoSlotKey is null)
            {
                continue;
            }

            var root = p.ConsolidateIntoSlotKey;
            var guard = 0;
            while (composite.TryGetValue(root, out var anchor) && anchor.ConsolidateIntoSlotKey is { } nextRoot
                && !string.Equals(nextRoot, root, StringComparison.Ordinal) && guard++ < 16)
            {
                root = nextRoot;
            }

            if (!composite.TryGetValue(root, out var rootPlacement))
            {
                continue;
            }

            if (!string.Equals(root, p.ConsolidateIntoSlotKey, StringComparison.Ordinal)
                || !string.Equals(rootPlacement.TargetContainerId, p.TargetContainerId, StringComparison.Ordinal))
            {
                composite[key] = new PlannedItemPlacement
                {
                    OriginalStack = p.OriginalStack,
                    SourceContainerId = p.SourceContainerId,
                    TargetContainerId = rootPlacement.TargetContainerId,
                    PlannedQuantity = p.PlannedQuantity,
                    ChangeKind = PlannedChangeKind.Consolidated,
                    Disposition = p.Disposition,
                    Reason = p.Reason,
                    IsProtected = p.IsProtected,
                    IsUserPinned = p.IsUserPinned,
                    StageInInventory3Plus = p.StageInInventory3Plus,
                    PreferredTargetLinearSlot = p.PreferredTargetLinearSlot,
                    ConsolidateIntoSlotKey = root,
                };
            }
        }
    }

    private static IReadOnlyDictionary<string, T> RemapKeys<T>(
        IReadOnlyDictionary<string, T> source,
        IReadOnlyDictionary<string, string> keyMap,
        IReadOnlyDictionary<string, string>? extraNewToOld = null,
        Func<T, string, T>? rewrite = null)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var (oldKey, value) in source)
        {
            if (keyMap.TryGetValue(oldKey, out var newKey))
            {
                result[newKey] = rewrite is null ? value : rewrite(value, newKey);
            }
        }

        if (extraNewToOld is not null)
        {
            foreach (var (newKey, oldKey) in extraNewToOld)
            {
                if (!result.ContainsKey(newKey) && source.TryGetValue(oldKey, out var value))
                {
                    result[newKey] = rewrite is null ? value : rewrite(value, newKey);
                }
            }
        }

        return result;
    }

    private sealed record SimulatedState(
        CharacterInventoryState State,
        Dictionary<string, string> KeyMap,
        Dictionary<string, string> OverflowSourceKeys);

    /// <summary>
    /// Builds the inventory state that results from executing <paramref name="placements"/>: every stack lands
    /// at its planned slot in its target container and absorbed stacks merge into their anchor.
    /// </summary>
    private static SimulatedState SimulateApplied(
        CharacterInventoryState state,
        IReadOnlyList<PlannedItemPlacement> placements,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById,
        Dictionary<string, ContainerMeta> containerMeta,
        bool sortPlacements,
        DateTimeOffset nowUtc)
    {
        var ordered = sortPlacements
            ? SortAndGroupPlacements(placements.ToList(), metadataById, containerMeta)
            : placements.ToList();
        var layout = new ProposedLayout { CharacterContentId = state.CharacterContentId, GeneratedAtUtc = nowUtc, Placements = ordered };
        var slots = PlannedSlotLayout.Compute(layout, state, metadataService);
        var mergedQty = ordered
            .Where(p => p.ConsolidateIntoSlotKey is not null)
            .GroupBy(p => p.ConsolidateIntoSlotKey!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.PlannedQuantity), StringComparer.Ordinal);
        var byTarget = ordered
            .Where(p => p.ConsolidateIntoSlotKey is null)
            .GroupBy(p => p.TargetContainerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var keyMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var overflowSourceKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = new List<ContainerStateEntry>(state.Containers.Count);
        foreach (var entry in state.Containers)
        {
            var c = entry.Snapshot;
            var items = new List<ItemStack>();
            var usedLinear = new HashSet<int>();
            var usedPhysical = new HashSet<(string, int)>();
            var nextLinear = 0;

            (string Sub, int Index) NextFree(string fallbackSub)
            {
                while (true)
                {
                    var linear = nextLinear++;
                    var pos = SlotLinearMapper.FromLinear(c.Type, linear, fallbackSub);
                    if (usedLinear.Add(linear) && usedPhysical.Add(pos))
                    {
                        return pos;
                    }
                }
            }

            ItemStack Place(ItemStack source, string sub, int index, int qty) => new()
            {
                ContainerId = c.ContainerId,
                SubContainerKey = sub,
                SlotIndex = index,
                ItemId = source.ItemId,
                Quantity = qty,
                IsHq = source.IsHq,
                SpiritbondOrCollectability = source.SpiritbondOrCollectability,
                Condition = source.Condition,
                MateriaIds = source.MateriaIds,
                MateriaGrades = source.MateriaGrades,
                StainIds = source.StainIds,
                GlamourId = source.GlamourId,
                CrafterContentId = source.CrafterContentId,
                Flags = source.Flags,
                CapturedAtUtc = source.CapturedAtUtc,
                IdentityKey = source.IdentityKey,
            };

            if (!byTarget.TryGetValue(c.ContainerId, out var incoming))
            {
                incoming = [];
            }

            // Stacks staying in a container without a computed slot keep their physical position.
            var positioned = new List<(PlannedItemPlacement P, string Sub, int Index)>();
            var deferred = new List<PlannedItemPlacement>();
            foreach (var p in incoming)
            {
                var key = KeyOfPlacement(p);
                if (slots.TryGetValue(key, out var linear) && !usedLinear.Contains(linear))
                {
                    var pos = SlotLinearMapper.FromLinear(c.Type, linear, p.OriginalStack.SubContainerKey);
                    if (usedPhysical.Add(pos))
                    {
                        usedLinear.Add(linear);
                        positioned.Add((p, pos.SubContainerKey, pos.SlotIndex));
                        continue;
                    }
                }

                if (string.Equals(p.SourceContainerId, c.ContainerId, StringComparison.Ordinal)
                    && usedPhysical.Add((p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex)))
                {
                    positioned.Add((p, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex));
                    continue;
                }

                deferred.Add(p);
            }

            foreach (var p in deferred)
            {
                var pos = NextFree(p.OriginalStack.SubContainerKey);
                positioned.Add((p, pos.Sub, pos.Index));
            }

            foreach (var (p, sub, index) in positioned)
            {
                var key = KeyOfPlacement(p);
                var total = p.PlannedQuantity + mergedQty.GetValueOrDefault(key);
                var max = Math.Max(1, metadataById.GetValueOrDefault(p.OriginalStack.ItemId)?.StackSize ?? 1);
                items.Add(Place(p.OriginalStack, sub, index, Math.Min(total, max)));
                keyMap[key] = Core.Ownership.OwnershipAssessment.MakeSlotKey(c.ContainerId, sub, index);
                total -= Math.Min(total, max);
                while (total > 0)
                {
                    var overflow = NextFree(sub);
                    items.Add(Place(p.OriginalStack, overflow.Sub, overflow.Index, Math.Min(total, max)));
                    overflowSourceKeys[Core.Ownership.OwnershipAssessment.MakeSlotKey(c.ContainerId, overflow.Sub, overflow.Index)] = key;
                    total -= Math.Min(total, max);
                }
            }

            entries.Add(new ContainerStateEntry
            {
                Freshness = entry.Freshness,
                Snapshot = new ContainerSnapshot
                {
                    ContainerId = c.ContainerId,
                    DisplayName = c.DisplayName,
                    Type = c.Type,
                    Capacity = c.Capacity,
                    IsAvailable = c.IsAvailable,
                    Access = c.Access,
                    Capabilities = c.Capabilities,
                    RetainerId = c.RetainerId,
                    RetainerOrder = c.RetainerOrder,
                    IsPaidRetainer = c.IsPaidRetainer,
                    CapturedAtUtc = c.CapturedAtUtc,
                    IsLiveCapture = c.IsLiveCapture,
                    Items = items,
                },
            });
        }

        return new SimulatedState(new CharacterInventoryState
        {
            CharacterContentId = state.CharacterContentId,
            CharacterName = state.CharacterName,
            HomeWorld = state.HomeWorld,
            DataCenter = state.DataCenter,
            EvaluatedAtUtc = state.EvaluatedAtUtc,
            Containers = entries,
        }, keyMap, overflowSourceKeys);
    }

    private sealed record CoreResult(
        List<PlannedItemPlacement> Placements,
        List<string> Warnings,
        List<OrganizationPassSummary> PassLog,
        IReadOnlyList<string> PruningCandidates,
        int SlotsFreedByConsolidation,
        Dictionary<string, ContainerMeta> ContainerMeta,
        IReadOnlyDictionary<uint, ItemMetadata> MetadataById);

    private CoreResult GenerateLayoutCore(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        PlanningSettings settings,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles,
        IReadOnlyDictionary<string, StackLayoutOverride>? stackOverrides,
        IReadOnlySet<string>? gearsetLockedSlotKeys,
        Action<OrganizationPassSummary>? onPassProgress)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(settings);

        var passLog = new List<OrganizationPassSummary>(TotalOrganizationPasses);
        void BeginPass(int number, string name, string detail)
        {
            var entry = new OrganizationPassSummary(number, TotalOrganizationPasses, name, OrganizationPassStatus.Running, detail);
            onPassProgress?.Invoke(entry);
        }
        void CompletePass(int number, string name, string detail)
        {
            var entry = new OrganizationPassSummary(number, TotalOrganizationPasses, name, OrganizationPassStatus.Completed, detail);
            passLog.Add(entry);
            onPassProgress?.Invoke(entry);
        }

        BeginPass(1, "Protection, Locks & Classification", "Scanning containers, locks, tradeability, and item groups...");
        var warnings = new List<string>();
        var containerMeta = ClassifyContainers(state, settings, warnings);
        var heuristicProfile = BuildHeuristicProfile(state);

        var allSlots = state.Containers
            .SelectMany(c => c.Snapshot.Items.Select(item => new SlotEntry(
                c,
                item,
                Core.Ownership.OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex))))
            .ToList();

        var distinctIds = allSlots.Select(s => s.Item.ItemId).Distinct().ToList();
        var metadataById = metadataService.GetItemMetadataBatch(distinctIds);
        var plannableMeta = allSlots
            .Where(s => containerMeta[s.Entry.Snapshot.ContainerId].Tier != StorageTier.Excluded
                && containerMeta[s.Entry.Snapshot.ContainerId].Type != ContainerType.ArmouryChest
                && metadataById.ContainsKey(s.Item.ItemId))
            .Select(s => metadataById[s.Item.ItemId])
            .ToList();
        var levels = CuratedArrangementRules.HighestLevels(plannableMeta.Count > 0 ? plannableMeta : metadataById.Values);
        var itemCounts = allSlots.GroupBy(s => s.Item.ItemId).ToDictionary(g => g.Key, g => g.Count());
        var curatedTargets = Enum.GetValues<CuratedTarget>().ToDictionary(t => t,
            t => CuratedArrangementRules.ResolveContainers(t, state, settings).ToList());
        var housingByRetainer = allSlots
            .Where(s => s.Entry.Snapshot.Type == ContainerType.Retainer
                && metadataById.TryGetValue(s.Item.ItemId, out var m)
                && StorageGroupResolver.Resolve(s.Item.ItemId, m.Name, m.UiCategoryName, m.IsEquippable,
                    settings.StorageGroups, m.SearchCategoryName, m.ExchangesForDyeableGear) == StorageGroup.Housing)
            .GroupBy(s => s.Entry.Snapshot.ContainerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var playerInventoryIds = state.Containers
            .Where(c => c.Snapshot.Type == ContainerType.PlayerInventory)
            .Select(c => c.Snapshot.ContainerId)
            .ToHashSet(StringComparer.Ordinal);
        var duplicatePlayerMaps = allSlots
            .Where(s => playerInventoryIds.Contains(s.Entry.Snapshot.ContainerId)
                && metadataById.TryGetValue(s.Item.ItemId, out var metadata)
                && (metadata.Name.Contains("Timeworn", StringComparison.OrdinalIgnoreCase)
                    || metadata.Name.Contains("Treasure Map", StringComparison.OrdinalIgnoreCase)))
            .GroupBy(s => metadataById[s.Item.ItemId].Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Quantity: g.Sum(s => s.Item.Quantity)))
            .Where(g => g.Quantity > 1)
            .ToList();
        foreach (var duplicateMap in duplicatePlayerMaps)
        {
            warnings.Add($"Keep one {duplicateMap.Name} in your inventory. Maps stay in place because they are awkward to transfer.");
        }

        var gearsetLockedKeys = gearsetLockedSlotKeys ?? new HashSet<string>(StringComparer.Ordinal);

        var availableRetainerCount = containerMeta.Values.Count(c =>
            c.Type == ContainerType.Retainer && c.Tier != StorageTier.Excluded);

        // Pre-scan which cohesion categories currently span multiple plannable containers so
        // split same-category items (even in Player Inventory or Saddlebags) are never frozen apart in Step 1.
        var cohesionContainersByKey = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in allSlots)
        {
            var cInfo = containerMeta[slot.Entry.Snapshot.ContainerId];
            if (cInfo.Tier == StorageTier.Excluded || cInfo.Type == ContainerType.ArmouryChest)
            {
                continue;
            }
            metadataById.TryGetValue(slot.Item.ItemId, out var meta);
            var grp = meta is null
                ? StorageGroup.Miscellaneous
                : StorageGroupResolver.Resolve(slot.Item.ItemId, meta.Name, meta.UiCategoryName,
                    meta.IsEquippable, settings.StorageGroups, meta.SearchCategoryName, meta.ExchangesForDyeableGear, meta.IsNormalRaidNonDyeableExchange);
            var key = GetCategoryCohesionKey(meta, grp);
            if (key is null) continue;
            if (!cohesionContainersByKey.TryGetValue(key, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                cohesionContainersByKey[key] = set;
            }
            set.Add(cInfo.ContainerId);
        }

        var placements = new Dictionary<string, PlannedItemPlacement>(allSlots.Count, StringComparer.Ordinal);
        var plannedSlotsUsed = containerMeta.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        var plannedImmediateSaleSlots = containerMeta.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        var plannedCategorySlots = containerMeta.Keys.ToDictionary(k => k, _ => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        var plannedGroupSlots = containerMeta.Keys.ToDictionary(k => k, _ => new Dictionary<StorageGroup, int>(), StringComparer.Ordinal);
        var plannedSecondarySlots = containerMeta.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        var plannedUniqueItemIds = containerMeta.Keys.ToDictionary(k => k, _ => new HashSet<uint>(), StringComparer.Ordinal);
        var fixedCohesionSlots = containerMeta.Keys.ToDictionary(k => k, _ => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        var movableSlots = new List<MovableSlot>();

        void RecordPlacedCategory(string containerId, ItemMetadata? metadata, int slotDelta = 1, uint itemId = 0)
        {
            var cat = NormalizeCategory(metadata?.UiCategoryName);
            var catMap = plannedCategorySlots[containerId];
            catMap[cat] = catMap.GetValueOrDefault(cat) + slotDelta;
            if (containerMeta.TryGetValue(containerId, out var cm)
                && cm.Role is not null
                && cm.Role.SecondaryCategories.Contains(cat))
            {
                plannedSecondarySlots[containerId] += slotDelta;
            }

            var group = StorageGroupResolver.Resolve(
                itemId,
                metadata?.Name,
                metadata?.UiCategoryName,
                metadata?.IsEquippable == true,
                settings.StorageGroups,
                metadata?.SearchCategoryName,
                metadata?.ExchangesForDyeableGear == true,
                metadata?.IsNormalRaidNonDyeableExchange == true);
            var groupMap = plannedGroupSlots[containerId];
            groupMap[group] = groupMap.GetValueOrDefault(group) + slotDelta;

            if (metadata?.IsUnique == true && itemId != 0)
            {
                plannedUniqueItemIds[containerId].Add(itemId);
            }
        }

        void RecordFixedCohesion(string containerId, ItemMetadata? metadata, uint itemId)
        {
            var group = StorageGroupResolver.Resolve(
                itemId,
                metadata?.Name,
                metadata?.UiCategoryName,
                metadata?.IsEquippable == true,
                settings.StorageGroups,
                metadata?.SearchCategoryName,
                metadata?.ExchangesForDyeableGear == true,
                metadata?.IsNormalRaidNonDyeableExchange == true);
            var cohesionKey = GetCategoryCohesionKey(metadata, group);
            if (cohesionKey is not null)
            {
                var map = fixedCohesionSlots[containerId];
                map[cohesionKey] = map.GetValueOrDefault(cohesionKey) + 1;
            }
        }

        if (stackOverrides is not null)
        {
            foreach (var ambiguous in stackOverrides.Values.Where(o => o.IsAmbiguous))
            {
                warnings.Add($"Ambiguous desired-layout override for item #{ambiguous.ItemId} ({ambiguous.OriginSlotKey}): {ambiguous.AmbiguityReason ?? "Exact stack identity could not be verified after snapshot refresh."}");
            }
        }

        // Precompute Unique item IDs that are fixed in the player's personal uniqueness scope
        // (Equipped Gear, or Armoury Chest items staying in Armoury Chest). FFXIV forbids staging
        // a second copy of any Unique item through Player Inventory while one is already in that scope.
        var playerScopeFixedUniqueIds = new HashSet<uint>();
        foreach (var c in state.Containers)
        {
            if (c.Snapshot.Type == ContainerType.Equipped)
            {
                foreach (var it in c.Snapshot.Items)
                {
                    if (metadataById.TryGetValue(it.ItemId, out var m) && m.IsUnique)
                    {
                        playerScopeFixedUniqueIds.Add(it.ItemId);
                    }
                }
            }
            else if (c.Snapshot.Type == ContainerType.ArmouryChest)
            {
                foreach (var it in c.Snapshot.Items)
                {
                    if (!metadataById.TryGetValue(it.ItemId, out var m) || !m.IsUnique)
                    {
                        continue;
                    }

                    var sk = $"{c.Snapshot.ContainerId}|{it.SubContainerKey}|{it.SlotIndex}";
                    dispositions.TryGetValue(sk, out var dec);
                    overrides.TryGetValue(it.ItemId, out var uo);
                    StackLayoutOverride? so = null;
                    if (stackOverrides is not null && stackOverrides.TryGetValue(sk, out var candSo) && !candSo.IsAmbiguous)
                    {
                        so = candSo;
                    }
                    var pinnedId = !string.IsNullOrWhiteSpace(so?.TargetContainerId) ? so.TargetContainerId : uo?.PinnedContainerId;
                    var hasPin = !string.IsNullOrWhiteSpace(pinnedId)
                        && containerMeta.TryGetValue(pinnedId, out var pm)
                        && pm.Tier != StorageTier.Excluded;
                    var isGearset = IsGearsetAssigned(sk, gearsetLockedKeys, dec);
                    var isRelicItem = StorageGroupResolver.IsRelicItem(it, m);
                    var isDispAcc = !isGearset && DispositionService.IsDisposableArmouryAccessory(it, m);

                    if (isGearset || (!hasPin && !isRelicItem && !isDispAcc))
                    {
                        playerScopeFixedUniqueIds.Add(it.ItemId);
                    }
                }
            }
        }

        // Step 1: Keep excluded containers, user-protected stacks, NPC-sale items and static dispositions in place.
        foreach (var slot in allSlots)
        {
            var cInfo = containerMeta[slot.Entry.Snapshot.ContainerId];
            dispositions.TryGetValue(slot.SlotKey, out var decision);
            overrides.TryGetValue(slot.Item.ItemId, out var userOverride);
            StackLayoutOverride? stackOverride = null;
            if (stackOverrides is not null && stackOverrides.TryGetValue(slot.SlotKey, out var candidateStackOv) && !candidateStackOv.IsAmbiguous)
            {
                stackOverride = candidateStackOv;
            }
            metadataById.TryGetValue(slot.Item.ItemId, out var itemMeta);
            var ownedGlam = itemCounts.GetValueOrDefault(slot.Item.ItemId) > 1
                || decision?.Classification.HasTag(ClassificationTags.AlreadyOwned) == true
                || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
            var expiredInvitation = itemMeta is not null && CuratedArrangementRules.IsInvitationExpired(
                slot.Item, itemMeta, nowUtc, settings.Curated.IsExpired(state.CharacterContentId, slot.SlotKey));
            var curatedId = itemMeta is null ? null : CuratedArrangementRules.Match(
                itemMeta, settings.Curated, levels.Food, levels.Medicine, ownedGlam, expiredInvitation);
            List<string>? curated = null;
            if (curatedId is not null && itemMeta is not null)
            {
                curated = [];
                foreach (var target in CuratedArrangementRules.Targets(curatedId, settings.Curated))
                {
                    if (CuratedArrangementRules.IsReview(target))
                    {
                        if (CuratedArrangementRules.CanSuggest(target, slot.Item, itemMeta, state, settings, decision: decision)) break;
                        continue;
                    }
                    curated.AddRange(curatedTargets[target]);
                }
                if (curated.Count == 0)
                {
                    curated = null;
                }
            }

            var dispAction = decision?.Action ?? ItemDisposition.Unknown;
            var heuristicResult = itemMeta is null
                ? null
                : HeuristicEngine.Evaluate(itemMeta, slot.Item, null, heuristicProfile);
            var heuristicCategoryId = heuristicResult?.MatchedRuleId ?? string.Empty;
            var heuristicCategoryName = heuristicResult?.SubCategory ?? string.Empty;
            var hasDifferentHeuristicReceiver = !string.IsNullOrWhiteSpace(heuristicCategoryId)
                && InventoryHeuristicEngine.CanAssignToReceiver(heuristicCategoryId)
                && containerMeta.Values.Any(target =>
                    target.Tier != StorageTier.Excluded
                    && !string.Equals(target.ContainerId, cInfo.ContainerId, StringComparison.Ordinal)
                    && (target.Role?.PreferredHeuristicCategories.Contains(heuristicCategoryId) == true
                        || target.Role?.SecondaryHeuristicCategories.Contains(heuristicCategoryId) == true));
            // User protection and gearset membership lock movement.
            var isProtected = stackOverride?.IsProtectedOverride == true;
            var isGearsetAssigned = IsGearsetAssigned(slot.SlotKey, gearsetLockedKeys, decision);
            var isGearsetLocked = gearsetLockedKeys.Contains(slot.SlotKey)
                || (cInfo.Type == ContainerType.ArmouryChest && isGearsetAssigned);

            if (cInfo.Tier == StorageTier.Excluded || isProtected || isGearsetLocked)
            {
                placements[slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = slot.Item,
                    SourceContainerId = cInfo.ContainerId,
                    TargetContainerId = cInfo.ContainerId,
                    PlannedQuantity = slot.Item.Quantity,
                    ChangeKind = isProtected && !isGearsetLocked ? PlannedChangeKind.Protected : PlannedChangeKind.Unchanged,
                    Disposition = dispAction,
                    Reason = isGearsetLocked
                        ? "Assigned to a gearset."
                        : isProtected ? "User-protected item kept in its current location." : "Container is excluded/unavailable.",
                    IsProtected = isProtected && !isGearsetLocked,
                };
                plannedSlotsUsed[cInfo.ContainerId]++;
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                RecordFixedCohesion(cInfo.ContainerId, itemMeta, slot.Item.ItemId);
                continue;
            }

            var requestedPinId = !string.IsNullOrWhiteSpace(stackOverride?.TargetContainerId)
                ? stackOverride.TargetContainerId
                : userOverride?.PinnedContainerId;
            var isExplicitStackPin = !string.IsNullOrWhiteSpace(stackOverride?.TargetContainerId);

            var hasValidPin = !string.IsNullOrWhiteSpace(requestedPinId)
                && containerMeta.TryGetValue(requestedPinId, out var pinnedMeta)
                && pinnedMeta.Tier != StorageTier.Excluded;

            // Armoury Chest items stay where they are unless the user pins them elsewhere,
            // EXCEPT non-gearset Relics (which group with other Relics) and non-gearset disposable accessories
            // (which move out to Main Inventory Inventory 3+ for GC / desynth / NPC sale).
            var isRelic = StorageGroupResolver.IsRelicItem(slot.Item, itemMeta);
            var isDisposableArmouryAccessory = cInfo.Type == ContainerType.ArmouryChest
                && !isGearsetAssigned
                && DispositionService.IsDisposableArmouryAccessory(slot.Item, itemMeta);
            if (cInfo.Type == ContainerType.ArmouryChest && !hasValidPin && !isRelic && !isDisposableArmouryAccessory)
            {
                var isNpcSale = dispAction == ItemDisposition.PrepareForNpcSale;
                placements[slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = slot.Item,
                    SourceContainerId = cInfo.ContainerId,
                    TargetContainerId = cInfo.ContainerId,
                    PlannedQuantity = slot.Item.Quantity,
                    ChangeKind = isNpcSale ? PlannedChangeKind.PlannedNpcSale : PlannedChangeKind.Unchanged,
                    Disposition = dispAction,
                    Reason = isNpcSale
                        ? (decision?.Reason ?? "Queued for NPC sale review.")
                        : "Kept in the Armoury Chest.",
                    IsProtected = false,
                };
                plannedSlotsUsed[cInfo.ContainerId]++;
                if (isNpcSale)
                {
                    plannedImmediateSaleSlots[cInfo.ContainerId]++;
                }
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                continue;
            }

            // Unique items stored in a retainer/saddlebag cannot be staged through Player Inventory
            // if the player already holds a fixed copy in Equipped Gear or Armoury Chest.
            if (itemMeta?.IsUnique == true
                && cInfo.Type is not (ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped)
                && !hasValidPin
                && playerScopeFixedUniqueIds.Contains(slot.Item.ItemId))
            {
                placements[slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = slot.Item,
                    SourceContainerId = cInfo.ContainerId,
                    TargetContainerId = cInfo.ContainerId,
                    PlannedQuantity = slot.Item.Quantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                    Disposition = dispAction,
                    Reason = "Kept in place: another copy of this Unique item is already in Equipped Gear or Armoury Chest.",
                    IsProtected = false,
                };
                plannedSlotsUsed[cInfo.ContainerId]++;
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                RecordFixedCohesion(cInfo.ContainerId, itemMeta, slot.Item.ItemId);
                continue;
            }

            // Treasure maps are awkward to transfer and naturally limited by map type.
            // Keep them where they are unless the user pins this exact item to a receiver.
            if (string.Equals(heuristicCategoryId, "treasure_maps", StringComparison.Ordinal)
                && !hasValidPin)
            {
                placements[slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = slot.Item,
                    SourceContainerId = cInfo.ContainerId,
                    TargetContainerId = cInfo.ContainerId,
                    PlannedQuantity = slot.Item.Quantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                    Disposition = dispAction,
                    Reason = "Treasure maps stay where they are to avoid awkward transfers.",
                    IsProtected = false,
                };
                plannedSlotsUsed[cInfo.ContainerId]++;
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                continue;
            }

            var isMarketPriorityCurrency = StorageGroupResolver.IsMarketPriorityCurrencyItem(itemMeta);
            var hasMarketRetainer = containerMeta.Values.Any(c =>
                c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && IsMarketStagingRetainer(c, settings));

            if (dispAction == ItemDisposition.PrepareForNpcSale && !hasValidPin && curated is null && !(isMarketPriorityCurrency && hasMarketRetainer))
            {
                placements[slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = slot.Item,
                    SourceContainerId = cInfo.ContainerId,
                    TargetContainerId = cInfo.ContainerId,
                    PlannedQuantity = slot.Item.Quantity,
                    ChangeKind = PlannedChangeKind.PlannedNpcSale,
                    Disposition = dispAction,
                    Reason = decision?.Reason ?? "Queued for NPC sale review.",
                    IsProtected = false,
                };
                plannedSlotsUsed[cInfo.ContainerId]++;
                plannedImmediateSaleSlots[cInfo.ContainerId]++;
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                continue;
            }

            var isStaticDisposition = dispAction is ItemDisposition.Unknown
                or ItemDisposition.ReviewOwnership
                or ItemDisposition.ReviewManually
                or ItemDisposition.AdvisoryOnly
                or ItemDisposition.Keep;

            var storageGroup = itemMeta is null
                ? StorageGroup.Miscellaneous
                : StorageGroupResolver.Resolve(slot.Item.ItemId, itemMeta.Name,
                    itemMeta.UiCategoryName, itemMeta.IsEquippable, settings.StorageGroups, itemMeta.SearchCategoryName,
                    itemMeta.ExchangesForDyeableGear, itemMeta.IsNormalRaidNonDyeableExchange);
            var isHousing = storageGroup == StorageGroup.Housing;
            var isProhibitedFromMarket = IsProhibitedFromMarketStaging(slot.Item, itemMeta, storageGroup);
            var inDisallowedMarketRetainer = isProhibitedFromMarket
                && IsMarketStagingRetainer(cInfo, settings)
                && containerMeta.Values.Any(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && !IsMarketStagingRetainer(c, settings));
            var inDisallowedSaddlebag = availableRetainerCount > 0
                && IsProhibitedFromSaddlebag(cInfo, itemMeta, storageGroup);
            var isMagickedPrism = StorageGroupResolver.IsMagickedPrism(itemMeta);
            var cohesionKey = GetCategoryCohesionKey(itemMeta, storageGroup);
            var isSplitAcrossContainers = cohesionKey is not null
                && cohesionContainersByKey.TryGetValue(cohesionKey, out var splitContainers)
                && splitContainers.Count > 1;
            var canCoalesceRetainerCategory = cohesionKey is not null
                && ((storageGroup is StorageGroup.Materia or StorageGroup.FieldOperations or StorageGroup.BattleTotems && availableRetainerCount > 0)
                    || isRelic
                    || StorageGroupResolver.IsCrackedCluster(itemMeta)
                    || (cInfo.Type == ContainerType.Retainer && (StorageGroupResolver.IsBlueNonGlamGear(itemMeta) || StorageGroupResolver.IsUntradableGlam(itemMeta)))
                    || isMarketPriorityCurrency
                    || isMagickedPrism
                    || StorageGroupResolver.IsChocoboFood(itemMeta)
                    || (dispAction is ItemDisposition.Keep or ItemDisposition.Unknown
                        && (isSplitAcrossContainers || (availableRetainerCount > 1 && cInfo.Type == ContainerType.Retainer))));
            if (isStaticDisposition && !hasValidPin && !isHousing && !canCoalesceRetainerCategory && curated is null
                && !(isMarketPriorityCurrency && hasMarketRetainer)
                && !inDisallowedMarketRetainer
                && !inDisallowedSaddlebag
                && !(hasDifferentHeuristicReceiver && heuristicResult?.HardLocked != true))
            {
                placements[slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = slot.Item,
                    SourceContainerId = cInfo.ContainerId,
                    TargetContainerId = cInfo.ContainerId,
                    PlannedQuantity = slot.Item.Quantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                    Disposition = dispAction,
                    Reason = decision?.Reason ?? "Preserved in current container.",
                    IsProtected = false,
                };
                plannedSlotsUsed[cInfo.ContainerId]++;
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                RecordFixedCohesion(cInfo.ContainerId, itemMeta, slot.Item.ItemId);
                continue;
            }

            ItemUsageProfile? usageProfile = null;
            usageProfiles?.TryGetValue(slot.Item.ItemId, out usageProfile);

            movableSlots.Add(new MovableSlot(
                slot,
                cInfo,
                itemMeta,
                decision,
                hasValidPin ? requestedPinId : null,
                isExplicitStackPin && hasValidPin,
                hasValidPin ? stackOverride?.PreferredTargetLinearSlot : null,
                usageProfile,
                heuristicCategoryId,
                heuristicCategoryName,
                curated,
                storageGroup,
                cohesionKey));
        }

        CompletePass(1, "Protection, Locks & Classification", $"{placements.Count} fixed/protected stack(s); {movableSlots.Count} movable stack(s).");

        // Pass 2: Plan whole-category home retainers so same-category items stay together in one retainer
        // whenever capacity allows. Pinned items and curated rules reserve space first and keep priority.
        BeginPass(2, "Retainer Home & Affinity Planning", "Assigning cohesive homes for categories, furniture clusters, totems, field ops, and market staging...");
        var categoryHomeRetainers = PlanRetainerCategoryHomes(
            movableSlots,
            containerMeta,
            settings,
            plannedSlotsUsed,
            plannedCategorySlots,
            plannedGroupSlots,
            plannedSecondarySlots,
            fixedCohesionSlots);
        CompletePass(2, "Retainer Home & Affinity Planning", $"Planned home retainers for {categoryHomeRetainers.Count} item group(s).");

        var slotsFreedByConsolidation = 0;
        var remainingMovable = new List<MovableSlot>();

        // Pass 3: Stack Consolidation Analysis (respecting per-stack destination overrides so distinct pinned stacks stay independent)
        BeginPass(3, "Stack Consolidation", "Merging duplicate stackable items into their home containers...");
        var identityGroups = movableSlots
            .GroupBy(m =>
            {
                var baseKey = string.IsNullOrEmpty(m.Slot.Item.IdentityKey)
                    ? $"item:{m.Slot.Item.ItemId}:{(m.Slot.Item.IsHq ? 1 : 0)}"
                    : m.Slot.Item.IdentityKey;
                return m.IsExplicitStackPin
                    ? $"{baseKey}||pin:{m.PinnedContainerId}||{m.PreferredTargetLinearSlot?.ToString() ?? "auto"}"
                    : baseKey;
            }, StringComparer.Ordinal)
            .ToList();

        foreach (var group in identityGroups)
        {
            var members = group.ToList();
            var maxStack = members[0].Metadata?.StackSize ?? 1;
            var isPlainStackable = maxStack > 1
                && members[0].Slot.Item.IdentityKey.StartsWith("stack:", StringComparison.Ordinal);

            if (!isPlainStackable || members.Count <= 1)
            {
                remainingMovable.AddRange(members);
                continue;
            }

            var totalQty = members.Sum(m => m.Slot.Item.Quantity);
            var neededSlots = (totalQty + maxStack - 1) / maxStack;
            if (neededSlots >= members.Count)
            {
                remainingMovable.AddRange(members);
                continue;
            }

            // Pick target container for consolidation using inertia (prefer container holding largest qty)
            var primary = members[0];
            var candidateIds = BuildCandidateContainerIds(primary, containerMeta, settings, plannedCategorySlots, plannedGroupSlots, housingByRetainer, categoryHomeRetainers);
            var targetId = ChooseConsolidationTarget(members, candidateIds, containerMeta, plannedSlotsUsed, neededSlots);

            if (targetId is null)
            {
                remainingMovable.AddRange(members);
                continue;
            }

            var anchorSlotKey = members
                .Where(m => string.Equals(m.Container.ContainerId, targetId, StringComparison.Ordinal))
                .OrderByDescending(m => m.Slot.Item.Quantity)
                .ThenBy(m => m.Slot.SlotKey, StringComparer.Ordinal)
                .Select(m => m.Slot.SlotKey)
                .FirstOrDefault() ?? members[0].Slot.SlotKey;

            plannedSlotsUsed[targetId] += neededSlots;
                            RecordPlacedCategory(targetId, primary.Metadata, neededSlots, primary.Slot.Item.ItemId);
            slotsFreedByConsolidation += members.Count - neededSlots;

            foreach (var member in members)
            {
                var sameContainer = string.Equals(member.Container.ContainerId, targetId, StringComparison.Ordinal);
                var isAnchor = string.Equals(member.Slot.SlotKey, anchorSlotKey, StringComparison.Ordinal);

                var changeKind = (sameContainer && isAnchor)
                    ? PlannedChangeKind.Unchanged
                    : PlannedChangeKind.Consolidated;

                placements[member.Slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = member.Slot.Item,
                    SourceContainerId = member.Container.ContainerId,
                    TargetContainerId = targetId,
                    PlannedQuantity = member.Slot.Item.Quantity,
                    ChangeKind = changeKind,
                    Disposition = member.Decision?.Action ?? ItemDisposition.Consolidate,
                    Reason = isAnchor && sameContainer
                        ? $"Consolidation anchor in {containerMeta[targetId].DisplayName}."
                        : $"Consolidate stack into {containerMeta[targetId].DisplayName} ({members.Count} -> {neededSlots} slot(s)).",
                    IsProtected = false,
                    IsUserPinned = !string.IsNullOrWhiteSpace(member.PinnedContainerId),
                    PreferredTargetLinearSlot = member.PreferredTargetLinearSlot,
                    ConsolidateIntoSlotKey = isAnchor ? null : anchorSlotKey,
                };
            }
        }

        CompletePass(3, "Stack Consolidation", slotsFreedByConsolidation > 0
            ? $"Freed {slotsFreedByConsolidation} slot(s) via stack consolidation."
            : "No duplicate stacks needed merging.");

        // Pass 4: Inertia Pass — keep items already in an acceptable target container (unless violating diversity cap or category cohesion).
        BeginPass(4, "Inertia & Cohesive Retention", "Keeping items already in optimal homes...");
        var needsRelocation = new List<MovableSlot>();
        foreach (var item in remainingMovable)
        {
            var candidates = BuildCandidateContainerIds(item, containerMeta, settings, plannedCategorySlots, plannedGroupSlots, housingByRetainer, categoryHomeRetainers);
            var isPinned = !string.IsNullOrWhiteSpace(item.PinnedContainerId);
            var uiCat = NormalizeCategory(item.Metadata?.UiCategoryName);
            var storageGroup = item.StorageGroup;
            var inertiaOk = candidates.Count > 0 && IsInertiaSatisfied(item, candidates, containerMeta, uiCat, storageGroup, categoryHomeRetainers);
            if (storageGroup == StorageGroup.Housing && candidates.Count > 0
                && !string.Equals(candidates[0], item.Container.ContainerId, StringComparison.Ordinal))
                inertiaOk = false;
            if (inertiaOk && !isPinned)
            {
                var usedForRegular = item.Container.Type == ContainerType.PlayerInventory
                    ? plannedSlotsUsed[item.Container.ContainerId] - plannedImmediateSaleSlots[item.Container.ContainerId]
                    : plannedSlotsUsed[item.Container.ContainerId];
                if (usedForRegular >= item.Container.EffectiveCapacity)
                {
                    inertiaOk = false;
                }
            }
            if (inertiaOk && !isPinned && item.CuratedTargets is null && storageGroup is not (StorageGroup.Materia or StorageGroup.FieldOperations or StorageGroup.BattleTotems) && !StorageGroupResolver.IsMarketPriorityCurrencyItem(item.Metadata))
            {
                inertiaOk = CanAcceptWithDiversity(
                    item.Container,
                    uiCat,
                    plannedSlotsUsed[item.Container.ContainerId],
                    pendingInTarget: 0,
                    plannedCategorySlots[item.Container.ContainerId],
                    plannedSecondarySlots[item.Container.ContainerId]);
            }

            if (inertiaOk)
            {
                plannedSlotsUsed[item.Container.ContainerId]++;
                RecordPlacedCategory(item.Container.ContainerId, item.Metadata, 1, item.Slot.Item.ItemId);
                placements[item.Slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = item.Slot.Item,
                    SourceContainerId = item.Container.ContainerId,
                    TargetContainerId = item.Container.ContainerId,
                    PlannedQuantity = item.Slot.Item.Quantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                    Disposition = item.Decision?.Action ?? ItemDisposition.Keep,
                    Reason = isPinned
                        ? $"User-pinned to current container ({item.Container.DisplayName})."
                        : item.Container.Role?.PreferredHeuristicCategories.Contains(item.HeuristicCategoryId) == true
                            ? $"Already in {item.Container.DisplayName}, a priority receiver for {item.HeuristicCategoryName}."
                            : "Already in a suitable place; kept there to avoid an unnecessary move.",
                    IsProtected = false,
                    IsUserPinned = isPinned,
                    PreferredTargetLinearSlot = item.PreferredTargetLinearSlot,
                };
            }
            else
            {
                needsRelocation.Add(item);
            }
        }

        var retainedCount = remainingMovable.Count - needsRelocation.Count;
        CompletePass(4, "Inertia & Cohesive Retention", $"Kept {retainedCount} stack(s) in place; {needsRelocation.Count} queued for relocation.");

        // Pass 5: Deterministic relocation ordering so layout results are reproducible across runs.
        // Pinned items, market-priority currency (Allagan gil pieces & Duck Bones), normal/curated items,
        // Materia, and Field Ops are placed first; bottom-of-the-barrel low-importance items are placed last.
        BeginPass(5, "Cohesive Relocation & Space Optimization", $"Placing {needsRelocation.Count} stack(s) across available containers...");
        needsRelocation = needsRelocation
            .OrderByDescending(m => !string.IsNullOrWhiteSpace(m.PinnedContainerId))
            .ThenByDescending(m => StorageGroupResolver.IsMarketPriorityCurrencyItem(m.Metadata))
            .ThenBy(m => m.StorageGroup is not (StorageGroup.Materia or StorageGroup.FieldOperations or StorageGroup.BattleTotems)
                && SpaceAllocationImportance.Evaluate(m.Metadata, settings.CurrentItemLevel, settings.StorageGroups).IsLowImportance)
            .ThenByDescending(m => m.CuratedTargets is not null)
            .ThenByDescending(m => m.StorageGroup == StorageGroup.BattleTotems)
            .ThenByDescending(m => m.StorageGroup == StorageGroup.Materia)
            .ThenByDescending(m => m.StorageGroup == StorageGroup.FieldOperations)
            .ThenBy(m => SpaceAllocationImportance.Evaluate(m.Metadata, settings.CurrentItemLevel, settings.StorageGroups),
                SpaceAllocationImportance.AllocationPriorityComparer)
            .ThenBy(m => m.Slot.Item.ContainerId, StringComparer.Ordinal)
            .ThenBy(m => m.Slot.Item.SubContainerKey, StringComparer.Ordinal)
            .ThenBy(m => m.Slot.Item.SlotIndex)
            .ToList();

        // Track pending outgoing counts so we never over-commit a container whose own item might fail to relocate.
        var pendingOutgoingByContainer = needsRelocation
            .GroupBy(m => m.Container.ContainerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        // Step 4: Relocate remaining items where capacity & diversity constraints allow (pins override diversity caps).
        foreach (var item in needsRelocation)
        {
            var sourceId = item.Container.ContainerId;
            pendingOutgoingByContainer[sourceId]--;

            var candidates = BuildCandidateContainerIds(item, containerMeta, settings, plannedCategorySlots, plannedGroupSlots, housingByRetainer, categoryHomeRetainers);
            var isPinned = !string.IsNullOrWhiteSpace(item.PinnedContainerId);
            var uiCat = NormalizeCategory(item.Metadata?.UiCategoryName);
            string? chosenTarget = null;
            var usedSoftCapFallback = false;

            // Pass 4a: Strict capacity + diversity cap & secondary reservation (bypassed for explicit user pins)
            foreach (var candidateId in candidates)
            {
                var targetMeta = containerMeta[candidateId];
                var isSame = string.Equals(candidateId, sourceId, StringComparison.Ordinal);
                var pendingInTarget = pendingOutgoingByContainer.GetValueOrDefault(candidateId);
                var projectedInTarget = plannedSlotsUsed[candidateId] + pendingInTarget;
                var projectedRegularInTarget = targetMeta.Type == ContainerType.PlayerInventory
                    ? (plannedSlotsUsed[candidateId] - plannedImmediateSaleSlots[candidateId]) + pendingInTarget
                    : projectedInTarget;
                var capLimit = isPinned ? targetMeta.Capacity : targetMeta.EffectiveCapacity;

                var isDirectPinTarget = isPinned && string.Equals(candidateId, item.PinnedContainerId, StringComparison.Ordinal);
                var targetUsedCheck = isDirectPinTarget ? plannedSlotsUsed[candidateId] : projectedInTarget;
                var targetRegularCheck = isDirectPinTarget
                    ? (targetMeta.Type == ContainerType.PlayerInventory
                        ? plannedSlotsUsed[candidateId] - plannedImmediateSaleSlots[candidateId]
                        : plannedSlotsUsed[candidateId])
                    : projectedRegularInTarget;

                if (targetMeta.Type == ContainerType.PlayerInventory && !isPinned && projectedRegularInTarget >= targetMeta.EffectiveCapacity)
                {
                    continue;
                }

                if (!isSame && (targetRegularCheck >= capLimit || targetUsedCheck >= targetMeta.Capacity))
                {
                    continue;
                }

                if (!isSame && item.Metadata?.IsUnique == true && plannedUniqueItemIds[candidateId].Contains(item.Slot.Item.ItemId))
                {
                    continue;
                }

                if (!isPinned && item.CuratedTargets is null && item.StorageGroup is not (StorageGroup.Materia or StorageGroup.FieldOperations or StorageGroup.BattleTotems) && !StorageGroupResolver.IsMarketPriorityCurrencyItem(item.Metadata) && !CanAcceptWithDiversity(
                        targetMeta,
                        uiCat,
                        plannedSlotsUsed[candidateId],
                        pendingInTarget,
                        plannedCategorySlots[candidateId],
                        plannedSecondarySlots[candidateId]))
                {
                    continue;
                }

                chosenTarget = candidateId;
                break;
            }

            // Pass 4b: Soft-cap fallback if diversity cap or secondary reservation made placement impossible
            if (chosenTarget is null)
            {
                foreach (var candidateId in candidates)
                {
                    if (string.Equals(candidateId, sourceId, StringComparison.Ordinal))
                    {
                        chosenTarget = sourceId;
                        usedSoftCapFallback = true;
                        break;
                    }

                    if (item.Metadata?.IsUnique == true && plannedUniqueItemIds[candidateId].Contains(item.Slot.Item.ItemId))
                    {
                        continue;
                    }

                    var targetMeta = containerMeta[candidateId];
                    var pendingInTarget = pendingOutgoingByContainer.GetValueOrDefault(candidateId);
                    var projectedInTarget = plannedSlotsUsed[candidateId] + pendingInTarget;
                    var projectedRegularInTarget = targetMeta.Type == ContainerType.PlayerInventory
                        ? (plannedSlotsUsed[candidateId] - plannedImmediateSaleSlots[candidateId]) + pendingInTarget
                        : projectedInTarget;

                    if (projectedRegularInTarget < targetMeta.EffectiveCapacity && projectedInTarget < targetMeta.Capacity)
                    {
                        chosenTarget = candidateId;
                        usedSoftCapFallback = true;
                        break;
                    }
                }
            }

            if (chosenTarget is null)
            {
                chosenTarget = sourceId;
                warnings.Add($"No capacity available in target tier for item #{item.Slot.Item.ItemId}; kept in {item.Container.DisplayName}.");
            }
            else if (usedSoftCapFallback && !isPinned && containerMeta[chosenTarget].Role is { } fallbackRole)
            {
                warnings.Add($"Category '{uiCat}' exceeded diversity cap ({fallbackRole.MaxCategoryShare:P0}) or secondary reservation in {containerMeta[chosenTarget].DisplayName} (soft-cap fallback).");
            }

            plannedSlotsUsed[chosenTarget]++;
            RecordPlacedCategory(chosenTarget, item.Metadata, 1, item.Slot.Item.ItemId);
            var moved = !string.Equals(chosenTarget, sourceId, StringComparison.Ordinal);
            var chosenRole = containerMeta[chosenTarget].Role;
            var receiverPriority = chosenRole?.PreferredHeuristicCategories.Contains(item.HeuristicCategoryId) == true
                ? "priority"
                : chosenRole?.SecondaryHeuristicCategories.Contains(item.HeuristicCategoryId) == true
                    ? "secondary"
                    : null;

            placements[item.Slot.SlotKey] = new PlannedItemPlacement
            {
                OriginalStack = item.Slot.Item,
                SourceContainerId = sourceId,
                TargetContainerId = chosenTarget,
                PlannedQuantity = item.Slot.Item.Quantity,
                ChangeKind = moved ? PlannedChangeKind.Moved : PlannedChangeKind.Unchanged,
                Disposition = item.Decision?.Action ?? ItemDisposition.Keep,
                Reason = moved
                    ? (isPinned
                        ? $"User-selected destination: {containerMeta[chosenTarget].DisplayName}."
                        : receiverPriority is not null
                            ? $"Moved to {containerMeta[chosenTarget].DisplayName}, marked {receiverPriority} for {item.HeuristicCategoryName}."
                            : $"Moved from {item.Container.DisplayName} to a suitable place.")
                    : $"Retained in {item.Container.DisplayName} ({(usedSoftCapFallback ? "soft-cap fallback" : "no target capacity")}).",
                IsProtected = false,
                IsUserPinned = isPinned,
                PreferredTargetLinearSlot = item.PreferredTargetLinearSlot,
            };
        }

        var movedInPass5 = needsRelocation.Count(m =>
            placements.TryGetValue(m.Slot.SlotKey, out var pl) && pl.ChangeKind == PlannedChangeKind.Moved);
        CompletePass(5, "Cohesive Relocation & Space Optimization", $"Relocated {movedInPass5} stack(s) into cohesive target containers.");

        // Pass 6: Crafting Material Space Pressure & Pruning Analysis
        BeginPass(6, "Crafting Material Space Check", "Evaluating crafting material load against retainer capacity...");
        var craftingPruningCandidates = EvaluateCraftingMaterialSpacePressure(
            allSlots,
            placements,
            metadataById,
            containerMeta,
            settings,
            warnings);
        CompletePass(6, "Crafting Material Space Check", craftingPruningCandidates.Count > 0
            ? $"Tight crafting-material space: flagged {craftingPruningCandidates.Count} low-value material(s) to consider pruning."
            : "Crafting material space is healthy across retainers.");

        // Pass 7: Final Refinement & Curated Enforcement
        BeginPass(7, "Final Refinement & Curated Enforcement", "Enforcing curated rules, consolidating Eureka/Occult, and staging GC/NPC/Armoire items...");
        var refinementMoves = RunFinalRefinementPass(
            state,
            allSlots,
            placements,
            metadataById,
            dispositions,
            overrides,
            stackOverrides,
            containerMeta,
            settings,
            levels,
            itemCounts,
            curatedTargets,
            gearsetLockedKeys,
            plannedSlotsUsed,
            plannedImmediateSaleSlots,
            plannedUniqueItemIds,
            nowUtc);
        CompletePass(7, "Final Refinement & Curated Enforcement", refinementMoves > 0
            ? $"Refined {refinementMoves} placement(s) for curated priority, Eureka/Occult consolidation, and Inventory 3+ staging."
            : "All refined constraints already satisfied.");

        var rawPlacements = allSlots.Select(s => placements[s.SlotKey]).ToList();
        // Exact space check: never hand an over-capacity layout to execution.
        var spaceChecked = PlanSpaceGuard.EnforceLayoutCapacity(
            new ProposedLayout
            {
                CharacterContentId = state.CharacterContentId,
                GeneratedAtUtc = nowUtc,
                Placements = rawPlacements,
                Warnings = warnings,
            },
            state,
            warnings);
        return new CoreResult(
            spaceChecked.Placements.ToList(),
            warnings,
            passLog,
            craftingPruningCandidates,
            slotsFreedByConsolidation,
            containerMeta,
            metadataById);
    }

    private static ProposedLayout BuildLayout(
        CharacterInventoryState state,
        CoreResult core,
        List<PlannedItemPlacement> rawPlacements,
        PlanningSettings settings,
        DateTimeOffset nowUtc,
        bool sortPlacements,
        Action<OrganizationPassSummary>? onPassProgress)
    {
        var warnings = core.Warnings;
        var passLog = core.PassLog;
        var containerMeta = core.ContainerMeta;
        var metadataById = core.MetadataById;
        var craftingPruningCandidates = core.PruningCandidates;
        var slotsFreedByConsolidation = core.SlotsFreedByConsolidation;

        // Pass 8: A new proposal sorts and groups placements once. Later recomputes keep
        // the current order so manual moves, undo/redo and refreshes never re-sort.
        onPassProgress?.Invoke(new OrganizationPassSummary(8, TotalOrganizationPasses, "In-Container Grouping & Sort", OrganizationPassStatus.Running,
            sortPlacements ? "Grouping and sorting slots inside each container..." : "Finalizing container summaries..."));
        rawPlacements = PlanSpaceGuard.EnforceLayoutCapacity(
            new ProposedLayout
            {
                CharacterContentId = state.CharacterContentId,
                GeneratedAtUtc = nowUtc,
                Placements = rawPlacements,
                Warnings = warnings,
            },
            state,
            warnings).Placements.ToList();
        var orderedPlacements = sortPlacements
            ? SortAndGroupPlacements(rawPlacements, metadataById, containerMeta)
            : rawPlacements;
        var finalPlannedCounts = orderedPlacements
            .Where(p => !PlanSpaceGuard.IsAbsorbedPlacement(p))
            .GroupBy(p => p.TargetContainerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var containerSummaries = state.Containers.Select(entry =>
        {
            var meta = containerMeta[entry.Snapshot.ContainerId];
            var incoming = orderedPlacements.Count(p =>
                string.Equals(p.TargetContainerId, meta.ContainerId, StringComparison.Ordinal)
                && !string.Equals(p.SourceContainerId, meta.ContainerId, StringComparison.Ordinal));
            var outgoing = orderedPlacements.Count(p =>
                string.Equals(p.SourceContainerId, meta.ContainerId, StringComparison.Ordinal)
                && !string.Equals(p.TargetContainerId, meta.ContainerId, StringComparison.Ordinal));
            var descriptor = meta.Type == ContainerType.Retainer
                ? RetainerDescriptorService.ComputeDescriptor(
                    meta.ContainerId,
                    orderedPlacements
                        .Where(p => string.Equals(p.TargetContainerId, meta.ContainerId, StringComparison.Ordinal))
                        .Select(p => metadataById.GetValueOrDefault(p.OriginalStack.ItemId)),
                    meta.Role,
                    settings)
                : null;

            return new PlannedContainerSummary
            {
                ContainerId = meta.ContainerId,
                DisplayName = meta.DisplayName,
                Type = meta.Type,
                Tier = meta.Tier,
                IsAvailable = meta.IsAvailable,
                Capacity = meta.Capacity,
                EffectiveCapacity = meta.EffectiveCapacity,
                OriginalOccupiedSlots = entry.Snapshot.Items.Count,
                PlannedOccupiedSlots = finalPlannedCounts.GetValueOrDefault(meta.ContainerId),
                IncomingCount = incoming,
                OutgoingCount = outgoing,
                Freshness = entry.Freshness,
                SuggestedDescriptor = descriptor,
            };
        }).ToList();

        var physicalMoves = orderedPlacements.Count(p =>
            p.ChangeKind == PlannedChangeKind.Moved
            || (p.ChangeKind == PlannedChangeKind.Consolidated && !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal)));

        var consolidationOps = orderedPlacements.Count(p => p.ChangeKind == PlannedChangeKind.Consolidated);
        var npcSales = orderedPlacements.Count(p => p.ChangeKind == PlannedChangeKind.PlannedNpcSale);

        var touchedRetainerIds = orderedPlacements
            .Where(p => p.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated)
            .SelectMany(p => new[] { p.SourceContainerId, p.TargetContainerId })
            .Distinct(StringComparer.Ordinal)
            .Count(id => containerMeta.TryGetValue(id, out var m) && m.Type == ContainerType.Retainer);

        var pass8 = new OrganizationPassSummary(8, TotalOrganizationPasses, "In-Container Grouping & Sort", OrganizationPassStatus.Completed,
            $"Completed plan: {physicalMoves} move(s), {consolidationOps} consolidation(s), {touchedRetainerIds} retainer visit(s).");
        passLog.Add(pass8);
        onPassProgress?.Invoke(pass8);

        return new ProposedLayout
        {
            CharacterContentId = state.CharacterContentId,
            GeneratedAtUtc = nowUtc,
            Containers = containerSummaries,
            Placements = orderedPlacements,
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
            Passes = passLog,
            CraftingMaterialPruningCandidateKeys = craftingPruningCandidates,
            PhysicalMoveCount = physicalMoves,
            ConsolidationCount = consolidationOps,
            SlotsFreedByConsolidation = slotsFreedByConsolidation,
            PlannedNpcSaleCount = npcSales,
            RetainerVisitCount = touchedRetainerIds,
        };
    }

    /// <summary>
    /// Orders placements inside each target container so similar items (same UI category, then
    /// search category, disposition, item name and identity) sit next to each other. Explicitly
    /// slot-pinned, protected, consolidated and NPC-sale-anchored stacks are emitted first and
    /// keep their exact slot targets; only the freely movable block is re-ordered, so consumers
    /// that fill free slots sequentially (the Planned view, move graph) read a grouped plan.
    /// </summary>
    private static List<PlannedItemPlacement> SortAndGroupPlacements(
        List<PlannedItemPlacement> placements,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById,
        IReadOnlyDictionary<string, ContainerMeta> containerMeta)
    {
        var result = new List<PlannedItemPlacement>(placements.Count);

        foreach (var containerGroup in placements.GroupBy(p => p.TargetContainerId, StringComparer.Ordinal))
        {
            var isArmoury = containerMeta.TryGetValue(containerGroup.Key, out var meta)
                && meta.Type == ContainerType.ArmouryChest;
            var anchored = new List<PlannedItemPlacement>();
            var sortable = new List<PlannedItemPlacement>();

            foreach (var p in containerGroup)
            {
                var isAnchored = isArmoury
                    ? p.ChangeKind == PlannedChangeKind.PlannedNpcSale
                      || p.PreferredTargetLinearSlot.HasValue
                      || p.ConsolidateIntoSlotKey is not null
                    : IsSlotAnchored(p);
                if (isAnchored)
                {
                    anchored.Add(p);
                }
                else
                {
                    sortable.Add(p);
                }
            }

            sortable.Sort((a, b) => CompareForGrouping(a, b, metadataById));

            result.AddRange(anchored);
            result.AddRange(sortable);
        }

        return result;
    }

    /// <summary>
    /// True when a placement must keep the exact slot the plan already assigned to it.
    /// </summary>
    public static bool IsSlotAnchored(PlannedItemPlacement p)
        => p.ChangeKind is PlannedChangeKind.Protected or PlannedChangeKind.PlannedNpcSale
           || p.IsProtected
           || p.PreferredTargetLinearSlot.HasValue
           || p.ConsolidateIntoSlotKey is not null;

    /// <summary>
    /// Arrangement order used by the proposal and Re-sort: game item sort category,
    /// subcategory sort key, then item ID and stack tie breakers.
    /// </summary>
    public static int CompareForGrouping(
        PlannedItemPlacement a,
        PlannedItemPlacement b,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById)
    {
        var metaA = metadataById.GetValueOrDefault(a.OriginalStack.ItemId);
        var metaB = metadataById.GetValueOrDefault(b.OriginalStack.ItemId);

        // Missing metadata goes last. UI categories are broader than the game's sort categories.
        if (metaA is null || metaB is null)
        {
            var missing = (metaA is null).CompareTo(metaB is null);
            if (missing != 0)
                return missing;
        }

        var category = (metaA?.SortCategoryId ?? 0).CompareTo(metaB?.SortCategoryId ?? 0);
        if (category != 0)
            return category;

        var subcategory = (metaA?.SubcategorySort ?? 0).CompareTo(metaB?.SubcategorySort ?? 0);
        if (subcategory != 0)
            return subcategory;

        var itemId = a.OriginalStack.ItemId.CompareTo(b.OriginalStack.ItemId);
        if (itemId != 0)
        {
            return itemId;
        }

        var hq = a.OriginalStack.IsHq.CompareTo(b.OriginalStack.IsHq);
        if (hq != 0)
        {
            return hq;
        }

        var identity = string.Compare(a.OriginalStack.IdentityKey, b.OriginalStack.IdentityKey, StringComparison.Ordinal);
        if (identity != 0)
        {
            return identity;
        }

        return a.OriginalStack.SlotIndex.CompareTo(b.OriginalStack.SlotIndex);
    }

    private static Dictionary<string, ContainerMeta> ClassifyContainers(
        CharacterInventoryState state,
        PlanningSettings settings,
        List<string> warnings)
    {
        var map = new Dictionary<string, ContainerMeta>(StringComparer.Ordinal);
        var availableRetainerIndex = 0;

        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            var id = snap.ContainerId;

            if (snap.Type == ContainerType.PlayerInventory)
            {
                settings.RetainerRoles.TryGetValue(id, out var playerRole);
                var eff = PlayerInventoryPolicy.EffectiveRegularCapacity(snap.Capacity, settings.PlayerInventoryFreeSlotReserve);
                map[id] = new ContainerMeta(id, snap.DisplayName, snap.Type, StorageTier.Tier0_PlayerInventory, snap.IsAvailable, snap.Capacity, eff, playerRole?.Priority ?? 0, playerRole);
                continue;
            }

            if (snap.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
            {
                settings.RetainerRoles.TryGetValue(id, out var saddleRole);
                var plannable = snap.IsAvailable && snap.CapturedAtUtc.HasValue && snap.Capacity > 0 && saddleRole?.ExcludedFromPlanning != true;
                if (!plannable && snap.Items.Count > 0 && saddleRole?.ExcludedFromPlanning != true)
                {
                    warnings.Add($"{snap.DisplayName} has no verified snapshot; excluded from planning.");
                }

                var maxUtil = saddleRole?.MaxUtilization ?? settings.DefaultMaxUtilization;
                var eff = plannable ? Math.Min(snap.Capacity, (int)Math.Floor(snap.Capacity * maxUtil)) : 0;
                var prio = saddleRole?.Priority ?? 50;
                map[id] = new ContainerMeta(id, snap.DisplayName, snap.Type, plannable ? StorageTier.Tier0_5_Saddlebag : StorageTier.Excluded, snap.IsAvailable, snap.Capacity, eff, prio, saddleRole);
                continue;
            }

            if (snap.Type == ContainerType.Retainer)
            {
                settings.RetainerRoles.TryGetValue(id, out var role);
                var isExcluded = role?.ExcludedFromPlanning == true || !snap.IsAvailable || !snap.CapturedAtUtc.HasValue;

                if (!snap.IsAvailable && snap.Items.Count > 0)
                {
                    warnings.Add($"Unavailable retainer '{snap.DisplayName}' holds {snap.Items.Count} cached stack(s); excluded from incoming/outgoing moves.");
                }
                else if (snap.IsAvailable && !snap.CapturedAtUtc.HasValue)
                {
                    warnings.Add($"Retainer '{snap.DisplayName}' has never been scanned at a Summoning Bell; excluded until scanned.");
                }
                else if (snap.IsAvailable && entry.Freshness is SnapshotFreshness.Cached or SnapshotFreshness.Stale)
                {
                    warnings.Add($"Retainer '{snap.DisplayName}' snapshot is {entry.Freshness}; live verification required before execution.");
                }

                if (isExcluded)
                {
                    map[id] = new ContainerMeta(id, snap.DisplayName, snap.Type, StorageTier.Excluded, snap.IsAvailable, snap.Capacity, 0, int.MaxValue, role);
                    continue;
                }

                var tier = role?.Tier ?? (availableRetainerIndex < 2 ? StorageTier.Tier1_FreeRetainer : StorageTier.Tier2_PaidRetainer);
                var prio = role?.Priority ?? (100 + availableRetainerIndex);
                var maxUtil = role?.MaxUtilization ?? settings.DefaultMaxUtilization;
                var eff = Math.Min(snap.Capacity, Math.Max(0, (int)Math.Floor(snap.Capacity * maxUtil)));

                availableRetainerIndex++;
                map[id] = new ContainerMeta(id, snap.DisplayName, snap.Type, tier, snap.IsAvailable, snap.Capacity, eff, prio, role);
                continue;
            }

            if (snap.Type == ContainerType.ArmouryChest)
            {
                var plannable = snap.IsAvailable && snap.CapturedAtUtc.HasValue;
                var capacity = SlotLinearMapper.ArmouryTotalSlots;
                map[id] = new ContainerMeta(
                    id,
                    snap.DisplayName,
                    snap.Type,
                    plannable ? StorageTier.Tier0_2_ArmouryChest : StorageTier.Excluded,
                    snap.IsAvailable,
                    capacity,
                    plannable ? capacity : 0,
                    0,
                    null);
                continue;
            }

            map[id] = new ContainerMeta(id, snap.DisplayName, snap.Type, StorageTier.Excluded, snap.IsAvailable, snap.Capacity, 0, int.MaxValue, null);
        }

        return map;
    }

    internal static string? GetCategoryCohesionKey(ItemMetadata? metadata, StorageGroup storageGroup)
    {
        if (StorageGroupResolver.IsCrackedCluster(metadata))
        {
            return "group:CrackedClusters";
        }

        if (StorageGroupResolver.IsMarketPriorityCurrencyItem(metadata))
        {
            return "group:MarketPriorityCurrency";
        }

        if (StorageGroupResolver.IsMagickedPrism(metadata))
        {
            return "group:MagickedPrisms";
        }

        if (StorageGroupResolver.IsChocoboFood(metadata))
        {
            return "group:ChocoboFood";
        }

        if (StorageGroupResolver.IsBlueNonGlamGear(metadata))
        {
            return "gear:BlueNonGlam";
        }

        if (StorageGroupResolver.IsUntradableGlam(metadata))
        {
            return "gear:UntradableGlam";
        }

        if (storageGroup == StorageGroup.Housing)
        {
            var sub = StorageGroupResolver.ResolveHousingSubCluster(metadata);
            return sub == HousingSubCluster.None ? "housing:Indoor" : $"housing:{sub}";
        }

        if (storageGroup == StorageGroup.FieldOperations)
        {
            var family = StorageGroupResolver.ResolveFieldOperationFamily(metadata);
            return family == FieldOperationFamily.None ? $"group:{storageGroup}" : $"fieldops:{family}";
        }

        if (storageGroup is StorageGroup.BattleTotems
            or StorageGroup.RelicMaterials
            or StorageGroup.Seasonal
            or StorageGroup.Materia)
        {
            return $"group:{storageGroup}";
        }

        if (!string.IsNullOrWhiteSpace(metadata?.UiCategoryName))
        {
            return $"ui:{metadata.UiCategoryName.Trim()}";
        }

        if (storageGroup != StorageGroup.Miscellaneous)
        {
            return $"group:{storageGroup}";
        }

        return null;
    }

    private static bool IsCraftingMaterialItem(ItemMetadata? metadata, StorageGroup group)
        => !StorageGroupResolver.IsChocoboFood(metadata)
            && (StorageGroupResolver.IsCraftingMaterialGroup(group)
                || metadata?.IsCraftingIngredient == true
                || metadata?.UiCategoryName is "Stone" or "Metal" or "Lumber" or "Cloth" or "Leather" or "Bone" or "Reagent" or "Ingredient" or "Part" or "Parts" or "Catalyst");

    private static bool IsProhibitedFromSaddlebag(ContainerMeta container, ItemMetadata? metadata, StorageGroup group)
    {
        if (container.Type is not (ContainerType.Saddlebag or ContainerType.PremiumSaddlebag))
        {
            return false;
        }

        if (group == StorageGroup.Housing)
        {
            return true;
        }

        if (IsCraftingMaterialItem(metadata, group))
        {
            return true;
        }

        if (group == StorageGroup.BattleTotems)
        {
            var saddleConfiguredForTotems = container.Role is not null
                && (container.Role.PreferredStorageGroups.Contains(StorageGroup.BattleTotems)
                    || container.Role.SecondaryStorageGroups.Contains(StorageGroup.BattleTotems));
            return !saddleConfiguredForTotems;
        }

        return false;
    }

    private static bool IsMarketableItem(DispositionDecision? decision, StorageGroup group)
        => group == StorageGroup.MarketStaging
            || decision?.Action == ItemDisposition.PrepareForMarketBoard
            || decision?.Classification.HasTag(ClassificationTags.MarketableNow) == true
            || decision?.Classification.HasTag(ClassificationTags.TradableDuplicate) == true;

    private static bool HasCraftingRole(RetainerRoleConfig? role)
        => role is not null
            && (role.PreferredStorageGroups.Any(StorageGroupResolver.IsCraftingMaterialGroup)
                || role.PreferredUiCategories.Any(cat =>
                    cat is "Stone" or "Metal" or "Lumber" or "Cloth" or "Leather" or "Bone" or "Reagent" or "Ingredient" or "Part" or "Catalyst"));

    private static bool HasMarketRole(RetainerRoleConfig? role)
        => role is not null
            && (role.PreferredStorageGroups.Contains(StorageGroup.MarketStaging)
                || role.SecondaryStorageGroups.Contains(StorageGroup.MarketStaging)
                || (role.PreferredDispositions.Contains(ItemDisposition.PrepareForMarketBoard)
                    && !HasCraftingRole(role)));

    private static bool IsMarketStagingRetainer(ContainerMeta container, PlanningSettings settings)
        => HasMarketRole(container.Role)
            || string.Equals(
                settings.Curated.RetainerTargets.GetValueOrDefault(CuratedTarget.FutureMarketRetainer),
                container.ContainerId,
                StringComparison.Ordinal);

    private static bool IsFieldOperationsRetainer(ContainerMeta container, PlanningSettings settings)
        => container.Role?.PreferredStorageGroups.Contains(StorageGroup.FieldOperations) == true
            || string.Equals(
                settings.Curated.RetainerTargets.GetValueOrDefault(CuratedTarget.FieldOperationsRetainer),
                container.ContainerId,
                StringComparison.Ordinal);

    private static bool IsProhibitedFromMarketStaging(ItemStack stack, ItemMetadata? metadata, StorageGroup storageGroup)
        => !StorageGroupResolver.IsMarketPriorityCurrencyItem(metadata)
            && !StorageGroupResolver.IsCrackedCluster(metadata)
            && (storageGroup == StorageGroup.FieldOperations
                || !ItemTradeability.CanSellOnMarket(stack, metadata));

    private static int RunFinalRefinementPass(
        CharacterInventoryState state,
        List<SlotEntry> allSlots,
        Dictionary<string, PlannedItemPlacement> placements,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        IReadOnlyDictionary<string, StackLayoutOverride>? stackOverrides,
        Dictionary<string, ContainerMeta> containerMeta,
        PlanningSettings settings,
        (uint Food, uint Medicine) levels,
        Dictionary<uint, int> itemCounts,
        Dictionary<CuratedTarget, List<string>> curatedTargets,
        IReadOnlySet<string> gearsetLockedKeys,
        Dictionary<string, int> plannedSlotsUsed,
        Dictionary<string, int> plannedImmediateSaleSlots,
        Dictionary<string, HashSet<uint>> plannedUniqueItemIds,
        DateTimeOffset nowUtc)
    {
        var moves = 0;

        bool IsLockedSlot(SlotEntry slot)
        {
            dispositions.TryGetValue(slot.SlotKey, out var slotDecision);
            var isGearset = IsGearsetAssigned(slot.SlotKey, gearsetLockedKeys, slotDecision);
            if (gearsetLockedKeys.Contains(slot.SlotKey)) return true;
            if (containerMeta[slot.Entry.Snapshot.ContainerId].Tier == StorageTier.Excluded) return true;
            metadataById.TryGetValue(slot.Item.ItemId, out var slotMeta);
            if (containerMeta[slot.Entry.Snapshot.ContainerId].Type == ContainerType.ArmouryChest)
            {
                if (isGearset) return true;
                if (!StorageGroupResolver.IsRelicItem(slot.Item, slotMeta)
                    && !DispositionService.IsDisposableArmouryAccessory(slot.Item, slotMeta))
                    return true;
            }
            if (stackOverrides is not null && stackOverrides.TryGetValue(slot.SlotKey, out var ov) && !ov.IsAmbiguous)
            {
                if (ov.IsProtectedOverride == true || !string.IsNullOrWhiteSpace(ov.TargetContainerId)) return true;
            }
            if (overrides.TryGetValue(slot.Item.ItemId, out var uo) && !string.IsNullOrWhiteSpace(uo.PinnedContainerId))
                return true;
            if (placements.TryGetValue(slot.SlotKey, out var pl) && (pl.IsProtected || pl.IsUserPinned || !string.IsNullOrWhiteSpace(pl.ConsolidateIntoSlotKey)))
                return true;
            return false;
        }

        (string? RuleId, List<string> StorageTargets, CuratedTarget? ReviewAction) ResolveCuratedInfo(SlotEntry slot, ItemMetadata? meta, DispositionDecision? decision)
        {
            if (!settings.Curated.Enabled || meta is null) return (null, [], null);
            var ownedGlam = itemCounts.GetValueOrDefault(slot.Item.ItemId) > 1
                || decision?.Classification.HasTag(ClassificationTags.AlreadyOwned) == true
                || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
            var expired = CuratedArrangementRules.IsInvitationExpired(
                slot.Item, meta, nowUtc, settings.Curated.IsExpired(state.CharacterContentId, slot.SlotKey));
            var ruleId = CuratedArrangementRules.Match(meta, settings.Curated, levels.Food, levels.Medicine, ownedGlam, expired);
            if (ruleId is null) return (null, [], null);

            var storage = new List<string>();
            CuratedTarget? review = null;
            foreach (var target in CuratedArrangementRules.Targets(ruleId, settings.Curated))
            {
                if (CuratedArrangementRules.IsReview(target))
                {
                    if (CuratedArrangementRules.CanSuggest(target, slot.Item, meta, state, settings, decision: decision))
                    {
                        review = target;
                        break;
                    }
                    continue;
                }
                storage.AddRange(curatedTargets[target]);
            }
            return (ruleId, storage.Where(id => containerMeta.TryGetValue(id, out var cm) && cm.Tier != StorageTier.Excluded).Distinct(StringComparer.Ordinal).ToList(), review);
        }

        void MovePlacement(SlotEntry slot, ItemMetadata? meta, string newTargetId, string reason, bool stageInInventory3Plus = false)
        {
            var current = placements[slot.SlotKey];
            var oldTargetId = current.TargetContainerId;
            if (string.Equals(oldTargetId, newTargetId, StringComparison.Ordinal) && current.StageInInventory3Plus == stageInInventory3Plus)
            {
                return;
            }

            if (!string.Equals(oldTargetId, newTargetId, StringComparison.Ordinal))
            {
                plannedSlotsUsed[oldTargetId] = Math.Max(0, plannedSlotsUsed[oldTargetId] - 1);
                if (PlayerInventoryPolicy.IsImmediateSalePlacement(current))
                {
                    plannedImmediateSaleSlots[oldTargetId] = Math.Max(0, plannedImmediateSaleSlots[oldTargetId] - 1);
                }
                if (meta?.IsUnique == true)
                {
                    plannedUniqueItemIds[oldTargetId].Remove(slot.Item.ItemId);
                }

                plannedSlotsUsed[newTargetId]++;
                if (stageInInventory3Plus || current.ChangeKind == PlannedChangeKind.PlannedNpcSale || current.Disposition == ItemDisposition.PrepareForNpcSale)
                {
                    plannedImmediateSaleSlots[newTargetId]++;
                }
                if (meta?.IsUnique == true)
                {
                    plannedUniqueItemIds[newTargetId].Add(slot.Item.ItemId);
                }
            }
            else if (stageInInventory3Plus && !PlayerInventoryPolicy.IsImmediateSalePlacement(current))
            {
                plannedImmediateSaleSlots[newTargetId]++;
            }

            var movedFromSource = !string.Equals(newTargetId, current.SourceContainerId, StringComparison.Ordinal);
            placements[slot.SlotKey] = new PlannedItemPlacement
            {
                OriginalStack = current.OriginalStack,
                SourceContainerId = current.SourceContainerId,
                TargetContainerId = newTargetId,
                PlannedQuantity = current.PlannedQuantity,
                ChangeKind = current.ChangeKind == PlannedChangeKind.PlannedNpcSale
                    ? PlannedChangeKind.PlannedNpcSale
                    : movedFromSource ? PlannedChangeKind.Moved : PlannedChangeKind.Unchanged,
                Disposition = current.Disposition,
                Reason = reason,
                IsProtected = current.IsProtected,
                IsUserPinned = current.IsUserPinned,
                StageInInventory3Plus = stageInInventory3Plus || current.StageInInventory3Plus,
                PreferredTargetLinearSlot = null,
                ConsolidateIntoSlotKey = current.ConsolidateIntoSlotKey,
            };
            moves++;
        }

        bool HasRegularSpace(string containerId, ItemMetadata? meta, uint itemId)
        {
            if (!containerMeta.TryGetValue(containerId, out var cm) || cm.Tier == StorageTier.Excluded) return false;
            if (meta?.IsUnique == true && plannedUniqueItemIds[containerId].Contains(itemId)) return false;
            var used = cm.Type == ContainerType.PlayerInventory
                ? plannedSlotsUsed[containerId] - plannedImmediateSaleSlots[containerId]
                : plannedSlotsUsed[containerId];
            return used < cm.EffectiveCapacity && plannedSlotsUsed[containerId] < cm.Capacity;
        }

        // Precompute curated storage slots so eviction never evicts another curated item.
        var curatedBySlotKey = new Dictionary<string, (string RuleId, List<string> Targets, CuratedTarget? Review)>(StringComparer.Ordinal);
        foreach (var slot in allSlots)
        {
            metadataById.TryGetValue(slot.Item.ItemId, out var meta);
            dispositions.TryGetValue(slot.SlotKey, out var decision);
            var info = ResolveCuratedInfo(slot, meta, decision);
            if (info.RuleId is not null)
            {
                curatedBySlotKey[slot.SlotKey] = (info.RuleId, info.StorageTargets, info.ReviewAction);
            }
        }

        // 7a. Maximum-priority second enforcement of Curated Arrangement Rules (including rare green-background dyes).
        var slotByKey = allSlots.ToDictionary(s => s.SlotKey, StringComparer.Ordinal);
        foreach (var slot in allSlots)
        {
            if (IsLockedSlot(slot)) continue;
            if (!curatedBySlotKey.TryGetValue(slot.SlotKey, out var curated) || curated.Targets.Count == 0) continue;

            metadataById.TryGetValue(slot.Item.ItemId, out var meta);
            var currentTarget = placements[slot.SlotKey].TargetContainerId;
            var preferredTarget = curated.Targets[0];
            if (string.Equals(currentTarget, preferredTarget, StringComparison.Ordinal)) continue;

            // Try each allowed curated target in priority order; if the top target is full of non-curated items,
            // evict one non-curated item to another retainer so the curated rule takes maximum priority.
            string? chosenTarget = null;
            foreach (var candidateId in curated.Targets)
            {
                if (string.Equals(candidateId, currentTarget, StringComparison.Ordinal))
                {
                    chosenTarget = candidateId;
                    break;
                }

                if (HasRegularSpace(candidateId, meta, slot.Item.ItemId))
                {
                    chosenTarget = candidateId;
                    break;
                }

                // Attempt to evict a non-curated, non-locked item from candidateId to make room for this curated item.
                if (meta?.IsUnique == true && plannedUniqueItemIds[candidateId].Contains(slot.Item.ItemId))
                {
                    continue;
                }

                var evictable = allSlots.FirstOrDefault(other =>
                    !string.Equals(other.SlotKey, slot.SlotKey, StringComparison.Ordinal)
                    && string.Equals(placements[other.SlotKey].TargetContainerId, candidateId, StringComparison.Ordinal)
                    && !IsLockedSlot(other)
                    && !PlayerInventoryPolicy.IsImmediateSalePlacement(placements[other.SlotKey])
                    && (!curatedBySlotKey.TryGetValue(other.SlotKey, out var otherCurated) || otherCurated.Targets.Count == 0));

                if (evictable is not null)
                {
                    metadataById.TryGetValue(evictable.Item.ItemId, out var evictMeta);
                    var evictGroup = evictMeta is null
                        ? StorageGroup.Miscellaneous
                        : StorageGroupResolver.Resolve(evictable.Item.ItemId, evictMeta.Name, evictMeta.UiCategoryName,
                            evictMeta.IsEquippable, settings.StorageGroups, evictMeta.SearchCategoryName,
                            evictMeta.ExchangesForDyeableGear, evictMeta.IsNormalRaidNonDyeableExchange);
                    var evictProhibitedMarket = IsProhibitedFromMarketStaging(evictable.Item, evictMeta, evictGroup);
                    var evictDest = containerMeta.Values
                        .Where(c => c.Tier != StorageTier.Excluded
                            && c.Type == ContainerType.Retainer
                            && !string.Equals(c.ContainerId, candidateId, StringComparison.Ordinal)
                            && (!evictProhibitedMarket || !IsMarketStagingRetainer(c, settings))
                            && HasRegularSpace(c.ContainerId, evictMeta, evictable.Item.ItemId))
                        .OrderByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
                        .ThenBy(c => c.Priority)
                        .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (evictDest is not null)
                    {
                        MovePlacement(evictable, evictMeta, evictDest.ContainerId, $"Relocated to {evictDest.DisplayName} to make room for curated rule.");
                        chosenTarget = candidateId;
                        break;
                    }
                }
            }

            if (chosenTarget is not null && !string.Equals(chosenTarget, currentTarget, StringComparison.Ordinal))
            {
                MovePlacement(slot, meta, chosenTarget, $"Curated rule ({curated.RuleId}) enforced with maximum priority.");
            }
        }

        // 7b. Eureka + Occult Crescent consolidation: rearrange into the same inventory (unless in Main Inventory
        // or Saddlebag), electing the most empty non-market retainer (unless an explicit Field Ops retainer is configured).
        var explicitFieldOpsId = settings.Curated.RetainerTargets.GetValueOrDefault(CuratedTarget.FieldOperationsRetainer);
        var hasExplicitFieldOps = !string.IsNullOrWhiteSpace(explicitFieldOpsId)
            && containerMeta.TryGetValue(explicitFieldOpsId, out var explicitFieldOpsMeta)
            && explicitFieldOpsMeta.Tier != StorageTier.Excluded;

        var eurekaOccultSlots = allSlots.Where(slot =>
        {
            if (IsLockedSlot(slot)) return false;
            if (!metadataById.TryGetValue(slot.Item.ItemId, out var meta)) return false;
            var family = StorageGroupResolver.ResolveFieldOperationFamily(meta);
            if (family is not (FieldOperationFamily.Eureka or FieldOperationFamily.OccultCrescent)) return false;
            var targetType = containerMeta[placements[slot.SlotKey].TargetContainerId].Type;
            return targetType is not (ContainerType.PlayerInventory or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag);
        }).ToList();

        if (eurekaOccultSlots.Count > 0)
        {
            var countByContainer = eurekaOccultSlots
                .GroupBy(s => placements[s.SlotKey].TargetContainerId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var candidateRetainers = containerMeta.Values
                .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && !IsMarketStagingRetainer(c, settings))
                .ToList();
            if (candidateRetainers.Count == 0)
            {
                candidateRetainers = containerMeta.Values
                    .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer)
                    .ToList();
            }

            var electedRetainer = hasExplicitFieldOps
                ? containerMeta[explicitFieldOpsId!]
                : candidateRetainers
                    .OrderByDescending(c => c.EffectiveCapacity - Math.Max(0, plannedSlotsUsed[c.ContainerId] - countByContainer.GetValueOrDefault(c.ContainerId)))
                    .ThenBy(c => c.Priority)
                    .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                    .FirstOrDefault();

            if (electedRetainer is not null)
            {
                foreach (var slot in eurekaOccultSlots)
                {
                    var currentTarget = placements[slot.SlotKey].TargetContainerId;
                    if (string.Equals(currentTarget, electedRetainer.ContainerId, StringComparison.Ordinal)) continue;
                    metadataById.TryGetValue(slot.Item.ItemId, out var meta);
                    if (HasRegularSpace(electedRetainer.ContainerId, meta, slot.Item.ItemId))
                    {
                        MovePlacement(slot, meta, electedRetainer.ContainerId, $"Consolidated Eureka/Occult Crescent items into {electedRetainer.DisplayName}.");
                    }
                }
            }
        }

        // 7c. Items to be moved to Armoire/Armoury or sold to GC or NPC move to Main Inventory (Inventory 3 onwards).
        var playerContainer = containerMeta.Values.FirstOrDefault(c => c.Type == ContainerType.PlayerInventory && c.Tier != StorageTier.Excluded);
        if (playerContainer is not null)
        {
            var hasMarketRetainer = containerMeta.Values.Any(c =>
                c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && IsMarketStagingRetainer(c, settings));
            var reservedCap = PlayerInventoryPolicy.RequiredVacantSlots(playerContainer.Capacity, settings.PlayerInventoryFreeSlotReserve);

            foreach (var slot in allSlots)
            {
                if (IsLockedSlot(slot)) continue;
                metadataById.TryGetValue(slot.Item.ItemId, out var meta);
                dispositions.TryGetValue(slot.SlotKey, out var decision);

                // Gearset-assigned or Off-Limits items must NEVER be staged for GC turn-in, NPC sale, desynth, or Armoire.
                if (IsGearsetAssigned(slot.SlotKey, gearsetLockedKeys, decision)
                    || decision?.Action == ItemDisposition.OffLimits)
                {
                    continue;
                }

                var isMarketPriorityCurrency = StorageGroupResolver.IsMarketPriorityCurrencyItem(meta);
                if (isMarketPriorityCurrency && hasMarketRetainer) continue;

                curatedBySlotKey.TryGetValue(slot.SlotKey, out var curated);
                var isDisposableArmouryAcc = containerMeta[slot.Entry.Snapshot.ContainerId].Type == ContainerType.ArmouryChest
                    && DispositionService.IsDisposableArmouryAccessory(slot.Item, meta);
                var isNpcSale = decision?.Action == ItemDisposition.PrepareForNpcSale
                    || curated.Review == CuratedTarget.NpcSaleReview
                    || (isDisposableArmouryAcc && meta?.Rarity is not (2 or 3) && meta?.DesynthLevel == 0);
                var isGcTurnIn = curated.Review == CuratedTarget.GrandCompanyReview
                    || (isDisposableArmouryAcc && meta?.Rarity is 2 or 3);
                var isDesynthAccessory = isDisposableArmouryAcc && meta?.Rarity is not (2 or 3) && meta?.DesynthLevel > 0;
                var isArmoireMove = (meta?.IsArmoireEligible == true
                        || decision?.Classification.HasTag(ClassificationTags.ArmoireEligible) == true)
                    && decision?.Classification.HasTag(ClassificationTags.AlreadyOwned) != true;

                if (!isNpcSale && !isGcTurnIn && !isDesynthAccessory && !isArmoireMove) continue;

                var currentTarget = placements[slot.SlotKey].TargetContainerId;
                var alreadyInPlayer = string.Equals(currentTarget, playerContainer.ContainerId, StringComparison.Ordinal);
                if (alreadyInPlayer && placements[slot.SlotKey].StageInInventory3Plus) continue;

                if (!alreadyInPlayer)
                {
                    if (meta?.IsUnique == true && plannedUniqueItemIds[playerContainer.ContainerId].Contains(slot.Item.ItemId)) continue;
                    if (plannedImmediateSaleSlots[playerContainer.ContainerId] >= reservedCap
                        || plannedSlotsUsed[playerContainer.ContainerId] >= playerContainer.Capacity)
                    {
                        continue;
                    }
                }

                var stageReason = isGcTurnIn
                    ? "Staged in Main Inventory (Inventory 3+) for Grand Company turn-in."
                    : isDesynthAccessory
                        ? "Staged in Main Inventory (Inventory 3+) for desynthesis."
                        : isArmoireMove
                            ? "Staged in Main Inventory (Inventory 3+) to store in Armoire."
                            : "Staged in Main Inventory (Inventory 3+) for NPC sale.";
                MovePlacement(slot, meta, playerContainer.ContainerId, stageReason, stageInInventory3Plus: true);
            }
        }

        // 7d. Relics must all be together at the end (excluding gearset-locked relics in Armoury Chest).
        // Non-gearset relics in Armoury Chest move out. Max priority for Premium Saddlebag, second priority
        // for regular Saddlebag, otherwise a non-market retainer.
        var relicSlots = allSlots.Where(slot =>
        {
            if (IsLockedSlot(slot)) return false;
            metadataById.TryGetValue(slot.Item.ItemId, out var meta);
            return StorageGroupResolver.IsRelicItem(slot.Item, meta);
        }).ToList();

        if (relicSlots.Count > 0)
        {
            bool TryMakeRoomIn(string targetId, int neededFree, bool allowEvictCurated)
            {
                var targetMeta = containerMeta[targetId];
                while (Math.Min(targetMeta.EffectiveCapacity - plannedSlotsUsed[targetId], targetMeta.Capacity - plannedSlotsUsed[targetId]) < neededFree)
                {
                    var evictable = allSlots.FirstOrDefault(other =>
                        string.Equals(placements[other.SlotKey].TargetContainerId, targetId, StringComparison.Ordinal)
                        && !IsLockedSlot(other)
                        && !PlayerInventoryPolicy.IsImmediateSalePlacement(placements[other.SlotKey])
                        && !StorageGroupResolver.IsRelicItem(other.Item, metadataById.GetValueOrDefault(other.Item.ItemId))
                        && (allowEvictCurated || !curatedBySlotKey.TryGetValue(other.SlotKey, out var oc) || oc.Targets.Count == 0));

                    if (evictable is null) return false;

                    metadataById.TryGetValue(evictable.Item.ItemId, out var evictMeta);
                    var evictGroup = evictMeta is null
                        ? StorageGroup.Miscellaneous
                        : StorageGroupResolver.Resolve(evictable.Item.ItemId, evictMeta.Name, evictMeta.UiCategoryName,
                            evictMeta.IsEquippable, settings.StorageGroups, evictMeta.SearchCategoryName,
                            evictMeta.ExchangesForDyeableGear, evictMeta.IsNormalRaidNonDyeableExchange);
                    var evictProhibitedMarket = IsProhibitedFromMarketStaging(evictable.Item, evictMeta, evictGroup);
                    var evictDest = containerMeta.Values
                        .Where(c => c.Tier != StorageTier.Excluded
                            && c.Type == ContainerType.Retainer
                            && !string.Equals(c.ContainerId, targetId, StringComparison.Ordinal)
                            && (!evictProhibitedMarket || !IsMarketStagingRetainer(c, settings))
                            && HasRegularSpace(c.ContainerId, evictMeta, evictable.Item.ItemId))
                        .OrderByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
                        .ThenBy(c => c.Priority)
                        .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (evictDest is null) return false;
                    MovePlacement(evictable, evictMeta, evictDest.ContainerId, $"Relocated to {evictDest.DisplayName} to make room for Relics.");
                }
                return true;
            }

            ContainerMeta? electedRelicTarget = null;
            var premiumSaddle = containerMeta.Values.FirstOrDefault(c => c.Type == ContainerType.PremiumSaddlebag && c.Tier != StorageTier.Excluded);
            var regularSaddle = containerMeta.Values.FirstOrDefault(c => c.Type == ContainerType.Saddlebag && c.Tier != StorageTier.Excluded);

            // Max priority: Premium Saddlebag (can evict non-relics to fit all Relics together).
            if (premiumSaddle is not null)
            {
                var alreadyInPremium = relicSlots.Count(s => string.Equals(placements[s.SlotKey].TargetContainerId, premiumSaddle.ContainerId, StringComparison.Ordinal));
                var needed = relicSlots.Count - alreadyInPremium;
                if (relicSlots.Count <= premiumSaddle.EffectiveCapacity && TryMakeRoomIn(premiumSaddle.ContainerId, needed, allowEvictCurated: true))
                {
                    electedRelicTarget = premiumSaddle;
                }
            }

            // Second priority: Regular Saddlebag (can evict non-curated items to fit all Relics together).
            if (electedRelicTarget is null && regularSaddle is not null)
            {
                var alreadyInRegular = relicSlots.Count(s => string.Equals(placements[s.SlotKey].TargetContainerId, regularSaddle.ContainerId, StringComparison.Ordinal));
                var needed = relicSlots.Count - alreadyInRegular;
                if (relicSlots.Count <= regularSaddle.EffectiveCapacity && TryMakeRoomIn(regularSaddle.ContainerId, needed, allowEvictCurated: false))
                {
                    electedRelicTarget = regularSaddle;
                }
            }

            // Fallback: non-market retainer that fits all Relics together.
            if (electedRelicTarget is null)
            {
                var relicCountByRetainer = relicSlots
                    .GroupBy(s => placements[s.SlotKey].TargetContainerId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                electedRelicTarget = containerMeta.Values
                    .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && !IsMarketStagingRetainer(c, settings))
                    .OrderByDescending(c => (c.EffectiveCapacity - (plannedSlotsUsed[c.ContainerId] - relicCountByRetainer.GetValueOrDefault(c.ContainerId))) >= relicSlots.Count)
                    .ThenByDescending(c => relicCountByRetainer.GetValueOrDefault(c.ContainerId))
                    .ThenByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
                    .ThenBy(c => c.Priority)
                    .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                    .FirstOrDefault();
            }

            if (electedRelicTarget is not null)
            {
                foreach (var slot in relicSlots)
                {
                    var currentTarget = placements[slot.SlotKey].TargetContainerId;
                    if (string.Equals(currentTarget, electedRelicTarget.ContainerId, StringComparison.Ordinal)) continue;
                    metadataById.TryGetValue(slot.Item.ItemId, out var meta);
                    if (HasRegularSpace(electedRelicTarget.ContainerId, meta, slot.Item.ItemId))
                    {
                        MovePlacement(slot, meta, electedRelicTarget.ContainerId, $"Consolidated Relic into {electedRelicTarget.DisplayName}.");
                    }
                }
            }
        }

        // 7f & 7g. Consolidate (1) all blue weapons & non-glam gear inside retainers together, and
        // (2) all untradable glamour among retainers together.
        void ConsolidateRetainerGroup(Func<ItemMetadata?, bool> predicate, string groupReason)
        {
            var groupSlots = allSlots.Where(slot =>
            {
                if (IsLockedSlot(slot)) return false;
                if (PlayerInventoryPolicy.IsImmediateSalePlacement(placements[slot.SlotKey])) return false;
                if (curatedBySlotKey.TryGetValue(slot.SlotKey, out var cur) && cur.Targets.Count > 0) return false;
                metadataById.TryGetValue(slot.Item.ItemId, out var meta);
                if (StorageGroupResolver.IsRelicItem(slot.Item, meta)) return false;
                if (!predicate(meta)) return false;
                var targetId = placements[slot.SlotKey].TargetContainerId;
                return containerMeta.TryGetValue(targetId, out var tm) && tm.Type == ContainerType.Retainer;
            }).ToList();

            if (groupSlots.Count <= 1) return;
            if (groupSlots.Select(s => placements[s.SlotKey].TargetContainerId).Distinct(StringComparer.Ordinal).Count() <= 1) return;

            var countByRetainer = groupSlots
                .GroupBy(s => placements[s.SlotKey].TargetContainerId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var targetRetainer = containerMeta.Values
                .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && !IsMarketStagingRetainer(c, settings))
                .OrderByDescending(c => (c.EffectiveCapacity - (plannedSlotsUsed[c.ContainerId] - countByRetainer.GetValueOrDefault(c.ContainerId))) >= groupSlots.Count)
                .ThenByDescending(c => countByRetainer.GetValueOrDefault(c.ContainerId))
                .ThenByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .FirstOrDefault();

            if (targetRetainer is null) return;

            foreach (var slot in groupSlots)
            {
                var currentTarget = placements[slot.SlotKey].TargetContainerId;
                if (string.Equals(currentTarget, targetRetainer.ContainerId, StringComparison.Ordinal)) continue;
                metadataById.TryGetValue(slot.Item.ItemId, out var meta);
                if (HasRegularSpace(targetRetainer.ContainerId, meta, slot.Item.ItemId))
                {
                    MovePlacement(slot, meta, targetRetainer.ContainerId, $"{groupReason} in {targetRetainer.DisplayName}.");
                }
            }
        }

        ConsolidateRetainerGroup(StorageGroupResolver.IsBlueNonGlamGear, "Consolidated blue weapons and non-glamour gear");
        ConsolidateRetainerGroup(StorageGroupResolver.IsUntradableGlam, "Consolidated untradable glamour");

        // 7g. Final crafting material consolidation: run last (after Relics/GC/NPC/Armoire/Eureka/Occult have
        // vacated slots) and pull reagents, cloth, metals, lumber, etc. from elsewhere into the retainer holding
        // the most crafting materials whenever there is space to fit them.
        var craftingSlotsByContainer = new Dictionary<string, List<(SlotEntry Slot, ItemMetadata Meta, string KindKey)>>(StringComparer.Ordinal);
        foreach (var slot in allSlots)
        {
            if (!metadataById.TryGetValue(slot.Item.ItemId, out var meta)) continue;
            var group = StorageGroupResolver.Resolve(
                slot.Item.ItemId,
                meta.Name,
                meta.UiCategoryName,
                meta.IsEquippable,
                settings.StorageGroups,
                meta.SearchCategoryName,
                meta.ExchangesForDyeableGear,
                meta.IsNormalRaidNonDyeableExchange);
            if (!IsCraftingMaterialItem(meta, group)) continue;

            var targetId = placements[slot.SlotKey].TargetContainerId;
            if (!containerMeta.TryGetValue(targetId, out var targetMeta) || targetMeta.Tier == StorageTier.Excluded) continue;

            var kindKey = GetCategoryCohesionKey(meta, group) ?? NormalizeCategory(meta.UiCategoryName);
            if (!craftingSlotsByContainer.TryGetValue(targetId, out var list))
            {
                list = [];
                craftingSlotsByContainer[targetId] = list;
            }
            list.Add((slot, meta, kindKey));
        }

        var primaryMaterialsRetainer = containerMeta.Values
            .Where(c => c.Tier != StorageTier.Excluded
                && c.Type == ContainerType.Retainer
                && !IsMarketStagingRetainer(c, settings)
                && craftingSlotsByContainer.GetValueOrDefault(c.ContainerId)?.Count > 0)
            .OrderByDescending(c => craftingSlotsByContainer[c.ContainerId].Count)
            .ThenByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
            .ThenBy(c => c.Priority)
            .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? containerMeta.Values
                .Where(c => c.Tier != StorageTier.Excluded
                    && c.Type == ContainerType.Retainer
                    && craftingSlotsByContainer.GetValueOrDefault(c.ContainerId)?.Count > 0)
                .OrderByDescending(c => craftingSlotsByContainer[c.ContainerId].Count)
                .ThenByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .FirstOrDefault();

        if (primaryMaterialsRetainer is not null)
        {
            var primaryId = primaryMaterialsRetainer.ContainerId;
            var absorbedByAnchor = allSlots
                .Where(s => !string.IsNullOrWhiteSpace(placements[s.SlotKey].ConsolidateIntoSlotKey))
                .GroupBy(s => placements[s.SlotKey].ConsolidateIntoSlotKey!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            var outsideMaterials = craftingSlotsByContainer
                .Where(kv => !string.Equals(kv.Key, primaryId, StringComparison.Ordinal))
                .SelectMany(kv => kv.Value)
                .Where(x => !IsLockedSlot(x.Slot)
                    && !PlayerInventoryPolicy.IsImmediateSalePlacement(placements[x.Slot.SlotKey])
                    && (!curatedBySlotKey.TryGetValue(x.Slot.SlotKey, out var cur) || cur.Targets.Count == 0))
                .ToList();

            var movedKeys = new HashSet<string>(StringComparer.Ordinal);

            void MoveSingleMaterial((SlotEntry Slot, ItemMetadata Meta, string KindKey) member)
            {
                MovePlacement(member.Slot, member.Meta, primaryId, $"Consolidated crafting materials into {primaryMaterialsRetainer.DisplayName}.");
                movedKeys.Add(member.Slot.SlotKey);

                // Keep any absorbed stacks consolidated into this anchor in sync with the anchor's new container.
                if (absorbedByAnchor.TryGetValue(member.Slot.SlotKey, out var absorbedList))
                {
                    foreach (var absorbedSlot in absorbedList)
                    {
                        var absCurrent = placements[absorbedSlot.SlotKey];
                        placements[absorbedSlot.SlotKey] = new PlannedItemPlacement
                        {
                            OriginalStack = absCurrent.OriginalStack,
                            SourceContainerId = absCurrent.SourceContainerId,
                            TargetContainerId = primaryId,
                            PlannedQuantity = absCurrent.PlannedQuantity,
                            ChangeKind = PlannedChangeKind.Consolidated,
                            Disposition = absCurrent.Disposition,
                            Reason = $"Consolidate stack into {primaryMaterialsRetainer.DisplayName}.",
                            IsProtected = absCurrent.IsProtected,
                            IsUserPinned = absCurrent.IsUserPinned,
                            StageInInventory3Plus = absCurrent.StageInInventory3Plus,
                            PreferredTargetLinearSlot = null,
                            ConsolidateIntoSlotKey = absCurrent.ConsolidateIntoSlotKey,
                        };
                    }
                }
            }

            bool TryEvictNonCraftingFromPrimary(int neededFree)
            {
                var currentFree = Math.Min(primaryMaterialsRetainer.EffectiveCapacity - plannedSlotsUsed[primaryId], primaryMaterialsRetainer.Capacity - plannedSlotsUsed[primaryId]);
                var deficit = neededFree - currentFree;
                if (deficit <= 0) return true;

                var evictCandidates = new List<(SlotEntry Slot, ItemMetadata? Meta, string GroupKey, bool ProhibitedMarket)>();
                foreach (var other in allSlots)
                {
                    if (!string.Equals(placements[other.SlotKey].TargetContainerId, primaryId, StringComparison.Ordinal)) continue;
                    if (IsLockedSlot(other) || PlayerInventoryPolicy.IsImmediateSalePlacement(placements[other.SlotKey])) continue;
                    if (curatedBySlotKey.TryGetValue(other.SlotKey, out var oc) && oc.Targets.Count > 0) continue;
                    metadataById.TryGetValue(other.Item.ItemId, out var om);
                    var og = om is null
                        ? StorageGroup.Miscellaneous
                        : StorageGroupResolver.Resolve(other.Item.ItemId, om.Name, om.UiCategoryName,
                            om.IsEquippable, settings.StorageGroups, om.SearchCategoryName,
                            om.ExchangesForDyeableGear, om.IsNormalRaidNonDyeableExchange);
                    if (IsCraftingMaterialItem(om, og)) continue;
                    var groupKey = GetCategoryCohesionKey(om, og) ?? NormalizeCategory(om?.UiCategoryName);
                    evictCandidates.Add((other, om, groupKey, IsProhibitedFromMarketStaging(other.Item, om, og)));
                }

                if (evictCandidates.Count < deficit) return false;

                var groupCounts = evictCandidates
                    .GroupBy(e => e.GroupKey, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                var orderedCandidates = evictCandidates
                    .OrderBy(e => groupCounts[e.GroupKey])
                    .ThenBy(e => e.GroupKey, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(e => e.Slot.Item.ItemId)
                    .ThenBy(e => e.Slot.SlotKey, StringComparer.Ordinal)
                    .ToList();

                // Dry-run destination assignment so we never evict items unless the entire batch can fit.
                var plannedEvictions = new List<(SlotEntry Slot, ItemMetadata? Meta, ContainerMeta Dest)>(deficit);
                var simUsed = new Dictionary<string, int>(StringComparer.Ordinal);
                var simUnique = new Dictionary<string, HashSet<uint>>(StringComparer.Ordinal);
                foreach (var cand in orderedCandidates)
                {
                    if (plannedEvictions.Count >= deficit) break;
                    var evictDest = containerMeta.Values
                        .Where(c => c.Tier != StorageTier.Excluded
                            && c.Type == ContainerType.Retainer
                            && !string.Equals(c.ContainerId, primaryId, StringComparison.Ordinal)
                            && (!cand.ProhibitedMarket || !IsMarketStagingRetainer(c, settings))
                            && (plannedSlotsUsed[c.ContainerId] + simUsed.GetValueOrDefault(c.ContainerId)) < Math.Min(c.EffectiveCapacity, c.Capacity)
                            && !(cand.Meta?.IsUnique == true
                                && (plannedUniqueItemIds[c.ContainerId].Contains(cand.Slot.Item.ItemId)
                                    || (simUnique.TryGetValue(c.ContainerId, out var su) && su.Contains(cand.Slot.Item.ItemId)))))
                        .OrderByDescending(c => c.EffectiveCapacity - (plannedSlotsUsed[c.ContainerId] + simUsed.GetValueOrDefault(c.ContainerId)))
                        .ThenBy(c => c.Priority)
                        .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (evictDest is null) continue;
                    plannedEvictions.Add((cand.Slot, cand.Meta, evictDest));
                    simUsed[evictDest.ContainerId] = simUsed.GetValueOrDefault(evictDest.ContainerId) + 1;
                    if (cand.Meta?.IsUnique == true)
                    {
                        if (!simUnique.TryGetValue(evictDest.ContainerId, out var su))
                        {
                            su = [];
                            simUnique[evictDest.ContainerId] = su;
                        }
                        su.Add(cand.Slot.Item.ItemId);
                    }
                }

                if (plannedEvictions.Count < deficit) return false;

                foreach (var (slot, meta, dest) in plannedEvictions)
                {
                    MovePlacement(slot, meta, dest.ContainerId, $"Relocated to {dest.DisplayName} to make room for crafting materials.");
                }
                return true;
            }

            // Respect the retainer role's category share and secondary reservation when consolidating
            // crafting materials so the final layout never breaks the configured space balance.
            bool PrimaryAllowsCategory(ItemMetadata? meta)
            {
                var role = primaryMaterialsRetainer.Role;
                if (role is null || primaryMaterialsRetainer.EffectiveCapacity <= 0) return true;
                var uiCat = NormalizeCategory(meta?.UiCategoryName);
                var maxShare = Math.Clamp(role.MaxCategoryShare, 0.05, 1.0);
                if (maxShare < 1.0)
                {
                    var maxForCat = Math.Max(1, (int)Math.Floor(primaryMaterialsRetainer.EffectiveCapacity * maxShare));
                    var alreadyInCat = allSlots.Count(s =>
                        string.Equals(placements[s.SlotKey].TargetContainerId, primaryId, StringComparison.Ordinal)
                        && string.Equals(NormalizeCategory(metadataById.GetValueOrDefault(s.Item.ItemId)?.UiCategoryName), uiCat, StringComparison.OrdinalIgnoreCase));
                    if (alreadyInCat + 1 > maxForCat) return false;
                }

                var minSecShare = Math.Clamp(role.MinSecondaryShare, 0.0, 0.95);
                if (minSecShare > 0.0 && role.SecondaryCategories.Count > 0 && !role.SecondaryCategories.Contains(uiCat))
                {
                    var reservedSecondary = (int)Math.Ceiling(primaryMaterialsRetainer.EffectiveCapacity * minSecShare);
                    var currentSecondary = allSlots.Count(s =>
                        string.Equals(placements[s.SlotKey].TargetContainerId, primaryId, StringComparison.Ordinal)
                        && role.SecondaryCategories.Contains(NormalizeCategory(metadataById.GetValueOrDefault(s.Item.ItemId)?.UiCategoryName)));
                    var remainingFreeAfter = primaryMaterialsRetainer.EffectiveCapacity - (plannedSlotsUsed[primaryId] + 1);
                    if (remainingFreeAfter < Math.Max(0, reservedSecondary - currentSecondary)) return false;
                }

                return true;
            }

            void TryMoveMaterialBatch(List<(SlotEntry Slot, ItemMetadata Meta, string KindKey)> batch)
            {
                var remainingMembers = batch
                    .Where(m => !movedKeys.Contains(m.Slot.SlotKey) && PrimaryAllowsCategory(m.Meta))
                    .ToList();
                if (remainingMembers.Count == 0) return;

                var hasUniqueConflict = remainingMembers.Any(m => m.Meta.IsUnique && plannedUniqueItemIds[primaryId].Contains(m.Slot.Item.ItemId));
                if (hasUniqueConflict) return;

                if (!TryEvictNonCraftingFromPrimary(remainingMembers.Count)) return;

                foreach (var member in remainingMembers)
                {
                    if (!PrimaryAllowsCategory(member.Meta)) continue;
                    MoveSingleMaterial(member);
                }
            }

            // First try moving entire crafting material kinds together.
            foreach (var kindGroup in outsideMaterials
                .GroupBy(x => x.KindKey, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                TryMoveMaterialBatch(kindGroup.ToList());
            }

            // Second pass: if a kind was split across multiple outside containers and one container's chunk fits, move it.
            foreach (var chunk in outsideMaterials
                .Where(x => !movedKeys.Contains(x.Slot.SlotKey))
                .GroupBy(x => (ContainerId: placements[x.Slot.SlotKey].TargetContainerId, x.KindKey))
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key.KindKey, StringComparer.OrdinalIgnoreCase))
            {
                TryMoveMaterialBatch(chunk.ToList());
            }

            // Third pass: if free slots still remain in primaryMaterialsRetainer, fill them with any remaining outside materials.
            foreach (var member in outsideMaterials.Where(x => !movedKeys.Contains(x.Slot.SlotKey)))
            {
                if (!HasRegularSpace(primaryId, member.Meta, member.Slot.Item.ItemId)) break;
                if (!PrimaryAllowsCategory(member.Meta)) continue;
                MoveSingleMaterial(member);
            }
        }

        // 7h. Duck Bones always go together with Allagan Platinum Piece (or other Allagan gil piece) wherever it is.
        var allaganAnchorTarget = allSlots
            .Where(s => metadataById.TryGetValue(s.Item.ItemId, out var m)
                && m.Name.Contains("Allagan Platinum Piece", StringComparison.OrdinalIgnoreCase))
            .Select(s => placements[s.SlotKey].TargetContainerId)
            .FirstOrDefault()
            ?? allSlots
                .Where(s => metadataById.TryGetValue(s.Item.ItemId, out var m)
                    && StorageGroupResolver.IsAllaganGilPiece(m))
                .Select(s => placements[s.SlotKey].TargetContainerId)
                .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(allaganAnchorTarget)
            && containerMeta.TryGetValue(allaganAnchorTarget, out var allaganTargetMeta)
            && allaganTargetMeta.Tier != StorageTier.Excluded)
        {
            foreach (var slot in allSlots)
            {
                if (IsLockedSlot(slot)) continue;
                if (!metadataById.TryGetValue(slot.Item.ItemId, out var meta)) continue;
                if (!meta.Name.Contains("Duck Bones", StringComparison.OrdinalIgnoreCase)) continue;
                var currentTarget = placements[slot.SlotKey].TargetContainerId;
                if (string.Equals(currentTarget, allaganAnchorTarget, StringComparison.Ordinal)) continue;
                if (plannedSlotsUsed[allaganAnchorTarget] < allaganTargetMeta.Capacity
                    && (meta.IsUnique != true || !plannedUniqueItemIds[allaganAnchorTarget].Contains(slot.Item.ItemId)))
                {
                    MovePlacement(slot, meta, allaganAnchorTarget, $"Placed Duck Bones alongside Allagan Platinum in {allaganTargetMeta.DisplayName}.");
                }
            }
        }

        // 7i. Totems (BattleTotems: totems, raid books, normal raid exchange, weapon & gear coffers)
        // must NEVER end up separated across retainers when any single retainer can hold them all.
        var totemSlots = allSlots.Where(slot =>
        {
            if (IsLockedSlot(slot)) return false;
            if (PlayerInventoryPolicy.IsImmediateSalePlacement(placements[slot.SlotKey])) return false;
            if (curatedBySlotKey.TryGetValue(slot.SlotKey, out var cur) && cur.Targets.Count > 0) return false;
            if (!metadataById.TryGetValue(slot.Item.ItemId, out var meta)) return false;
            var group = StorageGroupResolver.Resolve(
                slot.Item.ItemId,
                meta.Name,
                meta.UiCategoryName,
                meta.IsEquippable,
                settings.StorageGroups,
                meta.SearchCategoryName,
                meta.ExchangesForDyeableGear,
                meta.IsNormalRaidNonDyeableExchange);
            return group == StorageGroup.BattleTotems;
        }).ToList();

        if (totemSlots.Count > 1
            && totemSlots.Select(s => placements[s.SlotKey].TargetContainerId).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            var totemCountByContainer = totemSlots
                .GroupBy(s => placements[s.SlotKey].TargetContainerId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var nonMarketRetainers = containerMeta.Values
                .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && !IsMarketStagingRetainer(c, settings))
                .ToList();
            if (nonMarketRetainers.Count == 0)
            {
                nonMarketRetainers = containerMeta.Values
                    .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer)
                    .ToList();
            }

            var electedTotemRetainer = nonMarketRetainers
                .OrderByDescending(c => c.EffectiveCapacity >= totemSlots.Count)
                .ThenByDescending(c => c.Role?.PreferredStorageGroups.Contains(StorageGroup.BattleTotems) == true)
                .ThenByDescending(c => (c.EffectiveCapacity - (plannedSlotsUsed[c.ContainerId] - totemCountByContainer.GetValueOrDefault(c.ContainerId))) >= totemSlots.Count)
                .ThenByDescending(c => totemCountByContainer.GetValueOrDefault(c.ContainerId))
                .ThenByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .FirstOrDefault();

            if (electedTotemRetainer is not null)
            {
                var totemHomeId = electedTotemRetainer.ContainerId;
                var outsideTotems = totemSlots
                    .Where(s => !string.Equals(placements[s.SlotKey].TargetContainerId, totemHomeId, StringComparison.Ordinal))
                    .ToList();

                // Evict non-totem, non-locked, non-curated items from totemHomeId if needed so ALL totems fit together.
                while (Math.Min(electedTotemRetainer.EffectiveCapacity - plannedSlotsUsed[totemHomeId], electedTotemRetainer.Capacity - plannedSlotsUsed[totemHomeId]) < outsideTotems.Count)
                {
                    var evictable = allSlots.FirstOrDefault(other =>
                    {
                        if (!string.Equals(placements[other.SlotKey].TargetContainerId, totemHomeId, StringComparison.Ordinal)) return false;
                        if (IsLockedSlot(other) || PlayerInventoryPolicy.IsImmediateSalePlacement(placements[other.SlotKey])) return false;
                        if (curatedBySlotKey.TryGetValue(other.SlotKey, out var oc) && oc.Targets.Count > 0) return false;
                        metadataById.TryGetValue(other.Item.ItemId, out var om);
                        var og = om is null
                            ? StorageGroup.Miscellaneous
                            : StorageGroupResolver.Resolve(other.Item.ItemId, om.Name, om.UiCategoryName,
                                om.IsEquippable, settings.StorageGroups, om.SearchCategoryName,
                                om.ExchangesForDyeableGear, om.IsNormalRaidNonDyeableExchange);
                        return og != StorageGroup.BattleTotems;
                    });

                    if (evictable is null) break;

                    metadataById.TryGetValue(evictable.Item.ItemId, out var evictMeta);
                    var evictGroup = evictMeta is null
                        ? StorageGroup.Miscellaneous
                        : StorageGroupResolver.Resolve(evictable.Item.ItemId, evictMeta.Name, evictMeta.UiCategoryName,
                            evictMeta.IsEquippable, settings.StorageGroups, evictMeta.SearchCategoryName,
                            evictMeta.ExchangesForDyeableGear, evictMeta.IsNormalRaidNonDyeableExchange);
                    var evictProhibitedMarket = IsProhibitedFromMarketStaging(evictable.Item, evictMeta, evictGroup);
                    var evictDest = containerMeta.Values
                        .Where(c => c.Tier != StorageTier.Excluded
                            && c.Type == ContainerType.Retainer
                            && !string.Equals(c.ContainerId, totemHomeId, StringComparison.Ordinal)
                            && (!evictProhibitedMarket || !IsMarketStagingRetainer(c, settings))
                            && HasRegularSpace(c.ContainerId, evictMeta, evictable.Item.ItemId))
                        .OrderByDescending(c => c.EffectiveCapacity - plannedSlotsUsed[c.ContainerId])
                        .ThenBy(c => c.Priority)
                        .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (evictDest is null) break;
                    MovePlacement(evictable, evictMeta, evictDest.ContainerId, $"Relocated to {evictDest.DisplayName} to keep all totems together.");
                }

                foreach (var slot in outsideTotems)
                {
                    metadataById.TryGetValue(slot.Item.ItemId, out var meta);
                    if (HasRegularSpace(totemHomeId, meta, slot.Item.ItemId))
                    {
                        MovePlacement(slot, meta, totemHomeId, $"Consolidated totems together in {electedTotemRetainer.DisplayName}.");
                    }
                }
            }
        }

        // 7j. All Cracked Clusters must be together on the emptiest between:
        // Market Staging retainer(s) and retainer(s) containing Materia.
        var crackedClusterSlots = allSlots.Where(slot =>
        {
            if (IsLockedSlot(slot)) return false;
            if (PlayerInventoryPolicy.IsImmediateSalePlacement(placements[slot.SlotKey])) return false;
            if (curatedBySlotKey.TryGetValue(slot.SlotKey, out var cur) && cur.Targets.Count > 0) return false;
            metadataById.TryGetValue(slot.Item.ItemId, out var meta);
            return StorageGroupResolver.IsCrackedCluster(meta);
        }).ToList();

        if (crackedClusterSlots.Count > 0)
        {
            var materiaRetainerIds = allSlots
                .Where(s => metadataById.TryGetValue(s.Item.ItemId, out var m) && StorageGroupResolver.IsMateriaItem(m))
                .Select(s => placements[s.SlotKey].TargetContainerId)
                .Where(id => containerMeta.TryGetValue(id, out var cm) && cm.Type == ContainerType.Retainer && cm.Tier != StorageTier.Excluded)
                .ToHashSet(StringComparer.Ordinal);

            var crackedCountByRetainer = crackedClusterSlots
                .GroupBy(s => placements[s.SlotKey].TargetContainerId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var candidateRetainers = containerMeta.Values
                .Where(c => c.Tier != StorageTier.Excluded
                    && c.Type == ContainerType.Retainer
                    && (IsMarketStagingRetainer(c, settings) || materiaRetainerIds.Contains(c.ContainerId)))
                .ToList();
            if (candidateRetainers.Count == 0)
            {
                candidateRetainers = containerMeta.Values
                    .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer)
                    .ToList();
            }

            var electedCrackedTarget = candidateRetainers
                .OrderByDescending(c => (c.EffectiveCapacity - Math.Max(0, plannedSlotsUsed[c.ContainerId] - crackedCountByRetainer.GetValueOrDefault(c.ContainerId))) >= crackedClusterSlots.Count)
                .ThenByDescending(c => c.EffectiveCapacity - Math.Max(0, plannedSlotsUsed[c.ContainerId] - crackedCountByRetainer.GetValueOrDefault(c.ContainerId)))
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .FirstOrDefault();

            if (electedCrackedTarget is not null)
            {
                foreach (var slot in crackedClusterSlots)
                {
                    var currentTarget = placements[slot.SlotKey].TargetContainerId;
                    if (string.Equals(currentTarget, electedCrackedTarget.ContainerId, StringComparison.Ordinal)) continue;
                    metadataById.TryGetValue(slot.Item.ItemId, out var meta);
                    if (HasRegularSpace(electedCrackedTarget.ContainerId, meta, slot.Item.ItemId))
                    {
                        MovePlacement(slot, meta, electedCrackedTarget.ContainerId, $"Consolidated Cracked Clusters into {electedCrackedTarget.DisplayName}.");
                    }
                }
            }
        }

        return moves;
    }

    private static List<string> EvaluateCraftingMaterialSpacePressure(
        List<SlotEntry> allSlots,
        Dictionary<string, PlannedItemPlacement> placements,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById,
        Dictionary<string, ContainerMeta> containerMeta,
        PlanningSettings settings,
        List<string> warnings)
    {
        var plannableRetainers = containerMeta.Values
            .Where(c => c.Type == ContainerType.Retainer && c.Tier != StorageTier.Excluded)
            .ToList();
        if (plannableRetainers.Count == 0)
        {
            return [];
        }

        var totalRetainerCapacity = plannableRetainers.Sum(r => r.EffectiveCapacity);
        if (totalRetainerCapacity <= 0)
        {
            return [];
        }

        var retainerIds = plannableRetainers.Select(r => r.ContainerId).ToHashSet(StringComparer.Ordinal);
        var usedRetainerSlots = placements.Values.Count(p => retainerIds.Contains(p.TargetContainerId));
        var craftingSlots = new List<(string SlotKey, ItemMetadata Meta, SpaceAllocationRank Rank)>();
        var craftingOverflowedRetainers = false;

        foreach (var slot in allSlots)
        {
            if (!metadataById.TryGetValue(slot.Item.ItemId, out var meta)) continue;
            var group = StorageGroupResolver.Resolve(
                slot.Item.ItemId,
                meta.Name,
                meta.UiCategoryName,
                meta.IsEquippable,
                settings.StorageGroups,
                meta.SearchCategoryName,
                meta.ExchangesForDyeableGear,
                meta.IsNormalRaidNonDyeableExchange);
            if (!IsCraftingMaterialItem(meta, group)) continue;

            var rank = SpaceAllocationImportance.Evaluate(meta, settings.CurrentItemLevel, settings.StorageGroups);
            craftingSlots.Add((slot.SlotKey, meta, rank));

            if (placements.TryGetValue(slot.SlotKey, out var placement)
                && !retainerIds.Contains(placement.TargetContainerId)
                && !placement.IsProtected)
            {
                craftingOverflowedRetainers = true;
            }
        }

        var utilization = (double)usedRetainerSlots / totalRetainerCapacity;
        var craftingShare = (double)craftingSlots.Count / totalRetainerCapacity;
        var isTight = craftingOverflowedRetainers || (utilization >= 0.85 && craftingShare >= 0.35);
        if (!isTight || craftingSlots.Count == 0)
        {
            return [];
        }

        var candidates = craftingSlots
            .Where(c => c.Rank.IsLowImportance)
            .OrderBy(c => c.Rank, SpaceAllocationImportance.DecisionLimboComparer)
            .ThenBy(c => c.Meta.VendorSellPrice)
            .ThenBy(c => c.SlotKey, StringComparer.Ordinal)
            .Select(c => c.SlotKey)
            .ToList();

        if (candidates.Count > 0)
        {
            warnings.Add($"Retainer space is tight relative to crafting materials ({craftingSlots.Count} material stack(s) across {plannableRetainers.Count} retainer(s), {utilization:P0} full). Consider pruning {candidates.Count} low-value crafting material(s) (vendor-buyable or low-level gatherables).");
        }

        return candidates;
    }

    private static Dictionary<string, List<string>> PlanRetainerCategoryHomes(
        List<MovableSlot> movableSlots,
        Dictionary<string, ContainerMeta> containers,
        PlanningSettings settings,
        Dictionary<string, int> fixedSlotsUsed,
        Dictionary<string, Dictionary<string, int>> fixedCategorySlots,
        Dictionary<string, Dictionary<StorageGroup, int>> fixedGroupSlots,
        Dictionary<string, int> fixedSecondarySlots,
        Dictionary<string, Dictionary<string, int>> fixedCohesionSlots)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var storageContainers = containers.Values
            .Where(c => c.Tier != StorageTier.Excluded
                && c.Type is ContainerType.Retainer or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag or ContainerType.PlayerInventory)
            .ToList();
        if (storageContainers.Count <= 1)
        {
            return result;
        }

        var reservedUsed = storageContainers.ToDictionary(r => r.ContainerId, r => fixedSlotsUsed.GetValueOrDefault(r.ContainerId), StringComparer.Ordinal);
        var reservedCatSlots = storageContainers.ToDictionary(
            r => r.ContainerId,
            r => new Dictionary<string, int>(fixedCategorySlots[r.ContainerId], StringComparer.OrdinalIgnoreCase),
            StringComparer.Ordinal);
        var reservedSecondary = storageContainers.ToDictionary(r => r.ContainerId, r => fixedSecondarySlots.GetValueOrDefault(r.ContainerId), StringComparer.Ordinal);
        var anchorCohesionCounts = storageContainers.ToDictionary(
            r => r.ContainerId,
            r => new Dictionary<string, int>(fixedCohesionSlots[r.ContainerId], StringComparer.OrdinalIgnoreCase),
            StringComparer.Ordinal);
        var craftingMaterialCounts = storageContainers.ToDictionary(
            r => r.ContainerId,
            r => fixedGroupSlots[r.ContainerId].Where(kv => StorageGroupResolver.IsCraftingMaterialGroup(kv.Key)).Sum(kv => kv.Value),
            StringComparer.Ordinal);
        var marketableCounts = storageContainers.ToDictionary(
            r => r.ContainerId,
            r => fixedGroupSlots[r.ContainerId].GetValueOrDefault(StorageGroup.MarketStaging),
            StringComparer.Ordinal);

        void ReserveSingle(string containerId, MovableSlot slot, bool countsAsCategoryAnchor)
        {
            if (!reservedUsed.ContainsKey(containerId))
            {
                return;
            }

            var uiCat = NormalizeCategory(slot.Metadata?.UiCategoryName);
            reservedUsed[containerId]++;
            reservedCatSlots[containerId][uiCat] = reservedCatSlots[containerId].GetValueOrDefault(uiCat) + 1;
            if (containers[containerId].Role?.SecondaryCategories.Contains(uiCat) == true)
            {
                reservedSecondary[containerId]++;
            }

            if (IsCraftingMaterialItem(slot.Metadata, slot.StorageGroup))
            {
                craftingMaterialCounts[containerId]++;
            }

            if (IsMarketableItem(slot.Decision, slot.StorageGroup))
            {
                marketableCounts[containerId]++;
            }

            if (countsAsCategoryAnchor && slot.CohesionKey is not null)
            {
                var map = anchorCohesionCounts[containerId];
                map[slot.CohesionKey] = map.GetValueOrDefault(slot.CohesionKey) + 1;
            }
        }

        // Higher-priority items (pins and curated rules) reserve retainer space first.
        // Curated items do not anchor generic category cohesion so specialized rules
        // (e.g., OldContentRetainer / LastRetainer) do not pull unrelated items away.
        foreach (var m in movableSlots)
        {
            if (!string.IsNullOrWhiteSpace(m.PinnedContainerId))
            {
                ReserveSingle(m.PinnedContainerId, m, countsAsCategoryAnchor: true);
                continue;
            }

            if (m.CuratedTargets is { } curated)
            {
                var targetId = curated.FirstOrDefault(id =>
                    containers.TryGetValue(id, out var cm)
                    && cm.Tier != StorageTier.Excluded
                    && (reservedUsed.TryGetValue(id, out var u) ? u : fixedSlotsUsed.GetValueOrDefault(id)) < cm.EffectiveCapacity);
                if (targetId is not null)
                {
                    ReserveSingle(targetId, m, countsAsCategoryAnchor: false);
                }
            }
        }

        var groupsByKey = new Dictionary<string, List<MovableSlot>>(StringComparer.OrdinalIgnoreCase);
        var candidatePoolByKey = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in movableSlots)
        {
            if (!string.IsNullOrWhiteSpace(m.PinnedContainerId)
                || m.CuratedTargets is not null
                || m.CohesionKey is null)
            {
                continue;
            }

            var baseCandidates = BuildCandidateContainerIds(m, containers, settings);
            if (baseCandidates.Count == 0)
            {
                continue;
            }

            if (!groupsByKey.TryGetValue(m.CohesionKey, out var list))
            {
                list = [];
                groupsByKey[m.CohesionKey] = list;
                candidatePoolByKey[m.CohesionKey] = new HashSet<string>(StringComparer.Ordinal);
            }
            list.Add(m);
            foreach (var cid in baseCandidates)
            {
                if (reservedUsed.ContainsKey(cid))
                {
                    candidatePoolByKey[m.CohesionKey].Add(cid);
                }
            }
        }

        if (groupsByKey.Count == 0)
        {
            return result;
        }

        static int EstimateSlotDemand(List<MovableSlot> members)
        {
            var demand = 0;
            foreach (var grp in members.GroupBy(m =>
                string.IsNullOrEmpty(m.Slot.Item.IdentityKey)
                    ? $"item:{m.Slot.Item.ItemId}:{(m.Slot.Item.IsHq ? 1 : 0)}"
                    : m.Slot.Item.IdentityKey, StringComparer.Ordinal))
            {
                var stackList = grp.ToList();
                var maxStack = stackList[0].Metadata?.StackSize ?? 1;
                var isPlainStackable = maxStack > 1
                    && stackList[0].Slot.Item.IdentityKey.StartsWith("stack:", StringComparison.Ordinal);
                if (isPlainStackable && stackList.Count > 1)
                {
                    var totalQty = stackList.Sum(x => x.Slot.Item.Quantity);
                    demand += (totalQty + maxStack - 1) / maxStack;
                }
                else
                {
                    demand += stackList.Count;
                }
            }
            return demand;
        }

        var generalHousingCounts = storageContainers.ToDictionary(
            r => r.ContainerId,
            r => fixedCohesionSlots[r.ContainerId]
                .Where(kv => kv.Key.StartsWith("housing:", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(kv.Key, "housing:Fixtures", StringComparison.OrdinalIgnoreCase))
                .Sum(kv => kv.Value),
            StringComparer.Ordinal);
        var totemCounts = storageContainers.ToDictionary(
            r => r.ContainerId,
            r => fixedGroupSlots[r.ContainerId].GetValueOrDefault(StorageGroup.BattleTotems),
            StringComparer.Ordinal);
        var hasNonMarketRetainer = storageContainers.Any(c => c.Type == ContainerType.Retainer && !IsMarketStagingRetainer(c, settings));

        var plannedGroups = new List<(
            string Key,
            string UiCategory,
            bool IsMateria,
            bool IsFieldOps,
            bool IsGeneralHousing,
            bool IsFixtures,
            bool IsCraftingGroup,
            bool IsBattleTotems,
            bool IsMagickedPrism,
            bool IsChocoboFood,
            bool IsMarketPriority,
            bool ProhibitedFromMarket,
            int MarketableMemberCount,
            int DemandSlots,
            StorageTier PreferredTier,
            bool PreferRetainerType,
            int MaxRoleScore,
            List<ContainerMeta> EligibleContainers,
            Dictionary<string, int> RoleScores,
            Dictionary<string, int> CurrentCounts)>();

        foreach (var (key, members) in groupsByKey)
        {
            var isMateria = string.Equals(key, $"group:{StorageGroup.Materia}", StringComparison.OrdinalIgnoreCase);
            var isFieldOps = key.StartsWith("fieldops:", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, $"group:{StorageGroup.FieldOperations}", StringComparison.OrdinalIgnoreCase);
            var isFixtures = string.Equals(key, "housing:Fixtures", StringComparison.OrdinalIgnoreCase);
            var isGeneralHousing = key.StartsWith("housing:", StringComparison.OrdinalIgnoreCase) && !isFixtures;
            var isBattleTotems = string.Equals(key, $"group:{StorageGroup.BattleTotems}", StringComparison.OrdinalIgnoreCase);
            var isMagickedPrism = string.Equals(key, "group:MagickedPrisms", StringComparison.OrdinalIgnoreCase);
            var isChocoboFood = string.Equals(key, "group:ChocoboFood", StringComparison.OrdinalIgnoreCase);
            var isMarketPriority = string.Equals(key, "group:MarketPriorityCurrency", StringComparison.OrdinalIgnoreCase);
            var isCraftingGroup = members.Any(m => IsCraftingMaterialItem(m.Metadata, m.StorageGroup));
            var prohibitedFromMarket = isFieldOps || members.All(m => IsProhibitedFromMarketStaging(m.Slot.Item, m.Metadata, m.StorageGroup));

            var eligibleIds = candidatePoolByKey[key];
            var eligibleContainers = storageContainers
                .Where(c => eligibleIds.Contains(c.ContainerId))
                .ToList();
            if (isMateria || isFieldOps || isGeneralHousing || isFixtures || isCraftingGroup)
            {
                var retainersOnly = eligibleContainers.Where(c => c.Type == ContainerType.Retainer).ToList();
                if (retainersOnly.Count > 0)
                {
                    eligibleContainers = retainersOnly;
                }
            }
            if (isBattleTotems)
            {
                var allowedForTotems = eligibleContainers.Where(c => !IsProhibitedFromSaddlebag(c, members[0].Metadata, StorageGroup.BattleTotems)).ToList();
                if (allowedForTotems.Count > 0)
                {
                    eligibleContainers = allowedForTotems;
                }
            }
            if (prohibitedFromMarket && hasNonMarketRetainer)
            {
                var nonMarket = eligibleContainers.Where(c => !IsMarketStagingRetainer(c, settings)).ToList();
                if (nonMarket.Count > 0)
                {
                    eligibleContainers = nonMarket;
                }
            }
            if (eligibleContainers.Count == 0)
            {
                continue;
            }

            var demand = EstimateSlotDemand(members);
            var representativeUiCat = NormalizeCategory(members[0].Metadata?.UiCategoryName);
            var marketableMemberCount = members.Count(m => IsMarketableItem(m.Decision, m.StorageGroup));
            var roleScores = new Dictionary<string, int>(StringComparer.Ordinal);
            var currentCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var maxRoleScore = 0;

            foreach (var r in eligibleContainers)
            {
                var bestRole = 0;
                foreach (var m in members)
                {
                    var score = ScoreRoleMatch(
                        r.Role,
                        m.Decision?.Action ?? ItemDisposition.Keep,
                        NormalizeCategory(m.Metadata?.UiCategoryName),
                        m.StorageGroup,
                        m.HeuristicCategoryId);
                    if (score > bestRole)
                    {
                        bestRole = score;
                    }
                }
                if (isFieldOps && IsFieldOperationsRetainer(r, settings))
                {
                    bestRole += 25;
                }
                if (isMarketPriority && IsMarketStagingRetainer(r, settings))
                {
                    bestRole += 30;
                }
                roleScores[r.ContainerId] = bestRole;
                if (bestRole > maxRoleScore)
                {
                    maxRoleScore = bestRole;
                }

                var count = members.Count(m => string.Equals(m.Container.ContainerId, r.ContainerId, StringComparison.Ordinal))
                    + anchorCohesionCounts[r.ContainerId].GetValueOrDefault(key);
                if (isMarketPriority)
                {
                    count += members.Count(m => StorageGroupResolver.IsAllaganGilPiece(m.Metadata)
                        && string.Equals(m.Container.ContainerId, r.ContainerId, StringComparison.Ordinal)) * 5;
                }
                currentCounts[r.ContainerId] = count;
            }

            var allPlayerBag = !isMateria && !isFieldOps && !isBattleTotems && !isGeneralHousing && !isFixtures && !isCraftingGroup && !isChocoboFood && members.All(m =>
            {
                var baseCands = BuildCandidateContainerIds(m, containers, settings);
                return baseCands.Count > 0 && containers[baseCands[0]].Type == ContainerType.PlayerInventory;
            });
            var allSaddlebag = !isMateria && !isFieldOps && !isBattleTotems && !isGeneralHousing && !isFixtures && !isCraftingGroup && !allPlayerBag && (isChocoboFood || members.All(m =>
            {
                var baseCands = BuildCandidateContainerIds(m, containers, settings);
                return baseCands.Count > 0 && containers[baseCands[0]].Tier == StorageTier.Tier0_5_Saddlebag;
            }));
            var allPaid = members.All(m => (m.Decision?.Action ?? ItemDisposition.Keep) == ItemDisposition.MoveToPaidRetainer);
            var preferredTier = allPlayerBag
                ? StorageTier.Tier0_PlayerInventory
                : allSaddlebag
                    ? StorageTier.Tier0_5_Saddlebag
                    : allPaid
                        ? StorageTier.Tier2_PaidRetainer
                        : StorageTier.Tier1_FreeRetainer;
            var preferRetainerType = isMateria || isFieldOps || isBattleTotems || isGeneralHousing || isFixtures || isCraftingGroup || isMarketPriority || preferredTier is StorageTier.Tier1_FreeRetainer or StorageTier.Tier2_PaidRetainer;

            plannedGroups.Add((key, representativeUiCat, isMateria, isFieldOps, isGeneralHousing, isFixtures, isCraftingGroup, isBattleTotems, isMagickedPrism, isChocoboFood, isMarketPriority, prohibitedFromMarket, marketableMemberCount, demand, preferredTier, preferRetainerType, maxRoleScore, eligibleContainers, roleScores, currentCounts));
        }

        int AvailableCapacityForGroup(ContainerMeta r, string uiCat, bool ignoreCategoryShareCap = false)
        {
            var free = Math.Max(0, r.EffectiveCapacity - reservedUsed[r.ContainerId]);
            var role = r.Role;
            if (role is null || r.EffectiveCapacity <= 0)
            {
                return free;
            }

            var minSecShare = Math.Clamp(role.MinSecondaryShare, 0.0, 0.95);
            if (minSecShare > 0.0 && role.SecondaryCategories.Count > 0 && !role.SecondaryCategories.Contains(uiCat))
            {
                var reservedSec = (int)Math.Ceiling(r.EffectiveCapacity * minSecShare);
                var neededSec = Math.Max(0, reservedSec - reservedSecondary[r.ContainerId]);
                free = Math.Max(0, free - neededSec);
            }

            if (!ignoreCategoryShareCap)
            {
                var maxShare = Math.Clamp(role.MaxCategoryShare, 0.05, 1.0);
                if (maxShare < 1.0)
                {
                    var maxForCat = Math.Max(1, (int)Math.Floor(r.EffectiveCapacity * maxShare));
                    var alreadyInCat = reservedCatSlots[r.ContainerId].GetValueOrDefault(uiCat);
                    free = Math.Min(free, Math.Max(0, maxForCat - alreadyInCat));
                }
            }

            return free;
        }

        // First-Fit Decreasing: assign explicit role-matched categories first, then crafting/marketable/totems
        // before Materia, Magicked Prisms, and Chocobo Food so they see which retainers hold crafting materials,
        // marketable items, or totems/books/coffers.
        foreach (var g in plannedGroups
            .OrderByDescending(x => x.MaxRoleScore)
            .ThenByDescending(x => x.IsCraftingGroup)
            .ThenBy(x => (x.IsMateria || x.IsMagickedPrism || x.IsChocoboFood) && x.MaxRoleScore == 0)
            .ThenByDescending(x => x.DemandSlots)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            List<ContainerMeta> ranked;
            if (g.IsMateria)
            {
                bool IsCraftingRich(ContainerMeta r)
                    => HasCraftingRole(r.Role) || craftingMaterialCounts[r.ContainerId] > 0;

                ranked = g.EligibleContainers
                    .OrderByDescending(r => g.RoleScores[r.ContainerId])
                    .ThenByDescending(r => r.Type == ContainerType.Retainer)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory, ignoreCategoryShareCap: true) >= g.DemandSlots)
                    .ThenBy(r => IsCraftingRich(r))
                    .ThenByDescending(r => IsMarketStagingRetainer(r, settings))
                    .ThenByDescending(r => marketableCounts[r.ContainerId])
                    .ThenBy(r => craftingMaterialCounts[r.ContainerId])
                    .ThenByDescending(r => g.CurrentCounts[r.ContainerId])
                    .ThenByDescending(r => r.Tier == g.PreferredTier)
                    .ThenBy(r => r.Tier)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory, ignoreCategoryShareCap: true) >= g.DemandSlots
                        ? 0
                        : AvailableCapacityForGroup(r, g.UiCategory, ignoreCategoryShareCap: true))
                    .ThenBy(r => r.Priority)
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .ToList();
            }
            else if (g.IsMagickedPrism)
            {
                bool HasTotems(ContainerMeta r)
                    => totemCounts[r.ContainerId] > 0
                        || r.Role?.PreferredStorageGroups.Contains(StorageGroup.BattleTotems) == true;

                ranked = g.EligibleContainers
                    .OrderBy(r => HasTotems(r))
                    .ThenBy(r => g.ProhibitedFromMarket && IsMarketStagingRetainer(r, settings))
                    .ThenByDescending(r => g.RoleScores[r.ContainerId])
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots)
                    .ThenByDescending(r => g.CurrentCounts[r.ContainerId])
                    .ThenBy(r => r.Tier)
                    .ThenBy(r => r.Priority)
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .ToList();
            }
            else if (g.IsChocoboFood)
            {
                bool IsMaterialsRetainer(ContainerMeta r)
                    => r.Type == ContainerType.Retainer && (HasCraftingRole(r.Role) || craftingMaterialCounts[r.ContainerId] > 0);

                ranked = g.EligibleContainers
                    .OrderByDescending(r => r.Type == ContainerType.Saddlebag || IsMaterialsRetainer(r))
                    .ThenByDescending(r => r.Type == ContainerType.Saddlebag)
                    .ThenByDescending(r => craftingMaterialCounts[r.ContainerId])
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots)
                    .ThenByDescending(r => g.CurrentCounts[r.ContainerId])
                    .ThenBy(r => r.Priority)
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .ToList();
            }
            else if (g.IsFieldOps)
            {
                ranked = g.EligibleContainers
                    .OrderBy(r => IsMarketStagingRetainer(r, settings))
                    .ThenByDescending(r => IsFieldOperationsRetainer(r, settings))
                    .ThenByDescending(r => g.RoleScores[r.ContainerId])
                    .ThenByDescending(r => r.Type == ContainerType.Retainer)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory, ignoreCategoryShareCap: true) >= g.DemandSlots)
                    .ThenByDescending(r => g.CurrentCounts[r.ContainerId])
                    .ThenByDescending(r => r.Tier == g.PreferredTier)
                    .ThenBy(r => r.Tier)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory, ignoreCategoryShareCap: true) >= g.DemandSlots
                        ? 0
                        : AvailableCapacityForGroup(r, g.UiCategory, ignoreCategoryShareCap: true))
                    .ThenBy(r => r.Priority)
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .ToList();
            }
            else if (g.IsGeneralHousing)
            {
                ranked = g.EligibleContainers
                    .OrderBy(r => g.ProhibitedFromMarket && IsMarketStagingRetainer(r, settings))
                    .ThenByDescending(r => g.RoleScores[r.ContainerId])
                    .ThenByDescending(r => r.Type == ContainerType.Retainer)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots)
                    .ThenByDescending(r => generalHousingCounts[r.ContainerId])
                    .ThenByDescending(r => g.CurrentCounts[r.ContainerId])
                    .ThenByDescending(r => r.Tier == g.PreferredTier)
                    .ThenBy(r => r.Tier)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots ? 0 : AvailableCapacityForGroup(r, g.UiCategory))
                    .ThenBy(r => r.Priority)
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .ToList();
            }
            else
            {
                ranked = g.EligibleContainers
                    .OrderBy(r => g.ProhibitedFromMarket && IsMarketStagingRetainer(r, settings))
                    .ThenByDescending(r => g.RoleScores[r.ContainerId])
                    .ThenByDescending(r => g.PreferRetainerType ? r.Type == ContainerType.Retainer : r.Tier == g.PreferredTier)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots)
                    .ThenByDescending(r => g.IsCraftingGroup ? craftingMaterialCounts[r.ContainerId] : 0)
                    .ThenByDescending(r => g.CurrentCounts[r.ContainerId])
                    .ThenByDescending(r => r.Tier == g.PreferredTier)
                    .ThenBy(r => r.Tier)
                    .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots ? 0 : AvailableCapacityForGroup(r, g.UiCategory))
                    .ThenBy(r => r.Priority)
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .ToList();
            }

            result[g.Key] = ranked.Select(r => r.ContainerId).ToList();

            var remaining = g.DemandSlots;
            var remainingMarketable = g.MarketableMemberCount;
            foreach (var r in ranked)
            {
                if (remaining <= 0)
                {
                    break;
                }

                var take = Math.Min(remaining, AvailableCapacityForGroup(r, g.UiCategory, ignoreCategoryShareCap: g.IsMateria || g.IsFieldOps || g.IsMarketPriority || g.IsBattleTotems));
                if (take <= 0)
                {
                    continue;
                }

                reservedUsed[r.ContainerId] += take;
                reservedCatSlots[r.ContainerId][g.UiCategory] = reservedCatSlots[r.ContainerId].GetValueOrDefault(g.UiCategory) + take;
                if (r.Role?.SecondaryCategories.Contains(g.UiCategory) == true)
                {
                    reservedSecondary[r.ContainerId] += take;
                }
                if (g.IsCraftingGroup)
                {
                    craftingMaterialCounts[r.ContainerId] += take;
                }
                if (g.IsGeneralHousing)
                {
                    generalHousingCounts[r.ContainerId] += take;
                }
                if (g.IsBattleTotems)
                {
                    totemCounts[r.ContainerId] += take;
                }
                if (remainingMarketable > 0)
                {
                    var takeMarket = Math.Min(take, remainingMarketable);
                    marketableCounts[r.ContainerId] += takeMarket;
                    remainingMarketable -= takeMarket;
                }
                remaining -= take;
            }
        }

        return result;
    }

    private static List<string> BuildCandidateContainerIds(
        MovableSlot slot,
        Dictionary<string, ContainerMeta> containers,
        PlanningSettings settings,
        Dictionary<string, Dictionary<string, int>>? plannedCategorySlots = null,
        Dictionary<string, Dictionary<StorageGroup, int>>? plannedGroupSlots = null,
        IReadOnlyDictionary<string, int>? housingByRetainer = null,
        IReadOnlyDictionary<string, List<string>>? categoryHomeRetainers = null)
    {
        if (!string.IsNullOrWhiteSpace(slot.PinnedContainerId)
            && containers.TryGetValue(slot.PinnedContainerId, out var pinned)
            && pinned.Tier != StorageTier.Excluded)
        {
            return [pinned.ContainerId];
        }

        if (slot.CuratedTargets is { } curated)
            return curated.Where(id => containers.TryGetValue(id, out var c) && c.Tier != StorageTier.Excluded)
                .Append(slot.Container.ContainerId).Distinct(StringComparer.Ordinal).ToList();

        var disp = slot.Decision?.Action ?? ItemDisposition.Keep;
        var uiCat = NormalizeCategory(slot.Metadata?.UiCategoryName);
        var storageGroup = slot.StorageGroup;
        var isMarketPriorityCurrency = StorageGroupResolver.IsMarketPriorityCurrencyItem(slot.Metadata);
        var isProhibitedFromMarket = IsProhibitedFromMarketStaging(slot.Slot.Item, slot.Metadata, storageGroup);
        var allowsPlayerBag = PlayerInventoryPolicy.IsQuickAccessSuitable(slot.Metadata, storageGroup, settings.EssentialItemIds);
        var usageScore = slot.UsageProfile is { Confidence: >= 0.35f } u ? u.UsageScore : (double?)null;

        if (isMarketPriorityCurrency)
        {
            var marketRetainers = containers.Values
                .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && IsMarketStagingRetainer(c, settings))
                .OrderBy(c => c.Tier)
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .Select(c => c.ContainerId)
                .ToList();
            if (marketRetainers.Count > 0)
            {
                var fallback = containers.Values
                    .Where(c => c.Tier != StorageTier.Excluded && c.Type == ContainerType.Retainer && !marketRetainers.Contains(c.ContainerId, StringComparer.Ordinal))
                    .OrderBy(c => c.Tier)
                    .ThenBy(c => c.Priority)
                    .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                    .Select(c => c.ContainerId);
                return marketRetainers.Concat(fallback).ToList();
            }
        }

        var preferredTiers = StorageGroupResolver.IsChocoboFood(slot.Metadata)
            ? new[] { StorageTier.Tier0_5_Saddlebag, StorageTier.Tier1_FreeRetainer, StorageTier.Tier2_PaidRetainer }
            : storageGroup is StorageGroup.Materia or StorageGroup.FieldOperations
                ? new[] { StorageTier.Tier1_FreeRetainer, StorageTier.Tier2_PaidRetainer }
                : disp switch
            {
                ItemDisposition.KeepAccessible => allowsPlayerBag
                    ? new[] { StorageTier.Tier0_PlayerInventory, StorageTier.Tier0_5_Saddlebag, StorageTier.Tier1_FreeRetainer }
                    : new[] { StorageTier.Tier0_5_Saddlebag, StorageTier.Tier1_FreeRetainer, StorageTier.Tier2_PaidRetainer },
                ItemDisposition.MoveToSaddlebag => allowsPlayerBag
                    ? new[] { StorageTier.Tier0_5_Saddlebag, StorageTier.Tier0_PlayerInventory, StorageTier.Tier1_FreeRetainer }
                    : new[] { StorageTier.Tier0_5_Saddlebag, StorageTier.Tier1_FreeRetainer },
                ItemDisposition.PrepareForMarketBoard => new[] { StorageTier.Tier1_FreeRetainer, StorageTier.Tier2_PaidRetainer },
                ItemDisposition.MoveToFreeRetainer => usageScore is >= 0.65 && allowsPlayerBag
                    ? new[] { StorageTier.Tier0_5_Saddlebag, StorageTier.Tier1_FreeRetainer, StorageTier.Tier2_PaidRetainer }
                    : new[] { StorageTier.Tier1_FreeRetainer, StorageTier.Tier2_PaidRetainer },
                ItemDisposition.MoveToPaidRetainer => settings.AllowPaidRetainerFallbackToFree
                    ? new[] { StorageTier.Tier2_PaidRetainer, StorageTier.Tier1_FreeRetainer }
                    : new[] { StorageTier.Tier2_PaidRetainer },
                _ => new[] { StorageTier.Tier1_FreeRetainer, StorageTier.Tier2_PaidRetainer, StorageTier.Tier0_5_Saddlebag },
            };

        var ordered = new List<string>();
        if (InventoryHeuristicEngine.CanAssignToReceiver(slot.HeuristicCategoryId))
        {
            ordered.AddRange(containers.Values
                .Where(c => c.Tier != StorageTier.Excluded
                    && c.Role?.PreferredHeuristicCategories.Contains(slot.HeuristicCategoryId) == true)
                .OrderBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .Select(c => c.ContainerId));
            ordered.AddRange(containers.Values
                .Where(c => c.Tier != StorageTier.Excluded
                    && c.Role?.SecondaryHeuristicCategories.Contains(slot.HeuristicCategoryId) == true)
                .OrderBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .Select(c => c.ContainerId));
        }

        foreach (var tier in preferredTiers)
        {
            if (tier == StorageTier.Tier0_PlayerInventory && !allowsPlayerBag)
            {
                continue;
            }

            var matching = containers.Values
                .Where(c => c.Tier == tier)
                .OrderByDescending(c => ScoreRoleMatch(c.Role, disp, uiCat, storageGroup, slot.HeuristicCategoryId)
                    + ScoreCategoryAffinity(c.ContainerId, uiCat, plannedCategorySlots)
                    + ScoreGroupAffinity(c.ContainerId, storageGroup, plannedGroupSlots))
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .Select(c => c.ContainerId);

            ordered.AddRange(matching);
        }

        var distinct = ordered.Distinct(StringComparer.Ordinal).ToList();
        if (isProhibitedFromMarket)
        {
            var nonMarket = distinct.Where(id => !IsMarketStagingRetainer(containers[id], settings)).ToList();
            if (nonMarket.Count > 0)
            {
                distinct = nonMarket;
            }
        }

        var nonSaddlebag = distinct.Where(id => !IsProhibitedFromSaddlebag(containers[id], slot.Metadata, storageGroup)).ToList();
        if (nonSaddlebag.Count > 0)
        {
            distinct = nonSaddlebag;
        }

        if (categoryHomeRetainers is not null
            && slot.CohesionKey is not null
            && categoryHomeRetainers.TryGetValue(slot.CohesionKey, out var homeOrder)
            && homeOrder.Count > 0)
        {
            var orderedByHome = new List<string>(distinct.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var homeId in homeOrder)
            {
                if (containers.TryGetValue(homeId, out var homeMeta)
                    && homeMeta.Tier != StorageTier.Excluded
                    && (homeMeta.Type != ContainerType.PlayerInventory || allowsPlayerBag)
                    && (!isProhibitedFromMarket || !IsMarketStagingRetainer(homeMeta, settings) || distinct.All(id => IsMarketStagingRetainer(containers[id], settings)))
                    && (!IsProhibitedFromSaddlebag(homeMeta, slot.Metadata, storageGroup) || distinct.All(id => IsProhibitedFromSaddlebag(containers[id], slot.Metadata, storageGroup)))
                    && seen.Add(homeId))
                {
                    orderedByHome.Add(homeId);
                }
            }
            foreach (var id in distinct)
            {
                if (seen.Add(id))
                {
                    orderedByHome.Add(id);
                }
            }

            return orderedByHome;
        }

        if (storageGroup == StorageGroup.Housing && StorageGroupResolver.ResolveHousingSubCluster(slot.Metadata) != HousingSubCluster.Fixtures)
        {
            // Prefer an existing housing retainer, while respecting configured housing roles
            // and the free/paid tier order. Capacity checks still allow overflow elsewhere.
            var housingTargets = distinct.Where(id => containers[id].Type == ContainerType.Retainer)
                .OrderBy(id => containers[id].Tier)
                .ThenByDescending(id => containers[id].Role?.PreferredStorageGroups.Contains(StorageGroup.Housing) == true)
                .ThenByDescending(id => housingByRetainer?.GetValueOrDefault(id) ?? 0)
                .ThenBy(id => containers[id].Priority)
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToList();
            return housingTargets.Concat(distinct.Where(id => containers[id].Type != ContainerType.Retainer)).ToList();
        }
        return distinct;
    }

    private static int ScoreCategoryAffinity(
        string containerId,
        string uiCat,
        Dictionary<string, Dictionary<string, int>>? plannedCategorySlots)
    {
        if (plannedCategorySlots is null
            || string.IsNullOrEmpty(uiCat)
            || string.Equals(uiCat, "Uncategorized", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return plannedCategorySlots.TryGetValue(containerId, out var catMap) && catMap.GetValueOrDefault(uiCat) > 0
            ? 2
            : 0;
    }

    private static int ScoreGroupAffinity(
        string containerId,
        StorageGroup group,
        Dictionary<string, Dictionary<StorageGroup, int>>? plannedGroupSlots)
    {
        if (plannedGroupSlots is null || group == StorageGroup.Miscellaneous)
        {
            return 0;
        }

        return plannedGroupSlots.TryGetValue(containerId, out var groupMap) && groupMap.GetValueOrDefault(group) > 0
            ? 2
            : 0;
    }

    private static int ScoreRoleMatch(RetainerRoleConfig? role, ItemDisposition disp, string uiCat, StorageGroup storageGroup, string heuristicCategoryId)
    {
        if (role is null)
        {
            return 0;
        }

        var score = 0;
        if (role.PreferredStorageGroups.Contains(storageGroup))
        {
            score += 5;
        }
        else if (role.SecondaryStorageGroups.Contains(storageGroup))
        {
            score += 3;
        }

        if (!string.IsNullOrEmpty(uiCat) && role.PreferredUiCategories.Contains(uiCat))
        {
            score += 4;
        }
        else if (!string.IsNullOrEmpty(uiCat) && role.SecondaryCategories.Contains(uiCat))
        {
            score += 2;
        }

        if (role.PreferredDispositions.Contains(disp))
        {
            score += 1;
        }

        if (!string.IsNullOrWhiteSpace(heuristicCategoryId)
            && role.PreferredHeuristicCategories.Contains(heuristicCategoryId))
        {
            score += 20;
        }
        else if (!string.IsNullOrWhiteSpace(heuristicCategoryId)
            && role.SecondaryHeuristicCategories.Contains(heuristicCategoryId))
        {
            score += 10;
        }

        return score;
    }

    private static bool CanAcceptWithDiversity(
        ContainerMeta targetMeta,
        string uiCat,
        int currentPlannedSlots,
        int pendingInTarget,
        Dictionary<string, int> categoryCounts,
        int currentSecondarySlots)
    {
        var role = targetMeta.Role;
        if (role is null || targetMeta.EffectiveCapacity <= 0)
        {
            return true;
        }

        var maxShare = Math.Clamp(role.MaxCategoryShare, 0.05, 1.0);
        if (maxShare < 1.0)
        {
            var maxSlotsForCategory = Math.Max(1, (int)Math.Floor(targetMeta.EffectiveCapacity * maxShare));
            if (categoryCounts.GetValueOrDefault(uiCat) + 1 > maxSlotsForCategory)
            {
                return false;
            }
        }

        var minSecShare = Math.Clamp(role.MinSecondaryShare, 0.0, 0.95);
        if (minSecShare > 0.0 && role.SecondaryCategories.Count > 0 && !role.SecondaryCategories.Contains(uiCat))
        {
            var reservedSecondarySlots = (int)Math.Ceiling(targetMeta.EffectiveCapacity * minSecShare);
            var remainingSecondaryNeeded = Math.Max(0, reservedSecondarySlots - currentSecondarySlots);
            var remainingFreeAfterThis = targetMeta.EffectiveCapacity - (currentPlannedSlots + pendingInTarget + 1);
            if (remainingFreeAfterThis < remainingSecondaryNeeded)
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeCategory(string? uiCategoryName)
        => string.IsNullOrWhiteSpace(uiCategoryName) ? "Uncategorized" : uiCategoryName.Trim();

    private static bool IsInertiaSatisfied(
        MovableSlot slot,
        List<string> candidates,
        Dictionary<string, ContainerMeta> containers,
        string uiCat,
        StorageGroup storageGroup,
        IReadOnlyDictionary<string, List<string>>? categoryHomeRetainers = null)
    {
        if (!string.IsNullOrWhiteSpace(slot.PinnedContainerId))
        {
            return string.Equals(slot.Container.ContainerId, slot.PinnedContainerId, StringComparison.Ordinal);
        }

        if (slot.CuratedTargets is not null)
            return string.Equals(slot.Container.ContainerId, candidates[0], StringComparison.Ordinal);

        if (categoryHomeRetainers is not null
            && slot.CohesionKey is not null
            && categoryHomeRetainers.ContainsKey(slot.CohesionKey)
            && !string.Equals(slot.Container.ContainerId, candidates[0], StringComparison.Ordinal))
        {
            return false;
        }

        var currentTier = slot.Container.Tier;
        var primaryTier = containers[candidates[0]].Tier;

        // If item is already in the primary desired tier (or in a matching role-configured container), keep it there.
        if (currentTier != primaryTier)
        {
            return false;
        }

        // Category-aware placement: a configured role that does not prefer this storage group
        // or category should not preserve the item merely because the tier is correct.
        var role = slot.Container.Role;
        if (role is null)
        {
            return true;
        }

        var hasPreferences = role.PreferredStorageGroups.Count > 0
            || role.SecondaryStorageGroups.Count > 0
            || role.PreferredUiCategories.Count > 0
            || role.SecondaryCategories.Count > 0
            || role.PreferredHeuristicCategories.Count > 0
            || role.SecondaryHeuristicCategories.Count > 0;
        if (!hasPreferences)
        {
            return true;
        }

        return role.PreferredStorageGroups.Contains(storageGroup)
            || role.SecondaryStorageGroups.Contains(storageGroup)
            || (!string.IsNullOrEmpty(uiCat) && role.PreferredUiCategories.Contains(uiCat))
            || (!string.IsNullOrEmpty(uiCat) && role.SecondaryCategories.Contains(uiCat))
            || role.PreferredHeuristicCategories.Contains(slot.HeuristicCategoryId)
            || role.SecondaryHeuristicCategories.Contains(slot.HeuristicCategoryId);
    }

    private static string? ChooseConsolidationTarget(
        List<MovableSlot> members,
        List<string> candidateIds,
        Dictionary<string, ContainerMeta> containers,
        Dictionary<string, int> plannedSlotsUsed,
        int neededSlots)
    {
        var qtyByContainer = members
            .GroupBy(m => m.Container.ContainerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Slot.Item.Quantity), StringComparer.Ordinal);

        // Candidate order already reflects role/group preference, so keep it and only
        // use capacity as the filter. This avoids consolidating into a wrong-role compartment.
        foreach (var id in candidateIds)
        {
            var meta = containers[id];
            if (plannedSlotsUsed[id] + neededSlots <= meta.EffectiveCapacity && plannedSlotsUsed[id] + neededSlots <= meta.Capacity)
            {
                return id;
            }
        }

        // Fallback to any non-excluded container currently holding the largest stack if all preferred tiers are full
        foreach (var kvp in qtyByContainer
            .OrderByDescending(k => k.Value)
            .ThenBy(k => k.Key, StringComparer.Ordinal))
        {
            var meta = containers[kvp.Key];
            if (meta.Tier != StorageTier.Excluded && plannedSlotsUsed[meta.ContainerId] + neededSlots <= meta.Capacity)
            {
                return meta.ContainerId;
            }
        }

        return null;
    }

    private sealed record ContainerMeta(
        string ContainerId,
        string DisplayName,
        ContainerType Type,
        StorageTier Tier,
        bool IsAvailable,
        int Capacity,
        int EffectiveCapacity,
        int Priority,
        RetainerRoleConfig? Role);

    private sealed record SlotEntry(
        ContainerStateEntry Entry,
        ItemStack Item,
        string SlotKey);

    private sealed record MovableSlot(
        SlotEntry Slot,
        ContainerMeta Container,
        ItemMetadata? Metadata,
        DispositionDecision? Decision,
        string? PinnedContainerId,
        bool IsExplicitStackPin,
        int? PreferredTargetLinearSlot,
        ItemUsageProfile? UsageProfile,
        string HeuristicCategoryId,
        string HeuristicCategoryName,
        IReadOnlyList<string>? CuratedTargets,
        StorageGroup StorageGroup,
        string? CohesionKey);

    private static PlayerStorageProfile BuildHeuristicProfile(CharacterInventoryState state)
    {
        var retainers = ContainerOrdering.OrderRetainersOldestFirst(
            state.Containers
                .Select(c => c.Snapshot)
                .Where(s => s.Type == ContainerType.Retainer && s.Capacity > 0));
        var occupancy = retainers
            .Select((container, index) => (container, index: index + 1))
            .ToDictionary(x => x.index, x => (double)x.container.Items.Count / x.container.Capacity);
        var premium = state.Containers.Any(c => c.Snapshot.Type == ContainerType.PremiumSaddlebag);
        return new PlayerStorageProfile(Math.Max(2, retainers.Count), premium, 0, 0, occupancy);
    }

    private static bool IsGearsetAssigned(
        string slotKey,
        IReadOnlySet<string> gearsetLockedKeys,
        DispositionDecision? decision)
    {
        if (gearsetLockedKeys.Contains(slotKey))
        {
            return true;
        }

        if (decision is null)
        {
            return false;
        }

        if (decision.Reason.Contains("gearset", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return decision.Classification.Evaluations.Any(e =>
            e.RuleId == Configuration.RuleSettings.ProtectedRuleId
            && e.Explanation.Contains("gearset", StringComparison.OrdinalIgnoreCase));
    }
}
