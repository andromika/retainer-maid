using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Intelligence;

/// <summary>
/// Aggregates item-level recommendations into one clean card per actionable category
/// (e.g. all NPC sales in one card, all GC turn-ins in one card, all Market Board deals in one card).
/// </summary>
public sealed class AdvisoryAggregationService
{
    public IReadOnlyList<AdvisoryGroup> Aggregate(IEnumerable<AdvisoryRecommendation> recommendations)
    {
        ArgumentNullException.ThrowIfNull(recommendations);

        var groups = new List<AdvisoryGroup>();
        var byCategory = recommendations
            .Where(r => !r.IsDeferred)
            .GroupBy(r => r.Category);

        foreach (var group in byCategory)
        {
            var recs = group
                .OrderByDescending(r => r.EstimatedGil)
                .ThenBy(r => r.ItemName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var stacks = recs
                .SelectMany(r => r.AffectedStacks)
                .GroupBy(s => s.SlotKey, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderByDescending(s => s.EstimatedGil)
                .ThenBy(s => s.ItemName, StringComparer.OrdinalIgnoreCase)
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
            var totalGil = recs.Sum(r => r.EstimatedGil);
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
            var storageGroups = recs.Select(r => r.StorageGroup).Distinct().ToList();
            var destination = first.DestinationContainerName
                ?? recs.Select(r => r.DestinationContainerName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

            groups.Add(new AdvisoryGroup
            {
                Id = group.Key.ToString(),
                Category = first.Category,
                Action = first.SuggestedAction,
                Description = first.Reason,
                StorageGroup = storageGroups.Count == 1 ? storageGroups[0] : StorageGroup.Miscellaneous,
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
                IsDeferred = false,
                EstimatedGil = totalGil,
                Recommendations = recs,
            });
        }

        return groups
            .OrderBy(g => g.Category)
            .ToList();
    }
}
