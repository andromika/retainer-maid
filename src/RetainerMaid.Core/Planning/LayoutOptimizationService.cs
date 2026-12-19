using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;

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
        bool sortPlacements = true);
}

public sealed class LayoutOptimizationService : ILayoutOptimizationService
{
    public ProposedLayout GenerateLayout(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        PlanningSettings settings,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles = null,
        IReadOnlyDictionary<string, StackLayoutOverride>? stackOverrides = null,
        bool sortPlacements = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(settings);

        var warnings = new List<string>();
        var containerMeta = ClassifyContainers(state, settings, warnings);

        var allSlots = state.Containers
            .SelectMany(c => c.Snapshot.Items.Select(item => new SlotEntry(
                c,
                item,
                Core.Ownership.OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex))))
            .ToList();

        var distinctIds = allSlots.Select(s => s.Item.ItemId).Distinct().ToList();
        var metadataById = metadataService.GetItemMetadataBatch(distinctIds);

        var placements = new Dictionary<string, PlannedItemPlacement>(allSlots.Count, StringComparer.Ordinal);
        var plannedSlotsUsed = containerMeta.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        var plannedCategorySlots = containerMeta.Keys.ToDictionary(k => k, _ => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        var plannedGroupSlots = containerMeta.Keys.ToDictionary(k => k, _ => new Dictionary<StorageGroup, int>(), StringComparer.Ordinal);
        var plannedSecondarySlots = containerMeta.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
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
                metadata?.SearchCategoryName);
            var groupMap = plannedGroupSlots[containerId];
            groupMap[group] = groupMap.GetValueOrDefault(group) + slotDelta;
        }

        if (stackOverrides is not null)
        {
            foreach (var ambiguous in stackOverrides.Values.Where(o => o.IsAmbiguous))
            {
                warnings.Add($"Ambiguous desired-layout override for item #{ambiguous.ItemId} ({ambiguous.OriginSlotKey}): {ambiguous.AmbiguityReason ?? "Exact stack identity could not be verified after snapshot refresh."}");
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

            var dispAction = decision?.Action ?? ItemDisposition.Unknown;
            // Only explicit user protection locks movement. System safety classifications
            // (gearset, rarity, ownership, relic, special catalog) stay in destructive-action safety.
            var isProtected = stackOverride?.IsProtectedOverride == true;

            if (cInfo.Tier == StorageTier.Excluded || isProtected)
            {
                placements[slot.SlotKey] = new PlannedItemPlacement
                {
                    OriginalStack = slot.Item,
                    SourceContainerId = cInfo.ContainerId,
                    TargetContainerId = cInfo.ContainerId,
                    PlannedQuantity = slot.Item.Quantity,
                    ChangeKind = isProtected ? PlannedChangeKind.Protected : PlannedChangeKind.Unchanged,
                    Disposition = dispAction,
                    Reason = isProtected ? "User-protected item kept in its current location." : "Container is excluded/unavailable.",
                    IsProtected = isProtected,
                };
                plannedSlotsUsed[cInfo.ContainerId]++;
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                continue;
            }

            var requestedPinId = !string.IsNullOrWhiteSpace(stackOverride?.TargetContainerId)
                ? stackOverride.TargetContainerId
                : userOverride?.PinnedContainerId;
            var isExplicitStackPin = !string.IsNullOrWhiteSpace(stackOverride?.TargetContainerId);

            var hasValidPin = !string.IsNullOrWhiteSpace(requestedPinId)
                && containerMeta.TryGetValue(requestedPinId, out var pinnedMeta)
                && pinnedMeta.Tier != StorageTier.Excluded;

            if (dispAction == ItemDisposition.PrepareForNpcSale && !hasValidPin)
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
                RecordPlacedCategory(cInfo.ContainerId, itemMeta, 1, slot.Item.ItemId);
                continue;
            }

            var isStaticDisposition = dispAction is ItemDisposition.Unknown
                or ItemDisposition.ReviewOwnership
                or ItemDisposition.ReviewManually
                or ItemDisposition.AdvisoryOnly
                or ItemDisposition.Keep;

            if (isStaticDisposition && !hasValidPin)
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
                usageProfile));
        }

        var slotsFreedByConsolidation = 0;
        var remainingMovable = new List<MovableSlot>();

        // Step 2: Stack Consolidation Analysis (respecting per-stack destination overrides so distinct pinned stacks stay independent)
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
            var candidateIds = BuildCandidateContainerIds(primary, containerMeta, settings, plannedCategorySlots, plannedGroupSlots);
            var targetId = ChooseConsolidationTarget(members, candidateIds, containerMeta, plannedSlotsUsed, neededSlots);

            if (targetId is null)
            {
                remainingMovable.AddRange(members);
                continue;
            }

            var anchorSlotKey = members
                .Where(m => string.Equals(m.Container.ContainerId, targetId, StringComparison.Ordinal))
                .OrderByDescending(m => m.Slot.Item.Quantity)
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

        // Step 3: Inertia Pass — keep items already in an acceptable target container (unless violating diversity cap).
        var needsRelocation = new List<MovableSlot>();
        foreach (var item in remainingMovable)
        {
            var candidates = BuildCandidateContainerIds(item, containerMeta, settings, plannedCategorySlots, plannedGroupSlots);
            var isPinned = !string.IsNullOrWhiteSpace(item.PinnedContainerId);
            var uiCat = NormalizeCategory(item.Metadata?.UiCategoryName);
            var storageGroup = StorageGroupResolver.Resolve(item.Slot.Item.ItemId, item.Metadata?.Name, item.Metadata?.UiCategoryName, item.Metadata?.IsEquippable == true, settings.StorageGroups, item.Metadata?.SearchCategoryName);
            var inertiaOk = candidates.Count > 0 && IsInertiaSatisfied(item, candidates, containerMeta, uiCat, storageGroup);
            if (inertiaOk && !isPinned)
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
                        : "Already in optimal storage tier (inertia preserved).",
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

        // Deterministic ordering so layout results are reproducible across runs.
        needsRelocation = needsRelocation
            .OrderByDescending(m => !string.IsNullOrWhiteSpace(m.PinnedContainerId))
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

            var candidates = BuildCandidateContainerIds(item, containerMeta, settings, plannedCategorySlots, plannedGroupSlots);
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
                var capLimit = isPinned ? targetMeta.Capacity : targetMeta.EffectiveCapacity;

                if (!isSame && (projectedInTarget >= capLimit || projectedInTarget >= targetMeta.Capacity))
                {
                    continue;
                }

                if (!isPinned && !CanAcceptWithDiversity(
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

                    var targetMeta = containerMeta[candidateId];
                    var pendingInTarget = pendingOutgoingByContainer.GetValueOrDefault(candidateId);
                    var projectedInTarget = plannedSlotsUsed[candidateId] + pendingInTarget;

                    if (projectedInTarget < targetMeta.EffectiveCapacity && projectedInTarget < targetMeta.Capacity)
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
                        : $"Relocate from {item.Container.DisplayName} to {containerMeta[chosenTarget].DisplayName} ({item.Decision?.Action}).")
                    : $"Retained in {item.Container.DisplayName} ({(usedSoftCapFallback ? "soft-cap fallback" : "no target capacity")}).",
                IsProtected = false,
                IsUserPinned = isPinned,
                PreferredTargetLinearSlot = item.PreferredTargetLinearSlot,
            };
        }

        // Step 5: A new proposal sorts and groups placements once. Later recomputes keep
        // the current order so manual moves, undo/redo and refreshes never re-sort.
        var rawPlacements = allSlots.Select(s => placements[s.SlotKey]).ToList();
        var orderedPlacements = sortPlacements
            ? SortAndGroupPlacements(rawPlacements, metadataById)
            : rawPlacements;

        var containerSummaries = state.Containers.Select(entry =>
        {
            var meta = containerMeta[entry.Snapshot.ContainerId];
            var incoming = orderedPlacements.Count(p =>
                string.Equals(p.TargetContainerId, meta.ContainerId, StringComparison.Ordinal)
                && !string.Equals(p.SourceContainerId, meta.ContainerId, StringComparison.Ordinal));
            var outgoing = orderedPlacements.Count(p =>
                string.Equals(p.SourceContainerId, meta.ContainerId, StringComparison.Ordinal)
                && !string.Equals(p.TargetContainerId, meta.ContainerId, StringComparison.Ordinal));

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
                PlannedOccupiedSlots = plannedSlotsUsed[meta.ContainerId],
                IncomingCount = incoming,
                OutgoingCount = outgoing,
                Freshness = entry.Freshness,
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

        return new ProposedLayout
        {
            CharacterContentId = state.CharacterContentId,
            GeneratedAtUtc = nowUtc,
            Containers = containerSummaries,
            Placements = orderedPlacements,
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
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
        IReadOnlyDictionary<uint, ItemMetadata> metadataById)
    {
        var result = new List<PlannedItemPlacement>(placements.Count);

        foreach (var containerGroup in placements.GroupBy(p => p.TargetContainerId, StringComparer.Ordinal))
        {
            var anchored = new List<PlannedItemPlacement>();
            var sortable = new List<PlannedItemPlacement>();

            foreach (var p in containerGroup)
            {
                if (IsSlotAnchored(p))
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
    /// Arrangement order used by both the initial proposal and Re-sort: ItemUICategory
    /// (Lumina row ID, uncategorized last), then item ID ascending, with stack tie breakers.
    /// </summary>
    public static int CompareForGrouping(
        PlannedItemPlacement a,
        PlannedItemPlacement b,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById)
    {
        var metaA = metadataById.GetValueOrDefault(a.OriginalStack.ItemId);
        var metaB = metadataById.GetValueOrDefault(b.OriginalStack.ItemId);

        // Sort by the actual Lumina ItemUICategory row ID when available. Names can differ
        // for the same category, so the row ID keeps every item of a category together.
        var categoryIdA = metaA?.UiCategoryId ?? 0;
        var categoryIdB = metaB?.UiCategoryId ?? 0;
        if (categoryIdA != 0 && categoryIdB != 0)
        {
            var categoryId = categoryIdA.CompareTo(categoryIdB);
            if (categoryId != 0)
            {
                return categoryId;
            }
        }
        else if (categoryIdA != categoryIdB)
        {
            return categoryIdA == 0 ? 1 : -1;
        }
        else
        {
            var uncategorizedA = string.IsNullOrWhiteSpace(metaA?.UiCategoryName) ? 1 : 0;
            var uncategorizedB = string.IsNullOrWhiteSpace(metaB?.UiCategoryName) ? 1 : 0;
            var uncategorized = uncategorizedA.CompareTo(uncategorizedB);
            if (uncategorized != 0)
            {
                return uncategorized;
            }

            var category = string.Compare(
                metaA?.UiCategoryName ?? "Uncategorized",
                metaB?.UiCategoryName ?? "Uncategorized",
                StringComparison.OrdinalIgnoreCase);
            if (category != 0)
            {
                return category;
            }
        }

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
                var eff = Math.Max(0, snap.Capacity - Math.Max(0, settings.PlayerInventoryFreeSlotReserve));
                map[id] = new ContainerMeta(id, snap.DisplayName, snap.Type, StorageTier.Tier0_PlayerInventory, snap.IsAvailable, snap.Capacity, eff, 0, null);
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

            map[id] = new ContainerMeta(id, snap.DisplayName, snap.Type, StorageTier.Excluded, snap.IsAvailable, snap.Capacity, 0, int.MaxValue, null);
        }

        return map;
    }

    private static List<string> BuildCandidateContainerIds(
        MovableSlot slot,
        Dictionary<string, ContainerMeta> containers,
        PlanningSettings settings,
        Dictionary<string, Dictionary<string, int>>? plannedCategorySlots = null,
        Dictionary<string, Dictionary<StorageGroup, int>>? plannedGroupSlots = null)
    {
        if (!string.IsNullOrWhiteSpace(slot.PinnedContainerId)
            && containers.TryGetValue(slot.PinnedContainerId, out var pinned)
            && pinned.Tier != StorageTier.Excluded)
        {
            return [pinned.ContainerId];
        }

        var disp = slot.Decision?.Action ?? ItemDisposition.Keep;
        var uiCat = NormalizeCategory(slot.Metadata?.UiCategoryName);
        var storageGroup = StorageGroupResolver.Resolve(slot.Slot.Item.ItemId, slot.Metadata?.Name, slot.Metadata?.UiCategoryName, slot.Metadata?.IsEquippable == true, settings.StorageGroups, slot.Metadata?.SearchCategoryName);
        var allowsPlayerBag = PlayerInventoryPolicy.IsQuickAccessSuitable(slot.Metadata, storageGroup, settings.EssentialItemIds);
        var usageScore = slot.UsageProfile is { Confidence: >= 0.35f } u ? u.UsageScore : (double?)null;

        var preferredTiers = disp switch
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
        foreach (var tier in preferredTiers)
        {
            if (tier == StorageTier.Tier0_PlayerInventory && !allowsPlayerBag)
            {
                continue;
            }

            var matching = containers.Values
                .Where(c => c.Tier == tier)
                .OrderByDescending(c => ScoreRoleMatch(c.Role, disp, uiCat, storageGroup)
                    + ScoreCategoryAffinity(c.ContainerId, uiCat, plannedCategorySlots)
                    + ScoreGroupAffinity(c.ContainerId, storageGroup, plannedGroupSlots))
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .Select(c => c.ContainerId);

            ordered.AddRange(matching);
        }

        return ordered;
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

    private static int ScoreRoleMatch(RetainerRoleConfig? role, ItemDisposition disp, string uiCat, StorageGroup storageGroup)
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
        StorageGroup storageGroup)
    {
        if (!string.IsNullOrWhiteSpace(slot.PinnedContainerId))
        {
            return string.Equals(slot.Container.ContainerId, slot.PinnedContainerId, StringComparison.Ordinal);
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
            || role.SecondaryCategories.Count > 0;
        if (!hasPreferences)
        {
            return true;
        }

        return role.PreferredStorageGroups.Contains(storageGroup)
            || role.SecondaryStorageGroups.Contains(storageGroup)
            || (!string.IsNullOrEmpty(uiCat) && role.PreferredUiCategories.Contains(uiCat))
            || (!string.IsNullOrEmpty(uiCat) && role.SecondaryCategories.Contains(uiCat));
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
        foreach (var kvp in qtyByContainer.OrderByDescending(k => k.Value))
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
        ItemUsageProfile? UsageProfile);
}
