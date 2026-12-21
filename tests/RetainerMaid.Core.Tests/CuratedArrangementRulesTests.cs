using RetainerMaid.Core.Inventory;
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
        Assert.Equal("gc-ticket", Match(Meta("Grand Company Teleport Ticket", "Miscellany")));
        Assert.Equal("rare-dyes", Match(Meta("Metallic Gold Dye", "Dye", rarity: 2)));
        Assert.Equal("deep-pots", Match(Meta("Sustaining Potion", "Medicine", 620)));
        Assert.Equal("top-food", Match(Meta("Meal", "Meal", 600)));
        Assert.Null(Match(Meta("Older Meal", "Meal", 590)));
        settings.Preference("rare-dyes").Enabled = false;
        Assert.Equal("dyes-glam", Match(Meta("Metallic Gold Dye", "Dye", rarity: 2)));
        settings.Enabled = false;
        Assert.Null(Match(Meta("Phoenix Down")));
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
        Assert.True(CuratedArrangementRules.CanSuggest(CuratedTarget.MarketReview, stack, Meta("Item"), state, settings));
    }
}
