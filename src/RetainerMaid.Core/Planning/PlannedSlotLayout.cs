using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Resolves the visual linear slot of every planned placement inside its target container.
/// The order of <see cref="ProposedLayout.Placements"/> is authoritative. Explicit slot pins
/// and user-protected items anchor first; remaining stacks fill free slots in plan order.
/// </summary>
public static class PlannedSlotLayout
{
    public static IReadOnlyDictionary<string, int> ComputeOrganizerVisual(
        ProposedLayout layout,
        CharacterInventoryState state,
        IMetadataService? metadata = null)
    {
        // The plan placement order and explicit slot pins fully determine the visual layout,
        // and remaining stacks fill free slots without gaps.
        return Compute(layout, state, metadata);
    }

    public static IReadOnlyDictionary<string, int> Compute(
        ProposedLayout layout,
        CharacterInventoryState state,
        IMetadataService? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(state);

        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var containersById = state.Containers.ToDictionary(
            c => c.Snapshot.ContainerId,
            c => c.Snapshot,
            StringComparer.Ordinal);
        var summariesById = layout.Containers.ToDictionary(
            c => c.ContainerId,
            c => c,
            StringComparer.Ordinal);

        foreach (var group in layout.Placements.GroupBy(p => p.TargetContainerId, StringComparer.Ordinal))
        {
            containersById.TryGetValue(group.Key, out var snap);
            summariesById.TryGetValue(group.Key, out var summary);

            var type = snap?.Type ?? summary?.Type ?? ContainerType.Retainer;
            var isArmoury = type == ContainerType.ArmouryChest;
            var capacity = isArmoury
                ? SlotLinearMapper.ArmouryTotalSlots
                : snap?.Capacity > 0
                    ? snap.Capacity
                    : summary?.Capacity > 0
                        ? summary.Capacity
                        : Math.Max(35, group.Count());

            var totalSlots = isArmoury ? capacity : Math.Max(capacity, group.Count());
            var occupied = new string?[totalSlots];
            var absorbed = new List<(string OriginKey, string AnchorKey)>();

            foreach (var p in group)
            {
                var originKey = KeyOf(p);
                if (!string.IsNullOrWhiteSpace(p.ConsolidateIntoSlotKey)
                    && !string.Equals(p.ConsolidateIntoSlotKey, originKey, StringComparison.Ordinal))
                {
                    absorbed.Add((originKey, p.ConsolidateIntoSlotKey));
                }
            }

            // Pass 1: user-protected items stay at their original physical slot when staying in the same container.
            foreach (var p in group)
            {
                var originKey = KeyOf(p);
                if (result.ContainsKey(originKey) || absorbed.Any(a => a.OriginKey == originKey))
                {
                    continue;
                }

                if (isArmoury && !TryArmouryRange(type, p, metadata, out _, out _))
                {
                    continue;
                }

                if (!isArmoury && p.IsProtected && string.Equals(p.SourceContainerId, group.Key, StringComparison.Ordinal))
                {
                    var originalSlot = SlotLinearMapper.ToLinear(
                        type,
                        p.OriginalStack.SubContainerKey,
                        p.OriginalStack.SlotIndex,
                        -1,
                        totalSlots);
                    if (originalSlot >= 0 && originalSlot < totalSlots && occupied[originalSlot] is null)
                    {
                        occupied[originalSlot] = originKey;
                        result[originKey] = originalSlot;
                    }
                }
            }

            // Pass 2: explicit slot pins.
            foreach (var p in group)
            {
                var originKey = KeyOf(p);
                if (result.ContainsKey(originKey) || absorbed.Any(a => a.OriginKey == originKey))
                {
                    continue;
                }

                if (p.PreferredTargetLinearSlot is not { } preferred
                    || preferred < 0
                    || preferred >= totalSlots
                    || occupied[preferred] is not null)
                {
                    continue;
                }

                if (isArmoury
                    && (!TryArmouryRange(type, p, metadata, out var start, out var range)
                        || preferred < start
                        || preferred >= start + range))
                {
                    continue;
                }

                occupied[preferred] = originKey;
                result[originKey] = preferred;
            }

            // Pass 3: fill remaining slots in the current placement order without sorting.
            // For Player Inventory with >= 2 bags reserved, place items marked for immediate sale
            // into the reserved last 2 bags (staging & immediate-sale zone) so bags 1-2 hold kept items.
            var playerReservedStart = type == ContainerType.PlayerInventory && totalSlots >= PlayerInventoryPolicy.MinimumVacantSlots
                ? totalSlots - PlayerInventoryPolicy.MinimumVacantSlots
                : -1;
            foreach (var p in group)
            {
                var originKey = KeyOf(p);
                if (result.ContainsKey(originKey) || absorbed.Any(a => a.OriginKey == originKey))
                {
                    continue;
                }

                var cursor = 0;
                var limit = totalSlots;
                if (isArmoury)
                {
                    if (!TryArmouryRange(type, p, metadata, out var start, out var range))
                    {
                        continue;
                    }

                    cursor = start;
                    limit = start + range;
                }
                else if (playerReservedStart >= 0 && PlayerInventoryPolicy.IsImmediateSalePlacement(p))
                {
                    cursor = playerReservedStart;
                }

                while (cursor < limit && occupied[cursor] is not null)
                {
                    cursor++;
                }

                if (cursor >= limit)
                {
                    continue;
                }

                occupied[cursor] = originKey;
                result[originKey] = cursor;
            }

            foreach (var (originKey, anchorKey) in absorbed)
            {
                if (result.TryGetValue(anchorKey, out var anchorSlot))
                {
                    result[originKey] = anchorSlot;
                }
            }
        }

        return result;
    }

    private static bool TryArmouryRange(
        ContainerType type,
        PlannedItemPlacement placement,
        IMetadataService? metadata,
        out int start,
        out int capacity)
    {
        start = 0;
        capacity = 0;
        if (type != ContainerType.ArmouryChest)
        {
            return false;
        }

        var subKey = SlotLinearMapper.ArmourySubKeyForItem(metadata?.GetItemMetadata(placement.OriginalStack.ItemId));
        if (subKey is null && string.Equals(placement.OriginalStack.ContainerId, placement.TargetContainerId, StringComparison.Ordinal))
        {
            subKey = placement.OriginalStack.SubContainerKey;
        }

        if (subKey is null)
        {
            return false;
        }

        start = SlotLinearMapper.ArmouryOffset(subKey);
        capacity = SlotLinearMapper.ArmouryCapacity(subKey);
        return start >= 0 && capacity > 0;
    }

    public static string KeyOf(PlannedItemPlacement placement)
        => OwnershipAssessment.MakeSlotKey(
            placement.OriginalStack.ContainerId,
            placement.OriginalStack.SubContainerKey,
            placement.OriginalStack.SlotIndex);
}
