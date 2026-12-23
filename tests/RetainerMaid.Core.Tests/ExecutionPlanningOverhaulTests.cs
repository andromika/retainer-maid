using RetainerMaid.Core.Classification;
using RetainerMaid.Automation;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ExecutionPlanningOverhaulTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public ExecutionPlanningOverhaulTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-overhaul-{Guid.NewGuid():N}.db");
        _repository = new SqliteSnapshotRepository(_dbPath);
        _repository.Initialize();
    }

    public void Dispose()
    {
        _repository.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _dbPath + suffix;
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PlannerProducesStepsAndExactSpaceBudget_WithThePlan()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Iron Ore", StackSize = 999 },
            [20] = new() { ItemId = 20, Name = "Oak Lumber", StackSize = 999 },
        });
        var playerStack = MakeStack("player:inventory", "Inventory1", 0, 10, 5);
        var ret1Stack = MakeStack("retainer:1", "RetainerPage1", 0, 20, 3);
        var state = new CharacterInventoryState
        {
            CharacterContentId = 9001,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, now, [playerStack]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [ret1Stack], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, now, [], retainerId: 2),
            ],
        };

        var service = new DesiredLayoutService();
        service.SynchronizeState(
            state,
            metadata,
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<uint, UserItemOverride>(),
            new PlanningSettings { PlayerInventoryFreeSlotReserve = 5, DefaultMaxUtilization = 1.0 },
            now);
        Assert.NotNull(service.CurrentPlan);

        var result = service.ApplyPlannerAssignments(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [OwnershipAssessment.MakeSlotKey("player:inventory", "Inventory1", 0)] = "retainer:1",
                [OwnershipAssessment.MakeSlotKey("retainer:1", "RetainerPage1", 0)] = "retainer:2",
            },
            now);

        Assert.True(result.Accepted, result.Message);
        var plan = result.UpdatedPlan!;
        Assert.True(plan.IsComplete);
        // Planner never produces execution out-of-the-box.
        Assert.Empty(plan.MoveGraph.Operations);
        Assert.NotNull(plan.SpaceBudget);
        Assert.True(plan.SpaceBudget!.IsFeasible, string.Join("; ", plan.SpaceBudget.Issues));

        var calculated = new ExecutionPlanManager().CalculateFromScratch(
            state, plan, new Dictionary<string, DispositionDecision>(), metadata, now);
        Assert.NotNull(calculated);
        var exec = calculated!.Plan;
        Assert.True(exec.MoveGraph.IsFeasible, exec.MoveGraph.InfeasibilityReason);
        Assert.NotEmpty(exec.MoveGraph.Operations);
        Assert.NotEmpty(calculated.MacroSteps);
        Assert.Equal(
            exec.MoveGraph.Operations.Select(o => o.OperationId).OrderBy(id => id),
            calculated.MacroSteps.SelectMany(s => s.Operations).Select(o => o.OperationId).OrderBy(id => id));
        Assert.Equal(1, exec.SpaceBudget!.Containers.Single(c => c.ContainerId == "retainer:1").PlannedOccupiedSlots);
        Assert.Equal(1, exec.SpaceBudget.Containers.Single(c => c.ContainerId == "retainer:2").PlannedOccupiedSlots);
        Assert.Equal(1, exec.SpaceBudget.Containers.Single(c => c.ContainerId == "player:inventory").PlannedOccupiedSlots);
    }

    [Fact]
    public void PlannerWithoutStagingSpace_RepairsPlanInsteadOfExposingDeadlock()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Iron Ore", StackSize = 999 },
            [30] = new() { ItemId = 30, Name = "Filler", StackSize = 999 },
        });
        var playerStack = MakeStack("player:inventory", "Inventory1", 0, 30, 1);
        var ret1Stack = MakeStack("retainer:1", "RetainerPage1", 0, 10, 5);
        var state = new CharacterInventoryState
        {
            CharacterContentId = 9002,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 1, now, [playerStack]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [ret1Stack], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, now, [], retainerId: 2),
            ],
        };

        var service = new DesiredLayoutService();
        service.SynchronizeState(
            state,
            metadata,
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<uint, UserItemOverride>(),
            new PlanningSettings { PlayerInventoryFreeSlotReserve = 0, DefaultMaxUtilization = 1.0 },
            now);

        var result = service.ApplyPlannerAssignments(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [OwnershipAssessment.MakeSlotKey("player:inventory", "Inventory1", 0)] = "player:inventory",
                [OwnershipAssessment.MakeSlotKey("retainer:1", "RetainerPage1", 0)] = "retainer:2",
            },
            now);

        Assert.True(result.Accepted, result.Message);
        var plan = result.UpdatedPlan!;
        Assert.True(plan.IsComplete);
        Assert.NotNull(plan.SpaceBudget);
        Assert.Equal(0, plan.SpaceBudget!.StagingSlots);

        // New deadlock-free ExecutionPlanner resolves full PlayerInventory via 80% buffer diversion instead of deadlocking.
        var calculated = new ExecutionPlanManager().CalculateFromScratch(
            state, plan, new Dictionary<string, DispositionDecision>(), metadata, now);
        Assert.NotNull(calculated);
        Assert.True(calculated!.Plan.MoveGraph.IsFeasible);
        Assert.Empty(calculated.Plan.Validation.Errors);
    }

    [Fact]
    public void Automation_ResolvesFullDestination_ByRelocatingStackToFreeSpace()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Incoming Ore", StackSize = 999 },
            [30] = new() { ItemId = 30, Name = "Sitting Item", StackSize = 999 },
        });
        var incoming = MakeStack("player:inventory", "Inventory1", 0, 10, 1);
        var sitting = MakeStack("retainer:1", "RetainerPage1", 0, 30, 1);
        var state = new CharacterInventoryState
        {
            CharacterContentId = 9003,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, now, [incoming]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 1, now, [sitting], retainerId: 1),
            ],
        };

        // Live plan asks to deposit into a full destination (e.g. space changed after planning).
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
                    SourceContainerId = "player:inventory",
                    SourceSubContainerKey = "Inventory1",
                    SourceSlotIndex = 0,
                    DestinationContainerId = "retainer:1",
                    RequiredRetainerId = 1,
                    WaveIndex = 0,
                },
            ],
        };
        var plan = new ReorganizationPlan
        {
            Layout = new ProposedLayout { CharacterContentId = 9003, GeneratedAtUtc = now, Placements = [] },
            MoveGraph = graph,
            Validation = new PlanValidationResult(),
        };

        var driver = new FakeLiveDriver(state) { ActiveRetainerId = 1 };
        var machine = new AutomatedExecutionStateMachine(
            driver,
            _repository,
            metadata,
            new AutomatedExecutionSettings { EnableAutomatedMode = true, OperationCooldown = TimeSpan.FromMilliseconds(25) });

        Assert.True(machine.Start(state, plan, new Dictionary<string, DispositionDecision>(), now));

        var t = now;
        for (var i = 0; i < 80 && machine.IsActive; i++)
        {
            machine.Tick(t);
            if (machine.State == AutomatedExecutionState.WaitingForAck)
            {
                driver.CommitPendingMove();
                t = t.AddMilliseconds(10);
                machine.Tick(t);
            }
            t = t.AddMilliseconds(50);
        }

        Assert.Equal(AutomatedExecutionState.Completed, machine.State);
        Assert.Equal(2, driver.IssuedMoves.Count);
        // First move frees the full retainer by relocating the sitting stack to the player inventory.
        Assert.Equal(30u, driver.IssuedMoves[0].ExpectedItemId);
        Assert.Equal("retainer:1", driver.IssuedMoves[0].SourceContainerId);
        Assert.Equal("player:inventory", driver.IssuedMoves[0].DestinationContainerId);
        // Then the blocked deposit succeeds.
        Assert.Equal(10u, driver.IssuedMoves[1].ExpectedItemId);
        Assert.Equal("retainer:1", driver.IssuedMoves[1].DestinationContainerId);

        var finalRet1 = driver.LiveSnapshot("retainer:1")!;
        Assert.Contains(finalRet1.Items, i => i.ItemId == 10);
        var finalPlayer = driver.LiveSnapshot("player:inventory")!;
        Assert.Contains(finalPlayer.Items, i => i.ItemId == 30);
    }

    private static ItemStack MakeStack(string containerId, string subKey, int slot, uint itemId, int qty) => new()
    {
        ContainerId = containerId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        IdentityKey = $"stack:{itemId}:0",
    };

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        int capacity,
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
                IsAvailable = true,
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

    private sealed class FakeLiveDriver : ILiveMovementDriver
    {
        private readonly SimulatedInventoryBackend _backend;
        private MovementCommand? _pending;

        public ulong? ActiveRetainerId { get; set; }
        public List<MovementCommand> IssuedMoves { get; } = [];

        public FakeLiveDriver(CharacterInventoryState initialState)
        {
            _backend = new SimulatedInventoryBackend(initialState);
            _backend.OpenRetainer(1);
        }

        public ExecutionPreconditionResult CheckPreconditions() => new();

        public ulong? GetActiveRetainerId() => ActiveRetainerId;

        public RetainerNavigationResult EnsureRetainerOpen(ulong retainerId, DateTimeOffset nowUtc)
        {
            if (ActiveRetainerId == retainerId)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Ready");
            }

            ActiveRetainerId = retainerId;
            _backend.OpenRetainer(retainerId);
            return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Opened");
        }

        public RetainerNavigationResult EnsureContainerWindowOpen(string containerId, DateTimeOffset nowUtc)
            => new(RetainerNavigationStatus.Ready, "Ready");

        public ContainerSnapshot? ReadLiveContainer(string containerId, DateTimeOffset nowUtc)
        {
            if (ActiveRetainerId.HasValue) _backend.OpenRetainer(ActiveRetainerId.Value);
            else _backend.CloseRetainer();
            return _backend.GetLiveContainer(containerId);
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
            if (src is null) return null;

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
            _pending = command;
            errorMessage = null;
            return true;
        }

        public bool TrySortContainer(string containerId, out string? errorMessage)
        {
            errorMessage = null;
            return true;
        }

        public void CommitPendingMove()
        {
            if (_pending is null) return;
            if (ActiveRetainerId.HasValue) _backend.OpenRetainer(ActiveRetainerId.Value);
            var op = new MoveOperation
            {
                OperationId = "fake",
                Kind = MoveOperationKind.DirectMove,
                ItemId = _pending.ExpectedItemId,
                IdentityKey = _pending.ExpectedIdentityKey,
                Quantity = _pending.ExpectedQuantity,
                SourceContainerId = _pending.SourceContainerId,
                SourceSubContainerKey = _pending.SourceSubContainerKey,
                SourceSlotIndex = _pending.SourceSlotIndex,
                DestinationContainerId = _pending.DestinationContainerId,
            };
            var res = _backend.ExecuteMove(op, 999, DateTimeOffset.UtcNow);
            if (!res.Success) throw new InvalidOperationException(res.ErrorMessage);
            _pending = null;
        }

        public ContainerSnapshot? LiveSnapshot(string containerId)
        {
            if (ActiveRetainerId.HasValue) _backend.OpenRetainer(ActiveRetainerId.Value);
            return _backend.GetLiveContainer(containerId);
        }
    }
}
