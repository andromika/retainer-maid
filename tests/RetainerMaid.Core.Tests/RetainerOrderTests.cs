using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class RetainerOrderTests
{
    [Fact]
    public void ContainerOrdering_OrdersRetainersByRegistrationOrder_IgnoringNameAndRetainerId()
    {
        var containers = new[]
        {
            MakeRetainer("retainer:10", "Alpha", retainerId: 10, retainerOrder: 2),
            MakeRetainer("retainer:30", "Zeta", retainerId: 30, retainerOrder: 0),
            MakeRetainer("retainer:20", "Middle", retainerId: 20, retainerOrder: 1),
        };

        var ordered = ContainerOrdering.OrderRetainersOldestFirst(containers);

        Assert.Equal(["retainer:30", "retainer:20", "retainer:10"], ordered.Select(c => c.ContainerId));
    }

    [Fact]
    public void ContainerOrdering_FallsBackToRetainerIdAscending_WhenRetainerOrderIsNull()
    {
        var containers = new[]
        {
            MakeRetainer("retainer:300", "Alpha", retainerId: 300, retainerOrder: null),
            MakeRetainer("retainer:100", "Zeta", retainerId: 100, retainerOrder: null),
            MakeRetainer("retainer:200", "Middle", retainerId: 200, retainerOrder: null),
        };

        var ordered = ContainerOrdering.OrderRetainersOldestFirst(containers);

        Assert.Equal(["retainer:100", "retainer:200", "retainer:300"], ordered.Select(c => c.ContainerId));
    }

    [Fact]
    public void SqliteSnapshotRepository_PersistsAndLoadsRetainersInOldestToNewestOrder()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"retainer_order_test_{Guid.NewGuid():N}.db");
        try
        {
            using var repo = new SqliteSnapshotRepository(dbPath);
            repo.Initialize();

            var now = DateTimeOffset.UtcNow;
            repo.SaveContainerSnapshot(42, "Tester", "Gilgamesh", MakeRetainer("retainer:300", "Alpha", 300, retainerOrder: 2, capturedAt: now));
            repo.SaveContainerSnapshot(42, "Tester", "Gilgamesh", MakeRetainer("retainer:100", "Zeta", 100, retainerOrder: 0, capturedAt: now));
            repo.SaveContainerSnapshot(42, "Tester", "Gilgamesh", MakeRetainer("retainer:200", "Beta", 200, retainerOrder: 1, capturedAt: now));

            var loaded = repo.LoadCharacterSnapshots(42);
            Assert.Equal(["retainer:100", "retainer:200", "retainer:300"], loaded.Select(c => c.ContainerId));
            Assert.Equal([0, 1, 2], loaded.Select(c => c.RetainerOrder));
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public void HeuristicReceiverKey_AssignsRetainerNumbersByRegistrationOrder()
    {
        var now = DateTimeOffset.UtcNow;
        var oldest = MakeRetainer("retainer:999", "Zara", retainerId: 999, retainerOrder: 0, capturedAt: now);
        var second = MakeRetainer("retainer:500", "Beta", retainerId: 500, retainerOrder: 1, capturedAt: now);
        var newest = MakeRetainer("retainer:100", "Alpha", retainerId: 100, retainerOrder: 2, capturedAt: now);

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1,
            CharacterName = "Tester",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                new ContainerStateEntry { Snapshot = newest, Freshness = SnapshotFreshness.Fresh },
                new ContainerStateEntry { Snapshot = oldest, Freshness = SnapshotFreshness.Fresh },
                new ContainerStateEntry { Snapshot = second, Freshness = SnapshotFreshness.Fresh },
            ],
        };

        Assert.Equal("retainer:1", HeuristicReceiverKey.ForContainer(state, oldest));
        Assert.Equal("retainer:2", HeuristicReceiverKey.ForContainer(state, second));
        Assert.Equal("retainer:3", HeuristicReceiverKey.ForContainer(state, newest));
    }

    [Fact]
    public void AdvisoryVisitGrouping_OrdersRetainerGroupsOldestToNewest()
    {
        var now = DateTimeOffset.UtcNow;
        var oldest = MakeRetainer("retainer:10", "ZetaOldest", retainerId: 10, retainerOrder: 0, capturedAt: now);
        var newest = MakeRetainer("retainer:20", "AlphaNewest", retainerId: 20, retainerOrder: 1, capturedAt: now);

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1,
            CharacterName = "Tester",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                new ContainerStateEntry { Snapshot = newest, Freshness = SnapshotFreshness.Fresh },
                new ContainerStateEntry { Snapshot = oldest, Freshness = SnapshotFreshness.Fresh },
            ],
        };

        var recs = new[]
        {
            MakeRec("rec-new", "retainer:20", "AlphaNewest", 1),
            MakeRec("rec-old", "retainer:10", "ZetaOldest", 2),
        };

        var groups = new AdvisoryVisitGroupingService().Group(state, recs);
        Assert.Equal(["retainer:10", "retainer:20"], groups.Select(g => g.ContainerId));
    }

    private static ContainerSnapshot MakeRetainer(
        string containerId,
        string displayName,
        ulong retainerId,
        int? retainerOrder,
        DateTimeOffset? capturedAt = null) => new()
    {
        ContainerId = containerId,
        DisplayName = displayName,
        Type = ContainerType.Retainer,
        Capacity = 175,
        IsAvailable = true,
        Access = ContainerAccess.Live,
        Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached,
        RetainerId = retainerId,
        RetainerOrder = retainerOrder,
        IsPaidRetainer = retainerOrder >= 2,
        CapturedAtUtc = capturedAt,
        Items = [],
    };

    private static AdvisoryRecommendation MakeRec(string id, string containerId, string containerName, uint itemId) => new()
    {
        SlotKey = $"{containerId}|RetainerPage1|0|{id}",
        ItemId = itemId,
        ItemName = $"Item {itemId}",
        Quantity = 1,
        ContainerId = containerId,
        ContainerName = containerName,
        Category = AdvisoryCategory.NpcSale,
        SuggestedAction = "Sell to NPC",
        Reason = "Test",
        AffectedStacks =
        [
            new AdvisoryAffectedStack
            {
                SlotKey = $"{containerId}|RetainerPage1|0|{id}",
                ItemId = itemId,
                ItemName = $"Item {itemId}",
                Quantity = 1,
                SourceContainerId = containerId,
                SourceContainerName = containerName,
            },
        ],
    };
}
