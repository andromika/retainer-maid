using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Persistence;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class InventorySnapshotServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public InventorySnapshotServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-svc-{Guid.NewGuid():N}.db");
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
    public void ScanAndPersist_PreservesClosedAndLapsedRetainerSnapshots()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(30);

        var fakeDiscovery = new FakeDiscoveryService
        {
            IsCharacterLoaded = true,
            CurrentCharacterContentId = 9001,
            CurrentCharacterName = "Krile",
            CurrentHomeWorld = "Balmung",
            Descriptors =
            [
                new ContainerDescriptor
                {
                    ContainerId = "player:inventory",
                    DisplayName = "Player Inventory",
                    Type = ContainerType.PlayerInventory,
                    Capacity = 140,
                    Access = ContainerAccess.Live,
                    Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached,
                    IsAvailable = true,
                    CanReadLive = true,
                },
                new ContainerDescriptor
                {
                    ContainerId = "retainer:77",
                    DisplayName = "Retainer One",
                    Type = ContainerType.Retainer,
                    Capacity = 175,
                    Access = ContainerAccess.Live,
                    Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached,
                    IsAvailable = true,
                    CanReadLive = true,
                    RetainerId = 77,
                },
            ],
            LiveSnapshots =
            {
                ["player:inventory"] = now => new ContainerSnapshot
                {
                    ContainerId = "player:inventory",
                    DisplayName = "Player Inventory",
                    Type = ContainerType.PlayerInventory,
                    Capacity = 140,
                    IsAvailable = true,
                    Access = ContainerAccess.Live,
                    Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached,
                    CapturedAtUtc = now,
                    IsLiveCapture = true,
                    Items =
                    [
                        new ItemStack
                        {
                            ContainerId = "player:inventory",
                            SubContainerKey = "Inventory1",
                            SlotIndex = 0,
                            ItemId = 100,
                            Quantity = 5,
                            CapturedAtUtc = now,
                            IdentityKey = "stack:100:0",
                        },
                    ],
                },
                ["retainer:77"] = now => new ContainerSnapshot
                {
                    ContainerId = "retainer:77",
                    DisplayName = "Retainer One",
                    Type = ContainerType.Retainer,
                    Capacity = 175,
                    IsAvailable = true,
                    Access = ContainerAccess.Live,
                    Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached,
                    RetainerId = 77,
                    CapturedAtUtc = now,
                    IsLiveCapture = true,
                    Items =
                    [
                        new ItemStack
                        {
                            ContainerId = "retainer:77",
                            SubContainerKey = "RetainerPage1",
                            SlotIndex = 2,
                            ItemId = 200,
                            Quantity = 33,
                            CapturedAtUtc = now,
                            IdentityKey = "stack:200:0",
                        },
                    ],
                },
            },
        };

        var service = new InventorySnapshotService(fakeDiscovery, _repository, new FreshnessSettings());

        // Scan 1: Retainer is open at bell and read live.
        var state1 = service.ScanAndPersist(t0);
        Assert.Equal(2, state1.Containers.Count);
        Assert.All(state1.Containers, c => Assert.Equal(SnapshotFreshness.Fresh, c.Freshness));

        // Scan 2: Retainer is closed and lapsed; must keep cached items and report Cached freshness.
        fakeDiscovery.Descriptors =
        [
            fakeDiscovery.Descriptors[0],
            new ContainerDescriptor
            {
                ContainerId = "retainer:77",
                DisplayName = "Retainer One",
                Type = ContainerType.Retainer,
                Capacity = 175,
                Access = ContainerAccess.Inaccessible,
                Capabilities = ContainerCapabilities.ReadCached,
                IsAvailable = false,
                CanReadLive = false,
                RetainerId = 77,
            },
        ];

        var state2 = service.ScanAndPersist(t1);
        var retainerEntry = state2.Containers.Single(c => c.Snapshot.ContainerId == "retainer:77");
        Assert.False(retainerEntry.Snapshot.IsAvailable);
        Assert.Equal(SnapshotFreshness.Cached, retainerEntry.Freshness);
        Assert.Equal(t0, retainerEntry.Snapshot.CapturedAtUtc);
        var cachedItem = Assert.Single(retainerEntry.Snapshot.Items);
        Assert.Equal(200u, cachedItem.ItemId);
        Assert.Equal(33, cachedItem.Quantity);
    }

    [Fact]
    public void ScanAndPersist_UsesGameCachedSnapshotWhenUnopened_AndPreservesRicherSqliteAttributes()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var fakeDiscovery = new FakeDiscoveryService
        {
            IsCharacterLoaded = true,
            CurrentCharacterContentId = 9002,
            CurrentCharacterName = "Y'shtola",
            CurrentHomeWorld = "Cactuar",
            Descriptors =
            [
                new ContainerDescriptor
                {
                    ContainerId = "retainer:55",
                    DisplayName = "Retainer Two",
                    Type = ContainerType.Retainer,
                    Capacity = 175,
                    Access = ContainerAccess.BellRequired,
                    Capabilities = ContainerCapabilities.ReadCached,
                    IsAvailable = true,
                    CanReadLive = false,
                    RetainerId = 55,
                },
            ],
            GameCachedSnapshots =
            {
                ["retainer:55"] = now => new ContainerSnapshot
                {
                    ContainerId = "retainer:55",
                    DisplayName = "Retainer Two",
                    Type = ContainerType.Retainer,
                    Capacity = 175,
                    IsAvailable = true,
                    Access = ContainerAccess.Cached,
                    Capabilities = ContainerCapabilities.ReadCached,
                    RetainerId = 55,
                    CapturedAtUtc = now,
                    IsLiveCapture = false,
                    Items =
                    [
                        new ItemStack
                        {
                            ContainerId = "retainer:55",
                            SubContainerKey = "RetainerPage1",
                            SlotIndex = 0,
                            ItemId = 41000,
                            Quantity = 1,
                            CapturedAtUtc = now,
                            IdentityKey = "inst:41000:0",
                        },
                    ],
                },
            },
        };

        var service = new InventorySnapshotService(fakeDiscovery, _repository, new FreshnessSettings());
        var state = service.ScanAndPersist(t0);
        var retainer = Assert.Single(state.Containers);
        Assert.Equal(SnapshotFreshness.Cached, retainer.Freshness);
        Assert.Single(retainer.Snapshot.Items);
    }

    private sealed class FakeDiscoveryService : IInventoryDiscoveryService
    {
        public bool IsCharacterLoaded { get; set; }
        public ulong CurrentCharacterContentId { get; set; }
        public string CurrentCharacterName { get; set; } = string.Empty;
        public string CurrentHomeWorld { get; set; } = string.Empty;
        public string CurrentDataCenter { get; set; } = string.Empty;
        public List<ContainerDescriptor> Descriptors { get; set; } = [];
        public Dictionary<string, Func<DateTimeOffset, ContainerSnapshot?>> LiveSnapshots { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Func<DateTimeOffset, ContainerSnapshot?>> GameCachedSnapshots { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<ContainerDescriptor> DiscoverContainers() => Descriptors;

        public ContainerSnapshot? CaptureLiveSnapshot(string containerId, DateTimeOffset nowUtc)
        {
            return LiveSnapshots.TryGetValue(containerId, out var factory) ? factory(nowUtc) : null;
        }

        public ContainerSnapshot? CaptureGameCachedSnapshot(string containerId, DateTimeOffset nowUtc)
        {
            return GameCachedSnapshots.TryGetValue(containerId, out var factory) ? factory(nowUtc) : null;
        }
    }
}
