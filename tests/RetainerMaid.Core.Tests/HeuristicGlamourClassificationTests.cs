using RetainerMaid.Core.Heuristics;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class HeuristicGlamourClassificationTests
{
    private readonly InventoryHeuristicEngine _engine = InventoryHeuristicEngine.CreateDefault();
    private readonly PlayerStorageProfile _profile = new(2, false, 0.0, 0.0, new Dictionary<int, double>());

    [Theory]
    [InlineData("Copper Ore", "Stone")]
    [InlineData("Darksteel Ingot", "Metal")]
    [InlineData("Cedar Lumber", "Lumber")]
    [InlineData("Grade 8 Tincture of Strength", "Medicine")]
    [InlineData("Savage Aim Materia XII", "Materia")]
    [InlineData("Moogle Plush", "Tabletop")]
    [InlineData("Wind-up Cursor", "Minion")]
    [InlineData("Aloalo Potsherd", "Miscellany")]
    public void NonEquippableItemWithEquipLevel1_IsNotClassifiedAsLv1CosmeticGlamour(string name, string uiCategory)
    {
        var metadata = new RetainerMaid.Core.Metadata.ItemMetadata
        {
            ItemId = 1000,
            Name = name,
            UiCategoryName = uiCategory,
            EquipLevel = 1, // Lumina default for non-equippable items
            ItemLevel = 1,
            IsEquippable = false,
            Rarity = 1,
        };
        var stack = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "Retainer1",
            SlotIndex = 0,
            ItemId = 1000,
            Quantity = 10,
        };

        var result = _engine.Evaluate(metadata, stack, market: null, _profile);

        Assert.NotEqual("lv1_cosmetic_glamour", result.MatchedRuleId);
        Assert.NotEqual("Glamour (Lv1 Cosmetic)", result.SubCategory);
        Assert.Equal("Material / Other", result.ItemClass);
    }

    [Fact]
    public void EquippableLv1CosmeticGear_IsClassifiedAsLv1CosmeticGlamour()
    {
        var metadata = new RetainerMaid.Core.Metadata.ItemMetadata
        {
            ItemId = 2000,
            Name = "Calfskin Rider's Jacket",
            UiCategoryName = "Body",
            EquipLevel = 1,
            ItemLevel = 1,
            IsEquippable = true,
            Rarity = 1,
        };
        var stack = new ItemStack
        {
            ContainerId = "retainer:1",
            SubContainerKey = "Retainer1",
            SlotIndex = 1,
            ItemId = 2000,
            Quantity = 1,
        };

        var result = _engine.Evaluate(metadata, stack, market: null, _profile);

        Assert.Equal("lv1_cosmetic_glamour", result.MatchedRuleId);
        Assert.Equal("Glamour (Lv1 Cosmetic)", result.SubCategory);
        Assert.Equal("True Glamour (Lv 1)", result.ItemClass);
    }
}
