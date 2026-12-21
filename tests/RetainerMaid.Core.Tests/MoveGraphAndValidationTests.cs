using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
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
