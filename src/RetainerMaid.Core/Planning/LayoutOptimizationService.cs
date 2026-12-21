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
        IReadOnlySet<string>? gearsetLockedSlotKeys = null);
}

public sealed class LayoutOptimizationService : ILayoutOptimizationService
{
    private static readonly InventoryHeuristicEngine HeuristicEngine = InventoryHeuristicEngine.CreateDefault();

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
        IReadOnlySet<string>? gearsetLockedSlotKeys = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(settings);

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
        var levels = CuratedArrangementRules.HighestLevels(metadataById.Values);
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
                    meta.IsEquippable, settings.StorageGroups, meta.SearchCategoryName, meta.ExchangesForDyeableGear);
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
                metadata?.ExchangesForDyeableGear == true);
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
                metadata?.ExchangesForDyeableGear == true);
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
            var isGearsetLocked = gearsetLockedKeys.Contains(slot.SlotKey);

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

            // Armoury Chest items stay where they are unless the user pins them elsewhere.
            if (cInfo.Type == ContainerType.ArmouryChest && !hasValidPin)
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
                    itemMeta.ExchangesForDyeableGear);
            var isHousing = storageGroup == StorageGroup.Housing;
            var cohesionKey = GetCategoryCohesionKey(itemMeta, storageGroup);
            var isSplitAcrossContainers = cohesionKey is not null
                && cohesionContainersByKey.TryGetValue(cohesionKey, out var splitContainers)
                && splitContainers.Count > 1;
            var canCoalesceRetainerCategory = cohesionKey is not null
                && dispAction is ItemDisposition.Keep or ItemDisposition.Unknown
                && (isSplitAcrossContainers || (availableRetainerCount > 1 && cInfo.Type == ContainerType.Retainer));
            if (isStaticDisposition && !hasValidPin && !isHousing && !canCoalesceRetainerCategory && curated is null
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

        // Plan whole-category home retainers so same-category items stay together in one retainer
        // whenever capacity allows. Pinned items and curated rules reserve space first and keep priority.
        var categoryHomeRetainers = PlanRetainerCategoryHomes(
            movableSlots,
            containerMeta,
            settings,
            plannedSlotsUsed,
            plannedCategorySlots,
            plannedSecondarySlots,
            fixedCohesionSlots);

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

        // Step 3: Inertia Pass — keep items already in an acceptable target container (unless violating diversity cap or category cohesion).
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

        // Deterministic ordering so layout results are reproducible across runs.
        // Pinned items and normal/curated items are placed first; bottom-of-the-barrel low-importance
        // items are placed last (from least to most insignificant) so they never crowd out important items.
        needsRelocation = needsRelocation
            .OrderByDescending(m => !string.IsNullOrWhiteSpace(m.PinnedContainerId))
            .ThenBy(m => SpaceAllocationImportance.Evaluate(m.Metadata, settings.CurrentItemLevel, settings.StorageGroups).IsLowImportance)
            .ThenByDescending(m => m.CuratedTargets is not null)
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

                if (targetMeta.Type == ContainerType.PlayerInventory && !isPinned && projectedRegularInTarget >= targetMeta.EffectiveCapacity)
                {
                    continue;
                }

                if (!isSame && (projectedRegularInTarget >= capLimit || projectedInTarget >= targetMeta.Capacity))
                {
                    continue;
                }

                if (!isSame && item.Metadata?.IsUnique == true && plannedUniqueItemIds[candidateId].Contains(item.Slot.Item.ItemId))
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

        // Step 5: A new proposal sorts and groups placements once. Later recomputes keep
        // the current order so manual moves, undo/redo and refreshes never re-sort.
        var rawPlacements = allSlots.Select(s => placements[s.SlotKey]).ToList();
        var orderedPlacements = sortPlacements
            ? SortAndGroupPlacements(rawPlacements, metadataById, containerMeta)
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
        if (storageGroup is StorageGroup.Housing
            or StorageGroup.BattleTotems
            or StorageGroup.RelicMaterials
            or StorageGroup.FieldOperations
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

    private static Dictionary<string, List<string>> PlanRetainerCategoryHomes(
        List<MovableSlot> movableSlots,
        Dictionary<string, ContainerMeta> containers,
        PlanningSettings settings,
        Dictionary<string, int> fixedSlotsUsed,
        Dictionary<string, Dictionary<string, int>> fixedCategorySlots,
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

        var plannedGroups = new List<(
            string Key,
            string UiCategory,
            int DemandSlots,
            StorageTier PreferredTier,
            bool PreferRetainerType,
            int MaxRoleScore,
            List<ContainerMeta> EligibleContainers,
            Dictionary<string, int> RoleScores,
            Dictionary<string, int> CurrentCounts)>();

        foreach (var (key, members) in groupsByKey)
        {
            var eligibleIds = candidatePoolByKey[key];
            var eligibleContainers = storageContainers
                .Where(c => eligibleIds.Contains(c.ContainerId))
                .ToList();
            if (eligibleContainers.Count == 0)
            {
                continue;
            }

            var demand = EstimateSlotDemand(members);
            var representativeUiCat = NormalizeCategory(members[0].Metadata?.UiCategoryName);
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
                roleScores[r.ContainerId] = bestRole;
                if (bestRole > maxRoleScore)
                {
                    maxRoleScore = bestRole;
                }

                var count = members.Count(m => string.Equals(m.Container.ContainerId, r.ContainerId, StringComparison.Ordinal))
                    + anchorCohesionCounts[r.ContainerId].GetValueOrDefault(key);
                currentCounts[r.ContainerId] = count;
            }

            var allPlayerBag = members.All(m =>
            {
                var baseCands = BuildCandidateContainerIds(m, containers, settings);
                return baseCands.Count > 0 && containers[baseCands[0]].Type == ContainerType.PlayerInventory;
            });
            var allSaddlebag = !allPlayerBag && members.All(m =>
            {
                var baseCands = BuildCandidateContainerIds(m, containers, settings);
                return baseCands.Count > 0 && containers[baseCands[0]].Tier == StorageTier.Tier0_5_Saddlebag;
            });
            var allPaid = members.All(m => (m.Decision?.Action ?? ItemDisposition.Keep) == ItemDisposition.MoveToPaidRetainer);
            var preferredTier = allPlayerBag
                ? StorageTier.Tier0_PlayerInventory
                : allSaddlebag
                    ? StorageTier.Tier0_5_Saddlebag
                    : allPaid
                        ? StorageTier.Tier2_PaidRetainer
                        : StorageTier.Tier1_FreeRetainer;
            var preferRetainerType = preferredTier is StorageTier.Tier1_FreeRetainer or StorageTier.Tier2_PaidRetainer;

            plannedGroups.Add((key, representativeUiCat, demand, preferredTier, preferRetainerType, maxRoleScore, eligibleContainers, roleScores, currentCounts));
        }

        int AvailableCapacityForGroup(ContainerMeta r, string uiCat)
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

            var maxShare = Math.Clamp(role.MaxCategoryShare, 0.05, 1.0);
            if (maxShare < 1.0)
            {
                var maxForCat = Math.Max(1, (int)Math.Floor(r.EffectiveCapacity * maxShare));
                var alreadyInCat = reservedCatSlots[r.ContainerId].GetValueOrDefault(uiCat);
                free = Math.Min(free, Math.Max(0, maxForCat - alreadyInCat));
            }

            return free;
        }

        // First-Fit Decreasing: assign explicit role-matched categories first, then largest categories
        // first so whole categories land in a single container before smaller ones fill remaining gaps.
        foreach (var g in plannedGroups
            .OrderByDescending(x => x.MaxRoleScore)
            .ThenByDescending(x => x.DemandSlots)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var ranked = g.EligibleContainers
                .OrderByDescending(r => g.RoleScores[r.ContainerId])
                .ThenByDescending(r => g.PreferRetainerType ? r.Type == ContainerType.Retainer : r.Tier == g.PreferredTier)
                .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots)
                .ThenByDescending(r => g.CurrentCounts[r.ContainerId])
                .ThenByDescending(r => r.Tier == g.PreferredTier)
                .ThenBy(r => r.Tier)
                .ThenByDescending(r => AvailableCapacityForGroup(r, g.UiCategory) >= g.DemandSlots ? 0 : AvailableCapacityForGroup(r, g.UiCategory))
                .ThenBy(r => r.Priority)
                .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                .ToList();

            result[g.Key] = ranked.Select(r => r.ContainerId).ToList();

            var remaining = g.DemandSlots;
            foreach (var r in ranked)
            {
                if (remaining <= 0)
                {
                    break;
                }

                var take = Math.Min(remaining, AvailableCapacityForGroup(r, g.UiCategory));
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

        if (storageGroup == StorageGroup.Housing)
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
}
