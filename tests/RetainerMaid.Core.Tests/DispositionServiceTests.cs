using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class DispositionServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;
    private readonly DispositionService _dispositionService = new(new ClassificationService());

    public DispositionServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-disp-{Guid.NewGuid():N}.db");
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
    public void ProtectedAndUnknownItems_NeverResolveToNpcSale()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            // Protected via Indisposable even with low vendor/market value
            [1] = new() { ItemId = 1, Name = "Quest Relic", StackSize = 1, VendorSellPrice = 10, IsIndisposable = true, IsUntradable = true },
            // Protected via melded materia
            [2] = new() { ItemId = 2, Name = "Melded Ring", StackSize = 1, EquipLevel = 100, VendorSellPrice = 50, IsUntradable = false },
            // Unknown missing price, even if user tries forcing NPC sale
            [3] = new() { ItemId = 3, Name = "Unpriced Item", StackSize = 999, VendorSellPrice = 5, IsUntradable = false },
        });

        var prices = new Dictionary<uint, MarketPriceEvaluation>
        {
            [2] = FreshPrice(2, 100, 0.5, now),
            [3] = new MarketPriceEvaluation { ItemId = 3, Reliability = MarketDataReliability.Missing, Scope = MarketScope.None },
        };

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [2] = new() { ItemId = 2, IsOffLimits = false, ForcedDisposition = ItemDisposition.PrepareForNpcSale, UpdatedAtUtc = now },
            [3] = new() { ItemId = 3, IsOffLimits = false, ForcedDisposition = ItemDisposition.PrepareForNpcSale, UpdatedAtUtc = now },
        };

        var state = MakeState(now, [
            MakeStack(0, 1),
            new ItemStack
            {
                ContainerId = "player:inventory",
                SubContainerKey = "Inventory1",
                SlotIndex = 1,
                ItemId = 2,
                Quantity = 1,
                MateriaIds = [41771],
                MateriaGrades = [11],
                CapturedAtUtc = now,
                IdentityKey = "inst:2:0:m",
            },
            MakeStack(2, 3),
        ]);

        var decisions = _dispositionService.EvaluateInventory(state, metadata, prices, null, overrides, new RuleSettings());

        Assert.Equal(ItemDisposition.OffLimits, decisions["player:inventory|Inventory1|0"].Action);
        Assert.Equal(ItemDisposition.OffLimits, decisions["player:inventory|Inventory1|1"].Action);
        Assert.NotEqual(ItemDisposition.PrepareForNpcSale, decisions["player:inventory|Inventory1|2"].Action);
        Assert.Equal(ItemDisposition.ReviewManually, decisions["player:inventory|Inventory1|2"].Action);
    }

    [Fact]
    public void MarketableAndNpcTrash_ResolveWithExplainableTracesAndSafetyRestrictions()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Hot Materia", StackSize = 999, VendorSellPrice = 10, IsUntradable = false },
            [11] = new() { ItemId = 11, Name = "Common Junk", StackSize = 999, VendorSellPrice = 25, Rarity = 1, IsUntradable = false },
        });

        var prices = new Dictionary<uint, MarketPriceEvaluation>
        {
            [10] = FreshPrice(10, 5000, 25.0, now),
            [11] = FreshPrice(11, 20, 0.2, now),
        };

        var state = MakeState(now, [MakeStack(0, 10), MakeStack(1, 11)]);
        var decisions = _dispositionService.EvaluateInventory(
            state,
            metadata,
            prices,
            null,
            new Dictionary<uint, UserItemOverride>(),
            new RuleSettings());

        var marketDecision = decisions["player:inventory|Inventory1|0"];
        Assert.Equal(ItemDisposition.PrepareForMarketBoard, marketDecision.Action);
        Assert.Contains("p5.marketable_now", marketDecision.SupportingRules);
        Assert.False(string.IsNullOrWhiteSpace(marketDecision.Reason));

        var npcDecision = decisions["player:inventory|Inventory1|1"];
        Assert.Equal(ItemDisposition.PrepareForNpcSale, npcDecision.Action);
        Assert.Contains("p7.npc_trash", npcDecision.SupportingRules);
        Assert.Contains(npcDecision.SafetyRestrictions, s => s.Contains("double confirmation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SqliteOverrides_PersistAndMarkItemOffLimitsAcrossEvaluations()
    {
        const ulong charId = 4242;
        var now = DateTimeOffset.UtcNow;

        _repository.UpsertOverride(charId, new UserItemOverride
        {
            ItemId = 11,
            IsOffLimits = true,
            Note = "Sentimental",
            UpdatedAtUtc = now,
        });

        var loadedOverrides = _repository.LoadOverrides(charId);
        Assert.True(loadedOverrides[11].IsOffLimits);
        Assert.Equal("Sentimental", loadedOverrides[11].Note);

        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [11] = new() { ItemId = 11, Name = "Common Junk", StackSize = 999, VendorSellPrice = 25, Rarity = 1, IsUntradable = false },
        });
        var prices = new Dictionary<uint, MarketPriceEvaluation> { [11] = FreshPrice(11, 20, 0.2, now) };
        var state = MakeState(now, [MakeStack(0, 11)], charId);

        var offLimitsDecision = _dispositionService.EvaluateInventory(state, metadata, prices, null, loadedOverrides, new RuleSettings());
        Assert.Equal(ItemDisposition.OffLimits, offLimitsDecision["player:inventory|Inventory1|0"].Action);

        _repository.DeleteOverride(charId, 11);
        Assert.Empty(_repository.LoadOverrides(charId));
    }

    [Fact]
    public void SqliteOverrides_PersistItemMarks_AndBundleRoundTripsThem()
    {
        const ulong charId = 4243;
        var now = DateTimeOffset.UtcNow;

        _repository.UpsertOverride(charId, new UserItemOverride
        {
            ItemId = 21,
            MarkedForGcTurnIn = true,
            MarkedForNpcSale = true,
            UpdatedAtUtc = now,
        });

        var loaded = _repository.LoadOverrides(charId);
        Assert.True(loaded[21].MarkedForGcTurnIn);
        Assert.True(loaded[21].MarkedForNpcSale);
        Assert.False(loaded[21].MarkedForDesynth);
        Assert.True(loaded[21].HasAnyValue);

        var updated = loaded[21].WithMark(ItemMarkKind.NpcSale, false, now.AddMinutes(1));
        _repository.UpsertOverride(charId, updated);
        loaded = _repository.LoadOverrides(charId);
        Assert.True(loaded[21].MarkedForGcTurnIn);
        Assert.False(loaded[21].MarkedForNpcSale);

        var bundleService = new RetainerTemplateService();
        var json = bundleService.ExportBundleJson(
            new RuleSettings(),
            new PlanningSettings(),
            loaded);
        var imported = bundleService.ImportBundleJson(json);
        var importedOverride = Assert.Single(imported.Overrides);
        Assert.True(importedOverride.MarkedForGcTurnIn);
        Assert.False(importedOverride.MarkedForNpcSale);

        var cleared = updated.WithMark(ItemMarkKind.GcTurnIn, false, now.AddMinutes(2));
        Assert.False(cleared.HasAnyValue);

        _repository.DeleteOverride(charId, 21);
        Assert.Empty(_repository.LoadOverrides(charId));
    }

    private static MarketPriceEvaluation FreshPrice(uint itemId, int minNq, double velocity, DateTimeOffset now) => new()
    {
        ItemId = itemId,
        Reliability = MarketDataReliability.Fresh,
        Scope = MarketScope.HomeWorld,
        ScopeName = "Gilgamesh",
        Record = new MarketPriceRecord
        {
            ItemId = itemId,
            Scope = MarketScope.HomeWorld,
            ScopeName = "Gilgamesh",
            MinPriceNq = minNq,
            RegularSaleVelocity = velocity,
            FetchedAtUtc = now,
        },
    };

    private static CharacterInventoryState MakeState(DateTimeOffset now, List<ItemStack> items, ulong charId = 1) => new()
    {
        CharacterContentId = charId,
        CharacterName = "WoL",
        HomeWorld = "Gilgamesh",
        DataCenter = "Aether",
        EvaluatedAtUtc = now,
        Containers =
        [
            new ContainerStateEntry
            {
                Freshness = SnapshotFreshness.Fresh,
                Snapshot = new ContainerSnapshot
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
                    Items = items,
                },
            },
        ],
    };

    private static ItemStack MakeStack(int slot, uint itemId) => new()
    {
        ContainerId = "player:inventory",
        SubContainerKey = "Inventory1",
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = 1,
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
