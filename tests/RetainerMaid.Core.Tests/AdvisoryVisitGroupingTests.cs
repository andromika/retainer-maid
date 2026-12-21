using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class AdvisoryVisitGroupingTests
{
    [Fact]
    public void GroupsDifferentActionsAtOneRetainer_AndSeparatesTransferEndpoints()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new CharacterInventoryState
        {
            CharacterContentId = 1, CharacterName = "Test", HomeWorld = "Test", EvaluatedAtUtc = now,
            Containers = new[] { ("player", ContainerType.PlayerInventory), ("r1", ContainerType.Retainer), ("r2", ContainerType.Retainer) }
                .Select(c => new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = c.Item1, DisplayName = c.Item1, Type = c.Item2, Capacity = 10,
                        IsAvailable = true, Access = ContainerAccess.Live, Capabilities = ContainerCapabilities.ReadCached,
                    },
                }).ToList(),
        };
        AdvisoryRecommendation Rec(string key, string source, string? destination, AdvisoryCategory category) => new()
        {
            SlotKey = key, ItemId = 1, ItemName = "Item", Quantity = 1, ContainerId = source, ContainerName = source,
            SuggestedAction = category.ToString(), Reason = "Test", Category = category, DestinationContainerId = destination,
            AffectedStacks = [new AdvisoryAffectedStack
            {
                SlotKey = key, ItemId = 1, ItemName = "Item", Quantity = 1,
                SourceContainerId = source, SourceContainerName = source, DestinationContainerId = destination,
            }],
        };
        var groups = new AdvisoryVisitGroupingService().Group(state, [
            Rec("a", "r1", null, AdvisoryCategory.Armoire),
            Rec("b", "r1", "r2", AdvisoryCategory.Relocation),
            Rec("c", "player", "r1", AdvisoryCategory.Relocation),
            Rec("d", "r1", "r1", AdvisoryCategory.Consolidation),
        ]);
        var first = groups.Single(g => g.ContainerId == "r1");
        Assert.Contains(first.Actions, a => a.Category == AdvisoryCategory.Armoire);
        Assert.Contains(first.Actions, a => a.Step == AdvisoryVisitStep.Withdraw && a.Stacks.Any(s => s.SlotKey == "b"));
        Assert.Contains(first.Actions, a => a.Step == AdvisoryVisitStep.Deposit && a.Stacks.Any(s => s.SlotKey == "c"));
        Assert.Contains(first.Actions, a => a.Step == AdvisoryVisitStep.AtRetainer && a.Stacks.Any(s => s.SlotKey == "d"));
        Assert.Contains(groups.Single(g => g.ContainerId == "r2").Actions,
            a => a.Step == AdvisoryVisitStep.Deposit && a.Stacks.Any(s => s.SlotKey == "b"));
    }
}
