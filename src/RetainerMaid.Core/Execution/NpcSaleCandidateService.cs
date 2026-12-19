using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Configuration;

namespace RetainerMaid.Core.Execution;

public sealed class NpcSaleCandidateService
{
    public NpcSaleSession BuildSession(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        OwnershipAnalysisResult? ownership,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        NpcSaleSettings settings,
        RuleSettings? ruleSettings = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(prices);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(settings);

        var candidates = new List<NpcSaleLineItem>();

        foreach (var containerEntry in state.Containers)
        {
            var container = containerEntry.Snapshot;
            foreach (var item in container.Items)
            {
                var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                dispositions.TryGetValue(slotKey, out var decision);
                overrides.TryGetValue(item.ItemId, out var userOverride);

                var isCandidate = decision?.Action == ItemDisposition.PrepareForNpcSale
                    || userOverride?.ForcedDisposition == ItemDisposition.PrepareForNpcSale;
                if (!isCandidate)
                {
                    continue;
                }

                var meta = metadataService.GetItemMetadata(item.ItemId);
                prices.TryGetValue(item.ItemId, out var priceEval);
                OwnershipAssessment? own = null;
                ownership?.AssessmentsBySlotKey.TryGetValue(slotKey, out own);

                candidates.Add(EvaluateItem(container, item, meta, priceEval, decision, own, userOverride, settings, ruleSettings));
            }
        }

        // Order ready-to-sell PlayerInventory items first, then blocked/retrieval items by total vendor gil descending.
        var ordered = candidates
            .OrderBy(c => c.IsBlocked)
            .ThenByDescending(c => c.TotalVendorGil)
            .ThenBy(c => c.ItemName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new NpcSaleSession(ordered);
    }

    public static NpcSaleLineItem EvaluateItem(
        ContainerSnapshot container,
        ItemStack item,
        ItemMetadata? meta,
        MarketPriceEvaluation? priceEval,
        DispositionDecision? decision,
        OwnershipAssessment? ownership,
        UserItemOverride? userOverride,
        NpcSaleSettings settings,
        RuleSettings? ruleSettings = null)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(settings);

        var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
        var identityKey = string.IsNullOrEmpty(item.IdentityKey)
            ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}"
            : item.IdentityKey;
        var itemName = meta?.Name ?? $"Item #{item.ItemId}";
        var unitVendor = (long)(meta?.VendorSellPrice ?? 0);
        var totalVendor = unitVendor * item.Quantity;
        var marketUnit = priceEval?.Record?.GetPreferredUnitPrice(item.IsHq);
        var isUntradable = meta?.IsUntradable ?? false;

        var warnings = NpcSaleWarningFlags.None;
        if (item.IsHq)
        {
            warnings |= NpcSaleWarningFlags.HighQuality;
        }
        if (meta is { Rarity: >= 2 })
        {
            warnings |= NpcSaleWarningFlags.Rare;
        }
        if (isUntradable)
        {
            warnings |= NpcSaleWarningFlags.Untradable;
        }
        if (totalVendor >= settings.HighValueVendorThresholdGil
            || (marketUnit.HasValue && (long)marketUnit.Value * item.Quantity >= settings.HighValueMarketThresholdGil))
        {
            warnings |= NpcSaleWarningFlags.HighValue;
        }
        if (container.Type != ContainerType.PlayerInventory)
        {
            warnings |= NpcSaleWarningFlags.NeedsRetrieval;
        }

        string? blockReason = null;

        // Hard safety blocks (§14.5 Sale Protection Rules)
        if (userOverride?.IsOffLimits == true
            || decision?.Action == ItemDisposition.OffLimits
            || decision?.Classification.HasTag(ClassificationTags.Protected) == true
            || decision?.Classification.HasTag(ClassificationTags.OffLimits) == true
            || ownership?.Flags.HasFlag(OwnershipFlags.Protected) == true)
        {
            blockReason = "Protected / Off-Limits items cannot be sold.";
        }
        else if (container.Type == ContainerType.Equipped
                 || ownership?.Evidences.Any(e => e.Source == OwnershipSource.Equipped && e.Status == OwnershipStatus.Owned) == true)
        {
            blockReason = "Equipped items cannot be sold.";
        }
        else if (ownership?.Evidences.Any(e => e.Source == OwnershipSource.Gearset && e.Status == OwnershipStatus.Owned) == true)
        {
            blockReason = "Gearset-assigned items cannot be sold.";
        }
        else if (container.Type == ContainerType.RetainerMarket)
        {
            blockReason = "Items listed on Retainer Market cannot be sold to an NPC.";
        }
        else if (meta is null || meta.IsIndisposable || meta.VendorSellPrice == 0)
        {
            blockReason = meta is null
                ? "Item metadata unavailable."
                : (meta.IsIndisposable ? "Item is indisposable." : "Item has 0 gil NPC vendor value.");
        }
        else if (ruleSettings is not null)
        {
            var safety = new DestructiveActionSafetyService().Evaluate(
                DestructiveActionKind.NpcSale,
                item,
                container,
                meta,
                ownership,
                decision,
                userOverride,
                ruleSettings);
            if (!safety.IsAllowed)
            {
                blockReason = safety.PlayerExplanation;
            }
        }
        else if (decision?.Action == ItemDisposition.ReviewOwnership
                 || decision?.Classification.HasTag(ClassificationTags.Unknown) == true
                 || (ownership is not null && ownership.Evidences.Any(e =>
                     e.Status == OwnershipStatus.Unknown
                     && e.Source is OwnershipSource.UnlockState or OwnershipSource.Gearset))
                 || (meta.ItemActionType != 0 && ownership is null))
        {
            blockReason = "Unresolved ownership or unlock state; verify manually before selling.";
        }
        else if (!isUntradable && priceEval is not { Reliability: MarketDataReliability.Fresh or MarketDataReliability.Cached })
        {
            blockReason = "Tradable item is missing fresh/cached market data.";
        }
        else if (container.Type != ContainerType.PlayerInventory)
        {
            blockReason = $"Move item from {container.DisplayName} to Player Inventory before selling at an NPC vendor.";
        }
        else if (item.IsHq && !settings.AllowHqItems)
        {
            blockReason = "HQ items are blocked by default (opt in to include).";
        }
        else if (meta.Rarity >= 2 && !settings.AllowRareItems)
        {
            blockReason = "Rare items are blocked by default (opt in to include).";
        }

        return new NpcSaleLineItem
        {
            SlotKey = slotKey,
            ItemId = item.ItemId,
            ItemName = itemName,
            IdentityKey = identityKey,
            Quantity = item.Quantity,
            IsHq = item.IsHq,
            Rarity = meta?.Rarity ?? 0,
            IsUntradable = isUntradable,
            SourceContainerId = item.ContainerId,
            SourceContainerName = container.DisplayName,
            SourceSubContainerKey = item.SubContainerKey,
            SourceSlotIndex = item.SlotIndex,
            UnitVendorGil = unitVendor,
            TotalVendorGil = totalVendor,
            MarketUnitGil = marketUnit,
            Reason = decision?.Reason ?? "User forced NPC sale review.",
            Warnings = warnings,
            IsBlocked = blockReason is not null,
            BlockReason = blockReason,
            IsSelected = false,
        };
    }
}
