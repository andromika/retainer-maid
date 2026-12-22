using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Intelligence;

public sealed class AdvisoryContext
{
    public ReorganizationPlan? Plan { get; init; }
    public PlanningSettings? PlanningSettings { get; init; }
    public StorageGroupSettings? StorageGroups { get; init; }
    public ReacquisitionSettings? Reacquisition { get; init; }
    public RuleSettings? Rules { get; init; }
    public IReadOnlyDictionary<string, StackLayoutOverride>? StackOverrides { get; init; }
}

public interface IAdvisoryService
{
    IReadOnlyList<AdvisoryRecommendation> GenerateAdvisories(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        OwnershipAnalysisResult? ownership,
        AdvisoryContext? context = null);
}

/// <summary>
/// Generates only high-signal, directly actionable recommendations:
/// Market Board deals, NPC sales (including bad-deal low-qty craft mats),
/// Grand Company turn-ins, Doman Enclave deals, trash gear (desynth/sell),
/// Armoire storage, unregistered Triple Triad cards, and duplicate weapon/armor coffers.
/// </summary>
public sealed class AdvisoryService : IAdvisoryService
{
    private const uint TripleTriadCardActionType = 3357;
    private const int MaxLowQtyCraftMat = 10;
    private const long HighStackMarketDealMinGil = 10_000;
    private const double HighStackMarketDealMinVelocity = 1.0;

    private readonly DestructiveActionSafetyService _safetyService = new();

    public IReadOnlyList<AdvisoryRecommendation> GenerateAdvisories(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        OwnershipAnalysisResult? ownership,
        AdvisoryContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(prices);
        ArgumentNullException.ThrowIfNull(dispositions);

        var recommendations = new List<AdvisoryRecommendation>();
        var allItems = state.Containers
            .Where(c => c.Snapshot.Type is not (ContainerType.Armoire or ContainerType.GlamourDresser))
            .SelectMany(c => c.Snapshot.Items)
            .ToList();

        var metadataById = metadataService.GetItemMetadataBatch(allItems.Select(i => i.ItemId).Distinct());
        var ruleSettings = context?.Rules ?? new RuleSettings();
        var groupSettings = context?.StorageGroups;
        var reacquisition = context?.Reacquisition ?? ruleSettings.Reacquisition;

        var levels = CuratedArrangementRules.HighestLevels(metadataById.Values);
        var totalQtyByItemId = allItems
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var stackCountByItemId = allItems
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Count());

        foreach (var containerEntry in state.Containers)
        {
            var container = containerEntry.Snapshot;
            if (container.Type is ContainerType.Armoire
                or ContainerType.GlamourDresser
                or ContainerType.Equipped
                or ContainerType.RetainerEquipped
                or ContainerType.RetainerMarket)
            {
                continue;
            }

            foreach (var item in container.Items)
            {
                if (!metadataById.TryGetValue(item.ItemId, out var meta))
                {
                    continue;
                }

                var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                var itemName = string.IsNullOrWhiteSpace(meta.Name) ? $"Item #{item.ItemId}" : meta.Name;
                dispositions.TryGetValue(slotKey, out var decision);
                OwnershipAssessment? own = null;
                ownership?.AssessmentsBySlotKey.TryGetValue(slotKey, out own);

                var isInGearset = own?.Evidences.Any(e =>
                    e.Source is OwnershipSource.Equipped or OwnershipSource.Gearset
                    && e.Status == OwnershipStatus.Owned) == true;
                var isProtected = isInGearset
                    || decision?.Action == ItemDisposition.OffLimits
                    || decision?.Classification.HasTag(ClassificationTags.Protected) == true
                    || decision?.Classification.HasTag(ClassificationTags.OffLimits) == true
                    || own?.Flags.HasFlag(OwnershipFlags.Protected) == true
                    || context?.StackOverrides?.GetValueOrDefault(slotKey)?.IsProtectedOverride == true
                    || ProtectionCatalog.Evaluate(item.ItemId, meta, ruleSettings.ProtectedItems) != ProtectionKind.None;

                var group = StorageGroupResolver.Resolve(
                    item.ItemId,
                    itemName,
                    meta.UiCategoryName,
                    meta.IsEquippable,
                    groupSettings,
                    meta.SearchCategoryName,
                    meta.ExchangesForDyeableGear);

                // 1. Unregistered Triple Triad cards (use to register).
                if (meta.ItemActionType == TripleTriadCardActionType
                    && own?.Evidences.Any(e =>
                        e.Source == OwnershipSource.UnlockState
                        && e.Status == OwnershipStatus.NotOwned
                        && e.Confidence == OwnershipConfidence.Verified) == true)
                {
                    var detail = item.Quantity > 1 ? $"x{item.Quantity} · Not registered" : "Not registered";
                    var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "Card List", "None", 0, detail);
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.UnregisteredTripleTriad,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Register",
                        Reason = "Unregistered Triple Triad cards can be used to add them to your collection.",
                        DiagnosticExplanation = "Verified UnlockState=NotOwned for Triple Triad Card (ItemAction 3357).",
                        EstimatedBenefit = "Frees 1 slot",
                        StorageGroup = group,
                        DestinationContainerName = "Card List",
                        SlotsFreed = 1,
                        IsSlotImpactKnown = true,
                        FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                        FreesRetainerSlots = container.Type == ContainerType.Retainer,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.Informational,
                    });
                    continue;
                }

                // 2. Armoire-eligible items not yet stored in the Armoire.
                if (meta.IsArmoireEligible
                    && !isInGearset
                    && own?.Evidences.Any(e => e.Source == OwnershipSource.Armoire && e.Status == OwnershipStatus.Owned) != true)
                {
                    var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "Armoire", "None", 0, "Not in Armoire");
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.Armoire,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Send to Armoire",
                        Reason = "Store Armoire-eligible items in the Armoire to free up bag and retainer space.",
                        DiagnosticExplanation = "Armoire-eligible item; Cabinet state not confirmed as stored.",
                        EstimatedBenefit = "Frees 1 slot",
                        StorageGroup = group,
                        DestinationContainerName = "Armoire",
                        SlotsFreed = 1,
                        IsSlotImpactKnown = true,
                        FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                        FreesRetainerSlots = container.Type == ContainerType.Retainer,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.Informational,
                    });
                    continue;
                }

                // 3. Duplicate weapon / armor coffers.
                if (ItemSupercategoryResolver.IsGearCoffer(meta)
                    && context?.StackOverrides?.GetValueOrDefault(slotKey)?.IsProtectedOverride != true
                    && totalQtyByItemId.GetValueOrDefault(item.ItemId) > 1)
                {
                    var totalCopies = totalQtyByItemId[item.ItemId];
                    var detail = $"{totalCopies} copies owned";
                    var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "Open / Turn In", "None", 0, detail);
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.DuplicateCoffers,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Review Duplicates",
                        Reason = "You have duplicate weapon or armor coffers taking up extra storage slots.",
                        DiagnosticExplanation = $"Gear coffer with {totalCopies} total copies across containers.",
                        EstimatedBenefit = "Frees duplicate slots",
                        StorageGroup = group,
                        DestinationContainerName = "Open / Turn In",
                        SlotsFreed = 0,
                        IsSlotImpactKnown = false,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.SafeToReview,
                    });
                    continue;
                }

                if (isProtected || meta.IsIndisposable)
                {
                    continue;
                }

                prices.TryGetValue(item.ItemId, out var priceEval);
                if (!ItemTradeability.CanSellOnMarket(item, meta))
                {
                    priceEval = null;
                }

                var isGoodMarketDeal = IsGoodMarketBoardDeal(
                    item, meta, priceEval, ruleSettings,
                    out var mbUnitPrice, out var mbNetTotalGil, out var mbVelocity);

                // Check curated rules for duplicate Lv1 glamour and old-content NPC sale.
                CuratedTarget? curatedReview = null;
                if (context?.PlanningSettings is { Curated.Enabled: true } planning)
                {
                    var owned = stackCountByItemId.GetValueOrDefault(item.ItemId) > 1
                        || own?.Flags.HasFlag(OwnershipFlags.AlreadyOwned) == true
                        || own?.Evidences.Any(e => e.Status == OwnershipStatus.Owned
                            && e.Source is OwnershipSource.Armoire or OwnershipSource.GlamourDresser) == true
                        || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
                    var expiredInvitation = CuratedArrangementRules.IsInvitationExpired(
                        item, meta, DateTimeOffset.UtcNow, planning.Curated.IsExpired(state.CharacterContentId, slotKey));
                    var rule = CuratedArrangementRules.Match(meta, planning.Curated, levels.Food, levels.Medicine, owned, expiredInvitation);
                    if (rule is not null)
                    {
                        curatedReview = CuratedArrangementRules.ReviewTarget(
                            rule, item, meta, state, planning, priceEval, ruleSettings, decision);
                    }
                }

                // 4. Good deals for Doman Enclave (2x vendor price, not beaten by Market Board).
                if (IsDomanEnclaveGoodDeal(item, meta, priceEval, decision, ruleSettings, out var domanGil))
                {
                    var assessment = _safetyService.Evaluate(
                        DestructiveActionKind.DomanEnclave, item, container, meta, own, decision, null, ruleSettings, reacquisition);
                    if (assessment.IsAllowed)
                    {
                        var detail = item.Quantity > 1
                            ? $"x{item.Quantity} · 2x Doman: {domanGil:N0}g"
                            : $"2x Doman: {domanGil:N0}g";
                        var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "Doman Enclave", "None", domanGil, detail);
                        recommendations.Add(new AdvisoryRecommendation
                        {
                            Category = AdvisoryCategory.DomanEnclave,
                            SlotKey = slotKey,
                            ItemId = item.ItemId,
                            ItemName = itemName,
                            Quantity = item.Quantity,
                            ContainerId = container.ContainerId,
                            ContainerName = container.DisplayName,
                            SuggestedAction = "Donate (2x Gil)",
                            Reason = "Donate these commodities to the Doman Enclave for double NPC gil value.",
                            DiagnosticExplanation = assessment.DiagnosticDetails,
                            EstimatedBenefit = $"{domanGil:N0}g (2x NPC)",
                            StorageGroup = group,
                            DestinationContainerName = "Doman Enclave",
                            SlotsFreed = 1,
                            IsSlotImpactKnown = true,
                            FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                            FreesRetainerSlots = container.Type == ContainerType.Retainer,
                            AffectedStacks = [stack],
                            SafetyStatus = ToSafetyStatus(assessment.Status),
                            IsDisposalSuggestion = true,
                            EstimatedGil = domanGil,
                        });
                        continue;
                    }
                }

                var armouryGearsetsSafe = container.Type != ContainerType.ArmouryChest
                    || ownership is null
                    || ownership.GearsetsLoaded;

                // 5. Trash gear: grey gear (Rarity 1, IL > 1) with no gearset -> Desynth or Sell.
                if (armouryGearsetsSafe
                    && (DispositionService.IsGrayNonGlamArmouryGear(item, meta, ruleSettings.ProtectedItems)
                        || curatedReview == CuratedTarget.DesynthReview))
                {
                    var canDesynth = meta.DesynthLevel > 0;
                    var canVendor = meta.VendorSellPrice > 0;
                    var vendorGil = (long)meta.VendorSellPrice * item.Quantity;
                    var detail = (canDesynth, canVendor) switch
                    {
                        (true, true) => $"Desynth Lv {meta.DesynthLevel} or {vendorGil:N0}g NPC",
                        (true, false) => $"Desynth Lv {meta.DesynthLevel}",
                        _ => $"{vendorGil:N0}g NPC",
                    };
                    var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "Desynth / NPC", "None", vendorGil, detail);
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.Desynthesis,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Desynth or Sell",
                        Reason = "Unassigned grey gear (not in any gearset) can be desynthesized or sold to an NPC.",
                        DiagnosticExplanation = $"Trash gear (Rarity {meta.Rarity}, IL {meta.ItemLevel}, Desynth {meta.DesynthLevel}, Vendor {meta.VendorSellPrice:N0}g).",
                        EstimatedBenefit = detail,
                        StorageGroup = group,
                        DestinationContainerName = "Desynth / NPC",
                        SlotsFreed = 1,
                        IsSlotImpactKnown = true,
                        FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                        FreesRetainerSlots = container.Type == ContainerType.Retainer,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.SafeToReview,
                        IsDisposalSuggestion = true,
                        EstimatedGil = vendorGil,
                    });
                    continue;
                }

                // 6. Grand Company Turn-In: non-gearset green/blue gear & accessories (unless a strong MB deal).
                if (armouryGearsetsSafe
                    && !isGoodMarketDeal
                    && (IsGrandCompanyTurnInCandidate(item, meta) || curatedReview == CuratedTarget.GrandCompanyReview))
                {
                    var detail = $"IL {meta.ItemLevel} {(meta.Rarity == 3 ? "Blue" : "Green")} gear";
                    var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "GC Expert Delivery", "None", 0, detail);
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.GrandCompanyExpertDelivery,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Turn In (GC)",
                        Reason = "Turn in unassigned green and blue gear at your Grand Company for Company Seals.",
                        DiagnosticExplanation = $"GC Expert Delivery candidate (Rarity {meta.Rarity}, IL {meta.ItemLevel}).",
                        EstimatedBenefit = "GC Seals · frees 1 slot",
                        StorageGroup = group,
                        DestinationContainerName = "GC Expert Delivery",
                        SlotsFreed = 1,
                        IsSlotImpactKnown = true,
                        FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                        FreesRetainerSlots = container.Type == ContainerType.Retainer,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.SafeToReview,
                        IsDisposalSuggestion = true,
                    });
                    continue;
                }

                // 7. Good deals on Market Board (items in retainers, tradable duplicates, or curated market reviews).
                var isTradableDuplicate = own?.Flags.HasFlag(OwnershipFlags.TradableDuplicate) == true
                    || decision?.Classification.HasTag(ClassificationTags.TradableDuplicate) == true;
                if (isGoodMarketDeal
                    && (container.Type == ContainerType.Retainer
                        || isTradableDuplicate
                        || curatedReview == CuratedTarget.MarketReview))
                {
                    var detail = item.Quantity > 1
                        ? $"x{item.Quantity} · ~{mbNetTotalGil:N0}g ({mbUnitPrice:N0}g ea)"
                        : $"~{mbNetTotalGil:N0}g MB";
                    var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "Market Board", "None", mbNetTotalGil, detail);
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.MarketBoardDeal,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Sell on MB",
                        Reason = "High-value or fast-selling items in your retainers and storage are good deals on the Market Board.",
                        DiagnosticExplanation = $"MB deal: {mbUnitPrice:N0}g unit, {mbVelocity:0.0}/day velocity, net stack ~{mbNetTotalGil:N0}g.",
                        EstimatedBenefit = $"~{mbNetTotalGil:N0}g MB",
                        StorageGroup = group,
                        DestinationContainerName = "Market Board",
                        SlotsFreed = 1,
                        IsSlotImpactKnown = true,
                        FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                        FreesRetainerSlots = container.Type == ContainerType.Retainer,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.SafeToReview,
                        IsDisposalSuggestion = true,
                        EstimatedGil = mbNetTotalGil,
                    });
                    continue;
                }

                // 8. Sell to NPC: NPC sale candidates, curated NPC sales, and bad-deal low-qty craft mats.
                var isBadCraftMat = IsBadMarketDealLowQtyCraftMat(item, meta, priceEval, ruleSettings, out var craftMatDetail);
                if (meta.VendorSellPrice > 0
                    && (decision?.Action == ItemDisposition.PrepareForNpcSale
                        || curatedReview == CuratedTarget.NpcSaleReview
                        || isBadCraftMat))
                {
                    var assessment = _safetyService.Evaluate(
                        DestructiveActionKind.NpcSale, item, container, meta, own, decision, null, ruleSettings, reacquisition);
                    if (assessment.IsAllowed)
                    {
                        var vendorGil = (long)meta.VendorSellPrice * item.Quantity;
                        var detail = craftMatDetail ?? (item.Quantity > 1
                            ? $"x{item.Quantity} · {vendorGil:N0}g NPC"
                            : $"{vendorGil:N0}g NPC");
                        var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, "NPC Vendor", "None", vendorGil, detail);
                        recommendations.Add(new AdvisoryRecommendation
                        {
                            Category = AdvisoryCategory.NpcSale,
                            SlotKey = slotKey,
                            ItemId = item.ItemId,
                            ItemName = itemName,
                            Quantity = item.Quantity,
                            ContainerId = container.ContainerId,
                            ContainerName = container.DisplayName,
                            SuggestedAction = "Sell to NPC",
                            Reason = "Low-value items and low-quantity crafting materials with poor Market Board value can be sold to an NPC.",
                            DiagnosticExplanation = isBadCraftMat
                                ? $"Bad MB deal low-qty crafting mat: {craftMatDetail}"
                                : assessment.DiagnosticDetails,
                            EstimatedBenefit = $"{vendorGil:N0}g NPC",
                            StorageGroup = group,
                            DestinationContainerName = "NPC Vendor",
                            SlotsFreed = 1,
                            IsSlotImpactKnown = true,
                            FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                            FreesRetainerSlots = container.Type == ContainerType.Retainer,
                            AffectedStacks = [stack],
                            SafetyStatus = ToSafetyStatus(assessment.Status),
                            IsDisposalSuggestion = true,
                            EstimatedGil = vendorGil,
                        });
                    }
                }
            }
        }

        return recommendations
            .OrderBy(r => r.Category)
            .ThenByDescending(r => r.EstimatedGil)
            .ThenBy(r => r.ItemName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsDomanEnclaveGoodDeal(
        ItemStack item,
        ItemMetadata meta,
        MarketPriceEvaluation? priceEval,
        DispositionDecision? decision,
        RuleSettings ruleSettings,
        out long estimatedDomanGil)
    {
        estimatedDomanGil = 0;
        if (meta.VendorSellPrice == 0)
        {
            return false;
        }

        var isExplicitCommodity = meta.Name.Contains("Allagan ", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Clear Demimateria", StringComparison.OrdinalIgnoreCase)
            || ruleSettings.CommodityItemIds.Contains(item.ItemId)
            || decision?.Classification.HasTag(ClassificationTags.DomanEnclaveCandidate) == true;

        var isHighVendorNpcSale = meta.VendorSellPrice >= ruleSettings.MinCommodityVendorValue
            && !meta.IsEquippable
            && !meta.IsCraftingIngredient
            && decision?.Action == ItemDisposition.PrepareForNpcSale;

        if (!isExplicitCommodity && !isHighVendorNpcSale)
        {
            return false;
        }

        // If tradable and MB net price beats the 2x Doman payout, it's better sold on MB.
        var domanUnitGil = (double)meta.VendorSellPrice * 2.0;
        if (ItemTradeability.CanSellOnMarket(item, meta)
            && priceEval is { Reliability: MarketDataReliability.Fresh or MarketDataReliability.Cached, Record: not null }
            && priceEval.Record.GetPreferredUnitPrice(item.IsHq) is { } unitPrice)
        {
            var netUnit = unitPrice * (1.0 - ruleSettings.MarketTaxRate);
            if (netUnit > domanUnitGil)
            {
                return false;
            }
        }

        estimatedDomanGil = (long)meta.VendorSellPrice * 2 * item.Quantity;
        return estimatedDomanGil > 0;
    }

    private static bool IsGrandCompanyTurnInCandidate(ItemStack item, ItemMetadata meta)
    {
        if (!meta.IsEquippable
            || meta.Rarity is not (2 or 3)
            || meta.EquipLevel <= 1
            || meta.ItemLevel <= 1
            || meta.IsArmoireEligible
            || item.Flags.HasFlag(ItemFlags.Relic))
        {
            return false;
        }

        if (string.Equals(item.SubContainerKey, SlotLinearMapper.ArmourySoulCrystalKey, StringComparison.Ordinal)
            || string.Equals(meta.UiCategoryName, "Soul Crystal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !ProtectedRuleEvaluator.IsModifiedEquipment(item, meta);
    }

    private static bool IsGoodMarketBoardDeal(
        ItemStack item,
        ItemMetadata meta,
        MarketPriceEvaluation? priceEval,
        RuleSettings ruleSettings,
        out int unitPrice,
        out long netTotalGil,
        out double velocity)
    {
        unitPrice = 0;
        netTotalGil = 0;
        velocity = 0;

        if (!ItemTradeability.CanSellOnMarket(item, meta)
            || priceEval is not { Reliability: MarketDataReliability.Fresh or MarketDataReliability.Cached, Record: not null })
        {
            return false;
        }

        var preferred = priceEval.Record.GetPreferredUnitPrice(item.IsHq);
        if (!preferred.HasValue || preferred.Value <= 0)
        {
            return false;
        }

        unitPrice = preferred.Value;
        velocity = priceEval.Record.EffectiveVelocity;
        var netUnit = unitPrice * (1.0 - ruleSettings.MarketTaxRate);
        if (netUnit <= meta.VendorSellPrice)
        {
            return false;
        }

        netTotalGil = (long)Math.Round(netUnit * item.Quantity);
        var meetsStandard = netUnit >= ruleSettings.MinMarketPriceGil
            && velocity >= ruleSettings.MinSaleVelocityPerDay;
        var meetsHighStackDeal = netTotalGil >= HighStackMarketDealMinGil
            && velocity >= HighStackMarketDealMinVelocity;

        return meetsStandard || meetsHighStackDeal;
    }

    private static bool IsBadMarketDealLowQtyCraftMat(
        ItemStack item,
        ItemMetadata meta,
        MarketPriceEvaluation? priceEval,
        RuleSettings ruleSettings,
        out string? detail)
    {
        detail = null;
        if (!meta.IsCraftingIngredient
            || item.Quantity <= 0
            || item.Quantity > MaxLowQtyCraftMat
            || meta.VendorSellPrice == 0
            || string.Equals(meta.UiCategoryName, "Crystal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!ItemTradeability.CanSellOnMarket(item, meta)
            || priceEval is not { Reliability: MarketDataReliability.Fresh or MarketDataReliability.Cached, Record: not null })
        {
            return false;
        }

        var unitPrice = priceEval.Record.GetPreferredUnitPrice(item.IsHq);
        if (!unitPrice.HasValue)
        {
            return false;
        }

        var netUnit = unitPrice.Value * (1.0 - ruleSettings.MarketTaxRate);
        var totalNetMb = (long)Math.Round(netUnit * item.Quantity);
        var totalVendor = (long)meta.VendorSellPrice * item.Quantity;
        var velocity = priceEval.Record.EffectiveVelocity;

        var worseThanVendor = netUnit <= meta.VendorSellPrice;
        var lowValueSlowMat = unitPrice.Value <= ruleSettings.MaxNpcTrashMarketPriceGil
            && totalNetMb < ruleSettings.MinMarketPriceGil
            && velocity < ruleSettings.MinSaleVelocityPerDay;

        if (!worseThanVendor && !lowValueSlowMat)
        {
            return false;
        }

        detail = $"x{item.Quantity} · MB ~{totalNetMb:N0}g vs NPC {totalVendor:N0}g";
        return true;
    }

    private static AdvisoryAffectedStack MakeAffectedStack(
        string slotKey,
        ItemStack item,
        string itemName,
        ItemMetadata? meta,
        ContainerSnapshot? source,
        string? destinationName,
        string protectionState,
        long estimatedGil,
        string? detail) => new()
    {
        SlotKey = slotKey,
        ItemId = item.ItemId,
        ItemName = itemName,
        IconId = meta?.IconId,
        Quantity = item.Quantity,
        IsHq = item.IsHq,
        SourceContainerId = item.ContainerId,
        SourceContainerName = source?.DisplayName ?? item.ContainerId,
        DestinationContainerName = destinationName,
        ProtectionState = protectionState,
        EstimatedGil = estimatedGil,
        Detail = detail,
    };

    private static AdvisorySafetyStatus ToSafetyStatus(DestructiveSafetyStatus status) => status switch
    {
        DestructiveSafetyStatus.StoredCopyConfirmed => AdvisorySafetyStatus.StoredCopyConfirmed,
        DestructiveSafetyStatus.ReacquisitionVerified => AdvisorySafetyStatus.ReacquisitionVerified,
        DestructiveSafetyStatus.Protected => AdvisorySafetyStatus.Protected,
        DestructiveSafetyStatus.UnknownOwnership => AdvisorySafetyStatus.UnknownOwnership,
        DestructiveSafetyStatus.UnknownReacquisitionDifficulty => AdvisorySafetyStatus.UnknownReacquisition,
        DestructiveSafetyStatus.RequiresManualReview => AdvisorySafetyStatus.RequiresManualReview,
        _ => AdvisorySafetyStatus.SafeToReview,
    };
}
