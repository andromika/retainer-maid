using System.Collections.ObjectModel;

namespace RetainerMaid.Core.ExecutionPlanner;

public sealed record MissingItemRecord(
    ContainerId Container,
    string ItemKey,
    int MissingQuantity);

public sealed record UntouchedItemRecord(
    ContainerId Container,
    SlotRef SourceSlot,
    string ItemKey,
    int Quantity);

public sealed class ReconciliationReport
{
    public IReadOnlyList<MissingItemRecord> RemovedMissingItems { get; }
    public IReadOnlyList<UntouchedItemRecord> UntouchedNewItems { get; }
    public int MatchedItemInstances { get; }

    public ReconciliationReport(
        IEnumerable<MissingItemRecord> removedMissingItems,
        IEnumerable<UntouchedItemRecord> untouchedNewItems,
        int matchedItemInstances)
    {
        RemovedMissingItems = new ReadOnlyCollection<MissingItemRecord>(removedMissingItems.ToList());
        UntouchedNewItems = new ReadOnlyCollection<UntouchedItemRecord>(untouchedNewItems.ToList());
        MatchedItemInstances = matchedItemInstances;
    }
}

public sealed class ReconciliationResult
{
    public WorldStateSnapshot FrozenInitialState { get; }
    public TargetPlan FrozenTargetPlan { get; }
    public ReconciliationReport Report { get; }

    public ReconciliationResult(
        WorldStateSnapshot frozenInitialState,
        TargetPlan frozenTargetPlan,
        ReconciliationReport report)
    {
        FrozenInitialState = frozenInitialState;
        FrozenTargetPlan = frozenTargetPlan;
        Report = report;
    }
}

/// <summary>
/// Phase 2: 3-Way State Reconciliation & Freeze.
/// Diffs LiveCurrentState against PresumedOldState per container and ItemKey,
/// prunes missing items from TargetPlan, marks unexpected live items as IsLocked = true
/// so they are never moved and remain permanently occupying their slots, and deep-clones
/// both snapshots into immutable frozen models.
/// </summary>
public static class StateReconciler
{
    public static ReconciliationResult Reconcile(
        WorldStateSnapshot presumedOldState,
        TargetPlan targetPlan,
        WorldStateSnapshot liveCurrentState)
    {
        ArgumentNullException.ThrowIfNull(presumedOldState);
        ArgumentNullException.ThrowIfNull(targetPlan);
        ArgumentNullException.ThrowIfNull(liveCurrentState);

        var removedMissing = new List<MissingItemRecord>();
        var untouchedNew = new List<UntouchedItemRecord>();
        var missingQtyByItemKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var frozenContainers = new List<ContainerState>();
        var matchedInstances = 0;

        var allContainerIds = presumedOldState.Containers.Keys
            .Union(liveCurrentState.Containers.Keys)
            .OrderBy(id => id)
            .ToList();

        foreach (var containerId in allContainerIds)
        {
            var hasOld = presumedOldState.TryGet(containerId, out var oldContainer);
            var hasLive = liveCurrentState.TryGet(containerId, out var liveContainer);

            var oldItems = hasOld ? oldContainer.Items : [];
            var liveItems = hasLive ? liveContainer.Items : [];

            // Group old quantities by ItemKey in this container
            var oldQtyByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in oldItems)
            {
                oldQtyByKey[item.ItemKey] = oldQtyByKey.GetValueOrDefault(item.ItemKey) + item.Quantity;
            }

            // Track remaining old quantity per ItemKey to match against live stacks
            var remainingOldQtyByKey = new Dictionary<string, int>(oldQtyByKey, StringComparer.Ordinal);
            var reconciledLiveItems = new List<ItemInstance>();

            // Process live items in deterministic slot order
            foreach (var liveItem in liveItems.OrderBy(i => i.SourceSlot).ThenBy(i => i.ItemKey, StringComparer.Ordinal))
            {
                var availableOldQty = remainingOldQtyByKey.GetValueOrDefault(liveItem.ItemKey);

                if (availableOldQty <= 0)
                {
                    // Completely unexpected item in live state -> lock it in place
                    reconciledLiveItems.Add(liveItem.WithLocked(true));
                    untouchedNew.Add(new UntouchedItemRecord(
                        containerId,
                        liveItem.SourceSlot,
                        liveItem.ItemKey,
                        liveItem.Quantity));
                }
                else if (liveItem.Quantity <= availableOldQty)
                {
                    // Fully matched against presumed old state
                    remainingOldQtyByKey[liveItem.ItemKey] = availableOldQty - liveItem.Quantity;
                    reconciledLiveItems.Add(liveItem.WithLocked(false));
                    matchedInstances++;
                }
                else
                {
                    // Single live stack has excess quantity beyond presumed old state.
                    // Cannot move this stack without touching the unexpected excess quantity,
                    // so lock the stack in place and record the excess as untouched.
                    var excess = liveItem.Quantity - availableOldQty;
                    remainingOldQtyByKey[liveItem.ItemKey] = 0;
                    reconciledLiveItems.Add(liveItem.WithLocked(true));
                    untouchedNew.Add(new UntouchedItemRecord(
                        containerId,
                        liveItem.SourceSlot,
                        liveItem.ItemKey,
                        excess));
                    // The matched portion cannot be moved either because it shares the locked stack;
                    // prune it from TargetPlan so the solver never expects a locked stack to move.
                    missingQtyByItemKey[liveItem.ItemKey] = missingQtyByItemKey.GetValueOrDefault(liveItem.ItemKey) + availableOldQty;
                }
            }

            // Any leftover presumed-old quantity was missing in live state
            foreach (var (itemKey, leftoverQty) in remainingOldQtyByKey.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (leftoverQty > 0)
                {
                    removedMissing.Add(new MissingItemRecord(containerId, itemKey, leftoverQty));
                    missingQtyByItemKey[itemKey] = missingQtyByItemKey.GetValueOrDefault(itemKey) + leftoverQty;
                }
            }

            if (hasLive)
            {
                frozenContainers.Add(new ContainerState(containerId, liveContainer.TotalCapacity, reconciledLiveItems));
            }
        }

        // Prune missing quantities from TargetPlan (deep-cloned)
        var remainingToPrune = new Dictionary<string, int>(missingQtyByItemKey, StringComparer.Ordinal);
        var prunedAssignments = new List<TargetAssignment>();

        foreach (var assignment in targetPlan.Assignments)
        {
            var pruneQty = remainingToPrune.GetValueOrDefault(assignment.ItemKey);
            if (pruneQty <= 0)
            {
                prunedAssignments.Add(assignment with { });
                continue;
            }

            if (pruneQty >= assignment.Quantity)
            {
                remainingToPrune[assignment.ItemKey] = pruneQty - assignment.Quantity;
                // Entire assignment pruned
            }
            else
            {
                remainingToPrune[assignment.ItemKey] = 0;
                prunedAssignments.Add(new TargetAssignment(
                    assignment.ItemKey,
                    assignment.Quantity - pruneQty,
                    assignment.Destination));
            }
        }

        var frozenInitial = new WorldStateSnapshot(
            liveCurrentState.Timestamp,
            frozenContainers,
            liveCurrentState.ReadOnlyPlayerUniqueIds,
            liveCurrentState.ReadOnlyPlayerUniqueLocations).DeepClone();
        var frozenTarget = new TargetPlan(prunedAssignments).DeepClone();
        var report = new ReconciliationReport(removedMissing, untouchedNew, matchedInstances);

        return new ReconciliationResult(frozenInitial, frozenTarget, report);
    }
}
