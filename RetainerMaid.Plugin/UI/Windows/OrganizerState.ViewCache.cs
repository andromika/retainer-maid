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

public sealed partial class OrganizerState
{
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
