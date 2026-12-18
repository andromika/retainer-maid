using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Persistence;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class SqliteSnapshotRepositoryTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public SqliteSnapshotRepositoryTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-test-{Guid.NewGuid():N}.db");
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
    public void SaveAndLoad_RoundTripsItemAttributesAndLargeUnsignedIds()
    {
        const ulong contentId = 0x9000_0000_1234_5678UL;
        const ulong retainerId = 0xA000_0000_0000_0042UL;
        var capturedAt = new DateTimeOffset(2026, 12, 18, 6, 30, 0, TimeSpan.Zero);

        var snapshot = new ContainerSnapshot
        {
            ContainerId = $"retainer:{retainerId}",
            DisplayName = "Alphinaud",
            Type = ContainerType.Retainer,
            Capacity = 175,
            IsAvailable = true,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached,
            RetainerId = retainerId,
            IsPaidRetainer = false,
            CapturedAtUtc = capturedAt,
            IsLiveCapture = true,
            Items =
            [
                new ItemStack
                {
                    ContainerId = $"retainer:{retainerId}",
                    SubContainerKey = "RetainerPage1",
                    SlotIndex = 3,
                    ItemId = 41000,
                    Quantity = 1,
                    IsHq = true,
                    SpiritbondOrCollectability = 10000,
                    Condition = 29500,
                    MateriaIds = [41771, 41772, 0, 0, 0],
                    MateriaGrades = [11, 12, 0, 0, 0],
                    StainIds = [5, 12],
                    GlamourId = 39001,
                    CrafterContentId = contentId,
                    Flags = ItemFlags.HighQuality | ItemFlags.Relic,
                    CapturedAtUtc = capturedAt,
                    IdentityKey = "inst:41000:1:custom",
                },
            ],
        };

        _repository.SaveContainerSnapshot(contentId, "WoL", "Gilgamesh", snapshot);
        var loaded = _repository.LoadCharacterSnapshots(contentId);

        var container = Assert.Single(loaded);
        Assert.Equal($"retainer:{retainerId}", container.ContainerId);
        Assert.Equal("Alphinaud", container.DisplayName);
        Assert.Equal(retainerId, container.RetainerId);
        Assert.False(container.IsLiveCapture);
        Assert.Equal(capturedAt, container.CapturedAtUtc);

        var item = Assert.Single(container.Items);
        Assert.Equal(41000u, item.ItemId);
        Assert.True(item.IsHq);
        Assert.Equal((ushort)10000, item.SpiritbondOrCollectability);
        Assert.Equal((ushort)29500, item.Condition);
        Assert.Equal([41771, 41772, 0, 0, 0], item.MateriaIds);
        Assert.Equal([11, 12, 0, 0, 0], item.MateriaGrades);
        Assert.Equal([5, 12], item.StainIds);
        Assert.Equal(39001u, item.GlamourId);
        Assert.Equal(contentId, item.CrafterContentId);
        Assert.Equal(ItemFlags.HighQuality | ItemFlags.Relic, item.Flags);
        Assert.Equal("inst:41000:1:custom", item.IdentityKey);
    }

    [Fact]
    public void CharacterIsolation_KeepsSnapshotsSeparatedByContentId()
    {
        var now = DateTimeOffset.UtcNow;
        _repository.SaveContainerSnapshot(1001, "CharOne", "Cactuar", new ContainerSnapshot
        {
            ContainerId = "player:inventory",
            DisplayName = "Player Inventory",
            Type = ContainerType.PlayerInventory,
            Capacity = 140,
            IsAvailable = true,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive,
            CapturedAtUtc = now,
            IsLiveCapture = true,
            Items =
            [
                new ItemStack
                {
                    ContainerId = "player:inventory",
                    SubContainerKey = "Inventory1",
                    SlotIndex = 0,
                    ItemId = 5333,
                    Quantity = 99,
                    CapturedAtUtc = now,
                    IdentityKey = "stack:5333:0",
                },
            ],
        });

        Assert.Single(_repository.LoadCharacterSnapshots(1001));
        Assert.Empty(_repository.LoadCharacterSnapshots(2002));
    }

    [Fact]
    public void UpdateContainerAvailability_PreservesExistingCachedItemsAndCaptureTimestamp()
    {
        const ulong charId = 555;
        const ulong retainerId = 888;
        var capturedAt = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);

        _repository.SaveContainerSnapshot(charId, "WoL", "Siren", new ContainerSnapshot
        {
            ContainerId = $"retainer:{retainerId}",
            DisplayName = "Tataru",
            Type = ContainerType.Retainer,
            Capacity = 175,
            IsAvailable = true,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached,
            RetainerId = retainerId,
            CapturedAtUtc = capturedAt,
            IsLiveCapture = true,
            Items =
            [
                new ItemStack
                {
                    ContainerId = $"retainer:{retainerId}",
                    SubContainerKey = "RetainerPage1",
                    SlotIndex = 0,
                    ItemId = 2000,
                    Quantity = 50,
                    CapturedAtUtc = capturedAt,
                    IdentityKey = "stack:2000:0",
                },
            ],
        });

        _repository.UpdateContainerAvailability(charId, "WoL", "Siren", new ContainerDescriptor
        {
            ContainerId = $"retainer:{retainerId}",
            DisplayName = "Tataru",
            Type = ContainerType.Retainer,
            Capacity = 175,
            Access = ContainerAccess.Inaccessible,
            Capabilities = ContainerCapabilities.ReadCached,
            IsAvailable = false,
            CanReadLive = false,
            RetainerId = retainerId,
        });

        var loaded = Assert.Single(_repository.LoadCharacterSnapshots(charId));
        Assert.False(loaded.IsAvailable);
        Assert.Equal(ContainerAccess.Inaccessible, loaded.Access);
        Assert.Equal(capturedAt, loaded.CapturedAtUtc);
        var preserved = Assert.Single(loaded.Items);
        Assert.Equal(2000u, preserved.ItemId);
        Assert.Equal(50, preserved.Quantity);
    }
}
