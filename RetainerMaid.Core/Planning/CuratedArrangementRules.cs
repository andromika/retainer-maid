using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Planning;

public enum CuratedTarget
{
    MainInventory, Saddlebag, PremiumSaddlebag, LastPaidRetainer, LastRetainer, Retainer,
    OldContentRetainer, FieldOperationsRetainer, FutureMarketRetainer,
    GrandCompanyReview,
    MarketReview,
    NpcSaleReview, DiscardReview,
    DesynthReview,
}

public sealed record CuratedRuleDefinition(string Id, string Label, CuratedTarget[] Targets);

public sealed class CuratedRulePreference
{
    public bool Enabled { get; set; } = true;
    public List<CuratedTarget>? Targets { get; set; }
    // Additional exact item IDs for cases where the game metadata cannot identify a family.
    public HashSet<uint> ItemIds { get; set; } = [];
}

public sealed class CuratedArrangementSettings
{
    public bool Enabled { get; set; } = true;
    public int OldContentMaxItemLevel { get; set; } = 660;
    public int TightSpaceFreeSlots { get; set; } = 5;
    public Dictionary<string, CuratedRulePreference> Rules { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<CuratedTarget, string> RetainerTargets { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public HashSet<string> ConfirmedExpiredInvitations { get; } = new(StringComparer.Ordinal);

    public static string InvitationKey(ulong characterId, string slotKey) => $"{characterId}|{slotKey}";
    public bool IsExpired(ulong characterId, string slotKey) => ConfirmedExpiredInvitations.Contains(InvitationKey(characterId, slotKey));

    public CuratedRulePreference Preference(string id)
    {
        if (!Rules.TryGetValue(id, out var value))
        {
            if (id == "staple-items" && Rules.Remove("phoenix", out var legacy))
            {
                Rules[id] = value = legacy;
            }
            else
            {
                Rules[id] = value = new();
            }
        }
        return value;
    }

    internal CuratedRulePreference? FindPreference(string id)
    {
        if (Rules.TryGetValue(id, out var value)) return value;
        if (id == "staple-items" && Rules.TryGetValue("phoenix", out value)) return value;
        return null;
    }
}

public sealed class CuratedArrangementRules
{
    // Targets on each definition are the only categories allowed for that rule.
    // Users may reorder or drop them, but cannot add targets from other rules.
    public static IReadOnlyList<CuratedRuleDefinition> Definitions { get; } =
    [
        new("expired-invitations", "Expired Ceremony Invitations", [CuratedTarget.LastRetainer, CuratedTarget.PremiumSaddlebag, CuratedTarget.OldContentRetainer, CuratedTarget.LastPaidRetainer, CuratedTarget.DiscardReview]),
        new("invitations", "Non-expired Ceremony Invitations", [CuratedTarget.MainInventory, CuratedTarget.Saddlebag]),
        new("rare-dyes", "Rare dyes", [CuratedTarget.Saddlebag, CuratedTarget.FutureMarketRetainer, CuratedTarget.MainInventory]),
        new("dyes-glam", "Dyes and glamour supplies", [CuratedTarget.MainInventory, CuratedTarget.Saddlebag]),
        new("rng", "RNG redeemables", [CuratedTarget.Saddlebag, CuratedTarget.Retainer, CuratedTarget.PremiumSaddlebag]),
        new("gc-ticket", "Grand Company Teleport Tickets", [CuratedTarget.MainInventory]),
        new("dungeon-gear", "Green dungeon gear", [CuratedTarget.GrandCompanyReview]),
        new("accessories", "Green and blue accessories", [CuratedTarget.GrandCompanyReview]),
        new("duplicate-glam", "Owned or registered level 1 glamour", [CuratedTarget.MarketReview, CuratedTarget.DesynthReview, CuratedTarget.FutureMarketRetainer, CuratedTarget.MainInventory]),
        new("staple-items", "Staple Items", [CuratedTarget.MainInventory]),
        new("grade3-wheels", "Grade 3 Company Wheels", [CuratedTarget.Saddlebag]),
        new("potsherds", "Potsherds", [CuratedTarget.Saddlebag]),
        new("deep-pots", "Deep Dungeon potions", [CuratedTarget.Saddlebag, CuratedTarget.MainInventory]),
        new("old-medicine", "Old-content tinctures and gemdraughts", [CuratedTarget.NpcSaleReview, CuratedTarget.OldContentRetainer]),
        new("field-materials", "Field Operations materials", [CuratedTarget.FieldOperationsRetainer, CuratedTarget.OldContentRetainer]),
        new("top-food", "Highest item-level food", [CuratedTarget.MainInventory]),
        new("top-medicine", "Highest item-level medicine", [CuratedTarget.MainInventory]),
        new("tokens", "Tokens and tickets", [CuratedTarget.PremiumSaddlebag, CuratedTarget.Saddlebag, CuratedTarget.LastRetainer]),
    ];

    public const uint CeremonyInvitationItemId = 8699;

    public static bool IsCeremonyInvitation(ItemMetadata metadata)
    {
        if (metadata.ItemId == CeremonyInvitationItemId) return true;
        var n = metadata.Name;
        return n.Contains("Ceremony Invitation", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Invitation to Ceremony", StringComparison.OrdinalIgnoreCase);
    }

    // Ceremony Invitation stores its ceremony date in the first materia slot:
    // bits 0-4 = day, bits 5-8 = month, bits 9-15 = year offset from 2023.
    // Fixture data from the local RetainerMaid inventory database confirms this
    // packed layout for item 8699. Do not use generic timestamp guesses.
    public const int CeremonyDateYearBase = 2023;

    public static bool TryGetCeremonyDate(ItemStack stack, out DateTimeOffset date)
    {
        date = default;
        if (stack.ItemId != CeremonyInvitationItemId || stack.MateriaIds.Length == 0) return false;

        var packed = stack.MateriaIds[0];
        var day = packed & 0x1F;
        var month = (packed >> 5) & 0xF;
        var year = (packed >> 9) + CeremonyDateYearBase;
        if (month is < 1 or > 12 || day < 1) return false;
        if (day > DateTime.DaysInMonth(year, month)) return false;

        date = new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero);
        return true;
    }

    public static bool IsInvitationExpired(ItemStack stack, ItemMetadata metadata, DateTimeOffset nowUtc, bool confirmedExpired = false)
    {
        if (!IsCeremonyInvitation(metadata)) return false;
        if (TryGetCeremonyDate(stack, out var ceremonyDate)) return ceremonyDate.Date < nowUtc.UtcDateTime.Date;
        return confirmedExpired;
    }

    public static string? Match(ItemMetadata m, CuratedArrangementSettings settings, uint highestFood, uint highestMedicine,
        bool ownedOrRegistered, bool confirmedExpired = false)
    {
        if (!settings.Enabled) return null;
        var n = m.Name;
        bool Has(params string[] words) => words.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase));
        bool IsName(params string[] names) => names.Any(name => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        bool Category(string value) => string.Equals(m.UiCategoryName, value, StringComparison.OrdinalIgnoreCase);
        var expired = Has("Expired Ceremony Invitation", "Expired Invitation to Ceremony")
            || confirmedExpired && Has("Ceremony Invitation", "Invitation to Ceremony");
        var invitation = Has("Ceremony Invitation", "Invitation to Ceremony");
        var dye = Category("Dye")
            || string.Equals(m.SearchCategoryName, "Dyes", StringComparison.OrdinalIgnoreCase)
            || n.EndsWith(" Dye", StringComparison.OrdinalIgnoreCase);
        var isTravelTicket = Has("Aetheryte Ticket", "Aetherite Ticket", "Teleport Ticket", "Teleportation Ticket");
        var isGcName = Has("Grand Company", "Twin Adder", "Immortal Flames", "Maelstrom");
        var gcTicket = isTravelTicket && isGcName;
        var accessory = Category("Earrings") || Category("Ring") || Category("Necklace") || Category("Bracelets");
        var oldMedicine = Has("Tincture", "Gemdraught") && m.ItemLevel > 0 && m.ItemLevel <= settings.OldContentMaxItemLevel;
        foreach (var rule in Definitions)
            if (settings.FindPreference(rule.Id) is { Enabled: true } preference && preference.ItemIds.Contains(m.ItemId))
                return rule.Id;
        foreach (var rule in Definitions)
        {
            if (settings.FindPreference(rule.Id)?.Enabled == false) continue;
            var match = rule.Id switch
            {
                "expired-invitations" => expired,
                "invitations" => invitation && !expired,
                "rare-dyes" => dye && m.Rarity > 1,
                "dyes-glam" => Has("Terebinth", "Glamour Prism", "Glamour Dispeller", "Standard Spectrum", "Wide Spectrum"),
                "top-food" => IsMeal(m) && highestFood > 0 && m.ItemLevel == highestFood,
                "top-medicine" => Category("Medicine") && !oldMedicine && highestMedicine > 0 && m.ItemLevel == highestMedicine,
                "rng" => Has("Ancient Record", "Venture Coffer", "Deep Dungeon Sack", "Lockbox"),
                "tokens" => !gcTicket && !isTravelTicket && (Category("Miscellany") || Category("Other")) && Has("Token", "Ticket"),
                "gc-ticket" => gcTicket,
                "dungeon-gear" => m.IsEquippable && m.Rarity == 2 && m.IsUntradable && !accessory && m.EquipLevel > 1 && m.ItemLevel != 1 && !m.IsCraftableResult,
                "accessories" => accessory && m.IsEquippable && m.Rarity is 2 or 3 && m.EquipLevel > 1 && m.ItemLevel != 1 && !m.IsCraftableResult
                    && !(m.Rarity == 3 && (m.IsDyeable || m.Name.StartsWith("Augmented ", StringComparison.OrdinalIgnoreCase))),
                "duplicate-glam" => m.IsEquippable && m.EquipLevel == 1 && ownedOrRegistered,
                "staple-items" => IsName("Phoenix Down", "Grade 8 Dark Matter", "Superior Spiritbond Potion"),
                "grade3-wheels" => Has("Grade 3 Wheel"),
                "potsherds" => Has("Potsherd"),
                "deep-pots" => Has("Sustaining Potion", "Empyrean Potion", "Orthos Potion", "Heaven-on-High Potion"),
                "old-medicine" => oldMedicine,
                "field-materials" => !m.IsEquippable && StorageGroupResolver.ResolveFieldOperationFamily(m) != FieldOperationFamily.None,
                _ => false,
            };
            if (match) return rule.Id;
        }
        return null;
    }

    public static IReadOnlyList<CuratedTarget> Targets(string id, CuratedArrangementSettings settings)
    {
        var allowed = Definitions.First(r => r.Id == id).Targets;
        var preferred = settings.FindPreference(id)?.Targets;
        if (preferred is null) return allowed;
        var filtered = preferred.Where(allowed.Contains).Distinct().ToList();
        return filtered.Count == 0 ? allowed : filtered;
    }

    public static bool IsMeal(ItemMetadata m)
        => string.Equals(m.UiCategoryName, "Meal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.SearchCategoryName, "Meals", StringComparison.OrdinalIgnoreCase);

    public static (uint Food, uint Medicine) HighestLevels(IEnumerable<ItemMetadata> items)
    {
        var list = items.ToList();
        var highestFood = list.Where(IsMeal).Select(m => m.ItemLevel).DefaultIfEmpty(0u).Max();
        var highestMedicine = list.Where(m => string.Equals(m.UiCategoryName, "Medicine", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.ItemLevel).DefaultIfEmpty(0u).Max();
        return (highestFood, highestMedicine);
    }

    public static bool IsReview(CuratedTarget target) => target is CuratedTarget.GrandCompanyReview
        or CuratedTarget.MarketReview or CuratedTarget.DesynthReview
        or CuratedTarget.NpcSaleReview or CuratedTarget.DiscardReview;

    public static bool IsMarketWorthy(
        ItemStack stack,
        ItemMetadata meta,
        MarketPriceEvaluation? price,
        RuleSettings? ruleSettings = null)
    {
        if (!ItemTradeability.CanSellOnMarket(stack, meta)) return false;
        if (price is not { Reliability: MarketDataReliability.Fresh or MarketDataReliability.Cached, Record: not null })
            return false;
        var unitPrice = price.Record.GetPreferredUnitPrice(stack.IsHq);
        if (!unitPrice.HasValue) return false;

        var rules = ruleSettings ?? new RuleSettings();
        var netUnitPrice = unitPrice.Value * (1.0 - rules.MarketTaxRate);
        var velocity = price.Record.EffectiveVelocity;
        return netUnitPrice >= rules.MinMarketPriceGil
            && velocity >= rules.MinSaleVelocityPerDay
            && netUnitPrice > meta.VendorSellPrice;
    }

    public static bool CanSuggest(CuratedTarget target, ItemStack stack, ItemMetadata meta,
        CharacterInventoryState state, PlanningSettings settings,
        MarketPriceEvaluation? price = null, RuleSettings? ruleSettings = null, DispositionDecision? decision = null)
        => target switch
        {
            CuratedTarget.MarketReview => price is not null
                ? IsMarketWorthy(stack, meta, price, ruleSettings)
                : decision is not null
                    && ItemTradeability.CanSellOnMarket(stack, meta)
                    && decision.Classification.HasTag(ClassificationTags.MarketableNow),
            CuratedTarget.DesynthReview => CanSuggestDesynth(stack, meta, price, ruleSettings, decision),
            CuratedTarget.NpcSaleReview => meta.VendorSellPrice > 0,
            CuratedTarget.DiscardReview => state.Containers.Select(c => c.Snapshot)
                .Where(c => DesiredLayoutService.IsPlannerInventory(c, settings))
                .Sum(c => Math.Max(0, c.Capacity - c.Items.Count)) <= settings.Curated.TightSpaceFreeSlots,
            _ => true,
        };

    private static bool CanSuggestDesynth(
        ItemStack stack,
        ItemMetadata meta,
        MarketPriceEvaluation? price,
        RuleSettings? ruleSettings,
        DispositionDecision? decision)
    {
        if (meta.DesynthLevel == 0) return false;
        if (!ItemTradeability.CanSellOnMarket(stack, meta)) return true;

        if (price is not null)
        {
            return price.Reliability is MarketDataReliability.Fresh or MarketDataReliability.Cached
                && price.Record?.GetPreferredUnitPrice(stack.IsHq).HasValue == true
                && !IsMarketWorthy(stack, meta, price, ruleSettings);
        }

        return decision is not null
            && !decision.Classification.HasTag(ClassificationTags.MarketableNow)
            && !decision.Classification.HasTag(ClassificationTags.Unknown);
    }

    public static CuratedTarget? ReviewTarget(string rule, ItemStack stack, ItemMetadata meta,
        CharacterInventoryState state, PlanningSettings settings,
        MarketPriceEvaluation? price = null, RuleSettings? ruleSettings = null, DispositionDecision? decision = null)
    {
        var containers = state.Containers.Select(c => c.Snapshot).ToDictionary(c => c.ContainerId, StringComparer.Ordinal);
        foreach (var target in Targets(rule, settings.Curated))
        {
            if (IsReview(target))
            {
                if (CanSuggest(target, stack, meta, state, settings, price, ruleSettings, decision)) return target;
            }
            else if (ResolveContainers(target, state, settings).Any(id =>
                id == stack.ContainerId || containers[id].Items.Count < containers[id].Capacity))
                return null;
        }
        return null;
    }

    public static IEnumerable<string> ResolveContainers(CuratedTarget target, CharacterInventoryState state, PlanningSettings settings)
    {
        var available = ContainerOrdering.OrderContainers(
            state.Containers.Select(c => c.Snapshot).Where(c => DesiredLayoutService.IsPlannerInventory(c, settings))).ToList();
        var retainers = ContainerOrdering.OrderRetainersOldestFirst(available);
        return target switch
        {
            CuratedTarget.MainInventory => available.Where(c => c.Type == ContainerType.PlayerInventory).Select(c => c.ContainerId),
            CuratedTarget.Saddlebag => available.Where(c => c.Type == ContainerType.Saddlebag).Select(c => c.ContainerId),
            CuratedTarget.PremiumSaddlebag => available.Where(c => c.Type == ContainerType.PremiumSaddlebag).Select(c => c.ContainerId),
            CuratedTarget.Retainer => retainers.Select(c => c.ContainerId),
            CuratedTarget.LastRetainer => retainers.TakeLast(1).Select(c => c.ContainerId),
            CuratedTarget.LastPaidRetainer => retainers.Where((c, i) => c.IsPaidRetainer ?? i >= 2).TakeLast(1).Select(c => c.ContainerId),
            CuratedTarget.OldContentRetainer or CuratedTarget.FieldOperationsRetainer
                => settings.Curated.RetainerTargets.TryGetValue(target, out var id) && retainers.Any(c => c.ContainerId == id) ? [id] : [],
            CuratedTarget.FutureMarketRetainer
                => settings.Curated.RetainerTargets.TryGetValue(target, out var marketId) && retainers.Any(c => c.ContainerId == marketId)
                    ? [marketId]
                    : retainers
                        .Where(c => settings.RetainerRoles.TryGetValue(c.ContainerId, out var role)
                            && (role.PreferredStorageGroups.Contains(StorageGroup.MarketStaging)
                                || role.SecondaryStorageGroups.Contains(StorageGroup.MarketStaging)
                                || role.PreferredDispositions.Contains(ItemDisposition.PrepareForMarketBoard)))
                        .Select(c => c.ContainerId),
            _ => [],
        };
    }
}
