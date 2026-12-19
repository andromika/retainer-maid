using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class OwnershipServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public OwnershipServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-own-{Guid.NewGuid():N}.db");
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
    public void AnalyzeInventory_ProtectsGearsets_DetectsDuplicatesAcrossCachedRetainers_AndFlagsTradableMinions()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [101] = new() { ItemId = 101, Name = "Raid Weapon", StackSize = 1, EquipLevel = 100, IsUnique = true, IsUntradable = true },
            [102] = new() { ItemId = 102, Name = "Duplicate Coat", StackSize = 1, EquipLevel = 90, IsUnique = true, IsUntradable = false },
            [103] = new() { ItemId = 103, Name = "Unlocked Minion", StackSize = 1, IsUntradable = false, ItemActionType = 853, ItemActionData0 = 42 },
            [104] = new() { ItemId = 104, Name = "Armoire Coat", StackSize = 1, EquipLevel = 1, IsUntradable = true, IsArmoireEligible = true, CabinetRowId = 77 },
        });

        var probe = new FakeOwnershipProbe
        {
            Gearsets = new GearsetMembershipSnapshot
            {
                IsAvailable = true,
                ItemIdToGearsets = new Dictionary<uint, IReadOnlyList<string>>
                {
                    [101] = ["PCT 100"],
                },
            },
            IsCabinetLoaded = false,
            IsGlamourDresserLoaded = false,
            CollectibleUnlocks =
            {
                [103] = (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Minion unlocked."),
            },
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 12345,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, isAvailable: true, [
                        MakeStack("player:inventory", "Inventory1", 0, 101),
                        MakeStack("player:inventory", "Inventory1", 1, 102),
                        MakeStack("player:inventory", "Inventory1", 2, 103),
                        MakeStack("player:inventory", "Inventory1", 3, 104),
                    ]),
                },
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Cached,
                    Snapshot = MakeContainer("retainer:99", "Lapsed Retainer", ContainerType.Retainer, isAvailable: false, [
                        MakeStack("retainer:99", "RetainerPage1", 0, 102),
                    ]),
                },
            ],
        };

        var service = new OwnershipService(probe, _repository);
        var result = service.AnalyzeInventory(state, metadata, now);

        var gearsetItem = result.AssessmentsBySlotKey["player:inventory|Inventory1|0"];
        Assert.True(gearsetItem.Flags.HasFlag(OwnershipFlags.Protected));
        Assert.Equal(OwnershipConfidence.Verified, gearsetItem.HighestConfidence);

        var dupCoat = result.AssessmentsBySlotKey["player:inventory|Inventory1|1"];
        Assert.True(dupCoat.Flags.HasFlag(OwnershipFlags.TradableDuplicate));
        Assert.Equal(2, dupCoat.TotalOwnedQuantity);
        Assert.Contains("Lapsed Retainer", dupCoat.ContainerLocations);

        var minion = result.AssessmentsBySlotKey["player:inventory|Inventory1|2"];
        Assert.True(minion.Flags.HasFlag(OwnershipFlags.AlreadyOwned));
        Assert.True(minion.Flags.HasFlag(OwnershipFlags.TradableDuplicate));

        var armoireCoat = result.AssessmentsBySlotKey["player:inventory|Inventory1|3"];
        Assert.Contains(armoireCoat.Evidences, e => e.Source == OwnershipSource.Armoire && e.Status == OwnershipStatus.Unknown && e.Confidence == OwnershipConfidence.Unverified);
    }

    [Fact]
    public void AnalyzeInventory_CachesGlamourDresserAndReusesWhenClosed()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [500] = new() { ItemId = 500, Name = "Glam Top", StackSize = 1, EquipLevel = 90, IsEquippable = true, IsUntradable = false },
        });

        var probe = new FakeOwnershipProbe
        {
            Gearsets = new GearsetMembershipSnapshot { IsAvailable = true },
            IsGlamourDresserLoaded = true,
            GlamourDresserItems = new HashSet<uint> { 500 },
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 777,
            CharacterName = "WoL",
            HomeWorld = "Siren",
            EvaluatedAtUtc = t0,
            Containers =
            [
                new ContainerStateEntry
                {
                    Freshness = SnapshotFreshness.Fresh,
                    Snapshot = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, true, [
                        MakeStack("player:inventory", "Inventory1", 0, 500),
                    ]),
                },
            ],
        };

        var service = new OwnershipService(probe, _repository);

        // Pass 1: Dresser open -> Verified
        var res1 = service.AnalyzeInventory(state, metadata, t0);
        Assert.True(res1.GlamourDresserLive);
        var a1 = res1.AssessmentsBySlotKey["player:inventory|Inventory1|0"];
        Assert.Contains(a1.Evidences, e => e.Source == OwnershipSource.GlamourDresser && e.Confidence == OwnershipConfidence.Verified);

        // Pass 2: Dresser closed -> Cached from SQLite
        probe.IsGlamourDresserLoaded = false;
        probe.GlamourDresserItems = null;
        var res2 = service.AnalyzeInventory(state, metadata, t0.AddHours(1));
        Assert.False(res2.GlamourDresserLive);
        var a2 = res2.AssessmentsBySlotKey["player:inventory|Inventory1|0"];
        Assert.Contains(a2.Evidences, e => e.Source == OwnershipSource.GlamourDresser && e.Confidence == OwnershipConfidence.Cached && e.Status == OwnershipStatus.Owned);
    }

    private static ContainerSnapshot MakeContainer(string id, string name, ContainerType type, bool isAvailable, List<ItemStack> items)
        => new()
        {
            ContainerId = id,
            DisplayName = name,
            Type = type,
            Capacity = 140,
            IsAvailable = isAvailable,
            Access = isAvailable ? ContainerAccess.Live : ContainerAccess.Inaccessible,
            Capabilities = ContainerCapabilities.ReadCached,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Items = items,
        };

    private static ItemStack MakeStack(string containerId, string subKey, int slot, uint itemId)
        => new()
        {
            ContainerId = containerId,
            SubContainerKey = subKey,
            SlotIndex = slot,
            ItemId = itemId,
            Quantity = 1,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            IdentityKey = $"inst:{itemId}:0",
        };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }

    private sealed class FakeOwnershipProbe : IGameOwnershipProbe
    {
        public GearsetMembershipSnapshot Gearsets { get; set; } = new() { IsAvailable = false };
        public bool IsCabinetLoaded { get; set; }
        public HashSet<uint> ArmoireRows { get; } = [];
        public bool IsGlamourDresserLoaded { get; set; }
        public IReadOnlySet<uint>? GlamourDresserItems { get; set; }
        public Dictionary<uint, (OwnershipStatus, OwnershipConfidence, string)> CollectibleUnlocks { get; } = [];

        public GearsetMembershipSnapshot CaptureGearsetMembership() => Gearsets;
        public bool? IsItemInArmoire(uint cabinetRowId) => IsCabinetLoaded ? ArmoireRows.Contains(cabinetRowId) : null;
        public IReadOnlySet<uint>? CaptureGlamourDresserItemIds() => IsGlamourDresserLoaded ? GlamourDresserItems : null;

        public (OwnershipStatus Status, OwnershipConfidence Confidence, string Detail) CheckCollectibleUnlock(ItemMetadata metadata)
            => CollectibleUnlocks.TryGetValue(metadata.ItemId, out var res)
                ? res
                : (OwnershipStatus.Unknown, OwnershipConfidence.Unverified, "Unmapped");
    }
}
