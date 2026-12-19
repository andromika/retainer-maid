using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class AdvancedIntelligenceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public AdvancedIntelligenceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-m9-{Guid.NewGuid():N}.db");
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
    public void AdvisoryService_GeneratesPlayerFacingCategories_AndKeepsDeferredActionsOut()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "AF Event Hat", IsArmoireEligible = true, IsEquippable = true, IsUntradable = true, Rarity = 2, VendorSellPrice = 100 },
            [2] = new() { ItemId = 2, Name = "Glamour Coat", IsEquippable = true, IsArmoireEligible = false, Rarity = 2, ItemLevel = 500, VendorSellPrice = 500, DesynthLevel = 500 },
            [3] = new() { ItemId = 3, Name = "Allagan Gold Piece", VendorSellPrice = 2500, StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Protected Raid Weapon", IsEquippable = true, Rarity = 3, ItemLevel = 730, VendorSellPrice = 900, DesynthLevel = 700, IsUntradable = true },
            [5] = new() { ItemId = 5, Name = "Tradeable Minion", IsUntradable = false, VendorSellPrice = 60 },
        });

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1001,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, now, [
                    MakeStack("player:inventory", "Inventory1", 0, 1, 1, now),
                    MakeStack("player:inventory", "Inventory1", 1, 2, 1, now),
                    MakeStack("player:inventory", "Inventory1", 2, 3, 2, now),
                    MakeStack("player:inventory", "Inventory1", 3, 5, 1, now),
                ]),
                MakeContainer("player:equipped", "Equipped", ContainerType.Equipped, now, [
                    MakeStack("player:equipped", "EquippedItems", 0, 4, 1, now),
                ]),
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(1, ItemDisposition.AdvisoryOnly),
            ["player:inventory|Inventory1|1"] = MakeDecision(2, ItemDisposition.AdvisoryOnly),
            ["player:inventory|Inventory1|2"] = MakeDecision(3, ItemDisposition.Keep),
            ["player:inventory|Inventory1|3"] = MakeDecision(5, ItemDisposition.ReviewOwnership),
            ["player:equipped|EquippedItems|0"] = MakeDecision(4, ItemDisposition.OffLimits),
        };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state,
            metadata,
            new Dictionary<uint, MarketPriceEvaluation>(),
            dispositions,
            ownership: null);

        Assert.Contains(advisories, a => a.Category == AdvisoryCategory.Armoire && a.ItemId == 1 && a.SuggestedAction == "Store");
        Assert.Contains(advisories, a => a.Category == AdvisoryCategory.CalamitySalvager && a.ItemId == 1 && a.SuggestedAction == "Review");
        Assert.Contains(advisories, a => a.Category == AdvisoryCategory.GlamourDresser && a.ItemId == 2 && a.SuggestedAction == "Store");

        // GC Expert Delivery and Desynthesis stay deferred: no recommendations are generated.
        Assert.DoesNotContain(advisories, a => a.Category is AdvisoryCategory.GrandCompanyExpertDelivery or AdvisoryCategory.Desynthesis);

        // Unknown ownership/reacquisition blocks Doman donation and turns it into manual review instead.
        Assert.DoesNotContain(advisories, a => a.Category == AdvisoryCategory.DomanEnclave);
        Assert.Contains(advisories, a => a.Category == AdvisoryCategory.OwnershipReview && a.ItemId == 3);
        Assert.Contains(advisories, a => a.Category == AdvisoryCategory.OwnershipReview && a.ItemId == 5);

        // Equipped / OffLimits raid weapon (#4) must NOT appear in any disposal or review advisory
        Assert.DoesNotContain(advisories, a => a.ItemId == 4 && a.Category is
            AdvisoryCategory.DomanEnclave or AdvisoryCategory.OwnershipReview or AdvisoryCategory.NpcSale or AdvisoryCategory.CalamitySalvager);
    }

    [Fact]
    public void UsageTrackingService_DetectsRetrievalsAndClassifiesFrequentVsDormant_IsolatedPerCharacter()
    {
        var t0 = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        var service = new UsageTrackingService(_repository);

        // Scan 1: Item 10 (5 in Retainer 1), Item 20 (1 in Retainer 1)
        var scan1 = BuildScan(charId: 501, t0, playerItems: [], retainerItems: [(10u, 5), (20u, 1)]);
        service.RecordScanDelta(null, scan1, t0);

        // Retrieve Item 10 three times across scans (storage down, player up -> RetrievalEvent & QuantityChange/move)
        var scan2 = BuildScan(charId: 501, t0.AddDays(40), playerItems: [(10u, 1)], retainerItems: [(10u, 4), (20u, 1)]);
        service.RecordScanDelta(scan1, scan2, t0.AddDays(40));

        var scan3 = BuildScan(charId: 501, t0.AddDays(41), playerItems: [(10u, 2)], retainerItems: [(10u, 3), (20u, 1)]);
        service.RecordScanDelta(scan2, scan3, t0.AddDays(41));

        var scan4 = BuildScan(charId: 501, t0.AddDays(42), playerItems: [(10u, 3)], retainerItems: [(10u, 2), (20u, 1)]);
        var stats501 = service.RecordScanDelta(scan3, scan4, t0.AddDays(42));

        // Other character remains isolated
        var otherScan = BuildScan(charId: 502, t0.AddDays(42), playerItems: [(99u, 1)], retainerItems: []);
        service.RecordScanDelta(null, otherScan, t0.AddDays(42));

        var loaded501 = _repository.LoadUsageStats(501);
        var loaded502 = _repository.LoadUsageStats(502);

        Assert.Equal(2, loaded501.Count);
        Assert.Single(loaded502);
        Assert.True(loaded502.ContainsKey(99));

        Assert.Equal(4, loaded501[10].SeenCount);
        Assert.Equal(3, loaded501[10].RetrievalEvents);
        Assert.Equal(ItemUsageTier.Frequent, UsageTrackingService.ClassifyUsage(loaded501[10], t0.AddDays(43)));
        Assert.Equal(ItemUsageTier.Dormant, UsageTrackingService.ClassifyUsage(loaded501[20], t0.AddDays(43)));
    }

    [Fact]
    public void RetainerTemplateService_AppliesPresetsAndEnforcesSafetyOnBundleImport()
    {
        var now = DateTimeOffset.UtcNow;
        var state = new CharacterInventoryState
        {
            CharacterContentId = 777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("retainer:1", "Free Retainer", ContainerType.Retainer, now, [], isPaid: false),
                MakeContainer("retainer:2", "Paid Retainer", ContainerType.Retainer, now, [], isPaid: true),
            ],
        };

        var rules = new RuleSettings { MinMarketPriceGil = 2500, MinSaleVelocityPerDay = 12.5 };
        var planning = new PlanningSettings();
        var svc = new RetainerTemplateService();

        svc.ApplyPreset(RetainerTemplatePreset.CrafterGatherer, state, planning);
        Assert.Equal(2, planning.RetainerRoles.Count);
        Assert.Equal(StorageTier.Tier1_FreeRetainer, planning.RetainerRoles["retainer:1"].Tier);
        Assert.Equal(StorageTier.Tier2_PaidRetainer, planning.RetainerRoles["retainer:2"].Tier);
        Assert.Contains("Metal", planning.RetainerRoles["retainer:1"].PreferredUiCategories);

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [50] = new() { ItemId = 50, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
        };

        var json = svc.ExportBundleJson(rules, planning, overrides);

        // Inject forbidden attempt to disable P0 & P10 rules into exported JSON
        var tampered = json.Replace(
            "\"RuleEnabledOverrides\": {}",
            "\"RuleEnabledOverrides\": { \"p0.protected\": false, \"p10.unknown\": false }");

        var imported = svc.ImportBundleJson(tampered);
        Assert.Equal(2500, imported.Rules.MinMarketPriceGil);
        Assert.Equal(12.5, imported.Rules.MinSaleVelocityPerDay);
        Assert.False(imported.Rules.RuleEnabledOverrides.ContainsKey(RuleSettings.ProtectedRuleId));
        Assert.False(imported.Rules.RuleEnabledOverrides.ContainsKey(RuleSettings.UnknownRuleId));
        Assert.Equal(2, imported.Planning.RetainerRoles.Count);
        Assert.Single(imported.Overrides);
        Assert.Equal("retainer:2", imported.Overrides[0].PinnedContainerId);
    }

    private static CharacterInventoryState BuildScan(
        ulong charId,
        DateTimeOffset now,
        List<(uint ItemId, int Qty)> playerItems,
        List<(uint ItemId, int Qty)> retainerItems)
    {
        var pStacks = playerItems.Select((x, idx) => MakeStack("player:inventory", "Inventory1", idx, x.ItemId, x.Qty, now)).ToList();
        var rStacks = retainerItems.Select((x, idx) => MakeStack("retainer:1", "RetainerPage1", idx, x.ItemId, x.Qty, now)).ToList();
        return new CharacterInventoryState
        {
            CharacterContentId = charId,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, now, pStacks),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, now, rStacks),
            ],
        };
    }

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        DateTimeOffset now,
        List<ItemStack> items,
        bool? isPaid = null) => new()
        {
            Freshness = SnapshotFreshness.Fresh,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = 35,
                IsAvailable = true,
                Access = ContainerAccess.Live,
                Capabilities = ContainerCapabilities.ReadLive,
                IsPaidRetainer = isPaid,
                CapturedAtUtc = now,
                IsLiveCapture = true,
                Items = items,
            },
        };

    private static ItemStack MakeStack(string containerId, string subKey, int slot, uint itemId, int qty, DateTimeOffset now) => new()
    {
        ContainerId = containerId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        CapturedAtUtc = now,
        IdentityKey = $"item:{itemId}:0",
    };

    private static DispositionDecision MakeDecision(uint itemId, ItemDisposition action) => new()
    {
        ItemId = itemId,
        IdentityKey = $"item:{itemId}:0",
        Action = action,
        Reason = "Test",
        Confidence = 1.0f,
        Classification = new ClassificationResult { ItemId = itemId, IdentityKey = $"item:{itemId}:0", Tags = new HashSet<string>(), Evaluations = [] },
    };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
