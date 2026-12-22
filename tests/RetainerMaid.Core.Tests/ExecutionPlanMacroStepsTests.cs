using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ExecutionPlanMacroStepsTests
{
    private static CharacterInventoryState MakeState()
    {
        var now = DateTimeOffset.UtcNow;
        ContainerStateEntry MakeContainer(string id, string name, ContainerType type, int cap, ulong? retainerId = null) => new()
        {
            Freshness = SnapshotFreshness.Fresh,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = cap,
                IsAvailable = true,
                Access = ContainerAccess.Live,
                Capabilities = ContainerCapabilities.ReadCached,
                RetainerId = retainerId,
                CapturedAtUtc = now,
                IsLiveCapture = true,
                Items = [],
            },
        };

        return new CharacterInventoryState
        {
            CharacterContentId = 1001,
            CharacterName = "Test Character",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140),
                MakeContainer("retainer:1", "Retainer A", ContainerType.Retainer, 175, retainerId: 1),
                MakeContainer("retainer:2", "Retainer B", ContainerType.Retainer, 175, retainerId: 2),
                MakeContainer("saddlebag:0", "Chocobo Saddlebag", ContainerType.Saddlebag, 70),
            ],
        };
    }

    private static MoveOperation Op(
        string id,
        MoveOperationKind kind,
        string src,
        string dst,
        int wave,
        string reason = "")
        => new()
        {
            OperationId = id,
            Kind = kind,
            ItemId = 100,
            IdentityKey = $"100:NQ:{id}",
            Quantity = 1,
            SourceContainerId = src,
            SourceSubContainerKey = "Bag0",
            SourceSlotIndex = 0,
            DestinationContainerId = dst,
            WaveIndex = wave,
            Reason = reason,
        };

    [Fact]
    public void BuildSteps_GroupsConsecutiveOperationsAtSameInventory_AndPreservesVisitOrder()
    {
        var state = MakeState();
        var graph = new MoveGraph
        {
            IsFeasible = true,
            Operations =
            [
                // Visit Retainer A: deposit 2, then grab 3
                Op("op_0001", MoveOperationKind.DirectMove, "player:inventory", "retainer:1", 0),
                Op("op_0002", MoveOperationKind.DirectMove, "player:inventory", "retainer:1", 0),
                Op("op_0003", MoveOperationKind.StageToPlayer, "retainer:1", "player:inventory", 1),
                Op("op_0004", MoveOperationKind.StageToPlayer, "retainer:1", "player:inventory", 1),
                Op("op_0005", MoveOperationKind.StageToPlayer, "retainer:1", "player:inventory", 1),
                // Move to Retainer B: deposit 3
                Op("op_0006", MoveOperationKind.DepositFromPlayer, "player:inventory", "retainer:2", 1),
                Op("op_0007", MoveOperationKind.DepositFromPlayer, "player:inventory", "retainer:2", 1),
                Op("op_0008", MoveOperationKind.DepositFromPlayer, "player:inventory", "retainer:2", 1),
                // Return to Retainer A later: grab 1
                Op("op_0009", MoveOperationKind.DirectMove, "retainer:1", "player:inventory", 2, "Priority Step 1 (GC turn-in): sell"),
            ],
        };

        var steps = ExecutionPlanMacroStepsService.BuildSteps(state, graph);

        Assert.Equal(3, steps.Count);

        Assert.Equal(1, steps[0].StepNumber);
        Assert.Equal("retainer:1", steps[0].ContainerId);
        Assert.Equal("Retainer A", steps[0].ContainerName);
        Assert.Equal(2, steps[0].DepositCount);
        Assert.Equal(3, steps[0].GrabCount);
        Assert.Equal(0, steps[0].ConsolidateCount);
        Assert.Equal(0, steps[0].FirstWaveIndex);
        Assert.Equal(1, steps[0].LastWaveIndex);
        Assert.Equal("Go to Retainer A: deposit 2 items, then grab 3 items", steps[0].Summary);

        Assert.Equal(2, steps[1].StepNumber);
        Assert.Equal("retainer:2", steps[1].ContainerId);
        Assert.Equal(3, steps[1].DepositCount);
        Assert.Equal(0, steps[1].GrabCount);
        Assert.Equal("Go to Retainer B: deposit 3 items", steps[1].Summary);

        Assert.Equal(3, steps[2].StepNumber);
        Assert.Equal("retainer:1", steps[2].ContainerId);
        Assert.Equal(1, steps[2].GrabCount);
        Assert.True(steps[2].IncludesGcTurnIn);
        Assert.Equal("Go to Retainer A: grab 1 item", steps[2].Summary);
    }

    [Fact]
    public void BuildSteps_HandlesSameContainerConsolidation_Saddlebag_AndParkingFlags()
    {
        var state = MakeState();
        var graph = new MoveGraph
        {
            IsFeasible = true,
            Operations =
            [
                Op("op_0001", MoveOperationKind.ConsolidateMerge, "player:inventory", "player:inventory", 0),
                Op("op_0002", MoveOperationKind.DirectMove, "player:inventory", "retainer:2", 1, "Temporary parking while clearing full destination"),
                Op("op_0003", MoveOperationKind.DirectMove, "saddlebag:0", "player:inventory", 2),
            ],
        };

        var steps = ExecutionPlanMacroStepsService.BuildSteps(state, graph);

        Assert.Equal(3, steps.Count);
        Assert.Equal("In Player Inventory: merge 1 stack", steps[0].Summary);
        Assert.Equal(1, steps[0].ConsolidateCount);

        Assert.True(steps[1].IncludesTemporaryParking);
        Assert.Equal("Go to Retainer B: deposit 1 item", steps[1].Summary);

        Assert.Equal("Open Chocobo Saddlebag: grab 1 item", steps[2].Summary);
    }

    [Fact]
    public void BuildSteps_EmptyMoveGraph_ReturnsEmptyList()
    {
        var state = MakeState();
        var steps = ExecutionPlanMacroStepsService.BuildSteps(state, new MoveGraph { IsFeasible = true });
        Assert.Empty(steps);
    }

    [Fact]
    public void MoveGraphService_OnCapacityDeadlock_PopulatesStructuredDeadlockDiagnostics()
    {
        var now = DateTimeOffset.UtcNow;
        var playerStack = new ItemStack
        {
            ContainerId = "player:inventory",
            SubContainerKey = "Bag0",
            SlotIndex = 0,
            ItemId = 100,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "100:NQ:0",
        };
        var retainerStack = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 200,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "200:NQ:0",
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1001,
            CharacterName = "Test Character",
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
                        Capacity = 1,
                        IsAvailable = true,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadCached,
                        CapturedAtUtc = now,
                        IsLiveCapture = true,
                        Items = [playerStack],
                    },
                },
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = new ContainerSnapshot
                    {
                        ContainerId = "retainer:1",
                        DisplayName = "Retainer A",
                        Type = ContainerType.Retainer,
                        RetainerId = 1,
                        Capacity = 1,
                        IsAvailable = true,
                        Access = ContainerAccess.Live,
                        Capabilities = ContainerCapabilities.ReadCached,
                        CapturedAtUtc = now,
                        IsLiveCapture = true,
                        Items = [retainerStack],
                    },
                },
            ],
        };

        var layout = new ProposedLayout
        {
            CharacterContentId = 1001,
            GeneratedAtUtc = now,
            Placements =
            [
                new PlannedItemPlacement
                {
                    OriginalStack = playerStack,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "retainer:1",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                    Reason = "Move to Retainer A",
                },
                new PlannedItemPlacement
                {
                    OriginalStack = retainerStack,
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:1",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Unchanged,
                    Reason = "Stays in Retainer A",
                },
            ],
        };

        var moveGraph = new MoveGraphService().BuildMoveGraph(state, layout);

        Assert.False(moveGraph.IsFeasible);
        Assert.NotNull(moveGraph.Deadlock);
        Assert.Equal(0, moveGraph.Deadlock!.StalledAtWaveIndex);
        Assert.Equal(0, moveGraph.Deadlock.PlayerFreeSlotsAtDeadlock);
        var blocked = Assert.Single(moveGraph.Deadlock.BlockedTransfers);
        Assert.Equal("player:inventory", blocked.SourceContainerId);
        Assert.Equal("retainer:1", blocked.DestinationContainerId);
        Assert.Equal(1, blocked.ItemCount);
        Assert.Contains(moveGraph.Deadlock.InvolvedContainers, c => c.ContainerId == "retainer:1" && c.FreeSlots == 0);
        Assert.Contains(moveGraph.Deadlock.InvolvedContainers, c => c.ContainerId == "player:inventory" && c.FreeSlots == 0);
    }

    [Fact]
    public void RegularAndPremiumSaddlebag_ScheduledAdjacent_AndMergedIntoOneMacroStep()
    {
        var now = DateTimeOffset.UtcNow;
        var playerItems = new List<ItemStack>();
        for (var i = 0; i < 10; i++)
        {
            playerItems.Add(new ItemStack
            {
                ContainerId = "player:inventory",
                SubContainerKey = "Bag0",
                SlotIndex = i,
                ItemId = (uint)(100 + i),
                Quantity = 1,
                CapturedAtUtc = now,
                IdentityKey = $"{100 + i}:NQ:0",
            });
        }

        ContainerStateEntry MakeC(string id, string name, ContainerType type, int cap, List<ItemStack> items, ulong? retainerId = null) => new()
        {
            Freshness = SnapshotFreshness.Fresh,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = cap,
                IsAvailable = true,
                Access = ContainerAccess.Live,
                Capabilities = ContainerCapabilities.ReadCached,
                RetainerId = retainerId,
                CapturedAtUtc = now,
                IsLiveCapture = true,
                Items = items,
            },
        };

        // 5 items -> Regular Saddlebag, 3 items -> Retainer A, 2 items -> Premium Saddlebag.
        // Without adjacency preference, order would be Regular Saddlebag (5) -> Retainer A (3) -> Premium Saddlebag (2) = 3 steps.
        // With adjacency preference, Regular + Premium Saddlebag run back-to-back and merge into 1 macro step = 2 steps total!
        var state = new CharacterInventoryState
        {
            CharacterContentId = 1001,
            CharacterName = "Test Character",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeC("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 60, playerItems),
                MakeC("saddlebag:0", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, []),
                MakeC("saddlebag:1", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 70, []),
                MakeC("retainer:1", "Retainer A", ContainerType.Retainer, 175, [], retainerId: 1),
            ],
        };

        var placements = new List<PlannedItemPlacement>();
        for (var i = 0; i < 10; i++)
        {
            var target = i < 5 ? "saddlebag:0" : i < 8 ? "retainer:1" : "saddlebag:1";
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = playerItems[i],
                SourceContainerId = "player:inventory",
                TargetContainerId = target,
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                Reason = "Deposit",
            });
        }

        var layout = new ProposedLayout
        {
            CharacterContentId = 1001,
            GeneratedAtUtc = now,
            Placements = placements,
            PhysicalMoveCount = 10,
        };

        var graph = new MoveGraphService().BuildMoveGraph(state, layout);
        var steps = ExecutionPlanMacroStepsService.BuildSteps(state, graph);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.Equal(2, steps.Count);
        Assert.Equal("Chocobo Saddlebag (Regular + Premium)", steps[0].ContainerName);
        Assert.Equal(7, steps[0].DepositCount);
        Assert.Equal("Retainer A", steps[1].ContainerName);
        Assert.Equal(3, steps[1].DepositCount);
    }

    [Fact]
    public void GcTurnInWave_GroupsRegularAndPremiumSaddlebagTogether_NeverSplitByArmouryChest()
    {
        var now = DateTimeOffset.UtcNow;
        ItemStack MakeItem(string cid, int slot, uint itemId) => new()
        {
            ContainerId = cid,
            SubContainerKey = "Bag0",
            SlotIndex = slot,
            ItemId = itemId,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = $"{itemId}:NQ:{slot}",
        };

        var premItem = MakeItem("saddlebag:1", 0, 100);
        var armouryItems = Enumerable.Range(0, 4).Select(i => MakeItem("player:armoury", i, (uint)(200 + i))).ToList();
        var regItem = MakeItem("saddlebag:0", 0, 300);

        ContainerStateEntry MakeC(string id, string name, ContainerType type, int cap, List<ItemStack> items) => new()
        {
            Freshness = SnapshotFreshness.Fresh,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = cap,
                IsAvailable = true,
                Access = ContainerAccess.Live,
                Capabilities = ContainerCapabilities.ReadCached,
                CapturedAtUtc = now,
                IsLiveCapture = true,
                Items = items,
            },
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1001,
            CharacterName = "Test Character",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeC("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 60, []),
                MakeC("saddlebag:1", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 70, [premItem]),
                MakeC("player:armoury", "Armoury Chest", ContainerType.ArmouryChest, 50, armouryItems),
                MakeC("saddlebag:0", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, [regItem]),
            ],
        };

        // Placements deliberately interleaved: Premium Saddlebag -> Armoury Chest (4) -> Chocobo Saddlebag
        var placements = new List<PlannedItemPlacement>
        {
            new()
            {
                OriginalStack = premItem,
                SourceContainerId = "saddlebag:1",
                TargetContainerId = "player:inventory",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                StageInInventory3Plus = true,
                Reason = "Grand Company turn-in",
            },
        };
        foreach (var item in armouryItems)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = item,
                SourceContainerId = "player:armoury",
                TargetContainerId = "player:inventory",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                StageInInventory3Plus = true,
                Reason = "Grand Company turn-in",
            });
        }
        placements.Add(new PlannedItemPlacement
        {
            OriginalStack = regItem,
            SourceContainerId = "saddlebag:0",
            TargetContainerId = "player:inventory",
            PlannedQuantity = 1,
            ChangeKind = PlannedChangeKind.Moved,
            StageInInventory3Plus = true,
            Reason = "Grand Company turn-in",
        });

        var layout = new ProposedLayout
        {
            CharacterContentId = 1001,
            GeneratedAtUtc = now,
            Placements = placements,
            PhysicalMoveCount = 6,
        };

        var graph = new MoveGraphService().BuildMoveGraph(state, layout);
        var steps = ExecutionPlanMacroStepsService.BuildSteps(state, graph);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.Equal(2, steps.Count);
        Assert.Equal("Armoury Chest", steps[0].ContainerName);
        Assert.Equal(4, steps[0].GrabCount);
        Assert.Equal("Chocobo Saddlebag (Regular + Premium)", steps[1].ContainerName);
        Assert.Equal(2, steps[1].GrabCount);
        Assert.True(steps[1].IncludesGcTurnIn);
    }
}
