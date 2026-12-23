using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Execution;

public sealed class DealAppraisalCandidate
{
    public required string SlotKey { get; init; }
    public required uint ItemId { get; init; }
    public required string ItemName { get; init; }
    public ushort IconId { get; init; }
    public required int Quantity { get; init; }
    public required bool IsHq { get; init; }
    public required byte Rarity { get; init; }
    public required string SourceContainerId { get; init; }
    public required string SourceContainerName { get; init; }
    public required int SourceSlotIndex { get; init; }
    /// <summary>Market unit price for market deals; NPC unit vendor price for NPC deals.</summary>
    public required long UnitGil { get; init; }
    /// <summary>Net market total for market deals; vendor total for NPC deals.</summary>
    public required long TotalGil { get; init; }
    public required string Detail { get; init; }
    public double? VelocityPerDay { get; init; }
    public MarketDataReliability Reliability { get; init; } = MarketDataReliability.Missing;
    public string? MarketScopeName { get; init; }
    public bool IsUntradable { get; init; }
}

public sealed class DealAppraisalResult
{
    public static readonly DealAppraisalResult Empty = new();

    public IReadOnlyList<DealAppraisalCandidate> MarketDeals { get; init; } = [];
    public IReadOnlyList<DealAppraisalCandidate> NpcDeals { get; init; } = [];
    public int ScannedStacks { get; init; }
}

/// <summary>
/// Appraises the whole available inventory for outstandingly good sale deals.
/// Market and NPC deals are evaluated separately and kept strictly selective:
/// staples, useful items, and unregistered rare items are never listed.
/// </summary>
public sealed class DealAppraisalService
{
    // Market deal thresholds: high unit value, real demand, and a clear margin over NPC sale.
    public const long MinMarketNetUnitGil = 20_000;
    public const long MinMarketNetTotalOrUnitGil = 50_000;
    public const double MinMarketVelocityPerDay = 1.0;
    public const double MinMarketToVendorRatio = 3.0;

    // NPC deal thresholds: the vendor must pay an unusually high amount and the market must not clearly beat it.
    public const long MinNpcUnitGil = 500;
    public const long MinNpcTotalGil = 5_000;
    public const double MaxNpcMarketMultiple = 2.0;

    private const uint TripleTriadCardActionType = 3357;

    private readonly DestructiveActionSafetyService _safetyService = new();

    public DealAppraisalResult BuildAppraisal(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        OwnershipAnalysisResult? ownership,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        RuleSettings ruleSettings,
        DateTimeOffset? referenceTimeUtc = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(prices);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(ruleSettings);

        var now = referenceTimeUtc ?? (state.EvaluatedAtUtc != default ? state.EvaluatedAtUtc : DateTimeOffset.UtcNow);
        var marketDeals = new List<DealAppraisalCandidate>();
        var npcDeals = new List<DealAppraisalCandidate>();
        var scanned = 0;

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
                scanned++;
                var meta = metadataService.GetItemMetadata(item.ItemId);
                if (meta is null || meta.IsIndisposable)
                {
                    continue;
                }

                var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                dispositions.TryGetValue(slotKey, out var decision);
                overrides.TryGetValue(item.ItemId, out var userOverride);
                OwnershipAssessment? own = null;
                ownership?.AssessmentsBySlotKey.TryGetValue(slotKey, out own);

                if (!IsAvailableForDeals(item, container, meta, decision, userOverride, own, ruleSettings))
                {
                    continue;
                }

                prices.TryGetValue(item.ItemId, out var priceEval);
                if (!ItemTradeability.CanSellOnMarket(item, meta))
                {
                    priceEval = null;
                }

                var itemName = string.IsNullOrWhiteSpace(meta.Name) ? $"Item #{item.ItemId}" : meta.Name;

                if (TryBuildMarketDeal(item, meta, priceEval, ruleSettings, now, itemName, container, slotKey,
                        out var marketDeal))
                {
                    marketDeals.Add(marketDeal!);
                }

                if (TryBuildNpcDeal(item, container, meta, priceEval, decision, userOverride, own, ruleSettings,
                        itemName, slotKey, out var npcDeal))
                {
                    npcDeals.Add(npcDeal!);
                }
            }
        }

        return new DealAppraisalResult
        {
            MarketDeals = marketDeals
                .OrderByDescending(d => d.TotalGil)
                .ThenBy(d => d.ItemName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            NpcDeals = npcDeals
                .OrderByDescending(d => d.TotalGil)
                .ThenBy(d => d.ItemName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            ScannedStacks = scanned,
        };
    }

    private static bool IsAvailableForDeals(
        ItemStack item,
        ContainerSnapshot container,
        ItemMetadata meta,
        DispositionDecision? decision,
        UserItemOverride? userOverride,
        OwnershipAssessment? own,
        RuleSettings ruleSettings)
    {
        if (userOverride?.IsOffLimits == true
            || decision?.Action == ItemDisposition.OffLimits
            || decision?.Classification.HasTag(ClassificationTags.Protected) == true
            || decision?.Classification.HasTag(ClassificationTags.OffLimits) == true
            || decision?.Classification.HasTag(ClassificationTags.Unknown) == true
            || decision?.Classification.HasTag(ClassificationTags.NeedsReview) == true
            || own?.Flags.HasFlag(OwnershipFlags.Protected) == true
            || ProtectionCatalog.Evaluate(item.ItemId, meta, ruleSettings.ProtectedItems) != ProtectionKind.None)
        {
            return false;
        }

        if (own?.Evidences.Any(e => e.Status == OwnershipStatus.Owned
                && e.Source is OwnershipSource.Equipped or OwnershipSource.Gearset) == true)
        {
            return false;
        }

        if (container.Type == ContainerType.RetainerMarket)
        {
            return false;
        }

        // Avoid useful items and staples.
        if (ruleSettings.ImmediatelyUsefulItemIds.Contains(item.ItemId)
            || ruleSettings.EssentialItemIds.Contains(item.ItemId)
            || ruleSettings.ActiveGoalItemIds.Contains(item.ItemId)
            || ruleSettings.CommodityItemIds.Contains(item.ItemId)
            || ruleSettings.ImmediatelyUsefulUiCategories.Contains(meta.UiCategoryName)
            || string.Equals(meta.UiCategoryName, "Crystal", StringComparison.OrdinalIgnoreCase)
            || decision?.Classification.HasTag(ClassificationTags.ImmediatelyUseful) == true
            || decision?.Classification.HasTag(ClassificationTags.ActiveGoal) == true
            || decision?.Classification.HasTag(ClassificationTags.ShortTermUseful) == true
            || decision?.Classification.HasTag(ClassificationTags.Commodity) == true
            || decision?.Classification.HasTag(ClassificationTags.DomanEnclaveCandidate) == true)
        {
            return false;
        }

        // Avoid unregistered rare (collectible / Armoire / card) items.
        if (IsUnregisteredRare(meta, decision, own))
        {
            return false;
        }

        return true;
    }

    private static bool IsUnregisteredRare(
        ItemMetadata meta,
        DispositionDecision? decision,
        OwnershipAssessment? own)
    {
        if (meta.Rarity < 2)
        {
            return false;
        }

        var isCollectionItem = meta.IsArmoireEligible
            || meta.ItemActionType == TripleTriadCardActionType
            || string.Equals(meta.UiCategoryName, "Triple Triad Card", StringComparison.OrdinalIgnoreCase)
            || string.Equals(meta.UiCategoryName, "Minion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(meta.UiCategoryName, "Mount", StringComparison.OrdinalIgnoreCase)
            || string.Equals(meta.UiCategoryName, "Orchestrion Roll", StringComparison.OrdinalIgnoreCase)
            || decision?.Classification.HasTag(ClassificationTags.ArmoireEligible) == true
            || decision?.Classification.HasTag(ClassificationTags.UnownedCollectible) == true;
        if (!isCollectionItem)
        {
            return false;
        }

        var registered = own?.Evidences.Any(e => e.Status == OwnershipStatus.Owned
                && e.Source is OwnershipSource.Armoire or OwnershipSource.GlamourDresser or OwnershipSource.UnlockState) == true
            || decision?.Classification.HasTag(ClassificationTags.TradableDuplicate) == true
            || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
        return !registered;
    }

    private static bool TryBuildMarketDeal(
        ItemStack item,
        ItemMetadata meta,
        MarketPriceEvaluation? priceEval,
        RuleSettings ruleSettings,
        DateTimeOffset now,
        string itemName,
        ContainerSnapshot container,
        string slotKey,
        out DealAppraisalCandidate? candidate)
    {
        candidate = null;
        if (priceEval is not { Reliability: MarketDataReliability.Fresh or MarketDataReliability.Cached, Record: not null })
        {
            return false;
        }

        var record = priceEval.Record;
        if (!record.WasPurchasedWithin(MarketPriceRecord.AdvisorRecentPurchaseWindow, now))
        {
            return false;
        }

        var unitPrice = record.GetEstimatedUnitPrice(item.IsHq);
        if (!unitPrice.HasValue || unitPrice.Value <= 0)
        {
            return false;
        }

        var velocity = record.EffectiveVelocity;
        var netUnit = unitPrice.Value * (1.0 - ruleSettings.MarketTaxRate);
        var netTotal = (long)Math.Round(netUnit * item.Quantity);

        if (netUnit < MinMarketNetUnitGil
            || velocity < MinMarketVelocityPerDay
            || (netUnit < MinMarketNetTotalOrUnitGil && netTotal < MinMarketNetTotalOrUnitGil))
        {
            return false;
        }

        if (meta.VendorSellPrice > 0 && netUnit < meta.VendorSellPrice * MinMarketToVendorRatio)
        {
            return false;
        }

        candidate = new DealAppraisalCandidate
        {
            SlotKey = slotKey,
            ItemId = item.ItemId,
            ItemName = itemName,
            IconId = meta.IconId,
            Quantity = item.Quantity,
            IsHq = item.IsHq,
            Rarity = meta.Rarity,
            SourceContainerId = item.ContainerId,
            SourceContainerName = container.DisplayName,
            SourceSlotIndex = item.SlotIndex,
            UnitGil = unitPrice.Value,
            TotalGil = netTotal,
            VelocityPerDay = velocity,
            Reliability = priceEval.Reliability,
            MarketScopeName = priceEval.ScopeName,
            IsUntradable = false,
            Detail = $"~{unitPrice.Value:N0}g unit  •  {velocity:0.0}/day  •  net ~{netTotal:N0}g",
        };
        return true;
    }

    private bool TryBuildNpcDeal(
        ItemStack item,
        ContainerSnapshot container,
        ItemMetadata meta,
        MarketPriceEvaluation? priceEval,
        DispositionDecision? decision,
        UserItemOverride? userOverride,
        OwnershipAssessment? own,
        RuleSettings ruleSettings,
        string itemName,
        string slotKey,
        out DealAppraisalCandidate? candidate)
    {
        candidate = null;
        if (meta.VendorSellPrice == 0 || meta.Rarity >= 2 || item.IsHq)
        {
            return false;
        }

        var unitVendor = (long)meta.VendorSellPrice;
        var totalVendor = unitVendor * item.Quantity;
        if (unitVendor < MinNpcUnitGil || totalVendor < MinNpcTotalGil)
        {
            return false;
        }

        // The market must not clearly beat the NPC offer, otherwise it is not an NPC deal.
        long? netMarketUnit = null;
        double? marketVelocity = null;
        MarketDataReliability reliability = MarketDataReliability.NonTradable;
        if (priceEval is { Reliability: MarketDataReliability.Fresh or MarketDataReliability.Cached, Record: not null }
            && priceEval.Record.GetEstimatedUnitPrice(item.IsHq) is { } marketUnit)
        {
            netMarketUnit = (long)Math.Round(marketUnit * (1.0 - ruleSettings.MarketTaxRate));
            marketVelocity = priceEval.Record.EffectiveVelocity;
            reliability = priceEval.Reliability;
            if (netMarketUnit.Value > unitVendor * MaxNpcMarketMultiple)
            {
                return false;
            }
        }

        var safety = _safetyService.Evaluate(
            DestructiveActionKind.NpcSale,
            item,
            container,
            meta,
            own,
            decision,
            userOverride,
            ruleSettings);
        if (!safety.IsAllowed)
        {
            return false;
        }

        var comparison = netMarketUnit.HasValue
            ? $"market ~{netMarketUnit.Value:N0}g net"
            : "no market value";
        candidate = new DealAppraisalCandidate
        {
            SlotKey = slotKey,
            ItemId = item.ItemId,
            ItemName = itemName,
            IconId = meta.IconId,
            Quantity = item.Quantity,
            IsHq = item.IsHq,
            Rarity = meta.Rarity,
            SourceContainerId = item.ContainerId,
            SourceContainerName = container.DisplayName,
            SourceSlotIndex = item.SlotIndex,
            UnitGil = unitVendor,
            TotalGil = totalVendor,
            VelocityPerDay = marketVelocity,
            Reliability = reliability,
            IsUntradable = meta.IsUntradable,
            Detail = $"{unitVendor:N0}g each  •  {comparison}",
        };
        return true;
    }
}
