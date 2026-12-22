using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ItemSupercategoryResolverTests
{
    private static ItemStack MakeStack(uint itemId, ItemFlags flags = ItemFlags.None) => new()
    {
        ContainerId = "player",
        SubContainerKey = "Inventory1",
        SlotIndex = 0,
        ItemId = itemId,
        Quantity = 1,
        Flags = flags,
    };

    [Fact]
    public void Furniture_GroupsAllHousingUiCategoriesTogether()
    {
        var chair = new ItemMetadata { ItemId = 1, Name = "Riviera Chair", UiCategoryName = "Furnishing" };
        var vase = new ItemMetadata { ItemId = 2, Name = "Flower Vase", UiCategoryName = "Tabletop" };
        var painting = new ItemMetadata { ItemId = 3, Name = "Gridanian Landscape", UiCategoryName = "Painting" };
        var fence = new ItemMetadata { ItemId = 4, Name = "Stone Fence", UiCategoryName = "Fence" };

        Assert.Equal(ItemSupercategory.Furniture, ItemSupercategoryResolver.Resolve(MakeStack(1), chair));
        Assert.Equal(ItemSupercategory.Furniture, ItemSupercategoryResolver.Resolve(MakeStack(2), vase));
        Assert.Equal(ItemSupercategory.Furniture, ItemSupercategoryResolver.Resolve(MakeStack(3), painting));
        Assert.Equal(ItemSupercategory.Furniture, ItemSupercategoryResolver.Resolve(MakeStack(4), fence));
    }

    [Fact]
    public void CraftingMaterials_GroupsAllMaterialUiCategoriesTogether()
    {
        var metal = new ItemMetadata { ItemId = 10, Name = "Darksteel Ingot", UiCategoryName = "Metal" };
        var stone = new ItemMetadata { ItemId = 11, Name = "Darksteel Ore", UiCategoryName = "Stone" };
        var lumber = new ItemMetadata { ItemId = 12, Name = "Mahogany Lumber", UiCategoryName = "Lumber" };
        var cloth = new ItemMetadata { ItemId = 13, Name = "Undyed Linen", UiCategoryName = "Cloth" };
        var reagent = new ItemMetadata { ItemId = 14, Name = "Alchemical Reagent", UiCategoryName = "Reagent" };
        var ingredient = new ItemMetadata { ItemId = 15, Name = "Table Salt", UiCategoryName = "Ingredient" };
        var seafood = new ItemMetadata { ItemId = 16, Name = "Silver Shark", UiCategoryName = "Seafood" };

        foreach (var m in new[] { metal, stone, lumber, cloth, reagent, ingredient, seafood })
        {
            Assert.Equal(ItemSupercategory.CraftingMaterials, ItemSupercategoryResolver.Resolve(MakeStack(m.ItemId), m));
        }
    }

    [Fact]
    public void Relic_GroupsRelicWeaponsAndRelicMaterials()
    {
        var relicWeapon = new ItemMetadata { ItemId = 20, Name = "Excalibur Zeta", UiCategoryName = "Gladiator's Arm", IsEquippable = true, Rarity = 4, EquipLevel = 50 };
        var relicMat = new ItemMetadata { ItemId = 21, Name = "Anima Crystal", UiCategoryName = "Miscellany" };

        Assert.Equal(ItemSupercategory.Relic, ItemSupercategoryResolver.Resolve(MakeStack(20, ItemFlags.Relic), relicWeapon));
        Assert.Equal(ItemSupercategory.Relic, ItemSupercategoryResolver.Resolve(MakeStack(21), relicMat));
    }

    [Fact]
    public void GearCoffers_AreSeparateFromBattleTotems()
    {
        var weaponCoffer = new ItemMetadata { ItemId = 25, Name = "Clouddark Weapon Coffer (IL 735)", UiCategoryName = "Miscellany" };
        var gearCoffer = new ItemMetadata { ItemId = 26, Name = "Asphodelos Ring Coffer (IL 600)", UiCategoryName = "Miscellany" };
        var attireCoffer = new ItemMetadata { ItemId = 27, Name = "Casual Attire Coffer", UiCategoryName = "Miscellany" };
        var totem = new ItemMetadata { ItemId = 28, Name = "Honey B. Lovely Totem", UiCategoryName = "Miscellany" };
        var ventureCoffer = new ItemMetadata { ItemId = 29, Name = "Venture Coffer", UiCategoryName = "Miscellany" };

        Assert.Equal(ItemSupercategory.GearCoffers, ItemSupercategoryResolver.Resolve(MakeStack(25), weaponCoffer));
        Assert.Equal(ItemSupercategory.GearCoffers, ItemSupercategoryResolver.Resolve(MakeStack(26), gearCoffer));
        Assert.Equal(ItemSupercategory.GearCoffers, ItemSupercategoryResolver.Resolve(MakeStack(27), attireCoffer));
        Assert.Equal("Gear Coffers", ItemSupercategoryResolver.DisplayName(ItemSupercategory.GearCoffers));
        Assert.Equal(ItemSupercategory.BattleTotems, ItemSupercategoryResolver.Resolve(MakeStack(28), totem));
        Assert.Equal(ItemSupercategory.None, ItemSupercategoryResolver.Resolve(MakeStack(29), ventureCoffer));
    }

    [Fact]
    public void SingleUiCategoryAndGenericMiscItems_ReturnNone()
    {
        var materia = new ItemMetadata { ItemId = 30, Name = "Savage Aim Materia XII", UiCategoryName = "Materia" };
        var dye = new ItemMetadata { ItemId = 31, Name = "Jet Black Dye", UiCategoryName = "Dye" };
        var misc = new ItemMetadata { ItemId = 32, Name = "Venture", UiCategoryName = "Miscellany" };
        var soulCrystal = new ItemMetadata { ItemId = 33, Name = "Soul of the Paladin", UiCategoryName = "Soul Crystal", IsEquippable = true };

        Assert.Equal(ItemSupercategory.None, ItemSupercategoryResolver.Resolve(MakeStack(30), materia));
        Assert.Equal(ItemSupercategory.None, ItemSupercategoryResolver.Resolve(MakeStack(31), dye));
        Assert.Equal(ItemSupercategory.None, ItemSupercategoryResolver.Resolve(MakeStack(32), misc));
        Assert.Equal(ItemSupercategory.None, ItemSupercategoryResolver.Resolve(MakeStack(33), soulCrystal));
    }

    [Fact]
    public void CanTryOn_OnlyAllowsEquippableGearGlamAndWeapons()
    {
        var weapon = new ItemMetadata { ItemId = 40, Name = "Curtana", UiCategoryName = "Gladiator's Arm", IsEquippable = true, EquipLevel = 50 };
        var glam = new ItemMetadata { ItemId = 41, Name = "Spring Shirt", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1 };
        var ring = new ItemMetadata { ItemId = 42, Name = "Hero's Ring", UiCategoryName = "Ring", IsEquippable = true, EquipLevel = 90 };
        var soulCrystal = new ItemMetadata { ItemId = 43, Name = "Soul of the Paladin", UiCategoryName = "Soul Crystal", IsEquippable = true };
        var chair = new ItemMetadata { ItemId = 44, Name = "Riviera Chair", UiCategoryName = "Furnishing", IsEquippable = false };
        var meal = new ItemMetadata { ItemId = 45, Name = "Moqueca", UiCategoryName = "Meal", IsEquippable = false };

        Assert.True(ItemSupercategoryResolver.CanTryOn(weapon));
        Assert.True(ItemSupercategoryResolver.CanTryOn(glam));
        Assert.True(ItemSupercategoryResolver.CanTryOn(ring));
        Assert.False(ItemSupercategoryResolver.CanTryOn(soulCrystal));
        Assert.False(ItemSupercategoryResolver.CanTryOn(chair));
        Assert.False(ItemSupercategoryResolver.CanTryOn(meal));
        Assert.False(ItemSupercategoryResolver.CanTryOn(null));
    }
}
