using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Intelligence;

public enum AdvisoryVisitStep { Other, AtRetainer, Withdraw, Deposit }

public sealed record AdvisoryVisitAction(
    AdvisoryCategory Category, string Action, string? Destination, AdvisoryVisitStep Step,
    AdvisorySafetyStatus SafetyStatus, bool IsDeferred, IReadOnlyList<AdvisoryAffectedStack> Stacks,
    IReadOnlyList<string> Warnings, IReadOnlyList<string> Reasons);

public sealed record AdvisoryVisitGroup(string? ContainerId, string Name, IReadOnlyList<AdvisoryVisitAction> Actions);

/// <summary>Organizes suggestions around the inventory that must be open for each step.</summary>
public sealed class AdvisoryVisitGroupingService
{
    public IReadOnlyList<AdvisoryVisitGroup> Group(CharacterInventoryState state, IEnumerable<AdvisoryRecommendation> recommendations)
    {
        var containers = state.Containers.Select(c => c.Snapshot).ToDictionary(c => c.ContainerId, StringComparer.Ordinal);
        bool IsRetainer(string? id) => id is not null && containers.TryGetValue(id, out var c) && c.Type == ContainerType.Retainer;
        var entries = new List<(string Visit, AdvisoryVisitStep Step, AdvisoryRecommendation Rec, AdvisoryAffectedStack Stack)>();
        foreach (var rec in recommendations)
        {
            foreach (var stack in rec.AffectedStacks)
            {
                var source = stack.SourceContainerId;
                var destination = stack.DestinationContainerId ?? rec.DestinationContainerId;
                var transfer = rec.Category is AdvisoryCategory.Relocation or AdvisoryCategory.Consolidation;
                if (transfer)
                {
                    if (IsRetainer(source) && source != destination)
                        entries.Add((source, AdvisoryVisitStep.Withdraw, rec, stack));
                    if (IsRetainer(destination))
                        entries.Add((destination!, source == destination ? AdvisoryVisitStep.AtRetainer : AdvisoryVisitStep.Deposit, rec, stack));
                    else if (!IsRetainer(source))
                        entries.Add(("", AdvisoryVisitStep.Other, rec, stack));
                }
                else if (IsRetainer(source))
                {
                    var reviewOnly = rec.IsDeferred || rec.Category == AdvisoryCategory.OwnershipReview
                        || rec.SafetyStatus is AdvisorySafetyStatus.Protected or AdvisorySafetyStatus.RequiresManualReview;
                    entries.Add((source, reviewOnly ? AdvisoryVisitStep.AtRetainer : AdvisoryVisitStep.Withdraw, rec, stack));
                }
                else entries.Add(("", AdvisoryVisitStep.Other, rec, stack));
            }
        }
        return entries.GroupBy(e => e.Visit, StringComparer.Ordinal)
            .Select(visit => new AdvisoryVisitGroup(visit.Key.Length == 0 ? null : visit.Key,
                visit.Key.Length == 0 ? "Other actions" : containers[visit.Key].DisplayName,
                visit.GroupBy(e => (e.Step, e.Rec.Category, e.Rec.SuggestedAction,
                        Destination: e.Stack.DestinationContainerId ?? e.Rec.DestinationContainerId ?? e.Rec.DestinationContainerName,
                        e.Rec.SafetyStatus, e.Rec.IsDeferred))
                    .Select(action => new AdvisoryVisitAction(action.Key.Category, action.Key.SuggestedAction,
                        action.Key.Destination, action.Key.Step, action.Key.SafetyStatus, action.Key.IsDeferred,
                        action.Select(e => e.Stack).DistinctBy(s => s.SlotKey).ToList(),
                        action.Select(e => e.Rec.Warning).Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!).Distinct().ToList(),
                        action.Select(e => e.Rec.Reason).Distinct().ToList()))
                    .OrderBy(a => a.Step).ThenBy(a => a.Category).ToList()))
            .OrderBy(g => g.ContainerId is null)
            .ThenBy(g => g.ContainerId is not null && containers.TryGetValue(g.ContainerId, out var snap)
                ? snap.RetainerOrder ?? int.MaxValue
                : int.MaxValue)
            .ThenBy(g => g.ContainerId is not null && containers.TryGetValue(g.ContainerId, out var snap)
                ? snap.RetainerId ?? ulong.MaxValue
                : ulong.MaxValue)
            .ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
    }
}
