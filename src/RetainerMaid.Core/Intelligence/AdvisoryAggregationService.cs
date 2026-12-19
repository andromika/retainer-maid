using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Intelligence;

/// <summary>
/// Groups item-level recommendations into compact, meaningful actions. Grouping keys
/// include storage group and destination so unrelated items are never combined merely
/// because they share an action verb.
/// </summary>
public sealed class AdvisoryAggregationService
{
    public IReadOnlyList<AdvisoryGroup> Aggregate(IEnumerable<AdvisoryRecommendation> recommendations)
    {
        ArgumentNullException.ThrowIfNull(recommendations);

        var groups = new List<AdvisoryGroup>();
        var byKey = recommendations
            .GroupBy(r => (
                r.Category,
                Action: r.SuggestedAction,
                r.StorageGroup,
                Destination: r.DestinationContainerId ?? r.DestinationContainerName ?? string.Empty,
                r.IsDeferred));

        foreach (var group in byKey)
        {
            var recs = group.ToList();
            var stacks = recs
                .SelectMany(r => r.AffectedStacks)
                .GroupBy(s => s.SlotKey, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();

            var totalQuantity = stacks.Count > 0
                ? stacks.Sum(s => s.Quantity)
                : recs.Sum(r => r.Quantity);
            var stackCount = stacks.Count > 0 ? stacks.Count : recs.Count;
            var slotsFreed = recs.Sum(r => r.IsSlotImpactKnown ? r.SlotsFreed : 0);
            var consumed = recs.Sum(r => r.IsSlotImpactKnown ? r.SlotsConsumedAtDestination : 0);
            var isKnown = recs.All(r => r.IsSlotImpactKnown);
            var playerFreed = recs.Where(r => r.FreesPlayerInventorySlots).Sum(r => r.SlotsFreed);
            var retainerFreed = recs.Where(r => r.FreesRetainerSlots).Sum(r => r.SlotsFreed);
            var sources = recs
                .Select(r => r.ContainerName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            var warnings = recs
                .Select(r => r.Warning)
                .Where(w => !string.IsNullOrWhiteSpace(w))
                .Select(w => w!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var first = recs[0];
            var destination = first.DestinationContainerName
                ?? recs.Select(r => r.DestinationContainerName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

            var key = $"{group.Key.Category}|{group.Key.Action}|{group.Key.StorageGroup}|{group.Key.Destination}|{group.Key.IsDeferred}";
            groups.Add(new AdvisoryGroup
            {
                Id = key,
                Category = first.Category,
                Action = first.SuggestedAction,
                Description = first.Reason,
                StorageGroup = first.StorageGroup,
                AffectedStacks = stacks,
                TotalQuantity = totalQuantity,
                StackCount = stackCount,
                SlotsFreed = slotsFreed,
                SlotsConsumedAtDestination = consumed,
                PlayerInventorySlotsFreed = playerFreed,
                RetainerSlotsFreed = retainerFreed,
                IsSlotImpactKnown = isKnown,
                SlotImpactNote = first.SlotImpactNote,
                SourceContainerNames = sources,
                SuggestedDestination = destination,
                SafetyStatus = first.SafetyStatus,
                Warnings = warnings,
                IsDeferred = first.IsDeferred,
                Recommendations = recs,
            });
        }

        return groups
            .OrderBy(g => g.Category)
            .ThenBy(g => g.StorageGroup)
            .ThenBy(g => g.Action, StringComparer.Ordinal)
            .ThenBy(g => g.Id, StringComparer.Ordinal)
            .ToList();
    }
}
