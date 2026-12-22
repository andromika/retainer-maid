using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class MoveGraphAndValidationTests
{
    private readonly LayoutOptimizationService _planner = new();
    private readonly MoveGraphService _moveGraphService = new();
    private readonly PlanValidationService _validator = new();

    [Fact]
    public void CrossRetainerTransfer_DecomposesThroughPlayerStaging_AndPassesValidation()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Market Item", StackSize = 999 },
        });

        var settings = new PlanningSettings
        {
            PlayerInventoryFreeSlotReserve = 5,
            DefaultMaxUtilization = 1.0,
            RetainerRoles =
            {
                ["retainer:1"] = new() { ContainerId = "retainer:1", RoleName = "Active", Tier = StorageTier.Tier1_FreeRetainer, Priority = 1, MaxUtilization = 1.0 },
                ["retainer:2"] = new() { ContainerId = "retainer:2", RoleName = "Market", Tier = StorageTier.Tier1_FreeRetainer, Priority = 2, MaxUtilization = 1.0, PreferredDispositions = [ItemDisposition.PrepareForMarketBoard] },
            },
        };

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 10, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(10, "stack:10:0", ItemDisposition.PrepareForMarketBoard),
        };

        // Pin to retainer:2 so inertia doesn't keep it in retainer:1 (both are Tier1)
        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [10] = new() { ItemId = 10, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
        };

        var layout = _planner.GenerateLayout(state, metadata, dispositions, overrides, settings, now);
        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, dispositions);

        Assert.True(graph.IsFeasible);
        Assert.True(validation.IsValid);
        Assert.Equal(2, graph.Operations.Count);
        Assert.Equal(MoveOperationKind.StageToPlayer, graph.Operations[0].Kind);
        Assert.Equal(MoveOperationKind.DepositFromPlayer, graph.Operations[1].Kind);
        Assert.Equal([graph.Operations[0].OperationId], graph.Operations[1].DependsOnOperationIds);
        Assert.Equal([1UL, 2UL], graph.RetainersToVisit);
        Assert.Equal(1, graph.PeakStagingSlotsUsed);
    }

    [Fact]
    public void FullPlayerInventory_WithZeroOutgoingMoves_RendersCrossRetainerPlanInfeasible()
    {
        var now = DateTimeOffset.UtcNow;
        var fullPlayerItems = Enumerable.Range(0, 5)
            .Select(i => MakeStack("player:inventory", "Inventory1", i, (uint)(500 + i), 1, identityKey: $"inst:{500 + i}:0"))
            .ToList();

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 5, true, now, fullPlayerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 10, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 99, 10),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 10, true, now, [], retainerId: 2),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 5, 5, 5),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 10, 1, 0),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 10, 0, 1),
            ],
            Placements =
            [
                .. fullPlayerItems.Select(s => new PlannedItemPlacement
                {
                    OriginalStack = s,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "player:inventory",
                    PlannedQuantity = s.Quantity,
                    ChangeKind = PlannedChangeKind.Protected,
                    IsProtected = true,
                }),
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:1", "RetainerPage1", 0, 99, 10),
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 10,
                    ChangeKind = PlannedChangeKind.Moved,
                },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.False(graph.IsFeasible);
        Assert.Contains("Insufficient player inventory staging space", graph.InfeasibilityReason);
        Assert.False(validation.IsValid);
    }

    [Fact]
    public void FullPlayerInventory_WithOutgoingDeposit_ClearsStagingSpaceInWave0()
    {
        var now = DateTimeOffset.UtcNow;
        var playerItems = new List<ItemStack>
        {
            MakeStack("player:inventory", "Inventory1", 0, 10, 5),
            MakeStack("player:inventory", "Inventory1", 1, 11, 1, identityKey: "inst:11:0"),
        };

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 2, true, now, playerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 5, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 20, 3),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 5, true, now, [], retainerId: 2),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 2, 2, 1),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 5, 1, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 5, 0, 1),
            ],
            Placements =
            [
                new PlannedItemPlacement
                {
                    OriginalStack = playerItems[0],
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "retainer:1",
                    PlannedQuantity = 5,
                    ChangeKind = PlannedChangeKind.Moved,
                },
                new PlannedItemPlacement
                {
                    OriginalStack = playerItems[1],
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "player:inventory",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Protected,
                    IsProtected = true,
                },
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:1", "RetainerPage1", 0, 20, 3),
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 3,
                    ChangeKind = PlannedChangeKind.Moved,
                },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible);
        Assert.True(validation.IsValid);
        Assert.Equal(MoveOperationKind.DirectMove, graph.Operations[0].Kind);
        Assert.Equal(MoveOperationKind.StageToPlayer, graph.Operations[1].Kind);
        Assert.Equal(MoveOperationKind.DepositFromPlayer, graph.Operations[2].Kind);
    }

    [Fact]
    public void MixedDirectNormalAndBufferTransfers_KeepValidationAndPeakStagingCorrect()
    {
        var now = DateTimeOffset.UtcNow;
        var playerItems = Enumerable.Range(0, 34)
            .Select(i => MakeStack("player:inventory", "Inventory1", i, (uint)(1000 + i), 1, identityKey: $"inst:{1000 + i}:0"))
            .Concat(Enumerable.Range(0, 35)
                .Select(i => MakeStack("player:inventory", "Inventory2", i, (uint)(1100 + i), 1, identityKey: $"inst:{1100 + i}:0")))
            .ToList();

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, playerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, identityKey: "inst:10:0"),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, identityKey: "inst:20:0"),
            ], retainerId: 2),
            MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:3", "RetainerPage1", 0, 30, 1, identityKey: "inst:30:0"),
            ], retainerId: 3),
            MakeContainer("retainer:4", "Retainer 4", ContainerType.Retainer, 1, true, now, [], retainerId: 4),
            MakeContainer("retainer:5", "Retainer 5", ContainerType.Retainer, 1, true, now, [], retainerId: 5),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, 69, 68),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:3", "Retainer 3", ContainerType.Retainer, 1, 1, 0),
                Summary("retainer:4", "Retainer 4", ContainerType.Retainer, 1, 0, 1),
                Summary("retainer:5", "Retainer 5", ContainerType.Retainer, 1, 0, 1),
            ],
            Placements =
            [
                new PlannedItemPlacement
                {
                    OriginalStack = playerItems[0],
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "retainer:5",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
                .. playerItems.Skip(1).Select(s => new PlannedItemPlacement
                {
                    OriginalStack = s,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "player:inventory",
                    PlannedQuantity = s.Quantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                }),
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, identityKey: "inst:10:0"),
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, identityKey: "inst:20:0"),
                    SourceContainerId = "retainer:2",
                    TargetContainerId = "retainer:1",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:3", "RetainerPage1", 0, 30, 1, identityKey: "inst:30:0"),
                    SourceContainerId = "retainer:3",
                    TargetContainerId = "retainer:4",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.Equal(1, graph.Operations.Count(o => o.Kind == MoveOperationKind.DirectMove));
        Assert.Equal(3, graph.Operations.Count(o => o.Kind == MoveOperationKind.StageToPlayer));
        Assert.Equal(3, graph.Operations.Count(o => o.Kind == MoveOperationKind.DepositFromPlayer));
        Assert.Equal(2, graph.PeakStagingSlotsUsed);
    }

    [Fact]
    public void CapacityDeadlock_UsesFreeLastTwoPlayerBagsAsBuffer()
    {
        var now = DateTimeOffset.UtcNow;
        var playerItems = Enumerable.Range(0, 35)
            .Select(i => MakeStack("player:inventory", "Inventory1", i, (uint)(1000 + i), 1, identityKey: $"inst:{1000 + i}:0"))
            .Concat(Enumerable.Range(0, 35)
                .Select(i => MakeStack("player:inventory", "Inventory2", i, (uint)(1100 + i), 1, identityKey: $"inst:{1100 + i}:0")))
            .ToList();

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, playerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, identityKey: "inst:10:0"),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, identityKey: "inst:20:0"),
            ], retainerId: 2),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, 70, 70),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 1, 1, 1),
            ],
            Placements =
            [
                .. playerItems.Select(s => new PlannedItemPlacement
                {
                    OriginalStack = s,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "player:inventory",
                    PlannedQuantity = s.Quantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                }),
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, identityKey: "inst:10:0"),
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, identityKey: "inst:20:0"),
                    SourceContainerId = "retainer:2",
                    TargetContainerId = "retainer:1",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.Equal(2, graph.Operations.Count(o => o.Kind == MoveOperationKind.StageToPlayer));
        Assert.Equal(2, graph.Operations.Count(o => o.Kind == MoveOperationKind.DepositFromPlayer));
        Assert.Equal(2, graph.PeakStagingSlotsUsed);
    }

    [Fact]
    public void CapacityDeadlock_BreaksIntoWavesUsingAvailablePlayerSlots_WhenBufferBagsAreFull()
    {
        var now = DateTimeOffset.UtcNow;
        var playerItems = Enumerable.Range(0, 35)
            .Select(i => MakeStack("player:inventory", "Inventory3", i, (uint)(1200 + i), 1, identityKey: $"inst:{1200 + i}:0"))
            .Concat(Enumerable.Range(0, 35)
                .Select(i => MakeStack("player:inventory", "Inventory4", i, (uint)(1300 + i), 1, identityKey: $"inst:{1300 + i}:0")))
            .ToList();

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, playerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, identityKey: "inst:10:0"),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, identityKey: "inst:20:0"),
            ], retainerId: 2),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, 70, 70),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 1, 1, 1),
            ],
            Placements =
            [
                .. playerItems.Select(s => new PlannedItemPlacement
                {
                    OriginalStack = s,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "player:inventory",
                    PlannedQuantity = s.Quantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                }),
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, identityKey: "inst:10:0"),
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
                new PlannedItemPlacement
                {
                    OriginalStack = MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, identityKey: "inst:20:0"),
                    SourceContainerId = "retainer:2",
                    TargetContainerId = "retainer:1",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.True(graph.Operations.Select(o => o.WaveIndex).Distinct().Count() >= 2);
    }

    [Fact]
    public void ThreeWayRetainerCycle_BreaksCleanlyIntoWaves_AndPassesValidation()
    {
        var now = DateTimeOffset.UtcNow;
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, identityKey: "inst:10:0"),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, identityKey: "inst:20:0"),
            ], retainerId: 2),
            MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 1, true, now, [
                MakeStack("retainer:3", "RetainerPage1", 0, 30, 1, identityKey: "inst:30:0"),
            ], retainerId: 3),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, 0, 0),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:3", "Retainer 3", ContainerType.Retainer, 1, 1, 1),
            ],
            Placements =
            [
                new PlannedItemPlacement { OriginalStack = MakeStack("retainer:1", "RetainerPage1", 0, 10, 1, "inst:10:0"), SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = MakeStack("retainer:2", "RetainerPage1", 0, 20, 1, "inst:20:0"), SourceContainerId = "retainer:2", TargetContainerId = "retainer:3", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = MakeStack("retainer:3", "RetainerPage1", 0, 30, 1, "inst:30:0"), SourceContainerId = "retainer:3", TargetContainerId = "retainer:1", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.Equal(3, graph.Operations.Count(o => o.Kind == MoveOperationKind.StageToPlayer));
        Assert.Equal(3, graph.Operations.Count(o => o.Kind == MoveOperationKind.DepositFromPlayer));
    }

    [Fact]
    public void FullPlayerAndFullRetainerSwap_ParksTemporarilyInSpareContainer_BreaksIntoWaves()
    {
        var now = DateTimeOffset.UtcNow;
        var playerKeep = MakeStack("player:inventory", "Inventory1", 0, 11, 1, "inst:11:0");
        var playerOut = MakeStack("player:inventory", "Inventory1", 1, 10, 1, "inst:10:0");
        var r1Stack = MakeStack("retainer:1", "RetainerPage1", 0, 20, 1, "inst:20:0");

        // Player (2/2 full: item 11 kept, item 10 -> R1) and R1 (1/1 full: item 20 -> R2) are deadlocked.
        // R2 has 2 free slots -> Wave 0 parks item 10 in R2, freeing a player staging slot so R1 -> R2 and R2 -> R1 complete in waves!
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 2, true, now, [playerKeep, playerOut]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 1, true, now, [r1Stack], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 2, true, now, [], retainerId: 2),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 2, 2, 1),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 2, 0, 1),
            ],
            Placements =
            [
                new PlannedItemPlacement { OriginalStack = playerKeep, SourceContainerId = "player:inventory", TargetContainerId = "player:inventory", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Unchanged },
                new PlannedItemPlacement { OriginalStack = playerOut, SourceContainerId = "player:inventory", TargetContainerId = "retainer:1", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r1Stack, SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.True(graph.Operations.Select(o => o.WaveIndex).Distinct().Count() >= 3);
    }

    [Fact]
    public void DirectMovesIntoPlayer_DoNotStarveStagingForCrossContainerDeadlocks_AndGcTurnInRunsFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var r1Gc = MakeStack("retainer:1", "RetainerPage1", 0, 100, 1, "inst:100:0");
        var r1ToPlayer1 = MakeStack("retainer:1", "RetainerPage1", 1, 101, 1, "inst:101:0");
        var r1ToPlayer2 = MakeStack("retainer:1", "RetainerPage1", 2, 102, 1, "inst:102:0");
        var r1ToR2 = MakeStack("retainer:1", "RetainerPage1", 3, 103, 1, "inst:103:0");
        var r2ToR1 = MakeStack("retainer:2", "RetainerPage1", 0, 200, 1, "inst:200:0");

        // Player has only 3 free slots (cap 3, 0 occupied) and wants 3 items from R1 (GC + 2 regular),
        // PLUS R1 and R2 want to swap items (R2 is 1/1 full).
        // Previously, pulling all 3 Retainer -> Player moves filled Player to 3/3 and deadlocked the R1 <-> R2 swap!
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 3, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 4, true, now, [r1Gc, r1ToPlayer1, r1ToPlayer2, r1ToR2], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 1, true, now, [r2ToR1], retainerId: 2),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 3, 0, 3),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 4, 4, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 1, 1, 1),
            ],
            Placements =
            [
                new PlannedItemPlacement { OriginalStack = r1Gc, SourceContainerId = "retainer:1", TargetContainerId = "player:inventory", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved, StageInInventory3Plus = true, Reason = "Staged in Main Inventory (Inventory 3+) for Grand Company turn-in." },
                new PlannedItemPlacement { OriginalStack = r1ToPlayer1, SourceContainerId = "retainer:1", TargetContainerId = "player:inventory", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r1ToPlayer2, SourceContainerId = "retainer:1", TargetContainerId = "player:inventory", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r1ToR2, SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r2ToR1, SourceContainerId = "retainer:2", TargetContainerId = "retainer:1", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));

        // GC turn-in is the very first operation (Wave 0)
        Assert.Equal(100u, graph.Operations[0].ItemId);
        Assert.Equal(0, graph.Operations[0].WaveIndex);
        Assert.Contains(graph.Warnings, w => w.Contains("Grand Company", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CrossContainerConsolidation_IntoFullRetainer_DoesNotDeadlock_AndPassesValidation()
    {
        var now = DateTimeOffset.UtcNow;
        var anchor = MakeStack("retainer:1", "RetainerPage1", 0, 50, 10, "stack:50:0");
        var absorbed = MakeStack("retainer:2", "RetainerPage1", 0, 50, 5, "stack:50:0");

        // retainer:1 is 1/1 FULL (0 empty slots), and retainer:2 consolidates Iron Ore (x5) into retainer:1's existing Iron Ore (x10) stack.
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 10, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 1, true, now, [anchor], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 1, true, now, [absorbed], retainerId: 2),
        ]);

        var anchorKey = OwnershipAssessment.MakeSlotKey("retainer:1", "RetainerPage1", 0);
        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 10, 0, 0),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 1, 1, 1),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 1, 1, 0),
            ],
            Placements =
            [
                new PlannedItemPlacement { OriginalStack = anchor, SourceContainerId = "retainer:1", TargetContainerId = "retainer:1", PlannedQuantity = 10, ChangeKind = PlannedChangeKind.Unchanged },
                new PlannedItemPlacement { OriginalStack = absorbed, SourceContainerId = "retainer:2", TargetContainerId = "retainer:1", PlannedQuantity = 5, ChangeKind = PlannedChangeKind.Consolidated, ConsolidateIntoSlotKey = anchorKey },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.Contains(graph.Operations, o => o.Kind == MoveOperationKind.ConsolidateMerge && o.DestinationContainerId == "retainer:1");
    }

    [Fact]
    public void FullDestination_ParksBlockedPlayerItemsInEmptiestRetainer_ThenClearsDestinationInNextWave()
    {
        var now = DateTimeOffset.UtcNow;
        var p1 = MakeStack("player:inventory", "Inventory1", 0, 10, 1, "inst:10:0");
        var p2 = MakeStack("player:inventory", "Inventory1", 1, 11, 1, "inst:11:0");
        var p3 = MakeStack("player:inventory", "Inventory1", 2, 12, 1, "inst:12:0");
        var r1a = MakeStack("retainer:1", "RetainerPage1", 0, 20, 1, "inst:20:0");
        var r1b = MakeStack("retainer:1", "RetainerPage1", 1, 21, 1, "inst:21:0");
        var r1c = MakeStack("retainer:1", "RetainerPage1", 2, 22, 1, "inst:22:0");
        var r2keep = MakeStack("retainer:2", "RetainerPage1", 0, 30, 1, "inst:30:0");

        // Player (3/3 full) has 3 items bound for R1 (3/3 full).
        // R1 has 3 items bound for R2 (1/4 occupied, 3 free).
        // R3 is completely empty (0/10 -> emptiest retainer!).
        // D2 parks all 3 player items into R3 (emptiest retainer), freeing 3 player slots,
        // then clears all 3 items out of R1 in the next wave, then finishes all deposits cleanly!
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 3, true, now, [p1, p2, p3]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 3, true, now, [r1a, r1b, r1c], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 4, true, now, [r2keep], retainerId: 2),
            MakeContainer("retainer:3", "Emptiest Retainer", ContainerType.Retainer, 10, true, now, [], retainerId: 3),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 3, 3, 0),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 3, 3, 3),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 4, 1, 4),
                Summary("retainer:3", "Emptiest Retainer", ContainerType.Retainer, 10, 0, 0),
            ],
            Placements =
            [
                new PlannedItemPlacement { OriginalStack = p1, SourceContainerId = "player:inventory", TargetContainerId = "retainer:1", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = p2, SourceContainerId = "player:inventory", TargetContainerId = "retainer:1", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = p3, SourceContainerId = "player:inventory", TargetContainerId = "retainer:1", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r1a, SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r1b, SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r1c, SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = r2keep, SourceContainerId = "retainer:2", TargetContainerId = "retainer:2", PlannedQuantity = 1, ChangeKind = PlannedChangeKind.Unchanged },
            ],
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        // Wave 0 parked all 3 player items in retainer:3 (emptiest retainer)
        Assert.Equal(3, graph.Operations.Count(o => o.WaveIndex == 0 && o.DestinationContainerId == "retainer:3"));
        // Wave 1 cleared all 3 outgoing items from retainer:1
        Assert.Equal(3, graph.Operations.Count(o => o.WaveIndex == 1 && o.SourceContainerId == "retainer:1"));
    }

    [Fact]
    public void Validator_RejectsProtectedMoves_UnavailableContainers_AndCyclicDependencies()
    {
        var now = DateTimeOffset.UtcNow;
        var protectedStack = MakeStack("player:inventory", "Inventory1", 0, 777, 1, "inst:777:0");
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 10, true, now, [protectedStack]),
            MakeContainer("retainer:9", "Lapsed Retainer", ContainerType.Retainer, 10, false, now, [], retainerId: 9),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(777, "inst:777:0", ItemDisposition.OffLimits, isProtected: true),
        };

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 10, 1, 0),
                Summary("retainer:9", "Lapsed Retainer", ContainerType.Retainer, 10, 0, 1),
            ],
            Placements =
            [
                new PlannedItemPlacement
                {
                    OriginalStack = protectedStack,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "retainer:9",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                    Disposition = ItemDisposition.OffLimits,
                    IsProtected = true,
                },
            ],
        };

        var cyclicGraph = new MoveGraph
        {
            IsFeasible = true,
            Operations =
            [
                new MoveOperation
                {
                    OperationId = "op_1",
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = 777,
                    IdentityKey = "inst:777:0",
                    Quantity = 1,
                    SourceContainerId = "player:inventory",
                    SourceSubContainerKey = "Inventory1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "retainer:9",
                    DependsOnOperationIds = ["op_2"],
                },
                new MoveOperation
                {
                    OperationId = "op_2",
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = 777,
                    IdentityKey = "inst:777:0",
                    Quantity = 1,
                    SourceContainerId = "player:inventory",
                    SourceSubContainerKey = "Inventory1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "retainer:9",
                    DependsOnOperationIds = ["op_1"],
                },
            ],
        };

        var result = _validator.Validate(state, layout, cyclicGraph, dispositions);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Protected item", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("unavailable", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FullRetainer_WithPlannedNpcSaleItemsExiting_GrabsExitingItemsSoIncomingItemsFit()
    {
        var now = DateTimeOffset.UtcNow;
        var ret1Items = new List<ItemStack>();
        for (var i = 0; i < 3; i++)
        {
            ret1Items.Add(MakeStack("retainer:1", "RetainerPage1", i, (uint)(100 + i), 1, $"stack:{100 + i}:0"));
        }

        var ret2Items = new List<ItemStack>();
        for (var i = 0; i < 3; i++)
        {
            ret2Items.Add(MakeStack("retainer:2", "RetainerPage1", i, (uint)(200 + i), 1, $"stack:{200 + i}:0"));
        }

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
            // D'orothea is 3/3 FULL, with 3 PlannedNpcSale items moving to Player Inventory
            MakeContainer("retainer:1", "D'orothea", ContainerType.Retainer, 3, true, now, ret1Items, retainerId: 1),
            // Retainer 2 has 3 items moving into D'orothea
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 5, true, now, ret2Items, retainerId: 2),
        ]);

        var placements = new List<PlannedItemPlacement>();
        foreach (var item in ret1Items)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = item,
                SourceContainerId = "retainer:1",
                TargetContainerId = "player:inventory",
                PlannedQuantity = item.Quantity,
                ChangeKind = PlannedChangeKind.PlannedNpcSale,
                Disposition = ItemDisposition.PrepareForNpcSale,
                StageInInventory3Plus = true,
                Reason = "Move to Inventory 3+ for NPC sale.",
            });
        }

        foreach (var item in ret2Items)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = item,
                SourceContainerId = "retainer:2",
                TargetContainerId = "retainer:1",
                PlannedQuantity = item.Quantity,
                ChangeKind = PlannedChangeKind.Moved,
                Disposition = ItemDisposition.Keep,
                Reason = "Move into D'orothea.",
            });
        }

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, 0, 3),
                Summary("retainer:1", "D'orothea", ContainerType.Retainer, 3, 3, 3),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 5, 3, 0),
            ],
            Placements = placements,
            PhysicalMoveCount = 3,
            PlannedNpcSaleCount = 3,
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.Null(graph.Deadlock);
        Assert.Empty(validation.Errors);

        var grabbedFromDorothea = graph.Operations
            .Where(op => op.SourceContainerId == "retainer:1" && op.DestinationContainerId == "player:inventory")
            .ToList();
        var depositedIntoDorothea = graph.Operations
            .Where(op => op.DestinationContainerId == "retainer:1")
            .ToList();
        Assert.Equal(3, grabbedFromDorothea.Count);
        Assert.Equal(3, depositedIntoDorothea.Count);
        Assert.True(grabbedFromDorothea.Min(o => o.WaveIndex) <= depositedIntoDorothea.Min(o => o.WaveIndex));
    }

    [Fact]
    public void BulkFirstScheduling_ConsolidatesDepositsAndDefersSmallMicroAdjustmentsToEnd()
    {
        var now = DateTimeOffset.UtcNow;
        // Player has plenty of free slots (60).
        // Retainer 1 has 8 items for Retainer 3 and 1 item for Retainer 4.
        // Retainer 2 has 10 items for Retainer 3 and 1 item for Retainer 4.
        // Retainer 4 should be visited ONCE at the end with both items (deposit 2), not twice (deposit 1 + deposit 1).
        var ret1Items = new List<ItemStack>();
        for (var i = 0; i < 9; i++)
        {
            ret1Items.Add(MakeStack("retainer:1", "RetainerPage1", i, (uint)(100 + i), 1, $"stack:{100 + i}:0"));
        }

        var ret2Items = new List<ItemStack>();
        for (var i = 0; i < 11; i++)
        {
            ret2Items.Add(MakeStack("retainer:2", "RetainerPage1", i, (uint)(200 + i), 1, $"stack:{200 + i}:0"));
        }

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 60, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 30, true, now, ret1Items, retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 30, true, now, ret2Items, retainerId: 2),
            MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 30, true, now, [], retainerId: 3),
            MakeContainer("retainer:4", "Retainer 4", ContainerType.Retainer, 30, true, now, [], retainerId: 4),
        ]);

        var placements = new List<PlannedItemPlacement>();
        for (var i = 0; i < ret1Items.Count; i++)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = ret1Items[i],
                SourceContainerId = "retainer:1",
                TargetContainerId = i < 8 ? "retainer:3" : "retainer:4",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                Disposition = ItemDisposition.Keep,
                Reason = "Bulk transfer",
            });
        }
        for (var i = 0; i < ret2Items.Count; i++)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = ret2Items[i],
                SourceContainerId = "retainer:2",
                TargetContainerId = i < 10 ? "retainer:3" : "retainer:4",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                Disposition = ItemDisposition.Keep,
                Reason = "Bulk transfer",
            });
        }

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 60, 0, 0),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 30, 9, 0),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 30, 11, 0),
                Summary("retainer:3", "Retainer 3", ContainerType.Retainer, 30, 0, 18),
                Summary("retainer:4", "Retainer 4", ContainerType.Retainer, 30, 0, 2),
            ],
            Placements = placements,
            PhysicalMoveCount = 20,
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());
        var macroSteps = ExecutionPlanMacroStepsService.BuildSteps(state, graph);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.Empty(validation.Errors);

        // Retainer 3 (18 items) and Retainer 4 (2 items) should each be visited only ONCE,
        // with the small 2-item Retainer 4 deposit deferred to the very last macro step.
        Assert.Equal(4, macroSteps.Count);
        Assert.Single(macroSteps, s => s.ContainerId == "retainer:3" && s.DepositCount == 18);
        Assert.Equal("retainer:4", macroSteps[^1].ContainerId);
        Assert.Equal(2, macroSteps[^1].DepositCount);
    }

    [Fact]
    public void AvoidsSingleItemGrabVisits_ClearsTightTargetFirstAndPiggybacksDirectIntoPlayer()
    {
        var now = DateTimeOffset.UtcNow;
        // Retainer 1 has 5 items for Retainer 2 + 1 directIntoPlayer item.
        // Retainer 2 (cap 5) currently holds 4 items going to Retainer 3 (only 1 free slot!).
        // Instead of visiting Retainer 1 to grab 1 item (and returning later for the other 4 + 1),
        // the scheduler should clear Retainer 2 first, then visit Retainer 1 ONCE to grab all 6 items!
        var ret1Items = new List<ItemStack>();
        for (var i = 0; i < 6; i++)
        {
            ret1Items.Add(MakeStack("retainer:1", "RetainerPage1", i, (uint)(100 + i), 1, $"stack:{100 + i}:0"));
        }

        var ret2Items = new List<ItemStack>();
        for (var i = 0; i < 4; i++)
        {
            ret2Items.Add(MakeStack("retainer:2", "RetainerPage1", i, (uint)(200 + i), 1, $"stack:{200 + i}:0"));
        }

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 60, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 10, true, now, ret1Items, retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 5, true, now, ret2Items, retainerId: 2),
            MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 10, true, now, [], retainerId: 3),
        ]);

        var placements = new List<PlannedItemPlacement>();
        for (var i = 0; i < 5; i++)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = ret1Items[i],
                SourceContainerId = "retainer:1",
                TargetContainerId = "retainer:2",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                Disposition = ItemDisposition.Keep,
                Reason = "Move to Retainer 2",
            });
        }
        placements.Add(new PlannedItemPlacement
        {
            OriginalStack = ret1Items[5],
            SourceContainerId = "retainer:1",
            TargetContainerId = "player:inventory",
            PlannedQuantity = 1,
            ChangeKind = PlannedChangeKind.Moved,
            Disposition = ItemDisposition.Keep,
            Reason = "Bring to Player Inventory",
        });
        for (var i = 0; i < 4; i++)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = ret2Items[i],
                SourceContainerId = "retainer:2",
                TargetContainerId = "retainer:3",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                Disposition = ItemDisposition.Keep,
                Reason = "Move to Retainer 3",
            });
        }

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                Summary("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 60, 0, 1),
                Summary("retainer:1", "Retainer 1", ContainerType.Retainer, 10, 6, 0),
                Summary("retainer:2", "Retainer 2", ContainerType.Retainer, 5, 4, 5),
                Summary("retainer:3", "Retainer 3", ContainerType.Retainer, 10, 0, 4),
            ],
            Placements = placements,
            PhysicalMoveCount = 10,
        };

        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, new Dictionary<string, DispositionDecision>());
        var macroSteps = ExecutionPlanMacroStepsService.BuildSteps(state, graph);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.Empty(validation.Errors);

        // Retainer 1 should be visited ONLY ONCE (grabbing all 5 cross-moves + 1 directIntoPlayer = 6 items).
        var ret1Steps = macroSteps.Where(s => s.ContainerId == "retainer:1").ToList();
        Assert.Single(ret1Steps);
        Assert.Equal(6, ret1Steps[0].GrabCount);
        Assert.DoesNotContain(macroSteps, s => s.DepositCount == 0 && s.GrabCount == 1);
    }

    private static PlannedContainerSummary Summary(string id, string name, ContainerType type, int cap, int orig, int planned) => new()
    {
        ContainerId = id,
        DisplayName = name,
        Type = type,
        Tier = type == ContainerType.PlayerInventory ? StorageTier.Tier0_PlayerInventory : StorageTier.Tier1_FreeRetainer,
        IsAvailable = true,
        Capacity = cap,
        EffectiveCapacity = cap,
        OriginalOccupiedSlots = orig,
        PlannedOccupiedSlots = planned,
        IncomingCount = 0,
        OutgoingCount = 0,
        Freshness = SnapshotFreshness.Fresh,
    };

    private static DispositionDecision MakeDecision(uint itemId, string idKey, ItemDisposition action, bool isProtected = false) => new()
    {
        ItemId = itemId,
        IdentityKey = idKey,
        Action = action,
        Reason = "Test",
        Confidence = 1.0f,
        Classification = new ClassificationResult
        {
            ItemId = itemId,
            IdentityKey = idKey,
            Tags = isProtected ? new HashSet<string> { ClassificationTags.Protected } : new HashSet<string>(),
            Evaluations = [],
        },
    };

    private static CharacterInventoryState MakeState(DateTimeOffset now, List<ContainerStateEntry> containers) => new()
    {
        CharacterContentId = 1,
        CharacterName = "WoL",
        HomeWorld = "Gilgamesh",
        EvaluatedAtUtc = now,
        Containers = containers,
    };

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        int capacity,
        bool available,
        DateTimeOffset? capturedAt,
        List<ItemStack> items,
        ulong? retainerId = null)
        => new()
        {
            Freshness = available ? SnapshotFreshness.Fresh : SnapshotFreshness.Cached,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = capacity,
                IsAvailable = available,
                Access = available ? ContainerAccess.Live : ContainerAccess.Inaccessible,
                Capabilities = ContainerCapabilities.ReadCached,
                RetainerId = retainerId,
                CapturedAtUtc = capturedAt,
                IsLiveCapture = available,
                Items = items,
            },
        };

    private static ItemStack MakeStack(string cId, string subKey, int slot, uint itemId, int qty, string? identityKey = null) => new()
    {
        ContainerId = cId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        IdentityKey = identityKey ?? $"stack:{itemId}:0",
    };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
