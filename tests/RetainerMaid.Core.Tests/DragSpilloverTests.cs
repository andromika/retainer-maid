using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class DragSpilloverTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public DragSpilloverTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-spillover-{Guid.NewGuid():N}.db");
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
    public void TryMoveStacks_SpillsInOrder_Inventory_Saddlebag_PremiumSaddlebag_Retainers()
    {
        var now = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        // Source retainer holds 6 distinct items; drop all 6 onto PlayerInventory (capacity 1),
        // with Saddlebag (cap 1), PremiumSaddlebag (cap 2), Retainer 1 (cap 1), Retainer 2 (cap 10).
        var sourceItems = Enumerable.Range(0, 6)
            .Select(i => MakeStack("retainer:2", "RetainerPage1", i, (uint)(100 + i), 1))
            .ToList();

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1001,
            CharacterName = "Spill Tester",
            HomeWorld = "Balmung",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("retainer:2", "Retainer Two", ContainerType.Retainer, 10, sourceItems, now, retainerOrder: 1, retainerId: 2),
                MakeContainer("retainer:1", "Retainer One", ContainerType.Retainer, 1, [], now, retainerOrder: 0, retainerId: 1),
                MakeContainer("player:premium_saddlebag", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 2, [], now),
                MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 1, [], now),
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 1, [], now),
            ],
        };

        var metaMap = sourceItems.ToDictionary(
            s => s.ItemId,
            s => new ItemMetadata { ItemId = s.ItemId, Name = $"Item {s.ItemId}", UiCategoryName = "Miscellany", StackSize = 1 });

        var service = CreateLoadedService(state, metaMap, now);
        var keys = sourceItems.Select(s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex)).ToList();

        var result = service.TryMoveStacks(keys, "player:inventory", null, now.AddSeconds(1));

        Assert.True(result.Accepted, result.Message);
        Assert.NotNull(result.UpdatedPlan);

        var targetsByKey = result.UpdatedPlan!.Layout.Placements.ToDictionary(
            p => OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex),
            p => p.TargetContainerId,
            StringComparer.Ordinal);

        Assert.Equal("player:inventory", targetsByKey[keys[0]]);
        Assert.Equal("player:saddlebag", targetsByKey[keys[1]]);
        Assert.Equal("player:premium_saddlebag", targetsByKey[keys[2]]);
        Assert.Equal("player:premium_saddlebag", targetsByKey[keys[3]]);
        Assert.Equal("retainer:1", targetsByKey[keys[4]]);
        Assert.Equal("retainer:2", targetsByKey[keys[5]]);
    }

    [Fact]
    public void TryMoveStacks_DroppingOntoRetainer_SpillsToNextRetainerBeforeWrapping()
    {
        var now = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        var sourceItems = Enumerable.Range(0, 4)
            .Select(i => MakeStack("player:inventory", "Inventory1", i, (uint)(200 + i), 1))
            .ToList();

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1002,
            CharacterName = "Retainer Spill",
            HomeWorld = "Balmung",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 10, sourceItems, now),
                MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 5, [], now),
                MakeContainer("retainer:1", "Retainer One", ContainerType.Retainer, 1, [], now, retainerOrder: 0, retainerId: 1),
                MakeContainer("retainer:2", "Retainer Two", ContainerType.Retainer, 2, [], now, retainerOrder: 1, retainerId: 2),
            ],
        };

        var metaMap = sourceItems.ToDictionary(
            s => s.ItemId,
            s => new ItemMetadata { ItemId = s.ItemId, Name = $"Item {s.ItemId}", UiCategoryName = "Miscellany", StackSize = 1 });

        var service = CreateLoadedService(state, metaMap, now);
        var keys = sourceItems.Select(s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex)).ToList();

        var result = service.TryMoveStacks(keys, "retainer:1", null, now.AddSeconds(1));

        Assert.True(result.Accepted, result.Message);
        var targetsByKey = result.UpdatedPlan!.Layout.Placements.ToDictionary(
            p => OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex),
            p => p.TargetContainerId,
            StringComparer.Ordinal);

        Assert.Equal("retainer:1", targetsByKey[keys[0]]);
        Assert.Equal("retainer:2", targetsByKey[keys[1]]);
        Assert.Equal("retainer:2", targetsByKey[keys[2]]);
        // After the last retainer fills up, wraps to Inventory > Saddlebag
        Assert.Equal("player:inventory", targetsByKey[keys[3]]);
    }

    [Fact]
    public void TryMoveStacks_WhenAllContainersAreFull_RejectsWithCapacityExceeded()
    {
        var now = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        var invItem = MakeStack("player:inventory", "Inventory1", 0, 300, 1);
        var ret1Item = MakeStack("retainer:1", "RetainerPage1", 0, 301, 1);

        // Both containers are at full capacity (1/1 each) and we try to move an extra stack from a limbo/3rd source?
        // Actually, moving invItem when ret1 is 1/1 and inv is 1/1 works because invItem vacates its own slot in inv!
        // To test true overflow across all containers, use 2 items in a 1-capacity container? No, use a 2-slot source
        // that is excluded from planning? Simpler: drop 2 items onto a 1-cap container while the only other container is full.
        // Wait: the source items vacate their own slots, so total items <= total capacity unless we add an item to a full container
        // when the source container is excluded from planning. Let's exclude the source retainer from planning!
        var sourceItems = Enumerable.Range(0, 3)
            .Select(i => MakeStack("retainer:2", "RetainerPage1", i, (uint)(300 + i), 1))
            .ToList();

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1003,
            CharacterName = "Full Tester",
            HomeWorld = "Balmung",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 1, [], now),
                MakeContainer("retainer:1", "Retainer One", ContainerType.Retainer, 1, [], now, retainerOrder: 0, retainerId: 1),
                MakeContainer("retainer:2", "Excluded Source", ContainerType.Retainer, 5, sourceItems, now, retainerOrder: 1, retainerId: 2),
            ],
        };

        var metaMap = sourceItems.ToDictionary(
            s => s.ItemId,
            s => new ItemMetadata { ItemId = s.ItemId, Name = $"Item {s.ItemId}", UiCategoryName = "Miscellany", StackSize = 1 });

        var settings = new PlanningSettings();
        settings.RetainerRoles["retainer:2"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:2",
            RoleName = "Excluded",
            ExcludedFromPlanning = true,
        };

        var service = CreateLoadedService(state, metaMap, now, settings);
        var keys = sourceItems.Select(s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex)).ToList();

        var result = service.TryMoveStacks(keys, "player:inventory", null, now.AddSeconds(1));

        Assert.False(result.Accepted);
        Assert.Equal(DesiredLayoutRejectionCode.DestinationCapacityExceeded, result.RejectionCode);
    }

    [Fact]
    public void SetStacksMarked_OnlyMarksTargetStack_NotOtherStacksOfSameItemId_AndPersists()
    {
        var now = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

        var stackA = MakeStack("player:inventory", "Inventory1", 0, 500, 1);
        var stackB = MakeStack("player:inventory", "Inventory1", 1, 500, 1);
        var state = new CharacterInventoryState
        {
            CharacterContentId = 1004,
            CharacterName = "Mark Tester",
            HomeWorld = "Balmung",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 10, [stackA, stackB], now),
                MakeContainer("retainer:1", "Retainer One", ContainerType.Retainer, 10, [], now, retainerOrder: 0, retainerId: 1),
            ],
        };

        var metaMap = new Dictionary<uint, ItemMetadata>
        {
            [500] = new() { ItemId = 500, Name = "Vanguard Ring", UiCategoryName = "Ring", StackSize = 1 },
        };

        var keyA = OwnershipAssessment.MakeSlotKey(stackA.ContainerId, stackA.SubContainerKey, stackA.SlotIndex);
        var keyB = OwnershipAssessment.MakeSlotKey(stackB.ContainerId, stackB.SubContainerKey, stackB.SlotIndex);

        _repository.SaveContainerSnapshot(state.CharacterContentId, state.CharacterName, state.HomeWorld, state.Containers[0].Snapshot);

        var service = CreateLoadedService(state, metaMap, now);
        var markRes = service.SetStacksMarked([keyA], ItemMarkKind.GcTurnIn, true, now.AddSeconds(1));
        Assert.True(markRes.Accepted);

        Assert.True(service.Overrides.TryGetValue(keyA, out var ovA));
        Assert.True(ovA!.MarkedForGcTurnIn);
        Assert.False(service.Overrides.ContainsKey(keyB));

        // Reload from SQLite and verify per-stack mark persisted only on stackA
        var persisted = _repository.LoadStackLayoutOverrides(state.CharacterContentId);
        Assert.True(persisted.TryGetValue(keyA, out var reloadedA));
        Assert.True(reloadedA!.MarkedForGcTurnIn);
        Assert.False(persisted.ContainsKey(keyB));
    }

    private DesiredLayoutService CreateLoadedService(
        CharacterInventoryState state,
        Dictionary<uint, ItemMetadata> metaMap,
        DateTimeOffset now,
        PlanningSettings? settings = null)
    {
        var service = new DesiredLayoutService(repository: _repository);
        var metadata = new FakeMetadataService(metaMap);
        service.SynchronizeState(
            state,
            metadata,
            new Dictionary<string, DispositionDecision>(StringComparer.Ordinal),
            new Dictionary<uint, UserItemOverride>(),
            settings ?? new PlanningSettings(),
            now);
        return service;
    }

    private static ContainerStateEntry MakeContainer(
        string containerId,
        string displayName,
        ContainerType type,
        int capacity,
        IReadOnlyList<ItemStack> items,
        DateTimeOffset now,
        int? retainerOrder = null,
        ulong? retainerId = null) => new()
    {
        Freshness = SnapshotFreshness.Fresh,
        Snapshot = new ContainerSnapshot
        {
            ContainerId = containerId,
            DisplayName = displayName,
            Type = type,
            Capacity = capacity,
            IsAvailable = true,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadCached,
            RetainerOrder = retainerOrder,
            RetainerId = retainerId,
            CapturedAtUtc = now,
            IsLiveCapture = true,
            Items = items,
        },
    };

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

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
