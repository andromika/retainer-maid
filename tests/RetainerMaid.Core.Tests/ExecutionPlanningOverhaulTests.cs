using RetainerMaid.Core.Classification;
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

}
