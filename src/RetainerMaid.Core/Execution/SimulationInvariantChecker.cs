using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Execution;

public static class SimulationInvariantChecker
{
    public static IReadOnlyList<string> CheckInvariants(
        CharacterInventoryState initial,
        CharacterInventoryState current,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyCollection<string>? userProtectedSlotKeys = null)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(dispositions);

        var violations = new List<string>();

        // 1. Quantity conservation per IdentityKey (no duplication, no loss)
        _ = dispositions;
        var initialTotals = SumByIdentity(initial);
        var currentTotals = SumByIdentity(current);

        foreach (var (key, expectedQty) in initialTotals)
        {
            var actualQty = currentTotals.GetValueOrDefault(key);
            if (actualQty != expectedQty)
            {
                violations.Add($"Quantity mismatch for '{key}': expected {expectedQty}, found {actualQty}.");
            }
        }

        foreach (var key in currentTotals.Keys.Where(k => !initialTotals.ContainsKey(k)))
        {
            violations.Add($"Unexpected duplicated/foreign item identity '{key}' appeared in inventory.");
        }

        // 2. Non-positive quantities and container capacities
        foreach (var entry in current.Containers)
        {
            var snap = entry.Snapshot;
            if (snap.Capacity > 0 && snap.Items.Count > snap.Capacity)
            {
                violations.Add($"Container '{snap.DisplayName}' exceeded capacity ({snap.Items.Count}/{snap.Capacity}).");
            }

            foreach (var item in snap.Items)
            {
                if (item.Quantity <= 0)
                {
                    violations.Add($"Invalid quantity {item.Quantity} for item #{item.ItemId} in '{snap.DisplayName}'.");
                }
            }
        }

        // 3. User-protected items must remain in their exact original container with exact quantity.
        // System safety classifications are not movement locks.
        var currentByContainer = current.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);
        var protectedExpectedByContainer = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        if (userProtectedSlotKeys is { Count: > 0 })
        foreach (var entry in initial.Containers)
        {
            foreach (var item in entry.Snapshot.Items)
            {
                var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                if (userProtectedSlotKeys.Contains(slotKey))
                {
                    if (!protectedExpectedByContainer.TryGetValue(entry.Snapshot.ContainerId, out var map))
                    {
                        map = new Dictionary<string, int>(StringComparer.Ordinal);
                        protectedExpectedByContainer[entry.Snapshot.ContainerId] = map;
                    }

                    var idKey = NormalizeIdentity(item);
                    map[idKey] = map.GetValueOrDefault(idKey) + item.Quantity;
                }
            }
        }

        foreach (var (containerId, expectedMap) in protectedExpectedByContainer)
        {
            if (!currentByContainer.TryGetValue(containerId, out var snap))
            {
                violations.Add($"Protected item container '{containerId}' missing from current state.");
                continue;
            }

            foreach (var (idKey, minQty) in expectedMap)
            {
                var actualQty = snap.Items.Where(i => NormalizeIdentity(i) == idKey).Sum(i => i.Quantity);
                if (actualQty < minQty)
                {
                    violations.Add($"Protected item '{idKey}' moved or lost from '{containerId}' (expected >= {minQty}, found {actualQty}).");
                }
            }
        }

        // 4. Unavailable containers must remain untouched
        foreach (var entry in initial.Containers.Where(c => !c.Snapshot.IsAvailable))
        {
            if (!currentByContainer.TryGetValue(entry.Snapshot.ContainerId, out var currSnap))
            {
                violations.Add($"Unavailable container '{entry.Snapshot.DisplayName}' vanished.");
                continue;
            }

            if (currSnap.Items.Count != entry.Snapshot.Items.Count)
            {
                violations.Add($"Unavailable container '{entry.Snapshot.DisplayName}' item count changed ({entry.Snapshot.Items.Count} -> {currSnap.Items.Count}).");
            }
        }

        return violations;
    }

    private static Dictionary<string, int> SumByIdentity(CharacterInventoryState state)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in state.Containers)
        {
            foreach (var item in entry.Snapshot.Items)
            {
                var key = NormalizeIdentity(item);
                map[key] = map.GetValueOrDefault(key) + item.Quantity;
            }
        }
        return map;
    }

    private static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
}
