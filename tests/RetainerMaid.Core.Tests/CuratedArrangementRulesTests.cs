using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class CuratedArrangementRulesTests
{
    private static ItemMetadata Meta(string name, string category = "", uint level = 0, byte rarity = 1, bool gear = false, byte equip = 0)
        => new() { ItemId = 42, Name = name, UiCategoryName = category, ItemLevel = level, Rarity = rarity, IsEquippable = gear, EquipLevel = equip };

    [Fact]
    public void SpecificRulesTakePriorityAndCanBeDisabledOrOverridden()
    {
        var settings = new CuratedArrangementSettings();
        string? Match(ItemMetadata m) => CuratedArrangementRules.Match(m, settings, 600, 620, false);
        Assert.Equal("expired-invitations", Match(Meta("Expired Ceremony Invitation")));
        Assert.Equal("invitations", Match(Meta("Ceremony Invitation")));
        Assert.Equal("expired-invitations", CuratedArrangementRules.Match(Meta("Ceremony Invitation"), settings, 600, 620, false, true));
        var localizedInvitation = new ItemMetadata { ItemId = CuratedArrangementRules.CeremonyInvitationItemId, Name = "エターナルバンドの招待状" };
        Assert.Equal("invitations", Match(localizedInvitation));
        Assert.Equal("expired-invitations", CuratedArrangementRules.Match(localizedInvitation, settings, 600, 620, false, true));
        Assert.Equal("gc-ticket", Match(Meta("Grand Company Teleport Ticket", "Miscellany")));
        Assert.Equal("gc-ticket", Match(Meta("Grand Company Aetheryte Ticket", "Miscellany")));
        Assert.Equal("gc-ticket", Match(Meta("Twin Adder Aetheryte Ticket", "Miscellany")));
        Assert.Equal("gc-ticket", Match(Meta("Immortal Flames Aetheryte Ticket", "Miscellany")));
        Assert.Equal("gc-ticket", Match(Meta("Maelstrom Aetheryte Ticket", "Miscellany")));
        Assert.Equal("gc-ticket", Match(Meta("Twin Adder Aetherite Ticket", "Other")));
        Assert.Equal("gc-ticket", Match(Meta("Maelstrom Teleport Ticket", "Other")));
        Assert.Equal("gc-ticket", Match(Meta("Grand Company Aetherite Ticket", "Miscellany")));
        Assert.NotEqual("tokens", Match(Meta("Aetheryte Ticket", "Miscellany")));
        Assert.Equal("tokens", Match(Meta("Twin Adder Token", "Miscellany")));
        Assert.Equal("rare-dyes", Match(Meta("Metallic Gold Dye", "Dye", rarity: 2)));
        Assert.Equal("dyes-glam", Match(Meta("Terebinth")));
        Assert.Equal("dyes-glam", Match(Meta("Wide Spectrum Dye", "Dye")));
        Assert.Null(Match(Meta("Common Vendor Dye", "Dye")));
        Assert.Equal("rng", Match(Meta("Venture Coffer")));
        Assert.Equal("tokens", Match(Meta("Allagan Tomestone Token", "Miscellany")));
        Assert.Equal("staple-items", Match(Meta("Phoenix Down", "Medicine")));
        Assert.Equal("staple-items", Match(Meta("Grade 8 Dark Matter", "Other")));
        Assert.Equal("staple-items", Match(Meta("Superior Spiritbond Potion", "Medicine", 620)));
        Assert.Null(Match(Meta("Grade 7 Dark Matter", "Other")));
        Assert.Equal("potsherds", Match(Meta("Gelmorran Potsherd", "Miscellany")));
        Assert.Equal("potsherds", Match(Meta("Empyrean Potsherd", "Miscellany")));
        Assert.Equal([CuratedTarget.Saddlebag], CuratedArrangementRules.Targets("potsherds", settings));
        Assert.Equal("deep-pots", Match(Meta("Sustaining Potion", "Medicine", 620)));
        Assert.Equal("top-food", Match(Meta("Meal", "Meal", 600)));
        Assert.Null(Match(Meta("Older Meal", "Meal", 590)));
        Assert.Equal("duplicate-glam", CuratedArrangementRules.Match(Meta("Glamour Top", gear: true, equip: 1), settings, 600, 620, true));
        settings.Preference("rare-dyes").Enabled = false;
        Assert.Null(Match(Meta("Metallic Gold Dye", "Dye", rarity: 2)));
        Assert.Equal("dyes-glam", Match(Meta("Glamour Prism")));
        settings.Enabled = false;
        Assert.Null(Match(Meta("Phoenix Down")));
    }

    [Fact]
    public void CeremonyInvitationDateComesFromFirstMateriaSlotFixture()
    {
        static ItemStack Stack(ushort[] materiaIds, uint itemId = 8699) => new()
        {
            ContainerId = "player",
            SubContainerKey = "Inventory1",
            SlotIndex = 0,
            ItemId = itemId,
            Quantity = 1,
            MateriaIds = materiaIds,
        };

        // Real Ceremony Invitation rows captured from the local RetainerMaid database.
        Assert.True(CuratedArrangementRules.TryGetCeremonyDate(Stack([1706, 1275, 0, 0, 890]), out var a));
        Assert.Equal(new DateTimeOffset(2026, 5, 10, 0, 0, 0, TimeSpan.Zero), a);
        Assert.True(CuratedArrangementRules.TryGetCeremonyDate(Stack([1642, 91, 0, 0, 723]), out var d));
        Assert.Equal(new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero), d);
        Assert.True(CuratedArrangementRules.TryGetCeremonyDate(Stack([1683, 3431, 0, 0, 0]), out var ring));
        Assert.Equal(new DateTimeOffset(2026, 4, 19, 0, 0, 0, TimeSpan.Zero), ring);
        Assert.True(CuratedArrangementRules.TryGetCeremonyDate(Stack([1698, 807, 0, 0, 872]), out var f));
        Assert.Equal(new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero), f);

        // A non-invitation item is not decoded by this Ceremony Invitation decoder.
        Assert.False(CuratedArrangementRules.TryGetCeremonyDate(Stack([1706, 1275, 0, 0, 890], 42), out _));

        // Malformed packed date is rejected instead of falling back to another layout.
        Assert.False(CuratedArrangementRules.TryGetCeremonyDate(Stack([0]), out _));
        Assert.False(CuratedArrangementRules.TryGetCeremonyDate(Stack([(31 << 5) | 1]), out _));
    }

    [Fact]
    public void CeremonyInvitationExpiryUsesPackedDateOnItem()
    {
        var settings = new CuratedArrangementSettings();
        var meta = Meta("Ceremony Invitation");
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        static ItemStack Stack(ushort packed, bool withDate = true) => new()
        {
            ContainerId = "player",
            SubContainerKey = "Inventory1",
            SlotIndex = 0,
            ItemId = 8699,
            Quantity = 1,
            MateriaIds = withDate ? [packed] : [],
        };

        var past = Stack((3 << 9) | (5 << 5) | 10);
        var future = Stack((3 << 9) | (12 << 5) | 25);
        Assert.True(CuratedArrangementRules.IsInvitationExpired(past, meta, now));
        Assert.False(CuratedArrangementRules.IsInvitationExpired(future, meta, now));
        Assert.Equal("expired-invitations", CuratedArrangementRules.Match(meta, settings, 600, 620, false,
            CuratedArrangementRules.IsInvitationExpired(past, meta, now)));
        Assert.Equal("invitations", CuratedArrangementRules.Match(meta, settings, 600, 620, false,
            CuratedArrangementRules.IsInvitationExpired(future, meta, now)));

        var noDate = Stack(0, withDate: false);
        Assert.False(CuratedArrangementRules.IsInvitationExpired(noDate, meta, now));
        Assert.True(CuratedArrangementRules.IsInvitationExpired(noDate, meta, now, confirmedExpired: true));
    }

    [Fact]
    public void TargetsStayInsideEachRulesListButCanBeReordered()
    {
        var settings = new CuratedArrangementSettings();
        Assert.Equal(
            [CuratedTarget.MarketReview, CuratedTarget.DesynthReview, CuratedTarget.FutureMarketRetainer, CuratedTarget.MainInventory],
            CuratedArrangementRules.Targets("duplicate-glam", settings));

        // User can reorder the listed targets.
        settings.Preference("rare-dyes").Targets = [CuratedTarget.MainInventory, CuratedTarget.Saddlebag];
        Assert.Equal([CuratedTarget.MainInventory, CuratedTarget.Saddlebag],
            CuratedArrangementRules.Targets("rare-dyes", settings));

        // Targets from other rules are not allowed.
        settings.Preference("staple-items").Targets = [CuratedTarget.Saddlebag, CuratedTarget.MainInventory];
        Assert.Equal([CuratedTarget.MainInventory], CuratedArrangementRules.Targets("staple-items", settings));

        // User can drop a listed target, and an empty list falls back to defaults.
        settings.Preference("expired-invitations").Targets = [CuratedTarget.PremiumSaddlebag];
        Assert.Equal([CuratedTarget.PremiumSaddlebag], CuratedArrangementRules.Targets("expired-invitations", settings));
        settings.Preference("tokens").Targets = [CuratedTarget.MainInventory];
        Assert.Equal([CuratedTarget.PremiumSaddlebag, CuratedTarget.Saddlebag, CuratedTarget.LastRetainer],
            CuratedArrangementRules.Targets("tokens", settings));
    }

    [Fact]
    public void LegacyPhoenixPreferenceMigratesToStapleItems()
    {
        var settings = new CuratedArrangementSettings();
        settings.Rules["phoenix"] = new CuratedRulePreference { Enabled = false, ItemIds = [999] };

        Assert.Null(CuratedArrangementRules.Match(Meta("Phoenix Down"), settings, 600, 620, false));
        Assert.Null(CuratedArrangementRules.Match(Meta("Grade 8 Dark Matter"), settings, 600, 620, false));
        Assert.Null(CuratedArrangementRules.Match(Meta("Superior Spiritbond Potion"), settings, 600, 620, false));

        var pref = settings.Preference("staple-items");
        Assert.False(pref.Enabled);
        Assert.Contains(999u, pref.ItemIds);
        Assert.False(settings.Rules.ContainsKey("phoenix"));

        pref.Enabled = true;
        Assert.Equal("staple-items", CuratedArrangementRules.Match(new ItemMetadata { ItemId = 999, Name = "Custom Staple" }, settings, 600, 620, false));
    }

    [Fact]
    public void ReviewActionsRespectTradeabilityAndSpace()
    {
        var settings = new PlanningSettings();
        var now = DateTimeOffset.UtcNow;
        var state = new CharacterInventoryState
        {
            CharacterContentId = 1, CharacterName = "Test", HomeWorld = "Test", EvaluatedAtUtc = now,
            Containers = [new ContainerStateEntry
            {
                Freshness = SnapshotFreshness.Fresh,
                Snapshot = new ContainerSnapshot
                {
                    ContainerId = "player", DisplayName = "Inventory", Type = ContainerType.PlayerInventory,
                    Capacity = 4, IsAvailable = true, Access = ContainerAccess.Live,
                    Capabilities = ContainerCapabilities.ReadCached, CapturedAtUtc = now,
                },
            }],
        };
        var stack = new ItemStack { ContainerId = "player", SubContainerKey = "Inventory1", SlotIndex = 0, ItemId = 42, Quantity = 1 };
        Assert.True(CuratedArrangementRules.CanSuggest(CuratedTarget.DiscardReview, stack, Meta("Invitation"), state, settings));
        settings.Curated.TightSpaceFreeSlots = 0;
        Assert.False(CuratedArrangementRules.CanSuggest(CuratedTarget.DiscardReview, stack, Meta("Invitation"), state, settings));
    }

    [Fact]
    public void DuplicateLv1Glam_SelectsMarketOrDesynthByMarketValueAndTradeVolume()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new PlanningSettings();
        var rules = new RuleSettings { MinMarketPriceGil = 1000, MinSaleVelocityPerDay = 10.0, MarketTaxRate = 0.05 };
        var state = new CharacterInventoryState
        {
            CharacterContentId = 1, CharacterName = "Test", HomeWorld = "Test", EvaluatedAtUtc = now,
            Containers = [new ContainerStateEntry
            {
                Freshness = SnapshotFreshness.Fresh,
                Snapshot = new ContainerSnapshot
                {
                    ContainerId = "player", DisplayName = "Inventory", Type = ContainerType.PlayerInventory,
                    Capacity = 140, IsAvailable = true, Access = ContainerAccess.Live,
                    Capabilities = ContainerCapabilities.ReadLive, CapturedAtUtc = now,
                },
            }],
        };

        var tradableGlam = new ItemMetadata
        {
            ItemId = 42, Name = "Casual Jacket", IsEquippable = true, EquipLevel = 1,
            VendorSellPrice = 10, DesynthLevel = 1, IsUntradable = false,
        };
        var nonDesynthGlam = new ItemMetadata
        {
            ItemId = 43, Name = "Event Jacket", IsEquippable = true, EquipLevel = 1,
            VendorSellPrice = 10, DesynthLevel = 0, IsUntradable = false,
        };
        var untradableGlam = new ItemMetadata
        {
            ItemId = 44, Name = "Bound Jacket", IsEquippable = true, EquipLevel = 1,
            VendorSellPrice = 10, DesynthLevel = 1, IsUntradable = true,
        };
        var stack = new ItemStack { ContainerId = "player", SubContainerKey = "Inventory1", SlotIndex = 0, ItemId = 42, Quantity = 1 };

        MarketPriceEvaluation FreshPrice(uint itemId, int price, double velocity) => new()
        {
            ItemId = itemId,
            Reliability = MarketDataReliability.Fresh,
            Scope = MarketScope.HomeWorld,
            ScopeName = "Test",
            Record = new MarketPriceRecord
            {
                ItemId = itemId, Scope = MarketScope.HomeWorld, ScopeName = "Test",
                MinPriceNq = price, RegularSaleVelocity = velocity, FetchedAtUtc = now,
            },
        };

        // High value + high volume => Sell on Market Board
        Assert.Equal(CuratedTarget.MarketReview,
            CuratedArrangementRules.ReviewTarget("duplicate-glam", stack, tradableGlam, state, settings, FreshPrice(42, 50000, 15.0), rules));

        // Low value + high volume => Desynth
        Assert.Equal(CuratedTarget.DesynthReview,
            CuratedArrangementRules.ReviewTarget("duplicate-glam", stack, tradableGlam, state, settings, FreshPrice(42, 200, 25.0), rules));

        // High value + low volume => Desynth
        Assert.Equal(CuratedTarget.DesynthReview,
            CuratedArrangementRules.ReviewTarget("duplicate-glam", stack, tradableGlam, state, settings, FreshPrice(42, 50000, 1.0), rules));

        // Untradable + desynthable => Desynth
        Assert.Equal(CuratedTarget.DesynthReview,
            CuratedArrangementRules.ReviewTarget("duplicate-glam", stack, untradableGlam, state, settings, null, rules));

        // Missing market data on tradable glam => do not prematurely suggest market or desynth
        var missingPrice = new MarketPriceEvaluation { ItemId = 42, Reliability = MarketDataReliability.Missing, Scope = MarketScope.None };
        Assert.Null(CuratedArrangementRules.ReviewTarget("duplicate-glam", stack, tradableGlam, state, settings, missingPrice, rules));

        // Low value + not desynthable => falls back to storage (no review)
        Assert.Null(CuratedArrangementRules.ReviewTarget("duplicate-glam", stack, nonDesynthGlam, state, settings, FreshPrice(43, 200, 1.0), rules));
    }

    [Fact]
    public void AdvisoryService_MarksDuplicateLv1GlamForMarketOrDesynth()
    {
        var now = DateTimeOffset.UtcNow;
        var items = new List<ItemStack>
        {
            new() { ContainerId = "player", SubContainerKey = "Inventory1", SlotIndex = 0, ItemId = 100, Quantity = 1, CapturedAtUtc = now },
            new() { ContainerId = "player", SubContainerKey = "Inventory1", SlotIndex = 1, ItemId = 100, Quantity = 1, CapturedAtUtc = now },
            new() { ContainerId = "player", SubContainerKey = "Inventory1", SlotIndex = 2, ItemId = 101, Quantity = 1, CapturedAtUtc = now },
            new() { ContainerId = "player", SubContainerKey = "Inventory1", SlotIndex = 3, ItemId = 101, Quantity = 1, CapturedAtUtc = now },
        };
        var state = new CharacterInventoryState
        {
            CharacterContentId = 1, CharacterName = "Test", HomeWorld = "Test", EvaluatedAtUtc = now,
            Containers = [new ContainerStateEntry
            {
                Freshness = SnapshotFreshness.Fresh,
                Snapshot = new ContainerSnapshot
                {
                    ContainerId = "player", DisplayName = "Inventory", Type = ContainerType.PlayerInventory,
                    Capacity = 140, IsAvailable = true, Access = ContainerAccess.Live,
                    Capabilities = ContainerCapabilities.ReadLive, CapturedAtUtc = now, Items = items,
                },
            }],
        };
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [100] = new() { ItemId = 100, Name = "Valuable Glam Hat", IsEquippable = true, EquipLevel = 1, VendorSellPrice = 10, DesynthLevel = 1, IsUntradable = false },
            [101] = new() { ItemId = 101, Name = "Cheap Glam Hat", IsEquippable = true, EquipLevel = 1, VendorSellPrice = 10, DesynthLevel = 1, IsUntradable = false },
        });
        var prices = new Dictionary<uint, MarketPriceEvaluation>
        {
            [100] = new()
            {
                ItemId = 100, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Test",
                Record = new MarketPriceRecord { ItemId = 100, Scope = MarketScope.HomeWorld, ScopeName = "Test", MinPriceNq = 80000, AveragePurchasePrice3DaysNq = 80000, LastPurchaseTimeUtc = now.AddDays(-1), RegularSaleVelocity = 20.0, FetchedAtUtc = now },
            },
            [101] = new()
            {
                ItemId = 101, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Test",
                Record = new MarketPriceRecord { ItemId = 101, Scope = MarketScope.HomeWorld, ScopeName = "Test", MinPriceNq = 300, RegularSaleVelocity = 0.5, FetchedAtUtc = now },
            },
        };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state,
            metadata,
            prices,
            new Dictionary<string, DispositionDecision>(),
            null,
            new AdvisoryContext { PlanningSettings = new PlanningSettings(), Rules = new RuleSettings() });

        Assert.Contains(advisories, a => a.ItemId == 100 && a.Category == AdvisoryCategory.MarketBoardDeal && a.SuggestedAction == "Sell on MB");
        // Lv 1 glamour is never classified as Trash Gear (Desynthesis).
        Assert.DoesNotContain(advisories, a => a.ItemId == 101 && a.Category == AdvisoryCategory.Desynthesis);
    }

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
