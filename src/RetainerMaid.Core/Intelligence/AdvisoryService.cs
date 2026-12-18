using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Intelligence;

public interface IAdvisoryService
{
    IReadOnlyList<AdvisoryRecommendation> GenerateAdvisories(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        OwnershipAnalysisResult? ownership);
}

public sealed class AdvisoryService : IAdvisoryService
{
    public IReadOnlyList<AdvisoryRecommendation> GenerateAdvisories(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        OwnershipAnalysisResult? ownership)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(prices);
        ArgumentNullException.ThrowIfNull(dispositions);

        var recommendations = new List<AdvisoryRecommendation>();

        foreach (var containerEntry in state.Containers)
        {
            var container = containerEntry.Snapshot;
            if (container.Type is ContainerType.Armoire or ContainerType.GlamourDresser)
            {
                continue;
            }

            foreach (var item in container.Items)
            {
                var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                var meta = metadataService.GetItemMetadata(item.ItemId);
                var itemName = meta?.Name ?? $"Item #{item.ItemId}";
                dispositions.TryGetValue(slotKey, out var decision);
                OwnershipAssessment? own = null;
                ownership?.AssessmentsBySlotKey.TryGetValue(slotKey, out own);

                var isProtectedOrEquipped = container.Type == ContainerType.Equipped
                    || container.Type == ContainerType.RetainerEquipped
                    || decision?.Action == ItemDisposition.OffLimits
                    || decision?.Classification.HasTag(ClassificationTags.Protected) == true
                    || decision?.Classification.HasTag(ClassificationTags.OffLimits) == true
                    || own?.Flags.HasFlag(OwnershipFlags.Protected) == true;

                // 1. Armoire storage
                if (meta is not null
                    && meta.IsArmoireEligible
                    && own?.Evidences.Any(e => e.Source == OwnershipSource.Armoire && e.Status == OwnershipStatus.Owned) != true)
                {
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.Armoire,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Store in Armoire",
                        Reason = "Item is Armoire-eligible and not confirmed stored in Cabinet.",
                        EstimatedBenefit = "Frees 1 permanent storage slot",
                    });
                }

                // 2. Glamour Dresser storage / duplicate cleanup
                if (meta is not null
                    && meta.IsEquippable
                    && !meta.IsArmoireEligible
                    && (decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true
                        || (!isProtectedOrEquipped && decision?.Action == ItemDisposition.AdvisoryOnly)))
                {
                    var isDresserDup = decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.GlamourDresser,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = isDresserDup ? "Inspect Dresser Duplicate" : "Store in Glamour Dresser",
                        Reason = isDresserDup
                            ? "Already present in Glamour Dresser cache; verify before disposing."
                            : "Equippable glamour candidate eligible for Glamour Dresser.",
                        EstimatedBenefit = "Frees 1 slot (advisory only)",
                    });
                }

                // 3. Grand Company Expert Delivery (protected/equipped/gearset items excluded)
                if (!isProtectedOrEquipped
                    && meta is not null
                    && meta.IsEquippable
                    && meta.Rarity >= 2
                    && meta.VendorSellPrice > 0
                    && decision?.Action != ItemDisposition.PrepareForMarketBoard)
                {
                    var approxSeals = Math.Max(150, (int)meta.ItemLevel * 3);
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.GrandCompanyExpertDelivery,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "GC Expert Delivery",
                        Reason = $"Rare (rarity {meta.Rarity}) equippable item not in any gearset or protected list.",
                        EstimatedBenefit = $"~{approxSeals:N0} Company Seals (est.)",
                    });
                }

                // 4. Doman Enclave Donation (protected/equipped items excluded)
                if (!isProtectedOrEquipped
                    && meta is not null
                    && (meta.VendorSellPrice >= 500
                        || meta.Name.Contains("Allagan ", StringComparison.OrdinalIgnoreCase)
                        || meta.Name.Contains("Clear Demimateria", StringComparison.OrdinalIgnoreCase)))
                {
                    var donatedGil = (long)meta.VendorSellPrice * 2 * item.Quantity;
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.DomanEnclave,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Donate at Doman Enclave",
                        Reason = "High vendor-value commodity suitable for weekly Doman Enclave 200% bonus.",
                        EstimatedBenefit = $"{donatedGil:N0}g @ 200% (40,000g/wk cap)",
                    });
                }

                // 5. Calamity Salvager reclaimability
                if (!isProtectedOrEquipped
                    && meta is not null
                    && meta.IsUntradable
                    && (meta.IsArmoireEligible || own?.Flags.HasFlag(OwnershipFlags.Reclaimable) == true))
                {
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.CalamitySalvager,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Verify Calamity Salvager Reclaim",
                        Reason = "Untradable reward/Armoire item; may be reclaimable cheaply via Calamity Salvager.",
                        EstimatedBenefit = "Reclaimable on demand",
                    });
                }

                // 6. Desynthesis
                if (!isProtectedOrEquipped
                    && meta is not null
                    && meta.DesynthLevel > 0
                    && decision?.Action != ItemDisposition.PrepareForMarketBoard)
                {
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.Desynthesis,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = $"Desynthesize (Lv.{meta.DesynthLevel})",
                        Reason = "Item has a Lumina Desynth level and is not marked Protected or Market Board Sell.",
                        EstimatedBenefit = "Desynth skill + mats/demimateria",
                    });
                }

                // 7. Ownership / Manual Review
                if (decision is { Action: ItemDisposition.ReviewOwnership or ItemDisposition.ReviewManually })
                {
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.OwnershipReview,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = decision.Action.ToString(),
                        Reason = decision.Reason,
                        EstimatedBenefit = decision.SuggestedDestination ?? "Manual verification",
                    });
                }
            }
        }

        return recommendations
            .OrderBy(r => r.Category)
            .ThenBy(r => r.ItemName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
