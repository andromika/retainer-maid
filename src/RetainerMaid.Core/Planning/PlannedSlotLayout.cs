using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Resolves the visual linear slot of every planned placement inside its target container.
/// The order of <see cref="ProposedLayout.Placements"/> is authoritative. Explicit slot pins
/// and user-protected items anchor first; remaining stacks fill free slots in plan order.
/// </summary>
public static class PlannedSlotLayout
{
    public static IReadOnlyDictionary<string, int> ComputeOrganizerVisual(ProposedLayout layout, CharacterInventoryState state)
    {
        // The plan placement order and explicit slot pins fully determine the visual layout,
        // and remaining stacks fill free slots without gaps.
        return Compute(layout, state);
    }

    public static IReadOnlyDictionary<string, int> Compute(
        ProposedLayout layout,
        CharacterInventoryState state)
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
            var capacity = snap?.Capacity > 0
                ? snap.Capacity
                : summary?.Capacity > 0
                    ? summary.Capacity
                    : Math.Max(35, group.Count());

            var totalSlots = Math.Max(capacity, group.Count());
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

                if (p.IsProtected && string.Equals(p.SourceContainerId, group.Key, StringComparison.Ordinal))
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

                if (p.PreferredTargetLinearSlot is { } preferred
                    && preferred >= 0
                    && preferred < totalSlots
                    && occupied[preferred] is null)
                {
                    occupied[preferred] = originKey;
                    result[originKey] = preferred;
                }
            }

            // Pass 3: fill remaining slots in the current placement order without sorting.
            var cursor = 0;
            foreach (var p in group)
            {
                var originKey = KeyOf(p);
                if (result.ContainsKey(originKey) || absorbed.Any(a => a.OriginKey == originKey))
                {
                    continue;
                }

                while (cursor < totalSlots && occupied[cursor] is not null)
                {
                    cursor++;
                }

                if (cursor >= totalSlots)
                {
                    break;
                }

                occupied[cursor] = originKey;
                result[originKey] = cursor;
                cursor++;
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

    public static string KeyOf(PlannedItemPlacement placement)
        => OwnershipAssessment.MakeSlotKey(
            placement.OriginalStack.ContainerId,
            placement.OriginalStack.SubContainerKey,
            placement.OriginalStack.SlotIndex);
}
