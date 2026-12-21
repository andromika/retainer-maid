using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ClassificationEngineTests
{
    private readonly ClassificationService _service = new();

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]
    [InlineData(10000, false, false)]
    [InlineData(100, true, true)]
    public void Marketability_ExcludesBoundEquipmentButNotCollectability(int value, bool collectable, bool expected)
    {
        var stack = new ItemStack
        {
            ContainerId = "player:inventory", SubContainerKey = "Inventory1", SlotIndex = 0,
            ItemId = 1, Quantity = 1, SpiritbondOrCollectability = (ushort)value,
        };
        var metadata = new ItemMetadata { ItemId = 1, Name = "Item", IsEquippable = true, IsCollectable = collectable };
        Assert.Equal(expected, ItemTradeability.CanSellOnMarket(stack, metadata));
    }

    [Fact]
    public void Classify_EmitsMultipleNonExclusiveTagsAndTraces()
    {
        var now = DateTimeOffset.UtcNow;
        var context = new ItemEvaluationContext
        {
            ItemStack = new ItemStack
            {
                ContainerId = "player:inventory",
                SubContainerKey = "Inventory1",
                SlotIndex = 0,
                ItemId = 44000,
                Quantity = 10,
                IsHq = true,
                CapturedAtUtc = now,
                IdentityKey = "stack:44000:1",
            },
            Container = MakeContainer("player:inventory", ContainerType.PlayerInventory),
            Metadata = new ItemMetadata
            {
                ItemId = 44000,
                Name = "Raid Tincture",
                UiCategoryName = "Medicine",
                StackSize = 999,
                VendorSellPrice = 10,
                IsUntradable = false,
            },
            MarketPrice = new MarketPriceEvaluation
            {
                ItemId = 44000,
                Reliability = MarketDataReliability.Fresh,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 44000,
                    Scope = MarketScope.HomeWorld,
                    ScopeName = "Gilgamesh",
                    MinPriceNq = 1200,
                    MinPriceHq = 2500,
                    RegularSaleVelocity = 40.0,
                    FetchedAtUtc = now,
                },
            },
            SameIdentityStackCount = 2,
            Settings = new RuleSettings(),
        };

        var result = _service.Classify(context);

        Assert.True(result.HasTag(ClassificationTags.ImmediatelyUseful));
        Assert.True(result.HasTag(ClassificationTags.SplitStack));
        Assert.True(result.HasTag(ClassificationTags.MarketableNow));
        Assert.True(result.Evaluations.Count >= 3);
        Assert.All(result.Evaluations, e => Assert.False(string.IsNullOrWhiteSpace(e.Explanation)));
    }

    [Fact]
    public void Classify_EvaluatesCustomSandboxedRule_AndImportCannotDisableProtectedRules()
    {
        var settings = new RuleSettings();
        settings.RuleEnabledOverrides[RuleSettings.ProtectedRuleId] = false;
        settings.RuleEnabledOverrides[RuleSettings.UnknownRuleId] = false;
        settings.CustomRules.Add(new CustomRuleDefinition
        {
            Id = "crafted-glam",
            Name = "Crafted Glamour",
            Priority = 450,
            MatchUiCategoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Body" },
            MatchMinItemLevel = 1,
            MatchMaxItemLevel = 10,
            EmitTags = ["GlamourCrafted"],
            Explanation = "Low-iLvl body glamour piece.",
        });

        var json = RuleConfigurationSerializer.ExportJson(settings);
        var imported = RuleConfigurationSerializer.ImportJson(json);

        Assert.False(imported.RuleEnabledOverrides.ContainsKey(RuleSettings.ProtectedRuleId));
        Assert.False(imported.RuleEnabledOverrides.ContainsKey(RuleSettings.UnknownRuleId));

        var context = new ItemEvaluationContext
        {
            ItemStack = new ItemStack
            {
                ContainerId = "player:inventory",
                SubContainerKey = "Inventory1",
                SlotIndex = 0,
                ItemId = 9001,
                Quantity = 1,
                CapturedAtUtc = DateTimeOffset.UtcNow,
                IdentityKey = "inst:9001:0",
            },
            Container = MakeContainer("player:inventory", ContainerType.PlayerInventory),
            Metadata = new ItemMetadata
            {
                ItemId = 9001,
                Name = "Casual Jacket",
                UiCategoryName = "Body",
                ItemLevel = 1,
                StackSize = 1,
                IsUntradable = false,
            },
            Settings = imported,
        };

        var result = _service.Classify(context);
        Assert.True(result.HasTag("GlamourCrafted"));
        Assert.True(result.HasTag(ClassificationTags.Unknown)); // Missing market price keeps it Unknown
        Assert.False(result.HasTag(ClassificationTags.NpcTrashCandidate));
    }

    [Fact]
    public void Classify_MissingPriceTradableItem_IsNeverNpcTrash()
    {
        var context = new ItemEvaluationContext
        {
            ItemStack = new ItemStack
            {
                ContainerId = "player:inventory",
                SubContainerKey = "Inventory1",
                SlotIndex = 0,
                ItemId = 7001,
                Quantity = 1,
                CapturedAtUtc = DateTimeOffset.UtcNow,
                IdentityKey = "stack:7001:0",
            },
            Container = MakeContainer("player:inventory", ContainerType.PlayerInventory),
            Metadata = new ItemMetadata
            {
                ItemId = 7001,
                Name = "Unpriced Drop",
                StackSize = 999,
                VendorSellPrice = 12,
                Rarity = 1,
                IsUntradable = false,
            },
            MarketPrice = new MarketPriceEvaluation
            {
                ItemId = 7001,
                Reliability = MarketDataReliability.Missing,
                Scope = MarketScope.None,
            },
            Settings = new RuleSettings(),
        };

        var result = _service.Classify(context);

        Assert.True(result.HasTag(ClassificationTags.Unknown));
        Assert.False(result.HasTag(ClassificationTags.NpcTrashCandidate));
    }

    [Fact]
    public void Classify_BoundOrDyedFurniture_IsNotModifiedEquipment_AndCannotSellOnMarket()
    {
        var now = DateTimeOffset.UtcNow;
        var stack = new ItemStack
        {
            ContainerId = "player:inventory",
            SubContainerKey = "Inventory1",
            SlotIndex = 0,
            ItemId = 28123,
            Quantity = 1,
            SpiritbondOrCollectability = 10000,
            StainIds = [5],
            CapturedAtUtc = now,
            IdentityKey = "inst:28123:0:sb10000",
        };
        var metadata = new ItemMetadata
        {
            ItemId = 28123,
            Name = "Glade Bookshelf",
            UiCategoryName = "Furnishing",
            StackSize = 1,
            EquipLevel = 0,
            IsEquippable = false,
            VendorSellPrice = 150,
            Rarity = 1,
            IsUntradable = false,
        };
        var context = new ItemEvaluationContext
        {
            ItemStack = stack,
            Container = MakeContainer("player:inventory", ContainerType.PlayerInventory),
            Metadata = metadata,
            MarketPrice = new MarketPriceEvaluation
            {
                ItemId = 28123,
                Reliability = MarketDataReliability.Fresh,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 28123,
                    Scope = MarketScope.HomeWorld,
                    ScopeName = "Gilgamesh",
                    MinPriceNq = 50000,
                    RegularSaleVelocity = 10.0,
                    FetchedAtUtc = now,
                },
            },
            Settings = new RuleSettings(),
        };

        Assert.True(ItemTradeability.IsBound(stack, metadata));
        Assert.False(ItemTradeability.CanSellOnMarket(stack, metadata));

        var result = _service.Classify(context);

        Assert.False(result.HasTag(ClassificationTags.ModifiedEquipment));
        Assert.False(result.HasTag(ClassificationTags.Protected));
        Assert.False(result.HasTag(ClassificationTags.MarketableNow));
    }

    [Fact]
    public void Classify_SpiritbondedEquipment_RemainsProtectedAsModifiedEquipment()
    {
        var context = new ItemEvaluationContext
        {
            ItemStack = new ItemStack
            {
                ContainerId = "player:inventory",
                SubContainerKey = "Inventory1",
                SlotIndex = 0,
                ItemId = 35001,
                Quantity = 1,
                SpiritbondOrCollectability = 500,
                CapturedAtUtc = DateTimeOffset.UtcNow,
                IdentityKey = "inst:35001:0:sb500",
            },
            Container = MakeContainer("player:inventory", ContainerType.PlayerInventory),
            Metadata = new ItemMetadata
            {
                ItemId = 35001,
                Name = "Crafted Jacket",
                UiCategoryName = "Body",
                StackSize = 1,
                EquipLevel = 100,
                IsEquippable = true,
                IsUntradable = false,
            },
            Settings = new RuleSettings(),
        };

        var result = _service.Classify(context);

        Assert.True(result.HasTag(ClassificationTags.Protected));
        Assert.True(result.HasTag(ClassificationTags.ModifiedEquipment));
    }

    private static ContainerSnapshot MakeContainer(string id, ContainerType type) => new()
    {
        ContainerId = id,
        DisplayName = id,
        Type = type,
        Capacity = 140,
        IsAvailable = true,
        Access = ContainerAccess.Live,
        Capabilities = ContainerCapabilities.ReadLive,
    };
}
