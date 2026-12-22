using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ExecutionPlanManagerTests
{
    [Fact]
    public void StartsNotCalculated_AndBecomesFreshOnlyAfterCalculateFromScratch()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plannerPlan) = BuildSimplePlannerState(now, targetContainerId: "retainer:2");

        var manager = new ExecutionPlanManager();
        Assert.Equal(ExecutionPlanStatus.NotCalculated, manager.Status);
        Assert.False(manager.IsFresh);
        Assert.Null(manager.FreshPlan);

        // Notifying planner state alone must NOT auto-populate an execution plan.
        Assert.False(manager.NotifyPlannerState(state, plannerPlan));
        Assert.Equal(ExecutionPlanStatus.NotCalculated, manager.Status);
        Assert.Null(manager.FreshPlan);

        // Explicitly calculating from scratch produces a fresh execution plan.
        var calculated = manager.CalculateFromScratch(state, plannerPlan, dispositions, metadata, now);
        Assert.NotNull(calculated);
        Assert.Equal(ExecutionPlanStatus.Fresh, manager.Status);
        Assert.True(manager.IsFresh);
        Assert.Same(calculated, manager.FreshPlan);
        Assert.True(calculated!.Plan.MoveGraph.IsFeasible);
        Assert.NotEmpty(calculated.Plan.MoveGraph.Operations);
        Assert.NotEmpty(calculated.MacroSteps);
    }

    [Fact]
    public void PlannerChange_InvalidatesCalculatedExecutionPlan_UntilRecalculatedFromScratch()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, planA) = BuildSimplePlannerState(now, targetContainerId: "retainer:2");

        var manager = new ExecutionPlanManager();
        var calcA = manager.CalculateFromScratch(state, planA, dispositions, metadata, now);
        Assert.NotNull(calcA);
        Assert.True(manager.IsFresh);

        // Re-notifying the exact same planner state does NOT invalidate.
        Assert.False(manager.NotifyPlannerState(state, planA));
        Assert.True(manager.IsFresh);
        Assert.NotNull(manager.FreshPlan);

        // Changing the planner target invalidates the execution plan immediately.
        var (_, _, _, planB) = BuildSimplePlannerState(now, targetContainerId: "player:inventory");
        Assert.True(manager.NotifyPlannerState(state, planB));
        Assert.Equal(ExecutionPlanStatus.Invalidated, manager.Status);
        Assert.False(manager.IsFresh);
        Assert.Null(manager.FreshPlan);
        Assert.False(string.IsNullOrWhiteSpace(manager.InvalidationReason));

        // Recalculating from scratch produces a new fresh execution plan reflecting planB.
        var calcB = manager.CalculateFromScratch(state, planB, dispositions, metadata, now.AddSeconds(5));
        Assert.NotNull(calcB);
        Assert.Equal(ExecutionPlanStatus.Fresh, manager.Status);
        Assert.True(manager.IsFresh);
        Assert.NotEqual(calcA!.PlannerFingerprint, calcB!.PlannerFingerprint);
        Assert.All(calcB.Plan.MoveGraph.Operations, op => Assert.Equal("player:inventory", op.DestinationContainerId));
    }

    [Fact]
    public void IncompleteOrLimboPlanner_CannotCalculateExecutionPlan()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, completePlan) = BuildSimplePlannerState(now, targetContainerId: "retainer:2");

        var incompletePlan = new ReorganizationPlan
        {
            Layout = completePlan.Layout,
            MoveGraph = completePlan.MoveGraph,
            Validation = completePlan.Validation,
            UnassignedStackCount = 1,
        };

        var manager = new ExecutionPlanManager();
        Assert.Null(manager.CalculateFromScratch(state, incompletePlan, dispositions, metadata, now));
        Assert.False(manager.IsFresh);
        Assert.Null(manager.FreshPlan);

        var limboPlan = new ReorganizationPlan
        {
            Layout = completePlan.Layout,
            MoveGraph = completePlan.MoveGraph,
            Validation = completePlan.Validation,
            UnassignedStackCount = 0,
            DecisionLimboSlotKeys = ["retainer:1|RetainerPage1|0"],
        };

        Assert.Null(manager.CalculateFromScratch(state, limboPlan, dispositions, metadata, now));
        Assert.False(manager.IsFresh);
        Assert.Null(manager.FreshPlan);
    }

    [Fact]
    public void CalculateFromScratch_ComputesStraightPath_NeverMovesItemsAlreadyInTargetContainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Test Ore", StackSize = 999 },
        });

        var stackR1 = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 10,
            Quantity = 5,
            IdentityKey = "item:10:0",
        };
        var stackR2 = new ItemStack
        {
            ContainerId = "retainer:2",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 10,
            Quantity = 5,
            IdentityKey = "item:10:0",
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 4242,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "player:inventory",
                        DisplayName = "Player Inventory",
                        Type = ContainerType.PlayerInventory,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadLive,
                        Capacity = 20,
                        IsAvailable = true,
                        CapturedAtUtc = now,
                        Items = [],
                    },
                },
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "retainer:1",
                        DisplayName = "Retainer 1",
                        Type = ContainerType.Retainer,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadLive,
                        RetainerId = 1,
                        Capacity = 20,
                        IsAvailable = true,
                        CapturedAtUtc = now,
                        Items = [stackR1],
                    },
                },
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "retainer:2",
                        DisplayName = "Retainer 2",
                        Type = ContainerType.Retainer,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadLive,
                        RetainerId = 2,
                        Capacity = 20,
                        IsAvailable = true,
                        CapturedAtUtc = now,
                        Items = [stackR2],
                    },
                },
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "retainer:3",
                        DisplayName = "Retainer 3",
                        Type = ContainerType.Retainer,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadLive,
                        RetainerId = 3,
                        Capacity = 20,
                        IsAvailable = true,
                        CapturedAtUtc = now,
                        Items = [],
                    },
                },
            ],
        };

        // Raw planner layout has a redundant chain: R1 -> R2 (Consolidated) AND R2 -> R3 (Moved),
        // even though R2 ALREADY has Item 10 x5!
        var rawPlannerPlan = new ReorganizationPlan
        {
            Layout = new ProposedLayout
            {
                CharacterContentId = 4242,
                GeneratedAtUtc = now,
                Placements =
                [
                    new PlannedItemPlacement
                    {
                        OriginalStack = stackR1,
                        SourceContainerId = "retainer:1",
                        TargetContainerId = "retainer:2",
                        PlannedQuantity = 5,
                        ChangeKind = PlannedChangeKind.Consolidated,
                        ConsolidateIntoSlotKey = "retainer:2|RetainerPage1|0",
                        Reason = "Redundant consolidation",
                    },
                    new PlannedItemPlacement
                    {
                        OriginalStack = stackR2,
                        SourceContainerId = "retainer:2",
                        TargetContainerId = "retainer:3",
                        PlannedQuantity = 5,
                        ChangeKind = PlannedChangeKind.Moved,
                        Reason = "Redundant move out of R2",
                    },
                ],
            },
            MoveGraph = new MoveGraph { IsFeasible = true },
            Validation = new Validation.PlanValidationResult(),
        };

        var manager = new ExecutionPlanManager();
        var calculated = manager.CalculateFromScratch(
            state,
            rawPlannerPlan,
            new Dictionary<string, DispositionDecision>(StringComparer.Ordinal),
            metadata,
            now);

        Assert.NotNull(calculated);
        Assert.True(calculated!.Plan.MoveGraph.IsFeasible);
        // Straight path must ONLY move R1 -> Player -> R3, never touching R2!
        Assert.Equal(2, calculated.Plan.MoveGraph.Operations.Count);
        Assert.DoesNotContain(calculated.Plan.MoveGraph.Operations, op =>
            op.SourceContainerId == "retainer:2" || op.DestinationContainerId == "retainer:2");
        Assert.Equal("retainer:1", calculated.Plan.MoveGraph.Operations[0].SourceContainerId);
        Assert.Equal("player:inventory", calculated.Plan.MoveGraph.Operations[0].DestinationContainerId);
        Assert.Equal("player:inventory", calculated.Plan.MoveGraph.Operations[1].SourceContainerId);
        Assert.Equal("retainer:3", calculated.Plan.MoveGraph.Operations[1].DestinationContainerId);
    }

    private static (
        CharacterInventoryState State,
        IMetadataService Metadata,
        Dictionary<string, DispositionDecision> Dispositions,
        ReorganizationPlan PlannerPlan)
        BuildSimplePlannerState(DateTimeOffset now, string targetContainerId)
    {
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Test Ore", StackSize = 999 },
        });

        var stack = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 10,
            Quantity = 5,
            IdentityKey = "item:10:0",
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 4242,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "player:inventory",
                        DisplayName = "Player Inventory",
                        Type = ContainerType.PlayerInventory,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadLive,
                        Capacity = 20,
                        IsAvailable = true,
                        CapturedAtUtc = now,
                        Items = [],
                    },
                },
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "retainer:1",
                        DisplayName = "Retainer 1",
                        Type = ContainerType.Retainer,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadLive,
                        RetainerId = 1,
                        Capacity = 20,
                        IsAvailable = true,
                        CapturedAtUtc = now,
                        Items = [stack],
                    },
                },
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "retainer:2",
                        DisplayName = "Retainer 2",
                        Type = ContainerType.Retainer,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadLive,
                        RetainerId = 2,
                        Capacity = 20,
                        IsAvailable = true,
                        CapturedAtUtc = now,
                        Items = [],
                    },
                },
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>(StringComparer.Ordinal)
        {
            [OwnershipAssessment.MakeSlotKey("retainer:1", "RetainerPage1", 0)] = new DispositionDecision
            {
                ItemId = 10,
                IdentityKey = "item:10:0",
                Action = ItemDisposition.Keep,
                Reason = "Keep",
                Confidence = 1.0f,
                Classification = new ClassificationResult
                {
                    ItemId = 10,
                    IdentityKey = "item:10:0",
                    Tags = new HashSet<string>(),
                    Evaluations = [],
                },
            },
        };

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [10] = new() { ItemId = 10, PinnedContainerId = targetContainerId, UpdatedAtUtc = now },
        };

        var layout = new LayoutOptimizationService().GenerateLayout(
            state,
            metadata,
            dispositions,
            overrides,
            new PlanningSettings { PlayerInventoryFreeSlotReserve = 5, DefaultMaxUtilization = 1.0 },
            now);

        // Intentionally give the planner plan an empty MoveGraph to verify CalculateFromScratch
        // rebuilds MoveGraph + Validation completely from scratch.
        var plannerPlan = new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = new MoveGraph { IsFeasible = false },
            Validation = new Validation.PlanValidationResult(),
        };

        return (state, metadata, dispositions, plannerPlan);
    }

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
