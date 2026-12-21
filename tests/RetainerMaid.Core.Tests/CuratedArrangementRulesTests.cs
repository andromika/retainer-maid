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
        Assert.Equal([CuratedTarget.MainInventory, CuratedTarget.FutureMarketRetainer],
            CuratedArrangementRules.Targets("duplicate-glam", settings));

        // User can reorder the listed targets.
        settings.Preference("rare-dyes").Targets = [CuratedTarget.MainInventory, CuratedTarget.Saddlebag];
        Assert.Equal([CuratedTarget.MainInventory, CuratedTarget.Saddlebag],
            CuratedArrangementRules.Targets("rare-dyes", settings));

        // Targets from other rules are not allowed.
        settings.Preference("phoenix").Targets = [CuratedTarget.Saddlebag, CuratedTarget.MainInventory];
        Assert.Equal([CuratedTarget.MainInventory], CuratedArrangementRules.Targets("phoenix", settings));

        // User can drop a listed target, and an empty list falls back to defaults.
        settings.Preference("expired-invitations").Targets = [CuratedTarget.PremiumSaddlebag];
        Assert.Equal([CuratedTarget.PremiumSaddlebag], CuratedArrangementRules.Targets("expired-invitations", settings));
        settings.Preference("tokens").Targets = [CuratedTarget.MainInventory];
        Assert.Equal([CuratedTarget.PremiumSaddlebag, CuratedTarget.Saddlebag, CuratedTarget.LastRetainer],
            CuratedArrangementRules.Targets("tokens", settings));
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
}
