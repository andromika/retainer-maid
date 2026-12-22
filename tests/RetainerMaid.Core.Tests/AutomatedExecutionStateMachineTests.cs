using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class AutomatedExecutionStateMachineTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public AutomatedExecutionStateMachineTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-auto-{Guid.NewGuid():N}.db");
        _repository = new SqliteSnapshotRepository(_dbPath);
        _repository.Initialize();
    }

    public void Dispose()
    {
        _repository.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _dbPath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void OptInDisabled_RefusesToStart()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state);
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = false });

        Assert.False(machine.Start(state, plan, dispositions, now));
        Assert.Equal(AutomatedExecutionState.Idle, machine.State);
        Assert.Empty(driver.IssuedMoves);
    }

    [Fact]
    public void HappyPath_ExecutesVerifiedMoves_WaitsForRetainerSwitch_AndCompletes()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state) { ActiveRetainerId = null };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings
            {
                EnableAutomatedMode = true,
                OperationCooldown = TimeSpan.FromMilliseconds(100),
                AckTimeout = TimeSpan.FromSeconds(5),
            });

        Assert.True(machine.Start(state, plan, dispositions, now));

        // 1. Auto-navigation starts opening Retainer 1 (InProgress on first tick, opens on next)
        machine.Tick(now);
        Assert.Equal(AutomatedExecutionState.WaitingForRetainer, machine.State);
        Assert.Equal(1UL, machine.WaitingForRetainerId);
        Assert.Empty(driver.IssuedMoves);

        // 2. Driver finishes opening Retainer 1 -> issues op_0001 (StageToPlayer) and enters WaitingForAck
        machine.Tick(now.AddSeconds(1));
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.IssuedMoves);

        // 3. Simulated server ack commits move -> verified!
        driver.CommitPendingMove();
        machine.Tick(now.AddSeconds(1).AddMilliseconds(50));
        Assert.Equal(AutomatedExecutionState.Running, machine.State);
        Assert.Equal(OperationJournalStatus.VerifiedAfter, machine.ActiveRun!.Entries[0].Status);

        // 4. Cooldown expires -> sorts Retainer 1 on exit, then auto-navigates to Retainer 2
        machine.Tick(now.AddSeconds(2));
        Assert.Equal(AutomatedExecutionState.Running, machine.State);
        Assert.Equal(new[] { "retainer:1" }, driver.SortedContainers);

        machine.Tick(now.AddSeconds(3));
        Assert.Equal(AutomatedExecutionState.WaitingForRetainer, machine.State);
        Assert.Equal(2UL, machine.WaitingForRetainerId);

        // 5. Driver finishes opening Retainer 2 -> issues op_0002 -> server commits -> sorts Retainer 2 + Player Inventory -> completed!
        machine.Tick(now.AddSeconds(4));
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Equal(2, driver.IssuedMoves.Count);

        driver.CommitPendingMove();
        machine.Tick(now.AddSeconds(4).AddMilliseconds(50));
        machine.Tick(now.AddSeconds(5)); // sort retainer:2 on exit
        machine.Tick(now.AddSeconds(6)); // sort player:inventory on final exit
        machine.Tick(now.AddSeconds(7)); // complete

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(ExecutionRunStatus.Completed, machine.ActiveRun.Status);
        Assert.Equal(new[] { "retainer:1", "retainer:2", "player:inventory" }, driver.SortedContainers);
        Assert.All(machine.ActiveRun.Entries, e => Assert.Equal(OperationJournalStatus.VerifiedAfter, e.Status));
    }

    [Fact]
    public void RetainerNavigationBlocked_NoSummoningBell_PausesCleanly()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state) { BellInRange = false };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true });

        Assert.True(machine.Start(state, plan, dispositions, now));
        machine.Tick(now);

        Assert.Equal(AutomatedExecutionState.Paused, machine.State);
        Assert.Contains("Summoning Bell", machine.StatusMessage);
        Assert.Empty(driver.IssuedMoves);
    }

    [Fact]
    public void PreconditionFailure_InCombat_BlocksWithoutIssuingMove()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state)
        {
            ActiveRetainerId = 1,
            Preconditions = new ExecutionPreconditionResult { BlockingReasons = ["Player is in combat."] },
        };

        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true });

        Assert.False(machine.Start(state, plan, dispositions, now));
        Assert.Empty(driver.IssuedMoves);

        // If combat starts mid-run, Tick transitions to Paused without issuing next move
        driver.Preconditions = new ExecutionPreconditionResult();
        Assert.True(machine.Start(state, plan, dispositions, now));
        driver.Preconditions = new ExecutionPreconditionResult { BlockingReasons = ["Player is in combat."] };
        machine.Tick(now.AddSeconds(1));

        Assert.Equal(AutomatedExecutionState.Paused, machine.State);
        Assert.Empty(driver.IssuedMoves);
    }

    [Fact]
    public void AckTimeout_DoesNotHalt_SkipsAndCompletesCleanly()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state) { ActiveRetainerId = 1 };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings
            {
                EnableAutomatedMode = true,
                AckTimeout = TimeSpan.FromSeconds(2),
                OperationCooldown = TimeSpan.FromMilliseconds(50),
            });

        Assert.True(machine.Start(state, plan, dispositions, now));
        machine.Tick(now);
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.IssuedMoves);

        // Do NOT commit pending move; advance past AckTimeout -> must NOT halt!
        var t = now.AddSeconds(3);
        for (var i = 0; i < 40 && machine.IsActive; i++)
        {
            machine.Tick(t);
            t = t.AddSeconds(3);
        }

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.True(machine.SkippedCount > 0);
        Assert.NotEqual(AutomatedExecutionState.HaltedUncertain, machine.State);
        Assert.NotEqual(AutomatedExecutionState.HaltedError, machine.State);
    }

    [Fact]
    public void EmergencyStop_HaltsImmediatelyAndNeverIssuesSubsequentOperations()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state) { ActiveRetainerId = 1 };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true });

        Assert.True(machine.Start(state, plan, dispositions, now));
        machine.Tick(now);
        driver.CommitPendingMove();
        machine.Tick(now.AddMilliseconds(50));

        // Trigger emergency stop before op_0002
        machine.EmergencyStop(now.AddMilliseconds(60));
        driver.ActiveRetainerId = 2;
        machine.Tick(now.AddSeconds(2));

        Assert.Equal(AutomatedExecutionState.EmergencyStopped, machine.State);
        Assert.Equal(ExecutionRunStatus.Cancelled, machine.ActiveRun!.Status);
        Assert.Single(driver.IssuedMoves);
        Assert.Equal(OperationJournalStatus.Pending, machine.ActiveRun.Entries[1].Status);
    }

    [Fact]
    public void MultiItemCrossRetainerBatch_WithdrawsBatchFromOriginOnce_ThenEntrustsAllToDestinationOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Market Item A", StackSize = 999 },
            [11] = new() { ItemId = 11, Name = "Market Item B", StackSize = 999 },
        });

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [
                    new ItemStack
                    {
                        ContainerId = "retainer:1",
                        SubContainerKey = "RetainerPage1",
                        SlotIndex = 0,
                        ItemId = 10,
                        Quantity = 5,
                        CapturedAtUtc = now,
                        IdentityKey = "stack:10:0",
                    },
                    new ItemStack
                    {
                        ContainerId = "retainer:1",
                        SubContainerKey = "RetainerPage1",
                        SlotIndex = 1,
                        ItemId = 11,
                        Quantity = 3,
                        CapturedAtUtc = now,
                        IdentityKey = "stack:11:0",
                    },
                ], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = new()
            {
                ItemId = 10,
                IdentityKey = "stack:10:0",
                Action = ItemDisposition.PrepareForMarketBoard,
                Reason = "Test",
                Confidence = 1.0f,
                Classification = new ClassificationResult { ItemId = 10, IdentityKey = "stack:10:0", Tags = new HashSet<string>(), Evaluations = [] },
            },
            ["retainer:1|RetainerPage1|1"] = new()
            {
                ItemId = 11,
                IdentityKey = "stack:11:0",
                Action = ItemDisposition.PrepareForMarketBoard,
                Reason = "Test",
                Confidence = 1.0f,
                Classification = new ClassificationResult { ItemId = 11, IdentityKey = "stack:11:0", Tags = new HashSet<string>(), Evaluations = [] },
            },
        };

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [10] = new() { ItemId = 10, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
            [11] = new() { ItemId = 11, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
        };

        var layout = new LayoutOptimizationService().GenerateLayout(
            state, metadata, dispositions, overrides,
            new PlanningSettings { PlayerInventoryFreeSlotReserve = 5, DefaultMaxUtilization = 1.0 }, now);
        var graph = new MoveGraphService().BuildMoveGraph(state, layout);
        var validation = new PlanValidationService().Validate(state, layout, graph, dispositions);
        var plan = new ReorganizationPlan { Layout = layout, MoveGraph = graph, Validation = validation };

        var driver = new FakeLiveMovementDriver(state) { ActiveRetainerId = null };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings
            {
                EnableAutomatedMode = true,
                OperationCooldown = TimeSpan.FromMilliseconds(100),
                AckTimeout = TimeSpan.FromSeconds(5),
            });

        Assert.True(machine.Start(state, plan, dispositions, now));

        var t = now;
        for (var i = 0; i < 20 && machine.State != AutomatedExecutionState.Completed; i++)
        {
            machine.Tick(t);
            if (machine.State == AutomatedExecutionState.WaitingForAck)
            {
                driver.CommitPendingMove();
                t = t.AddMilliseconds(50);
                machine.Tick(t);
            }
            t = t.AddMilliseconds(200);
        }

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(new ulong[] { 1UL, 2UL }, driver.OpenedRetainerSequence);
        Assert.Equal(4, driver.IssuedMoves.Count);
        Assert.Equal("retainer:1", driver.IssuedMoves[0].SourceContainerId);
        Assert.Equal("player:inventory", driver.IssuedMoves[0].DestinationContainerId);
        Assert.Equal("retainer:1", driver.IssuedMoves[1].SourceContainerId);
        Assert.Equal("player:inventory", driver.IssuedMoves[1].DestinationContainerId);
        Assert.Equal("player:inventory", driver.IssuedMoves[2].SourceContainerId);
        Assert.Equal("retainer:2", driver.IssuedMoves[2].DestinationContainerId);
        Assert.Equal("player:inventory", driver.IssuedMoves[3].SourceContainerId);
        Assert.Equal("retainer:2", driver.IssuedMoves[3].DestinationContainerId);
        Assert.All(machine.ActiveRun!.Entries, e => Assert.Equal(OperationJournalStatus.VerifiedAfter, e.Status));
    }

    [Fact]
    public void StageToPlayer_WhenLivePlayerInventoryIsFull_MovesToNextDepositStepAndDefers_NeverHalts()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Retainer Item", StackSize = 999 },
            [20] = new() { ItemId = 20, Name = "Player Item", StackSize = 999 },
        });

        // Player Inventory capacity = 1 and currently holds Item 20 (0 free slots!).
        // Plan has: op_1 grab Item 10 from Retainer 1 -> Player, op_2 deposit Item 20 from Player -> Retainer 2.
        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 1, true, now, [
                    new ItemStack
                    {
                        ContainerId = "player:inventory",
                        SubContainerKey = "Inventory1",
                        SlotIndex = 0,
                        ItemId = 20,
                        Quantity = 1,
                        CapturedAtUtc = now,
                        IdentityKey = "stack:20:0",
                    },
                ]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [
                    new ItemStack
                    {
                        ContainerId = "retainer:1",
                        SubContainerKey = "RetainerPage1",
                        SlotIndex = 0,
                        ItemId = 10,
                        Quantity = 1,
                        CapturedAtUtc = now,
                        IdentityKey = "stack:10:0",
                    },
                ], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
            ],
        };

        var graph = new MoveGraph
        {
            IsFeasible = true,
            Operations =
            [
                new MoveOperation
                {
                    OperationId = "op_0001",
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = 10,
                    IdentityKey = "stack:10:0",
                    Quantity = 1,
                    SourceContainerId = "retainer:1",
                    SourceSubContainerKey = "RetainerPage1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "player:inventory",
                    RequiredRetainerId = 1,
                    WaveIndex = 0,
                },
                new MoveOperation
                {
                    OperationId = "op_0002",
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = 20,
                    IdentityKey = "stack:20:0",
                    Quantity = 1,
                    SourceContainerId = "player:inventory",
                    SourceSubContainerKey = "Inventory1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "retainer:2",
                    RequiredRetainerId = 2,
                    WaveIndex = 0,
                },
            ],
        };

        var plan = new ReorganizationPlan
        {
            Layout = new ProposedLayout { CharacterContentId = 7777, GeneratedAtUtc = now, Placements = [] },
            MoveGraph = graph,
            Validation = new PlanValidationResult(),
        };

        var driver = new FakeLiveMovementDriver(state) { ActiveRetainerId = 1 };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true, OperationCooldown = TimeSpan.FromMilliseconds(50) });

        Assert.True(machine.Start(state, plan, new Dictionary<string, DispositionDecision>(), now));

        var t = now;
        for (var i = 0; i < 20 && machine.IsActive; i++)
        {
            machine.Tick(t);
            if (machine.State == AutomatedExecutionState.WaitingForAck)
            {
                driver.CommitPendingMove();
                t = t.AddMilliseconds(25);
                machine.Tick(t);
            }
            t = t.AddMilliseconds(100);
        }

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.True(machine.DeferredCount >= 1);
        Assert.Equal(2, driver.IssuedMoves.Count);
        // Deposit (item 20 -> retainer:2) ran FIRST to free space, then deferred grab (item 10 -> player:inventory) succeeded!
        Assert.Equal(20u, driver.IssuedMoves[0].ExpectedItemId);
        Assert.Equal("retainer:2", driver.IssuedMoves[0].DestinationContainerId);
        Assert.Equal(10u, driver.IssuedMoves[1].ExpectedItemId);
        Assert.Equal("player:inventory", driver.IssuedMoves[1].DestinationContainerId);
    }

    [Fact]
    public void MissingSourceItem_FoundInAnotherContainer_RetargetsDefersAndCompletes()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Misplaced Gem", StackSize = 999 },
        });

        // Plan expects item 10 in retainer:1, but in live state it is actually in player:saddlebag!
        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
                MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, true, now, [
                    new ItemStack
                    {
                        ContainerId = "player:saddlebag",
                        SubContainerKey = "SaddleBag1",
                        SlotIndex = 0,
                        ItemId = 10,
                        Quantity = 3,
                        CapturedAtUtc = now,
                        IdentityKey = "stack:10:0",
                    },
                ]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [], retainerId: 1),
            ],
        };

        var graph = new MoveGraph
        {
            IsFeasible = true,
            Operations =
            [
                new MoveOperation
                {
                    OperationId = "op_0001",
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = 10,
                    IdentityKey = "stack:10:0",
                    Quantity = 3,
                    SourceContainerId = "retainer:1",
                    SourceSubContainerKey = "RetainerPage1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "player:inventory",
                    RequiredRetainerId = 1,
                    WaveIndex = 0,
                },
            ],
        };

        var plan = new ReorganizationPlan
        {
            Layout = new ProposedLayout { CharacterContentId = 7777, GeneratedAtUtc = now, Placements = [] },
            MoveGraph = graph,
            Validation = new PlanValidationResult(),
        };

        var driver = new FakeLiveMovementDriver(state) { ActiveRetainerId = 1 };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true, OperationCooldown = TimeSpan.FromMilliseconds(50) });

        Assert.True(machine.Start(state, plan, new Dictionary<string, DispositionDecision>(), now));

        var t = now;
        for (var i = 0; i < 15 && machine.IsActive; i++)
        {
            machine.Tick(t);
            if (machine.State == AutomatedExecutionState.WaitingForAck)
            {
                driver.CommitPendingMove();
                t = t.AddMilliseconds(25);
                machine.Tick(t);
            }
            t = t.AddMilliseconds(100);
        }

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(1, machine.DeferredCount);
        Assert.Single(driver.IssuedMoves);
        Assert.Equal("player:saddlebag", driver.IssuedMoves[0].SourceContainerId);
        Assert.Equal("player:inventory", driver.IssuedMoves[0].DestinationContainerId);
    }

    [Fact]
    public void UniqueItemDuplicate_ProhibitedAtRuntime_DefersUntilClearedAndNeverDuplicates()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [800] = new() { ItemId = 800, Name = "Unique Ring", StackSize = 1, IsUnique = true },
        });

        // Player holds Unique Ring #800 (bound for Retainer 2), Retainer 1 holds another Unique Ring #800 (bound for Player).
        // Plan tries grabbing Retainer 1's copy FIRST -> prohibited because Player already has #800!
        // State machine must defer op_1, execute op_2 (deposit Player's #800 -> Retainer 2), then execute op_1!
        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, [
                    new ItemStack
                    {
                        ContainerId = "player:inventory",
                        SubContainerKey = "Inventory1",
                        SlotIndex = 0,
                        ItemId = 800,
                        Quantity = 1,
                        CapturedAtUtc = now,
                        IdentityKey = "inst:800:player",
                    },
                ]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [
                    new ItemStack
                    {
                        ContainerId = "retainer:1",
                        SubContainerKey = "RetainerPage1",
                        SlotIndex = 0,
                        ItemId = 800,
                        Quantity = 1,
                        CapturedAtUtc = now,
                        IdentityKey = "inst:800:ret1",
                    },
                ], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
            ],
        };

        var graph = new MoveGraph
        {
            IsFeasible = true,
            Operations =
            [
                new MoveOperation
                {
                    OperationId = "op_0001",
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = 800,
                    IdentityKey = "inst:800:ret1",
                    Quantity = 1,
                    SourceContainerId = "retainer:1",
                    SourceSubContainerKey = "RetainerPage1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "player:inventory",
                    RequiredRetainerId = 1,
                    WaveIndex = 0,
                },
                new MoveOperation
                {
                    OperationId = "op_0002",
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = 800,
                    IdentityKey = "inst:800:player",
                    Quantity = 1,
                    SourceContainerId = "player:inventory",
                    SourceSubContainerKey = "Inventory1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "retainer:2",
                    RequiredRetainerId = 2,
                    WaveIndex = 0,
                },
            ],
        };

        var plan = new ReorganizationPlan
        {
            Layout = new ProposedLayout { CharacterContentId = 7777, GeneratedAtUtc = now, Placements = [] },
            MoveGraph = graph,
            Validation = new PlanValidationResult(),
        };

        var driver = new FakeLiveMovementDriver(state) { ActiveRetainerId = 1 };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true, OperationCooldown = TimeSpan.FromMilliseconds(50) });

        Assert.True(machine.Start(state, plan, new Dictionary<string, DispositionDecision>(), now));

        var t = now;
        for (var i = 0; i < 20 && machine.IsActive; i++)
        {
            machine.Tick(t);
            if (machine.State == AutomatedExecutionState.WaitingForAck)
            {
                driver.CommitPendingMove();
                t = t.AddMilliseconds(25);
                machine.Tick(t);
            }
            t = t.AddMilliseconds(100);
        }

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(2, driver.IssuedMoves.Count);
        // Must have deposited player's unique ring to retainer:2 FIRST before grabbing retainer:1's copy into player!
        Assert.Equal("player:inventory", driver.IssuedMoves[0].SourceContainerId);
        Assert.Equal("retainer:2", driver.IssuedMoves[0].DestinationContainerId);
        Assert.Equal("retainer:1", driver.IssuedMoves[1].SourceContainerId);
        Assert.Equal("player:inventory", driver.IssuedMoves[1].DestinationContainerId);
    }

    [Fact]
    public void Planner_MoveGraphAndValidator_PreventDuplicateUniqueItemsInIntermediateStates()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [800] = new() { ItemId = 800, Name = "Unique Ring", StackSize = 1, IsUnique = true },
        });

        var playerCopy = new ItemStack
        {
            ContainerId = "player:inventory",
            SubContainerKey = "Inventory1",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:p",
        };
        var ret1Copy = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:r1",
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, [playerCopy]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [ret1Copy], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
                MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 20, true, now, [], retainerId: 3),
            ],
        };

        // Player's unique copy -> Retainer 2; Retainer 1's unique copy -> Retainer 3.
        // MoveGraphService MUST deposit Player's copy to Retainer 2 BEFORE staging Retainer 1's copy into Player!
        var layout = new ProposedLayout
        {
            CharacterContentId = 7777,
            GeneratedAtUtc = now,
            Placements =
            [
                new PlannedItemPlacement
                {
                    OriginalStack = playerCopy,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                    Reason = "Move player unique copy",
                },
                new PlannedItemPlacement
                {
                    OriginalStack = ret1Copy,
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:3",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                    Reason = "Move retainer 1 unique copy",
                },
            ],
        };

        var graph = new MoveGraphService().BuildMoveGraph(state, layout, metadata);
        var validation = new PlanValidationService().Validate(state, layout, graph, new Dictionary<string, DispositionDecision>(), metadata);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.Equal(3, graph.Operations.Count);
        // Op 1 must move Player's copy out to Retainer 2 first!
        Assert.Equal("player:inventory", graph.Operations[0].SourceContainerId);
        Assert.Equal("retainer:2", graph.Operations[0].DestinationContainerId);
        // Op 2 can now safely stage Retainer 1's copy into Player!
        Assert.Equal("retainer:1", graph.Operations[1].SourceContainerId);
        Assert.Equal("player:inventory", graph.Operations[1].DestinationContainerId);
        // Op 3 deposits it into Retainer 3!
        Assert.Equal("player:inventory", graph.Operations[2].SourceContainerId);
        Assert.Equal("retainer:3", graph.Operations[2].DestinationContainerId);
    }

    [Fact]
    public void Planner_CrossRetainerUniqueMove_WhenUnchangedCopyInPlayerInventory_TemporarilyParksPlayerCopyWithoutDeadlock()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [800] = new() { ItemId = 800, Name = "Unique Ring", StackSize = 1, IsUnique = true },
        });

        var playerCopy = new ItemStack
        {
            ContainerId = "player:inventory",
            SubContainerKey = "Inventory1",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:p",
        };
        var ret1Copy = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:r1",
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [playerCopy]),
                MakeContainer("retainer:1", "Djaba", ContainerType.Retainer, 175, true, now, [ret1Copy], retainerId: 1),
                MakeContainer("retainer:2", "Totallynotmika", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
                MakeContainer("retainer:3", "Helper Retainer", ContainerType.Retainer, 175, true, now, [], retainerId: 3),
            ],
        };

        var layout = new ProposedLayout
        {
            CharacterContentId = 7777,
            GeneratedAtUtc = now,
            Placements =
            [
                new PlannedItemPlacement
                {
                    OriginalStack = playerCopy,
                    SourceContainerId = "player:inventory",
                    TargetContainerId = "player:inventory",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Unchanged,
                    Reason = "Keep in player inventory",
                },
                new PlannedItemPlacement
                {
                    OriginalStack = ret1Copy,
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                    Reason = "Move Djaba -> Totallynotmika",
                },
            ],
        };

        var graph = new MoveGraphService().BuildMoveGraph(state, layout, metadata);
        var validation = new PlanValidationService().Validate(state, layout, graph, new Dictionary<string, DispositionDecision>(), metadata);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.Equal(4, graph.Operations.Count);
        Assert.Equal("player:inventory", graph.Operations[0].SourceContainerId);
        Assert.Equal("retainer:3", graph.Operations[0].DestinationContainerId);
        Assert.Equal("retainer:1", graph.Operations[1].SourceContainerId);
        Assert.Equal("player:inventory", graph.Operations[1].DestinationContainerId);
        Assert.Equal("player:inventory", graph.Operations[2].SourceContainerId);
        Assert.Equal("retainer:2", graph.Operations[2].DestinationContainerId);
        Assert.Equal("retainer:3", graph.Operations[3].SourceContainerId);
        Assert.Equal("player:inventory", graph.Operations[3].DestinationContainerId);
    }

    [Fact]
    public void LayoutOptimizer_UniqueItemAlreadyEquipped_KeepsRetainerCopyInPlaceToAvoidDeadlock()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [800] = new() { ItemId = 800, Name = "Unique Raid Sword", StackSize = 1, IsUnique = true, IsEquippable = true, UiCategoryName = "Gladiator's Arm" },
        });

        var equippedCopy = new ItemStack
        {
            ContainerId = "player:equipped",
            SubContainerKey = "EquippedItems",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:eq",
        };
        var ret1Copy = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:r1",
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, []),
                MakeContainer("player:equipped", "Equipped Gear", ContainerType.Equipped, 14, true, now, [equippedCopy]),
                MakeContainer("retainer:1", "Djaba", ContainerType.Retainer, 175, true, now, [ret1Copy], retainerId: 1),
                MakeContainer("retainer:2", "Totallynotmika", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
            ],
        };

        var settings = new PlanningSettings { PlayerInventoryFreeSlotReserve = 35, DefaultMaxUtilization = 1.0 };
        settings.RetainerRoles["retainer:2"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:2",
            RoleName = "Gear",
            PreferredUiCategories = ["Gladiator's Arm"],
        };

        var layout = new LayoutOptimizationService().GenerateLayout(
            state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);
        var graph = new MoveGraphService().BuildMoveGraph(state, layout, metadata);
        var validation = new PlanValidationService().Validate(state, layout, graph, new Dictionary<string, DispositionDecision>(), metadata);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        var retPlacement = Assert.Single(layout.Placements, p => p.SourceContainerId == "retainer:1");
        Assert.Equal("retainer:1", retPlacement.TargetContainerId);
    }

    [Fact]
    public void Planner_DuplicateUniqueInPlayerInventory_DepositedToDestinationAsapBeforeBulkGrabs()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [800] = new() { ItemId = 800, Name = "Unique Ring", StackSize = 1, IsUnique = true },
            [10] = new() { ItemId = 10, Name = "Ore A", StackSize = 999 },
            [11] = new() { ItemId = 11, Name = "Ore B", StackSize = 999 },
            [12] = new() { ItemId = 12, Name = "Ore C", StackSize = 999 },
            [13] = new() { ItemId = 13, Name = "Ore D", StackSize = 999 },
        });

        var playerUnique = new ItemStack
        {
            ContainerId = "player:inventory",
            SubContainerKey = "Inventory1",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:p",
        };
        var ret3Unique = new ItemStack
        {
            ContainerId = "retainer:3",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:r3",
        };
        var bulkItems = new[] { 10u, 11u, 12u, 13u }.Select((id, idx) => new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = idx,
            ItemId = id,
            Quantity = 10,
            CapturedAtUtc = now,
            IdentityKey = $"stack:{id}:0",
        }).ToList();

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [playerUnique]),
                MakeContainer("retainer:1", "Bulk Retainer", ContainerType.Retainer, 175, true, now, bulkItems, retainerId: 1),
                MakeContainer("retainer:2", "Unique Dest", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
                MakeContainer("retainer:3", "Other Retainer", ContainerType.Retainer, 175, true, now, [ret3Unique], retainerId: 3),
            ],
        };

        var placements = new List<PlannedItemPlacement>
        {
            new()
            {
                OriginalStack = playerUnique,
                SourceContainerId = "player:inventory",
                TargetContainerId = "retainer:2",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                Reason = "Deposit duplicate unique asap",
            },
            new()
            {
                OriginalStack = ret3Unique,
                SourceContainerId = "retainer:3",
                TargetContainerId = "retainer:1",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Moved,
                Reason = "Move second unique copy",
            },
        };
        foreach (var b in bulkItems)
        {
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = b,
                SourceContainerId = "retainer:1",
                TargetContainerId = "retainer:3",
                PlannedQuantity = b.Quantity,
                ChangeKind = PlannedChangeKind.Moved,
                Reason = "Bulk move",
            });
        }

        var layout = new ProposedLayout
        {
            CharacterContentId = 7777,
            GeneratedAtUtc = now,
            Placements = placements,
        };

        var graph = new MoveGraphService().BuildMoveGraph(state, layout, metadata);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        // Very first operation must deposit the duplicate Unique item from Player Inventory to Retainer 2 ASAP!
        Assert.Equal(800u, graph.Operations[0].ItemId);
        Assert.Equal("player:inventory", graph.Operations[0].SourceContainerId);
        Assert.Equal("retainer:2", graph.Operations[0].DestinationContainerId);
    }

    [Fact]
    public void Deadlock_UniqueConflictWithEquippedCopy_PopulatesBlockedItemsWithSlotKeys()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [800] = new() { ItemId = 800, Name = "Unique Sword", StackSize = 1, IsUnique = true },
        });

        var equippedCopy = new ItemStack
        {
            ContainerId = "player:equipped",
            SubContainerKey = "EquippedItems",
            SlotIndex = 0,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:eq",
        };
        var ret1Copy = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "RetainerPage1",
            SlotIndex = 3,
            ItemId = 800,
            Quantity = 1,
            CapturedAtUtc = now,
            IdentityKey = "inst:800:r1",
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, []),
                MakeContainer("player:equipped", "Equipped Gear", ContainerType.Equipped, 14, true, now, [equippedCopy]),
                MakeContainer("retainer:1", "Djaba", ContainerType.Retainer, 175, true, now, [ret1Copy], retainerId: 1),
                MakeContainer("retainer:2", "Totallynotmika", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
            ],
        };

        var layout = new ProposedLayout
        {
            CharacterContentId = 7777,
            GeneratedAtUtc = now,
            Placements =
            [
                new PlannedItemPlacement
                {
                    OriginalStack = ret1Copy,
                    SourceContainerId = "retainer:1",
                    TargetContainerId = "retainer:2",
                    PlannedQuantity = 1,
                    ChangeKind = PlannedChangeKind.Moved,
                    Reason = "Manual move",
                },
            ],
        };

        var graph = new MoveGraphService().BuildMoveGraph(state, layout, metadata);

        Assert.False(graph.IsFeasible);
        Assert.NotNull(graph.Deadlock);
        var blocked = Assert.Single(graph.Deadlock!.BlockedItems);
        Assert.Equal(800u, blocked.ItemId);
        Assert.True(blocked.IsUniqueConflict);
        Assert.Equal("retainer:1|RetainerPage1|3", blocked.OriginSlotKey);
        Assert.Equal("player:equipped|EquippedItems|0", blocked.ConflictingSlotKey);
        Assert.Equal("Equipped Gear", blocked.ConflictingScopeContainerName);
    }

    [Fact]
    public void SecondPassVerification_WhenPass1MissesAnItem_FindsAndMovesItToPlannedDestination()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state)
        {
            ActiveRetainerId = 1,
            FailFirstMoveAttempts = 4, // Exhaust Pass 1 deferrals so op_1 is skipped in Pass 1 -> caught & fixed in Pass 2!
        };

        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings
            {
                EnableAutomatedMode = true,
                OperationCooldown = TimeSpan.FromMilliseconds(50),
                AckTimeout = TimeSpan.FromSeconds(2),
            });

        Assert.True(machine.Start(state, plan, dispositions, now));

        var t = now;
        for (var i = 0; i < 40 && machine.IsActive; i++)
        {
            machine.Tick(t);
            if (machine.State == AutomatedExecutionState.WaitingForAck)
            {
                driver.CommitPendingMove();
                t = t.AddMilliseconds(25);
                machine.Tick(t);
            }
            t = t.AddMilliseconds(100);
        }

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(2, machine.CurrentPass);

        // Verify item #10 actually landed in retainer:2 after Pass 2!
        driver.ActiveRetainerId = 2;
        var ret2 = driver.ReadLiveContainer("retainer:2", t);
        Assert.NotNull(ret2);
        Assert.Contains(ret2!.Items, i => i.ItemId == 10 && i.Quantity == 5);
    }

    [Fact]
    public void MoveGraphService_MinimizeMovesByContent_CancelsReciprocalAndShortCircuitsTransitiveChains()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Identical Ore", StackSize = 999 },
            [20] = new() { ItemId = 20, Name = "Chain Herb", StackSize = 999 },
        });

        var oreR1 = new ItemStack { ContainerId = "retainer:1", SubContainerKey = "RetainerPage1", SlotIndex = 0, ItemId = 10, Quantity = 5, IdentityKey = "stack:10:0", CapturedAtUtc = now };
        var oreR2 = new ItemStack { ContainerId = "retainer:2", SubContainerKey = "RetainerPage1", SlotIndex = 0, ItemId = 10, Quantity = 5, IdentityKey = "stack:10:0", CapturedAtUtc = now };
        var herbR1 = new ItemStack { ContainerId = "retainer:1", SubContainerKey = "RetainerPage1", SlotIndex = 1, ItemId = 20, Quantity = 3, IdentityKey = "stack:20:0", CapturedAtUtc = now };
        var herbR2 = new ItemStack { ContainerId = "retainer:2", SubContainerKey = "RetainerPage1", SlotIndex = 1, ItemId = 20, Quantity = 3, IdentityKey = "stack:20:0", CapturedAtUtc = now };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, []),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [oreR1, herbR1], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [oreR2, herbR2], retainerId: 2),
                MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 175, true, now, [], retainerId: 3),
            ],
        };

        // Reciprocal swap of identical Ore (R1->R2 + R2->R1) should cancel to 0 moves!
        // Transitive chain of identical Herb (R1->R2 + R2->R3) should short-circuit to single R1->R3 (2 ops: R1->Player->R3)!
        var layout = new ProposedLayout
        {
            CharacterContentId = 7777,
            GeneratedAtUtc = now,
            Placements =
            [
                new PlannedItemPlacement { OriginalStack = oreR1, SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 5, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = oreR2, SourceContainerId = "retainer:2", TargetContainerId = "retainer:1", PlannedQuantity = 5, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = herbR1, SourceContainerId = "retainer:1", TargetContainerId = "retainer:2", PlannedQuantity = 3, ChangeKind = PlannedChangeKind.Moved },
                new PlannedItemPlacement { OriginalStack = herbR2, SourceContainerId = "retainer:2", TargetContainerId = "retainer:3", PlannedQuantity = 3, ChangeKind = PlannedChangeKind.Moved },
            ],
        };

        var graph = new MoveGraphService().BuildMoveGraph(state, layout, metadata);

        Assert.True(graph.IsFeasible, graph.InfeasibilityReason);
        Assert.Equal(2, graph.Operations.Count);
        Assert.All(graph.Operations, op => Assert.Equal(20u, op.ItemId));
        Assert.Equal("retainer:1", graph.Operations[0].SourceContainerId);
        Assert.Equal("player:inventory", graph.Operations[0].DestinationContainerId);
        Assert.Equal("player:inventory", graph.Operations[1].SourceContainerId);
        Assert.Equal("retainer:3", graph.Operations[1].DestinationContainerId);
    }

    [Fact]
    public void DesiredLayoutService_LockForExecution_KeepsPlanImmutableDuringIntermediateScans_AndRecalculatesExecutionOnAbort()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Market Item A", StackSize = 999 },
            [11] = new() { ItemId = 11, Name = "Market Item B", StackSize = 999 },
        });

        var itemA = new ItemStack { ContainerId = "retainer:1", SubContainerKey = "RetainerPage1", SlotIndex = 0, ItemId = 10, Quantity = 5, IdentityKey = "stack:10:0", CapturedAtUtc = now };
        var itemB = new ItemStack { ContainerId = "retainer:1", SubContainerKey = "RetainerPage1", SlotIndex = 1, ItemId = 11, Quantity = 3, IdentityKey = "stack:11:0", CapturedAtUtc = now };

        var originState = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [itemA, itemB], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>();
        var itemOverrides = new Dictionary<uint, UserItemOverride>();
        var settings = new PlanningSettings { PlayerInventoryFreeSlotReserve = 5, DefaultMaxUtilization = 1.0 };

        var service = new DesiredLayoutService(new LayoutOptimizationService(), new MoveGraphService(), new PlanValidationService(), _repository);
        service.SynchronizeState(originState, metadata, dispositions, itemOverrides, settings, now);

        // User plans destination: both items -> Retainer 2 (4 execution ops: 2 stage + 2 deposit)
        var moveRes = service.TryMoveStacks(["retainer:1|RetainerPage1|0", "retainer:1|RetainerPage1|1"], "retainer:2", null, now);
        Assert.True(moveRes.Accepted);
        var lockedPlan = service.CurrentPlan!;
        Assert.Equal(4, lockedPlan.MoveGraph.Operations.Count);

        // Execution starts -> LOCK plan!
        service.LockForExecution();
        Assert.True(service.IsLocked);
        Assert.False(service.CanUndo);

        // Simulate mid-execution state where Item A has been staged into Player Inventory!
        var stagedA = new ItemStack { ContainerId = "player:inventory", SubContainerKey = "Inventory1", SlotIndex = 0, ItemId = 10, Quantity = 5, IdentityKey = "stack:10:0", CapturedAtUtc = now.AddSeconds(2) };
        var midExecutionState = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now.AddSeconds(2),
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now.AddSeconds(2), [stagedA]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now.AddSeconds(2), [itemB], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now.AddSeconds(2), [], retainerId: 2),
            ],
        };

        // 1. Background SynchronizeState during execution MUST NOT modify the locked plan at all!
        var afterSync = service.SynchronizeState(midExecutionState, metadata, dispositions, itemOverrides, settings, now.AddSeconds(2));
        Assert.Same(lockedPlan, afterSync);
        Assert.Same(lockedPlan, service.CurrentPlan);

        // 2. Edits, recalculations, resets, and undos MUST all be rejected while locked!
        Assert.Equal(DesiredLayoutRejectionCode.PlanLockedForExecution, service.TryMoveStacks(["retainer:1|RetainerPage1|1"], "player:inventory", null, now.AddSeconds(2)).RejectionCode);
        Assert.Equal(DesiredLayoutRejectionCode.PlanLockedForExecution, service.RecalculateProposal(now.AddSeconds(2)).RejectionCode);
        Assert.Equal(DesiredLayoutRejectionCode.PlanLockedForExecution, service.ResetToCurrentInventory(now.AddSeconds(2)).RejectionCode);
        Assert.Equal(DesiredLayoutRejectionCode.PlanLockedForExecution, service.Undo(now.AddSeconds(2)).RejectionCode);

        // 3. User ABORTS execution -> unlock and recalculate execution steps against midExecutionState while preserving destination!
        var postAbortPlan = service.UnlockAndRecalculateExecution(midExecutionState, metadata, dispositions, itemOverrides, settings, now.AddSeconds(3));
        Assert.False(service.IsLocked);
        Assert.Equal(0, service.AmbiguousOverrideCount);

        // Destination preserved: both Item A (currently in Player Inventory) and Item B (in Retainer 1) still target Retainer 2!
        Assert.All(postAbortPlan.Layout.Placements, p => Assert.Equal("retainer:2", p.TargetContainerId));

        // Execution steps freshly recalculated from midExecutionState: 3 ops (Player->Ret2 for A, Ret1->Player->Ret2 for B)!
        Assert.True(postAbortPlan.MoveGraph.IsFeasible, postAbortPlan.MoveGraph.InfeasibilityReason);
        Assert.Equal(3, postAbortPlan.MoveGraph.Operations.Count);
    }

    [Fact]
    public void PlayerAndSaddlebagMove_WaitsForBothContainerWindowsToOpen_BeforeIssuingMove()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [20] = new() { ItemId = 20, Name = "Saddlebag Potion", StackSize = 999 },
        });

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, [
                    new ItemStack
                    {
                        ContainerId = "player:inventory",
                        SubContainerKey = "Inventory1",
                        SlotIndex = 0,
                        ItemId = 20,
                        Quantity = 4,
                        CapturedAtUtc = now,
                        IdentityKey = "stack:20:0",
                    },
                ]),
                MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, true, now, []),
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = new()
            {
                ItemId = 20,
                IdentityKey = "stack:20:0",
                Action = ItemDisposition.PrepareForMarketBoard,
                Reason = "Test",
                Confidence = 1.0f,
                Classification = new ClassificationResult { ItemId = 20, IdentityKey = "stack:20:0", Tags = new HashSet<string>(), Evaluations = [] },
            },
        };

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [20] = new() { ItemId = 20, PinnedContainerId = "player:saddlebag", UpdatedAtUtc = now },
        };

        var layout = new LayoutOptimizationService().GenerateLayout(
            state, metadata, dispositions, overrides,
            new PlanningSettings { PlayerInventoryFreeSlotReserve = 5, DefaultMaxUtilization = 1.0 }, now);
        var graph = new MoveGraphService().BuildMoveGraph(state, layout);
        var validation = new PlanValidationService().Validate(state, layout, graph, dispositions);
        var plan = new ReorganizationPlan { Layout = layout, MoveGraph = graph, Validation = validation };

        var driver = new FakeLiveMovementDriver(state)
        {
            OpenWindowOverrides = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["player:inventory"] = false,
                ["player:saddlebag"] = false,
            },
        };

        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true, OperationCooldown = TimeSpan.FromMilliseconds(100) });

        Assert.True(machine.Start(state, plan, dispositions, now));

        // Tick 1: opens player:inventory (not ready yet) -> no move issued
        machine.Tick(now);
        Assert.Equal(AutomatedExecutionState.WaitingForRetainer, machine.State);
        Assert.Empty(driver.IssuedMoves);

        // Tick 2: player:inventory ready, opens player:saddlebag -> still no move issued
        machine.Tick(now.AddSeconds(1));
        Assert.Equal(AutomatedExecutionState.WaitingForRetainer, machine.State);
        Assert.Empty(driver.IssuedMoves);

        // Tick 3: both windows open -> issues move!
        machine.Tick(now.AddSeconds(2));
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.IssuedMoves);
        Assert.Contains("player:inventory", driver.OpenedContainerWindows);
        Assert.Contains("player:saddlebag", driver.OpenedContainerWindows);

        driver.CommitPendingMove();
        machine.Tick(now.AddSeconds(2).AddMilliseconds(50));
        machine.Tick(now.AddSeconds(3)); // sort player:saddlebag on exit
        machine.Tick(now.AddSeconds(4)); // sort player:inventory on final exit
        machine.Tick(now.AddSeconds(5)); // complete
        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(new[] { "player:saddlebag", "player:inventory" }, driver.SortedContainers);
    }

    [Fact]
    public void Enforces300msDelayBetweenNavigationFailedMoveAndSubsequentActions()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new AutomatedExecutionSettings
        {
            EnableAutomatedMode = true,
            OperationCooldown = TimeSpan.FromMilliseconds(300),
        };

        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state)
        {
            ActiveRetainerId = null,
            FailFirstMoveAttempts = 1,
        };
        var machine = new AutomatedExecutionStateMachine(driver, _repository, metadata, settings);

        Assert.True(machine.Start(state, plan, dispositions, now));

        // 1. Navigation InProgress at t=0 sets 300ms cooldown before next action.
        machine.Tick(now);
        Assert.Equal(AutomatedExecutionState.WaitingForRetainer, machine.State);
        Assert.Empty(driver.IssuedMoves);

        // Before 300ms elapses, no move is issued even though retainer is now open.
        machine.Tick(now.AddMilliseconds(299));
        Assert.Empty(driver.IssuedMoves);

        // 2. At t=300ms, first move attempt runs and fails -> defers op_1 and sets 300ms cooldown.
        machine.Tick(now.AddMilliseconds(300));
        Assert.Empty(driver.IssuedMoves);
        Assert.Equal(0, driver.FailFirstMoveAttempts);
        Assert.Equal(1, machine.DeferredCount);

        // Before 300ms elapses after failure, no tick work runs.
        machine.Tick(now.AddMilliseconds(599));
        Assert.Empty(driver.IssuedMoves);
        Assert.Equal(1, machine.DeferredCount);

        // 3. At t=600ms, op_2 defers behind its dependency op_1 (promoting op_1 back to front), then retry succeeds.
        machine.Tick(now.AddMilliseconds(600));
        machine.Tick(now.AddMilliseconds(601));
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.IssuedMoves);

        // 4. Ack verified at t=650ms -> sets 300ms cooldown before sorting/next action.
        driver.CommitPendingMove();
        machine.Tick(now.AddMilliseconds(650));
        Assert.Equal(AutomatedExecutionState.Running, machine.State);
        Assert.Empty(driver.SortedContainers);

        // Before 300ms elapses (t=949ms), exit sort does NOT fire.
        machine.Tick(now.AddMilliseconds(949));
        Assert.Empty(driver.SortedContainers);

        // At t=950ms, exit sort fires.
        machine.Tick(now.AddMilliseconds(950));
        Assert.Equal(new[] { "retainer:1" }, driver.SortedContainers);
    }

    [Fact]
    public void ServerAckDetection_WaitsForPendingServerOperationsBeforeVerifyingOrIssuingNextMove()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);
        var driver = new FakeLiveMovementDriver(state)
        {
            ActiveRetainerId = 1,
            PendingServerOperations = true,
        };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true });

        Assert.True(machine.Start(state, plan, dispositions, now));

        // 1. While a prior server transaction is still pending, no move is issued.
        machine.Tick(now);
        Assert.Equal(AutomatedExecutionState.Running, machine.State);
        Assert.Empty(driver.IssuedMoves);

        // 2. Prior server transaction clears -> move 1 is issued and enters WaitingForAck.
        driver.PendingServerOperations = false;
        machine.Tick(now.AddMilliseconds(50));
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.IssuedMoves);

        // 3. Even if local slots already reflect the move, pending server ACK keeps us in WaitingForAck.
        driver.PendingServerOperations = true;
        driver.CommitPendingMove();
        machine.Tick(now.AddMilliseconds(100));
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Equal(OperationJournalStatus.Executed, machine.ActiveRun!.Entries[0].Status);

        // 4. Server ACK arrives (PendingServerOperations clears) -> move is now verified!
        driver.PendingServerOperations = false;
        machine.Tick(now.AddMilliseconds(150));
        Assert.Equal(AutomatedExecutionState.Running, machine.State);
        Assert.Equal(OperationJournalStatus.VerifiedAfter, machine.ActiveRun.Entries[0].Status);
        Assert.Contains("Server ACK verified", machine.ActiveRun.Entries[0].AfterState);
    }

    private static (CharacterInventoryState State, IMetadataService Metadata, Dictionary<string, DispositionDecision> Dispositions, ReorganizationPlan Plan)
        BuildTwoStepCrossRetainerPlan(DateTimeOffset now)
    {
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Market Item", StackSize = 999 },
        });

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [
                    new ItemStack
                    {
                        ContainerId = "retainer:1",
                        SubContainerKey = "RetainerPage1",
                        SlotIndex = 0,
                        ItemId = 10,
                        Quantity = 5,
                        CapturedAtUtc = now,
                        IdentityKey = "stack:10:0",
                    },
                ], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = new()
            {
                ItemId = 10,
                IdentityKey = "stack:10:0",
                Action = ItemDisposition.PrepareForMarketBoard,
                Reason = "Test",
                Confidence = 1.0f,
                Classification = new ClassificationResult
                {
                    ItemId = 10,
                    IdentityKey = "stack:10:0",
                    Tags = new HashSet<string>(),
                    Evaluations = [],
                },
            },
        };

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [10] = new() { ItemId = 10, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
        };

        var layout = new LayoutOptimizationService().GenerateLayout(
            state,
            metadata,
            dispositions,
            overrides,
            new PlanningSettings { PlayerInventoryFreeSlotReserve = 5, DefaultMaxUtilization = 1.0 },
            now);
        var graph = new MoveGraphService().BuildMoveGraph(state, layout);
        var validation = new PlanValidationService().Validate(state, layout, graph, dispositions);

        return (state, metadata, dispositions, new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = graph,
            Validation = validation,
        });
    }

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        int capacity,
        bool available,
        DateTimeOffset capturedAt,
        List<ItemStack> items,
        ulong? retainerId = null) => new()
        {
            Freshness = SnapshotFreshness.Fresh,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = capacity,
                IsAvailable = available,
                Access = ContainerAccess.Live,
                Capabilities = ContainerCapabilities.ReadLive,
                RetainerId = retainerId,
                CapturedAtUtc = capturedAt,
                IsLiveCapture = true,
                Items = items,
            },
        };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }

    private sealed class FakeLiveMovementDriver : ILiveMovementDriver
    {
        private readonly SimulatedInventoryBackend _backend;
        private MovementCommand? _pendingCommit;

        public ExecutionPreconditionResult Preconditions { get; set; } = new();
        public ulong? ActiveRetainerId { get; set; }
        public bool BellInRange { get; set; } = true;
        public bool SimulateFullLivePlayerBag { get; set; }
        public bool PendingServerOperations { get; set; }
        public int FailFirstMoveAttempts { get; set; }
        public Dictionary<string, bool> OpenWindowOverrides { get; set; } = new(StringComparer.Ordinal);
        public List<MovementCommand> IssuedMoves { get; } = [];
        public List<ulong> OpenedRetainerSequence { get; } = [];
        public List<string> OpenedContainerWindows { get; } = [];
        public List<string> SortedContainers { get; } = [];

        public FakeLiveMovementDriver(CharacterInventoryState initialState)
        {
            _backend = new SimulatedInventoryBackend(initialState);
        }

        public ExecutionPreconditionResult CheckPreconditions() => Preconditions;

        public bool HasPendingServerOperations() => PendingServerOperations;

        public ulong? GetActiveRetainerId() => ActiveRetainerId;

        public RetainerNavigationResult EnsureContainerWindowOpen(string containerId, DateTimeOffset nowUtc)
        {
            if (OpenWindowOverrides.TryGetValue(containerId, out var isOpen) && !isOpen)
            {
                OpenWindowOverrides[containerId] = true;
                OpenedContainerWindows.Add(containerId);
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, $"Opening {containerId}...");
            }

            return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Ready");
        }

        public RetainerNavigationResult EnsureRetainerOpen(ulong retainerId, DateTimeOffset nowUtc)
        {
            if (ActiveRetainerId == retainerId)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Ready");
            }

            if (!BellInRange)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.Blocked, "No Summoning Bell within 4.5y.");
            }

            ActiveRetainerId = retainerId;
            OpenedRetainerSequence.Add(retainerId);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, $"Opening Retainer {retainerId}...");
        }

        public ContainerSnapshot? ReadLiveContainer(string containerId, DateTimeOffset nowUtc)
        {
            if (ActiveRetainerId.HasValue)
            {
                _backend.OpenRetainer(ActiveRetainerId.Value);
            }
            else
            {
                _backend.CloseRetainer();
            }

            var live = _backend.GetLiveContainer(containerId);
            if (live is not null && SimulateFullLivePlayerBag && live.Type == ContainerType.PlayerInventory)
            {
                var filler = Enumerable.Range(0, live.Capacity)
                    .Select(idx => new ItemStack
                    {
                        ContainerId = live.ContainerId,
                        SubContainerKey = "Inventory1",
                        SlotIndex = idx,
                        ItemId = 99999,
                        Quantity = 1,
                        CapturedAtUtc = nowUtc,
                        IdentityKey = "stack:99999:0",
                    })
                    .ToList();

                return new ContainerSnapshot
                {
                    ContainerId = live.ContainerId,
                    DisplayName = live.DisplayName,
                    Type = live.Type,
                    Capacity = live.Capacity,
                    IsAvailable = live.IsAvailable,
                    Access = live.Access,
                    Capabilities = live.Capabilities,
                    RetainerId = live.RetainerId,
                    CapturedAtUtc = live.CapturedAtUtc,
                    IsLiveCapture = true,
                    Items = filler,
                };
            }

            return live;
        }

        public MovementCommand? ResolveLiveSlotMove(
            ExecutionJournalEntry entry,
            ContainerSnapshot liveSource,
            ContainerSnapshot liveDest,
            int maxStackSize)
        {
            var src = entry.SourceSlotIndex >= 0
                ? liveSource.Items.FirstOrDefault(i => i.SubContainerKey == entry.SourceSubContainerKey && i.SlotIndex == entry.SourceSlotIndex)
                : liveSource.Items.FirstOrDefault(i => i.ItemId == entry.ItemId && i.Quantity == entry.Quantity);

            if (src is null)
            {
                return null;
            }

            return new MovementCommand
            {
                SourceContainerId = liveSource.ContainerId,
                SourceSubContainerKey = src.SubContainerKey,
                SourceSlotIndex = src.SlotIndex,
                DestinationContainerId = liveDest.ContainerId,
                DestinationSubContainerKey = liveDest.Type switch
                {
                    ContainerType.PlayerInventory => "Inventory1",
                    ContainerType.Saddlebag => "SaddleBag1",
                    _ => "RetainerPage1",
                },
                DestinationSlotIndex = liveDest.Items.Count,
                ExpectedItemId = entry.ItemId,
                ExpectedIdentityKey = entry.IdentityKey,
                ExpectedQuantity = entry.Quantity,
                IsMerge = false,
            };
        }

        public bool TryIssueMove(MovementCommand command, out string? errorMessage)
        {
            if (FailFirstMoveAttempts > 0)
            {
                FailFirstMoveAttempts--;
                errorMessage = "Simulated transient move failure.";
                return false;
            }

            IssuedMoves.Add(command);
            _pendingCommit = command;
            errorMessage = null;
            return true;
        }

        public bool TrySortContainer(string containerId, out string? errorMessage)
        {
            SortedContainers.Add(containerId);
            errorMessage = null;
            return true;
        }

        public void CommitPendingMove()
        {
            if (_pendingCommit is null)
            {
                return;
            }

            if (ActiveRetainerId.HasValue)
            {
                _backend.OpenRetainer(ActiveRetainerId.Value);
            }

            var op = new MoveOperation
            {
                OperationId = "fake",
                Kind = MoveOperationKind.DirectMove,
                ItemId = _pendingCommit.ExpectedItemId,
                IdentityKey = _pendingCommit.ExpectedIdentityKey,
                Quantity = _pendingCommit.ExpectedQuantity,
                SourceContainerId = _pendingCommit.SourceContainerId,
                SourceSubContainerKey = _pendingCommit.SourceSubContainerKey,
                SourceSlotIndex = _pendingCommit.SourceSlotIndex,
                DestinationContainerId = _pendingCommit.DestinationContainerId,
            };

            var res = _backend.ExecuteMove(op, 999, DateTimeOffset.UtcNow);
            if (!res.Success)
            {
                throw new InvalidOperationException(res.ErrorMessage);
            }

            _pendingCommit = null;
        }
    }
}
