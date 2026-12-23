using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Exact slot accounting for a plan. The planner uses this so a proposed layout is always
/// physically possible: no container is over capacity and cross-container moves always have
/// staging space in the player inventory or saddlebags. When the MoveGraph says a plan cannot
/// execute, the planner repairs the layout (keeps the affected stacks in place) instead of
/// handing an invalid plan to execution.
/// </summary>
public static class PlanSpaceGuard
{
    public static bool IsMovableContainer(ContainerSnapshot snapshot)
        => snapshot.IsAvailable
           && snapshot.Type is ContainerType.PlayerInventory
               or ContainerType.Retainer
               or ContainerType.Saddlebag
               or ContainerType.PremiumSaddlebag
               or ContainerType.ArmouryChest;

    public static bool IsAbsorbedPlacement(PlannedItemPlacement placement)
        => !string.IsNullOrWhiteSpace(placement.ConsolidateIntoSlotKey)
           && !string.Equals(placement.ConsolidateIntoSlotKey, PlannedSlotLayout.KeyOf(placement), StringComparison.Ordinal);

    public static bool IsCrossContainerMove(PlannedItemPlacement placement)
        => !placement.IsProtected
           && placement.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated
           && !string.Equals(placement.SourceContainerId, placement.TargetContainerId, StringComparison.Ordinal);

    public static ProposedLayout CopyWith(
        ProposedLayout layout,
        IReadOnlyList<PlannedItemPlacement> placements,
        IReadOnlyList<string>? warnings = null)
        => new()
        {
            CharacterContentId = layout.CharacterContentId,
            GeneratedAtUtc = layout.GeneratedAtUtc,
            Containers = layout.Containers,
            Placements = placements,
            Warnings = warnings ?? layout.Warnings,
            Passes = layout.Passes,
            CraftingMaterialPruningCandidateKeys = layout.CraftingMaterialPruningCandidateKeys,
            PhysicalMoveCount = placements.Count(p =>
                p.ChangeKind == PlannedChangeKind.Moved
                || (p.ChangeKind == PlannedChangeKind.Consolidated
                    && !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))),
            ConsolidationCount = placements.Count(p => p.ChangeKind == PlannedChangeKind.Consolidated),
            SlotsFreedByConsolidation = layout.SlotsFreedByConsolidation,
            PlannedNpcSaleCount = placements.Count(p => p.ChangeKind == PlannedChangeKind.PlannedNpcSale),
            RetainerVisitCount = layout.RetainerVisitCount,
        };

    public static PlannedItemPlacement RevertPlacement(PlannedItemPlacement p)
    {
        var sameContainer = string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal);
        return new PlannedItemPlacement
        {
            OriginalStack = p.OriginalStack,
            SourceContainerId = p.SourceContainerId,
            TargetContainerId = p.SourceContainerId,
            PlannedQuantity = p.PlannedQuantity,
            ChangeKind = p.IsProtected ? PlannedChangeKind.Protected : PlannedChangeKind.Unchanged,
            Disposition = p.Disposition,
            Reason = string.IsNullOrWhiteSpace(p.Reason)
                ? "Kept in place: no executable space for this move."
                : $"{p.Reason} Kept in place: no executable space for this move.",
            IsProtected = p.IsProtected,
            IsUserPinned = p.IsUserPinned,
            StageInInventory3Plus = p.StageInInventory3Plus && sameContainer,
            PreferredTargetLinearSlot = sameContainer ? p.PreferredTargetLinearSlot : null,
            ConsolidateIntoSlotKey = null,
        };
    }

    /// <summary>
    /// Reverts low-priority incoming placements until no container is planned above its physical capacity.
    /// </summary>
    public static ProposedLayout EnforceLayoutCapacity(
        ProposedLayout layout,
        CharacterInventoryState state,
        List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(warnings);

        var containersById = state.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);
        var placements = layout.Placements.ToList();
        var changed = false;
        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < placements.Count; i++)
        {
            indexByKey[PlannedSlotLayout.KeyOf(placements[i])] = i;
        }

        foreach (var group in placements
                     .GroupBy(p => p.TargetContainerId, StringComparer.Ordinal)
                     .ToList())
        {
            if (!containersById.TryGetValue(group.Key, out var targetSnap)
                || targetSnap.Type == ContainerType.ArmouryChest
                || targetSnap.Capacity <= 0)
            {
                continue;
            }

            var consumers = group.Where(p => !IsAbsorbedPlacement(p)).ToList();
            var overflow = consumers.Count - targetSnap.Capacity;
            if (overflow <= 0)
            {
                continue;
            }

            var revertCandidates = consumers
                .Where(IsCrossContainerMove)
                .OrderBy(p => p.IsUserPinned ? 1 : 0)
                .ThenByDescending(p => indexByKey.GetValueOrDefault(PlannedSlotLayout.KeyOf(p)))
                .ToList();

            foreach (var candidate in revertCandidates)
            {
                if (overflow <= 0)
                {
                    break;
                }

                var candidateKey = PlannedSlotLayout.KeyOf(candidate);
                var candidateIndex = indexByKey.GetValueOrDefault(candidateKey, -1);
                if (candidateIndex < 0)
                {
                    continue;
                }

                // If this placement anchors absorbed consolidation members, revert those members too.
                var absorbedMembers = placements
                    .Where(p => IsAbsorbedPlacement(p)
                        && string.Equals(p.ConsolidateIntoSlotKey, candidateKey, StringComparison.Ordinal))
                    .ToList();
                foreach (var member in absorbedMembers)
                {
                    var memberKey = PlannedSlotLayout.KeyOf(member);
                    var memberIndex = indexByKey.GetValueOrDefault(memberKey, -1);
                    if (memberIndex < 0)
                    {
                        continue;
                    }

                    placements[memberIndex] = RevertPlacement(member);
                    changed = true;
                }

                placements[candidateIndex] = RevertPlacement(candidate);
                changed = true;
                overflow--;

                warnings.Add(
                    $"Kept item #{candidate.OriginalStack.ItemId} in {containersById.GetValueOrDefault(candidate.SourceContainerId)?.DisplayName ?? candidate.SourceContainerId}: " +
                    $"{targetSnap.DisplayName} had no free slot for it ({consumers.Count}/{targetSnap.Capacity}).");
            }
        }

        if (!changed)
        {
            return layout;
        }

        return CopyWith(layout, placements, warnings.Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// Guarantees the planner returns an executable plan. When the MoveGraph cannot schedule the
    /// layout (full destinations, no staging space, unique conflicts), the affected stacks are
    /// kept in their current containers until the plan is feasible.
    /// </summary>
    public static (ProposedLayout Layout, MoveGraph Graph) RepairMoveGraph(
        CharacterInventoryState state,
        ProposedLayout layout,
        MoveGraph graph,
        IMetadataService? metadataService,
        IMoveGraphService moveGraphService,
        List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(moveGraphService);
        ArgumentNullException.ThrowIfNull(warnings);

        if (graph.IsFeasible)
        {
            var capacityChecked = EnforceLayoutCapacity(layout, state, warnings);
            if (!ReferenceEquals(capacityChecked, layout))
            {
                layout = capacityChecked;
                graph = moveGraphService.BuildMoveGraph(state, layout, metadataService);
            }

            return (layout, graph);
        }

        var originalReason = graph.InfeasibilityReason ?? "The plan could not be executed.";
        var currentLayout = EnforceLayoutCapacity(layout, state, warnings);
        var currentGraph = currentLayout == layout
            ? graph
            : moveGraphService.BuildMoveGraph(state, currentLayout, metadataService);

        for (var attempt = 0; attempt < 16 && !currentGraph.IsFeasible; attempt++)
        {
            var placementsSnapshot = currentLayout.Placements.ToList();
            var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < placementsSnapshot.Count; i++)
            {
                indexByKey[PlannedSlotLayout.KeyOf(placementsSnapshot[i])] = i;
            }

            var blockedKeys = (currentGraph.Deadlock?.BlockedItems ?? [])
                .Select(b => b.OriginSlotKey)
                .ToHashSet(StringComparer.Ordinal);
            var crossPlacements = placementsSnapshot.Where(IsCrossContainerMove).ToList();
            if (crossPlacements.Count == 0)
            {
                break;
            }

            var revertKeys = new HashSet<string>(StringComparer.Ordinal);
            if (blockedKeys.Count > 0)
            {
                foreach (var p in crossPlacements.Where(p => blockedKeys.Contains(PlannedSlotLayout.KeyOf(p))))
                {
                    revertKeys.Add(PlannedSlotLayout.KeyOf(p));
                }
            }

            if (revertKeys.Count == 0)
            {
                var take = Math.Max(1, crossPlacements.Count / 4);
                foreach (var p in crossPlacements
                    .OrderBy(p => p.IsUserPinned ? 1 : 0)
                    .ThenByDescending(p => indexByKey.GetValueOrDefault(PlannedSlotLayout.KeyOf(p)))
                    .Take(take))
                {
                    revertKeys.Add(PlannedSlotLayout.KeyOf(p));
                }
            }

            var reverted = 0;
            for (var i = 0; i < placementsSnapshot.Count; i++)
            {
                var p = placementsSnapshot[i];
                if (p.IsProtected || !revertKeys.Contains(PlannedSlotLayout.KeyOf(p)))
                {
                    continue;
                }

                placementsSnapshot[i] = RevertPlacement(p);
                reverted++;
            }

            // Absorbed consolidation members revert with their anchor.
            for (var i = 0; i < placementsSnapshot.Count; i++)
            {
                var p = placementsSnapshot[i];
                if (!IsAbsorbedPlacement(p) || p.ConsolidateIntoSlotKey is null)
                {
                    continue;
                }

                if (revertKeys.Contains(p.ConsolidateIntoSlotKey))
                {
                    placementsSnapshot[i] = RevertPlacement(p);
                    reverted++;
                }
            }

            if (reverted == 0)
            {
                break;
            }

            currentLayout = EnforceLayoutCapacity(CopyWith(currentLayout, placementsSnapshot), state, warnings);
            currentGraph = moveGraphService.BuildMoveGraph(state, currentLayout, metadataService);
        }

        if (!currentGraph.IsFeasible)
        {
            // Last resort: keep every movable stack in its source container. This is always executable.
            var placements = currentLayout.Placements
                .Select(p => IsCrossContainerMove(p) ? RevertPlacement(p) : p)
                .ToList();
            currentLayout = EnforceLayoutCapacity(CopyWith(currentLayout, placements), state, warnings);
            currentGraph = moveGraphService.BuildMoveGraph(state, currentLayout, metadataService);
        }

        if (currentGraph.IsFeasible)
        {
            var kept = currentLayout.Placements.Count(p =>
                p.ChangeKind == PlannedChangeKind.Unchanged
                && p.Reason.Contains("Kept in place: no executable space", StringComparison.Ordinal));
            if (kept > 0)
            {
                warnings.Add(
                    $"Planner kept {kept} stack(s) in their current containers because there was not enough space to move them safely. " +
                    originalReason);
            }
            else
            {
                warnings.Add($"Planner resolved an execution conflict by keeping stacks in place. {originalReason}");
            }
        }
        else
        {
            warnings.Add($"Planner could not produce an executable plan: {currentGraph.InfeasibilityReason}");
        }

        return (currentLayout, currentGraph);
    }

    public static PlanSpaceBudget BuildSpaceBudget(
        CharacterInventoryState state,
        ProposedLayout layout,
        MoveGraph? moveGraph = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(layout);

        var plannedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var incoming = new Dictionary<string, int>(StringComparer.Ordinal);
        var outgoing = new Dictionary<string, int>(StringComparer.Ordinal);
        var crossMoves = 0;
        var sameMoves = 0;

        foreach (var p in layout.Placements)
        {
            if (IsAbsorbedPlacement(p))
            {
                continue;
            }

            plannedCounts[p.TargetContainerId] = plannedCounts.GetValueOrDefault(p.TargetContainerId) + 1;
            var same = string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal);
            if (same)
            {
                if (p.ChangeKind == PlannedChangeKind.Consolidated)
                {
                    sameMoves++;
                }

                continue;
            }

            incoming[p.TargetContainerId] = incoming.GetValueOrDefault(p.TargetContainerId) + 1;
            outgoing[p.SourceContainerId] = outgoing.GetValueOrDefault(p.SourceContainerId) + 1;
            if (p.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated)
            {
                crossMoves++;
            }
        }

        var budgets = new List<ContainerSpaceBudget>();
        foreach (var snap in state.Containers.Select(c => c.Snapshot))
        {
            if (snap.Type is not (ContainerType.PlayerInventory
                or ContainerType.Retainer
                or ContainerType.Saddlebag
                or ContainerType.PremiumSaddlebag
                or ContainerType.ArmouryChest))
            {
                continue;
            }

            var capacity = snap.Type == ContainerType.ArmouryChest
                ? SlotLinearMapper.ArmouryTotalSlots
                : snap.Capacity;
            budgets.Add(new ContainerSpaceBudget
            {
                ContainerId = snap.ContainerId,
                DisplayName = snap.DisplayName,
                Type = snap.Type,
                Capacity = capacity,
                CurrentOccupiedSlots = snap.Items.Count,
                PlannedOccupiedSlots = plannedCounts.GetValueOrDefault(snap.ContainerId, snap.Items.Count),
                IncomingSlots = incoming.GetValueOrDefault(snap.ContainerId),
                OutgoingSlots = outgoing.GetValueOrDefault(snap.ContainerId),
            });
        }

        var playerFree = 0;
        var stagingSlots = 0;
        var totalFree = 0;
        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            if (!snap.IsAvailable)
            {
                continue;
            }

            var free = Math.Max(0, (snap.Type == ContainerType.ArmouryChest ? SlotLinearMapper.ArmouryTotalSlots : snap.Capacity) - snap.Items.Count);
            if (snap.Type is ContainerType.PlayerInventory or ContainerType.Retainer or ContainerType.Saddlebag
                or ContainerType.PremiumSaddlebag or ContainerType.ArmouryChest)
            {
                totalFree += free;
            }

            if (snap.Type == ContainerType.PlayerInventory)
            {
                playerFree += free;
                stagingSlots += free;
            }
            else if (snap.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
            {
                stagingSlots += free;
            }
        }

        var issues = new List<string>();
        foreach (var b in budgets)
        {
            if (b.OverflowSlots > 0)
            {
                issues.Add(
                    $"{b.DisplayName} is over capacity by {b.OverflowSlots} slot(s) ({b.PlannedOccupiedSlots}/{b.Capacity}).");
            }
        }

        if (crossMoves > 0 && stagingSlots <= 0)
        {
            issues.Add(
                "No free staging slot exists in Player Inventory or the Saddlebags, so items cannot move between containers.");
        }

        if (moveGraph is not null && !moveGraph.IsFeasible
            && !string.IsNullOrWhiteSpace(moveGraph.InfeasibilityReason))
        {
            issues.Add(moveGraph.InfeasibilityReason);
        }

        return new PlanSpaceBudget
        {
            Containers = budgets,
            TotalFreeSlots = totalFree,
            PlayerFreeSlots = playerFree,
            StagingSlots = stagingSlots,
            CrossContainerMoves = crossMoves,
            SameContainerMoves = sameMoves,
            Issues = issues.Distinct(StringComparer.Ordinal).ToList(),
        };
    }
}
