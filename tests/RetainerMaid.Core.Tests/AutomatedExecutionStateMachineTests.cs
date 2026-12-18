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

        // 4. Cooldown expires -> auto-navigates to Retainer 2
        machine.Tick(now.AddSeconds(2));
        Assert.Equal(AutomatedExecutionState.WaitingForRetainer, machine.State);
        Assert.Equal(2UL, machine.WaitingForRetainerId);

        // 5. Driver finishes opening Retainer 2 -> issues op_0002 -> server commits -> verified & completed!
        machine.Tick(now.AddSeconds(3));
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Equal(2, driver.IssuedMoves.Count);

        driver.CommitPendingMove();
        machine.Tick(now.AddSeconds(3).AddMilliseconds(50));
        machine.Tick(now.AddSeconds(4));

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(ExecutionRunStatus.Completed, machine.ActiveRun.Status);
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
    public void AckTimeout_TransitionsToHaltedUncertain_AndNeverBlindlyRetries()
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
            });

        Assert.True(machine.Start(state, plan, dispositions, now));
        machine.Tick(now);
        Assert.Equal(AutomatedExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.IssuedMoves);

        // Do NOT commit pending move; advance past AckTimeout
        machine.Tick(now.AddSeconds(3));
        Assert.Equal(AutomatedExecutionState.HaltedUncertain, machine.State);
        Assert.Equal(ExecutionRunStatus.Interrupted, machine.ActiveRun!.Status);
        Assert.Equal(OperationJournalStatus.Failed, machine.ActiveRun.Entries[0].Status);

        // Further ticks must never retry automatically
        machine.Tick(now.AddSeconds(10));
        Assert.Single(driver.IssuedMoves);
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
    public void StageToPlayer_WhenLivePlayerInventoryIsFull_HaltsWithInsufficientSpaceWithoutIssuingMove()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildTwoStepCrossRetainerPlan(now);

        var driver = new FakeLiveMovementDriver(state)
        {
            ActiveRetainerId = 1,
            SimulateFullLivePlayerBag = true,
        };

        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true });

        Assert.True(machine.Start(state, plan, dispositions, now));
        machine.Tick(now);

        Assert.Equal(AutomatedExecutionState.HaltedError, machine.State);
        Assert.Contains("Insufficient live free space", machine.StatusMessage);
        Assert.Empty(driver.IssuedMoves);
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
        machine.Tick(now.AddSeconds(3));
        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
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
        public Dictionary<string, bool> OpenWindowOverrides { get; set; } = new(StringComparer.Ordinal);
        public List<MovementCommand> IssuedMoves { get; } = [];
        public List<ulong> OpenedRetainerSequence { get; } = [];
        public List<string> OpenedContainerWindows { get; } = [];

        public FakeLiveMovementDriver(CharacterInventoryState initialState)
        {
            _backend = new SimulatedInventoryBackend(initialState);
        }

        public ExecutionPreconditionResult CheckPreconditions() => Preconditions;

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
            IssuedMoves.Add(command);
            _pendingCommit = command;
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
