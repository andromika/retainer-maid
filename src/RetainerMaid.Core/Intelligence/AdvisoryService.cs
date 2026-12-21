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

public sealed class AdvisoryService
{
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
        var metadataById = metadataService.GetItemMetadataBatch(
            state.Containers.SelectMany(c => c.Snapshot.Items).Select(i => i.ItemId).Distinct());
        var ruleSettings = context?.Rules ?? new RuleSettings();
        var groupSettings = context?.StorageGroups;
        var plan = context?.Plan;

        var containerById = state.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);
        var levels = CuratedArrangementRules.HighestLevels(metadataById.Values);
        var counts = state.Containers.SelectMany(c => c.Snapshot.Items).GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Count());

        // 1. Relocation and consolidation recommendations come straight from the optimizer plan
        // so the Advisor and Layout Optimization Service always agree on destinations.
        if (plan is not null)
        {
            AddRelocationRecommendations(state, plan, containerById, metadataById, groupSettings, context, recommendations);
            AddConsolidationRecommendations(state, plan, containerById, metadataById, groupSettings, context, recommendations);
        }

        // 2. Item-level recommendations.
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
                metadataById.TryGetValue(item.ItemId, out var meta);
                var itemName = meta?.Name ?? $"Item #{item.ItemId}";
                dispositions.TryGetValue(slotKey, out var decision);
                OwnershipAssessment? own = null;
                ownership?.AssessmentsBySlotKey.TryGetValue(slotKey, out own);

                var isProtectedOrEquipped = container.Type is ContainerType.Equipped or ContainerType.RetainerEquipped
                    || decision?.Action == ItemDisposition.OffLimits
                    || decision?.Classification.HasTag(ClassificationTags.Protected) == true
                    || decision?.Classification.HasTag(ClassificationTags.OffLimits) == true
                    || own?.Flags.HasFlag(OwnershipFlags.Protected) == true;

                var group = StorageGroupResolver.Resolve(
                    item.ItemId,
                    itemName,
                    meta?.UiCategoryName,
                    meta?.IsEquippable == true,
                    groupSettings,
                    meta?.SearchCategoryName,
                    meta?.ExchangesForDyeableGear == true);
                var stack = MakeAffectedStack(slotKey, item, itemName, meta, container, null, null,
                    isProtectedOrEquipped ? "Protected" : "None");

                if (context?.PlanningSettings is { Curated.Enabled: true } planning && meta is not null)
                {
                    var owned = counts.GetValueOrDefault(item.ItemId) > 1
                        || own?.Flags.HasFlag(OwnershipFlags.AlreadyOwned) == true
                        || own?.Evidences.Any(e => e.Status == OwnershipStatus.Owned
                            && e.Source is OwnershipSource.Armoire or OwnershipSource.GlamourDresser) == true
                        || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
                    var expiredInvitation = CuratedArrangementRules.IsInvitationExpired(
                        item, meta, DateTimeOffset.UtcNow, planning.Curated.IsExpired(state.CharacterContentId, slotKey));
                    var rule = CuratedArrangementRules.Match(meta, planning.Curated, levels.Food, levels.Medicine, owned,
                        expiredInvitation);
                    prices.TryGetValue(item.ItemId, out var priceEval);
                    if (!ItemTradeability.CanSellOnMarket(item, meta))
                    {
                        priceEval = null;
                    }
                    if (rule is not null && !isProtectedOrEquipped && !meta.IsIndisposable
                        && context.StackOverrides?.GetValueOrDefault(slotKey)?.IsProtectedOverride != true
                        && decision?.Classification.HasTag(ClassificationTags.OffLimits) != true
                        && ProtectionCatalog.Evaluate(item.ItemId, meta, ruleSettings.ProtectedItems) == ProtectionKind.None
                        && CuratedArrangementRules.ReviewTarget(rule, item, meta, state, planning, priceEval, ruleSettings, decision) is { } review)
                    {
                        var allowed = review != CuratedTarget.NpcSaleReview || _safetyService.Evaluate(
                            DestructiveActionKind.NpcSale, item, container, meta, own, decision, null,
                            ruleSettings, context.Reacquisition).IsAllowed;
                        if (allowed)
                        {
                            var ruleLabel = CuratedArrangementRules.Definitions.First(r => r.Id == rule).Label;
                            var action = review switch
                            {
                                CuratedTarget.GrandCompanyReview => "Review GC turn-in",
                                CuratedTarget.MarketReview => "Sell on Market Board",
                                CuratedTarget.DesynthReview => "Review desynthesis",
                                CuratedTarget.NpcSaleReview => "Review NPC sale",
                                _ => "Review discard",
                            };
                            var unitPrice = priceEval?.Record?.GetPreferredUnitPrice(item.IsHq);
                            var velocity = priceEval?.Record?.EffectiveVelocity;
                            var reason = review switch
                            {
                                CuratedTarget.MarketReview when unitPrice.HasValue && velocity.HasValue =>
                                    $"Curated rule: {ruleLabel}. Market value ({unitPrice.Value:N0}g) and trade volume ({velocity.Value:0.0}/day) meet Market Board thresholds.",
                                CuratedTarget.DesynthReview when !ItemTradeability.CanSellOnMarket(item, meta) =>
                                    $"Curated rule: {ruleLabel}. Untradable or bound; eligible for desynthesis.",
                                CuratedTarget.DesynthReview when unitPrice.HasValue && velocity.HasValue =>
                                    $"Curated rule: {ruleLabel}. Market value ({unitPrice.Value:N0}g) or trade volume ({velocity.Value:0.0}/day) is below Market Board thresholds; eligible for desynthesis.",
                                _ => $"Curated rule: {ruleLabel}. Verify eligibility and value before acting.",
                            };
                            recommendations.Add(new AdvisoryRecommendation
                            {
                                Category = AdvisoryCategory.CuratedReview, SlotKey = slotKey,
                                ItemId = item.ItemId, ItemName = itemName, Quantity = item.Quantity,
                                ContainerId = container.ContainerId, ContainerName = container.DisplayName,
                                SuggestedAction = action, Reason = reason,
                                StorageGroup = group, AffectedStacks = [stack], IsSlotImpactKnown = false,
                                SafetyStatus = AdvisorySafetyStatus.RequiresManualReview, IsDisposalSuggestion = true,
                                Warning = "Review manually. No sale, turn-in, or discard is performed automatically.",
                            });
                        }
                    }
                }

                // Armoire storage advisory (informational, not destructive).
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
                        SuggestedAction = "Store",
                        Reason = "This equipment can be stored in the Armoire.",
                        DiagnosticExplanation = "Armoire-eligible item; Cabinet state not confirmed as stored.",
                        EstimatedBenefit = "Frees 1 slot",
                        StorageGroup = group,
                        DestinationContainerName = "Armoire",
                        SlotsFreed = 1,
                        IsSlotImpactKnown = true,
                        FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                        AffectedStacks = [stack with { DestinationContainerName = "Armoire" }],
                        SafetyStatus = AdvisorySafetyStatus.Informational,
                    });
                }

                // Glamour Dresser storage / duplicate advisory.
                var isGrayNonGlamArmoury = container.Type == ContainerType.ArmouryChest
                    && !isProtectedOrEquipped
                    && context?.StackOverrides?.GetValueOrDefault(slotKey)?.IsProtectedOverride != true
                    && DispositionService.IsGrayNonGlamArmouryGear(item, meta, ruleSettings.ProtectedItems);
                var isLv1CosmeticGlam = meta is { IsEquippable: true, EquipLevel: 1, ItemLevel: <= 1, IsArmoireEligible: false };
                var isGlamourDresserAdvisory = decision?.Action == ItemDisposition.AdvisoryOnly
                    && (decision.SuggestedDestination is null
                        || string.Equals(decision.SuggestedDestination, "Glamour Dresser", StringComparison.OrdinalIgnoreCase));

                if (meta is not null
                    && meta.IsEquippable
                    && !meta.IsArmoireEligible
                    && !isGrayNonGlamArmoury
                    && ((meta.EquipLevel > 1 && decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true)
                        || (!isProtectedOrEquipped && isGlamourDresserAdvisory && (meta.EquipLevel > 1 || isLv1CosmeticGlam))))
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
                        SuggestedAction = isDresserDup ? "Review" : "Store",
                        Reason = isDresserDup
                            ? "A copy is already in the Glamour Dresser. Check it before you act."
                            : "This equipment can be stored in the Glamour Dresser.",
                        DiagnosticExplanation = isDresserDup
                            ? "GlamourDresserDuplicate tag detected from ownership evidence."
                            : "Equippable glamour candidate without Armoire eligibility.",
                        EstimatedBenefit = "Frees 1 slot (advisory only)",
                        StorageGroup = group,
                        DestinationContainerName = "Glamour Dresser",
                        SlotsFreed = isDresserDup ? 0 : 1,
                        IsSlotImpactKnown = true,
                        FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                        AffectedStacks = [stack with { DestinationContainerName = "Glamour Dresser" }],
                        SafetyStatus = AdvisorySafetyStatus.Informational,
                    });
                }

                // Gray non-glamour gear (IL > 1) in Armoury Chest: likely for desynthesis or selling to an NPC.
                if (isGrayNonGlamArmoury && meta is not null)
                {
                    if (meta.DesynthLevel > 0)
                    {
                        var canVendor = meta.VendorSellPrice > 0;
                        recommendations.Add(new AdvisoryRecommendation
                        {
                            Category = AdvisoryCategory.Desynthesis,
                            SlotKey = slotKey,
                            ItemId = item.ItemId,
                            ItemName = itemName,
                            Quantity = item.Quantity,
                            ContainerId = container.ContainerId,
                            ContainerName = container.DisplayName,
                            SuggestedAction = canVendor ? "Desynth or Sell" : "Desynth",
                            Reason = canVendor
                                ? "Gray non-glamour gear (IL > 1) in the Armoury Chest is likely for desynthesis or selling to an NPC."
                                : "Gray non-glamour gear (IL > 1) in the Armoury Chest is likely for desynthesis.",
                            DiagnosticExplanation = $"Armoury Chest common non-glamour gear (Rarity {meta.Rarity}, IL {meta.ItemLevel}, Desynth {meta.DesynthLevel}, Vendor {meta.VendorSellPrice:N0}g).",
                            EstimatedBenefit = canVendor
                                ? $"Frees 1 Armoury Chest slot (desynth or {meta.VendorSellPrice:N0}g NPC)"
                                : "Frees 1 Armoury Chest slot (desynth)",
                            StorageGroup = group,
                            SlotsFreed = 1,
                            IsSlotImpactKnown = true,
                            AffectedStacks = [stack],
                            IsDisposalSuggestion = true,
                            Warning = "Review manually before desynthesizing or selling to an NPC.",
                            SafetyStatus = AdvisorySafetyStatus.RequiresManualReview,
                        });
                    }
                    else if (meta.VendorSellPrice > 0 && decision?.Action != ItemDisposition.PrepareForNpcSale)
                    {
                        var assessment = _safetyService.Evaluate(
                            DestructiveActionKind.NpcSale,
                            item,
                            container,
                            meta,
                            own,
                            decision,
                            null,
                            ruleSettings,
                            context?.Reacquisition ?? ruleSettings.Reacquisition);

                        if (assessment.IsAllowed)
                        {
                            recommendations.Add(new AdvisoryRecommendation
                            {
                                Category = AdvisoryCategory.NpcSale,
                                SlotKey = slotKey,
                                ItemId = item.ItemId,
                                ItemName = itemName,
                                Quantity = item.Quantity,
                                ContainerId = container.ContainerId,
                                ContainerName = container.DisplayName,
                                SuggestedAction = "Sell",
                                Reason = "Gray non-glamour gear (IL > 1) in the Armoury Chest is likely for selling to an NPC.",
                                DiagnosticExplanation = assessment.DiagnosticDetails,
                                EstimatedBenefit = $"Frees 1 Armoury Chest slot ({meta.VendorSellPrice:N0}g NPC)",
                                StorageGroup = group,
                                SlotsFreed = 1,
                                IsSlotImpactKnown = true,
                                AffectedStacks = [stack],
                                IsDisposalSuggestion = true,
                                Warning = "NPC sales cannot be undone. Review every item before you confirm.",
                                SafetyStatus = ToSafetyStatus(assessment.Status),
                            });
                        }
                    }
                }

                // Calamity Salvager reclaim advisory.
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
                        SuggestedAction = "Review",
                        Reason = "This reward may be reclaimable from the Calamity Salvager.",
                        DiagnosticExplanation = "Untradable Armoire/reclaimable item; verify reclaim availability at the Calamity Salvager.",
                        EstimatedBenefit = "Reclaimable on demand",
                        StorageGroup = group,
                        SlotsFreed = 0,
                        IsSlotImpactKnown = false,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.Informational,
                    });
                }

                // Ownership / manual review from dispositions.
                if (decision is { Action: ItemDisposition.ReviewOwnership or ItemDisposition.ReviewManually })
                {
                    var plain = decision.Action == ItemDisposition.ReviewOwnership
                        ? "Ownership could not be confirmed, so these items need a manual check."
                        : "This item needs a manual check before any action.";
                    recommendations.Add(new AdvisoryRecommendation
                    {
                        Category = AdvisoryCategory.OwnershipReview,
                        SlotKey = slotKey,
                        ItemId = item.ItemId,
                        ItemName = itemName,
                        Quantity = item.Quantity,
                        ContainerId = container.ContainerId,
                        ContainerName = container.DisplayName,
                        SuggestedAction = "Review",
                        Reason = plain,
                        DiagnosticExplanation = $"{decision.Action}: {decision.Reason} (rules: {string.Join(", ", decision.SupportingRules)})",
                        EstimatedBenefit = "Manual check",
                        StorageGroup = group,
                        SlotsFreed = 0,
                        IsSlotImpactKnown = false,
                        AffectedStacks = [stack],
                        SafetyStatus = AdvisorySafetyStatus.RequiresManualReview,
                    });
                }

                // Doman Enclave donation candidates, gated by common preflight.
                if (!isProtectedOrEquipped
                    && meta is not null
                    && (meta.VendorSellPrice >= 500
                        || meta.Name.Contains("Allagan ", StringComparison.OrdinalIgnoreCase)
                        || meta.Name.Contains("Clear Demimateria", StringComparison.OrdinalIgnoreCase)))
                {
                    var assessment = _safetyService.Evaluate(
                        DestructiveActionKind.DomanEnclave,
                        item,
                        container,
                        meta,
                        own,
                        decision,
                        null,
                        ruleSettings,
                        context?.Reacquisition ?? ruleSettings.Reacquisition);

                    if (assessment.IsAllowed)
                    {
                        recommendations.Add(new AdvisoryRecommendation
                        {
                            Category = AdvisoryCategory.DomanEnclave,
                            SlotKey = slotKey,
                            ItemId = item.ItemId,
                            ItemName = itemName,
                            Quantity = item.Quantity,
                            ContainerId = container.ContainerId,
                            ContainerName = container.DisplayName,
                            SuggestedAction = "Donate",
                            Reason = "This item is a candidate for the Doman Enclave bonus.",
                            DiagnosticExplanation = assessment.DiagnosticDetails,
                            EstimatedBenefit = assessment.PlayerExplanation,
                            StorageGroup = group,
                            SlotsFreed = 1,
                            IsSlotImpactKnown = true,
                            FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                            AffectedStacks = [stack],
                            SafetyStatus = ToSafetyStatus(assessment.Status),
                        });
                    }
                    else if (IsUnknownSafety(assessment.Status))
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
                            SuggestedAction = "Review",
                            Reason = assessment.PlayerExplanation,
                            DiagnosticExplanation = assessment.DiagnosticDetails,
                            EstimatedBenefit = "Manual check",
                            StorageGroup = group,
                            SlotsFreed = 0,
                            IsSlotImpactKnown = false,
                            AffectedStacks = [stack],
                            SafetyStatus = ToSafetyStatus(assessment.Status),
                        });
                    }
                }

                // NPC sale candidates, gated by common preflight.
                if (!isProtectedOrEquipped
                    && (decision?.Action == ItemDisposition.PrepareForNpcSale))
                {
                    var assessment = _safetyService.Evaluate(
                        DestructiveActionKind.NpcSale,
                        item,
                        container,
                        meta,
                        own,
                        decision,
                        null,
                        ruleSettings,
                        context?.Reacquisition ?? ruleSettings.Reacquisition);

                    if (assessment.IsAllowed)
                    {
                        recommendations.Add(new AdvisoryRecommendation
                        {
                            Category = AdvisoryCategory.NpcSale,
                            SlotKey = slotKey,
                            ItemId = item.ItemId,
                            ItemName = itemName,
                            Quantity = item.Quantity,
                            ContainerId = container.ContainerId,
                            ContainerName = container.DisplayName,
                            SuggestedAction = "Sell",
                            Reason = "These low-value items are candidates for sale to an NPC.",
                            DiagnosticExplanation = assessment.DiagnosticDetails,
                            EstimatedBenefit = "NPC sale review",
                            StorageGroup = group,
                            SlotsFreed = 1,
                            IsSlotImpactKnown = true,
                            FreesPlayerInventorySlots = container.Type == ContainerType.PlayerInventory,
                            AffectedStacks = [stack],
                            Warning = "NPC sales cannot be undone. Review every item before you confirm.",
                            SafetyStatus = ToSafetyStatus(assessment.Status),
                        });
                    }
                    else if (IsUnknownSafety(assessment.Status))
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
                            SuggestedAction = "Review",
                            Reason = assessment.PlayerExplanation,
                            DiagnosticExplanation = assessment.DiagnosticDetails,
                            EstimatedBenefit = "Manual check",
                            StorageGroup = group,
                            SlotsFreed = 0,
                            IsSlotImpactKnown = false,
                            AffectedStacks = [stack],
                            SafetyStatus = ToSafetyStatus(assessment.Status),
                        });
                    }
                }
            }
        }

        return recommendations
            .OrderBy(r => r.Category)
            .ThenBy(r => r.StorageGroup)
            .ThenBy(r => r.DestinationContainerName, StringComparer.Ordinal)
            .ThenBy(r => r.ItemName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void AddRelocationRecommendations(
        CharacterInventoryState state,
        ReorganizationPlan plan,
        Dictionary<string, ContainerSnapshot> containerById,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById,
        StorageGroupSettings? groupSettings,
        AdvisoryContext? context,
        List<AdvisoryRecommendation> recommendations)
    {
        var planContainerNames = plan.Layout.Containers.ToDictionary(c => c.ContainerId, c => c.DisplayName, StringComparer.Ordinal);

        foreach (var placement in plan.Layout.Placements)
        {
            if (placement.ChangeKind != PlannedChangeKind.Moved || placement.IsProtected)
            {
                continue;
            }

            var item = placement.OriginalStack;
            metadataById.TryGetValue(item.ItemId, out var meta);
            var itemName = meta?.Name ?? $"Item #{item.ItemId}";
            containerById.TryGetValue(placement.SourceContainerId, out var sourceSnap);
            var sourceName = sourceSnap?.DisplayName ?? placement.SourceContainerId;
            var destName = planContainerNames.GetValueOrDefault(placement.TargetContainerId, placement.TargetContainerId);
            RoleNameFor(placement.TargetContainerId, context?.PlanningSettings, out var roleName);
            var destLabel = !string.IsNullOrWhiteSpace(roleName) && !string.Equals(roleName, destName, StringComparison.OrdinalIgnoreCase)
                ? $"{destName} — {roleName}"
                : destName;

            var group = StorageGroupResolver.Resolve(
                item.ItemId, itemName, meta?.UiCategoryName, meta?.IsEquippable == true, groupSettings, meta?.SearchCategoryName);
            var groupLabel = StorageGroupResolver.DisplayName(group);
            var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
            var isPlayerSource = sourceSnap?.Type == ContainerType.PlayerInventory;
            var isRetainerSource = sourceSnap?.Type == ContainerType.Retainer;

            var stack = MakeAffectedStack(slotKey, item, itemName, meta, sourceSnap, placement.TargetContainerId, destLabel, "None");
            recommendations.Add(new AdvisoryRecommendation
            {
                Category = AdvisoryCategory.Relocation,
                SlotKey = slotKey,
                ItemId = item.ItemId,
                ItemName = itemName,
                Quantity = item.Quantity,
                ContainerId = placement.SourceContainerId,
                ContainerName = sourceName,
                SuggestedAction = "Relocate",
                Reason = $"Move these {groupLabel} items into {destLabel} for easier access.",
                DiagnosticExplanation = $"LayoutOptimizationService placement ({placement.Disposition}): {placement.Reason}",
                EstimatedBenefit = $"Frees 1 {SourceSlotLabel(sourceSnap)} slot; uses 1 slot in {destName}",
                StorageGroup = group,
                DestinationContainerId = placement.TargetContainerId,
                DestinationContainerName = destLabel,
                RoleName = roleName,
                SlotsFreed = 1,
                SlotsConsumedAtDestination = 1,
                IsSlotImpactKnown = true,
                FreesPlayerInventorySlots = isPlayerSource,
                FreesRetainerSlots = isRetainerSource,
                SlotImpactNote = $"Frees 1 {SourceSlotLabel(sourceSnap)} slot and uses 1 slot in {destName}.",
                AffectedStacks = [stack],
                SafetyStatus = AdvisorySafetyStatus.Informational,
            });
        }
    }

    private static void AddConsolidationRecommendations(
        CharacterInventoryState state,
        ReorganizationPlan plan,
        Dictionary<string, ContainerSnapshot> containerById,
        IReadOnlyDictionary<uint, ItemMetadata> metadataById,
        StorageGroupSettings? groupSettings,
        AdvisoryContext? context,
        List<AdvisoryRecommendation> recommendations)
    {
        var planContainerNames = plan.Layout.Containers.ToDictionary(c => c.ContainerId, c => c.DisplayName, StringComparer.Ordinal);
        var placements = plan.Layout.Placements;

        var consolidated = placements.Where(p => p.ChangeKind == PlannedChangeKind.Consolidated).ToList();
        if (consolidated.Count == 0)
        {
            return;
        }

        var groups = new Dictionary<(string Target, StorageGroup Group), List<PlannedItemPlacement>>();
        foreach (var targetGroup in consolidated.GroupBy(p => p.TargetContainerId, StringComparer.Ordinal))
        {
            var identityKeys = targetGroup
                .Select(p => IdentityOf(p.OriginalStack))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var identity in identityKeys)
            {
                var participating = placements
                    .Where(p => string.Equals(p.TargetContainerId, targetGroup.Key, StringComparison.Ordinal)
                        && string.Equals(IdentityOf(p.OriginalStack), identity, StringComparison.Ordinal)
                        && (p.ChangeKind == PlannedChangeKind.Consolidated || p.ChangeKind == PlannedChangeKind.Unchanged))
                    .ToList();
                if (participating.Count == 0)
                {
                    continue;
                }

                var firstMeta = metadataById.GetValueOrDefault(participating[0].OriginalStack.ItemId);
                var group = StorageGroupResolver.Resolve(
                    participating[0].OriginalStack.ItemId,
                    firstMeta?.Name,
                    firstMeta?.UiCategoryName,
                    firstMeta?.IsEquippable == true,
                    groupSettings,
                    firstMeta?.SearchCategoryName);
                var key = (targetGroup.Key, group);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = [];
                    groups[key] = list;
                }
                list.AddRange(participating);
            }
        }

        foreach (var ((targetId, storageGroup), participating) in groups)
        {
            var distinctStacks = participating
                .GroupBy(p => OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex), StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
            if (distinctStacks.Count == 0)
            {
                continue;
            }

            var destName = planContainerNames.GetValueOrDefault(targetId, targetId);
            RoleNameFor(targetId, context?.PlanningSettings, out var roleName);
            var destLabel = !string.IsNullOrWhiteSpace(roleName) && !string.Equals(roleName, destName, StringComparison.OrdinalIgnoreCase)
                ? $"{destName} — {roleName}"
                : destName;

            // Calculate real remaining slots per identity after merge.
            var slotsFreed = 0;
            var resultingSlots = 0;
            foreach (var identityGroup in distinctStacks.GroupBy(p => IdentityOf(p.OriginalStack), StringComparer.Ordinal))
            {
                var stacks = identityGroup.ToList();
                var maxStack = metadataById.GetValueOrDefault(stacks[0].OriginalStack.ItemId)?.StackSize ?? 1;
                var totalQty = stacks.Sum(p => p.OriginalStack.Quantity);
                var needed = maxStack > 1 ? (totalQty + maxStack - 1) / maxStack : stacks.Count;
                resultingSlots += needed;
                slotsFreed += Math.Max(0, stacks.Count - needed);
            }

            var affected = new List<AdvisoryAffectedStack>();
            foreach (var p in distinctStacks)
            {
                metadataById.TryGetValue(p.OriginalStack.ItemId, out var meta);
                containerById.TryGetValue(p.SourceContainerId, out var sourceSnap);
                var slotKey = OwnershipAssessment.MakeSlotKey(p.OriginalStack.ContainerId, p.OriginalStack.SubContainerKey, p.OriginalStack.SlotIndex);
                affected.Add(MakeAffectedStack(
                    slotKey,
                    p.OriginalStack,
                    meta?.Name ?? $"Item #{p.OriginalStack.ItemId}",
                    meta,
                    sourceSnap,
                    targetId,
                    destLabel,
                    "None"));
            }

            var first = distinctStacks[0];
            var firstMeta = metadataById.GetValueOrDefault(first.OriginalStack.ItemId);
            var firstSource = containerById.GetValueOrDefault(first.SourceContainerId);
            var slotKeyFirst = OwnershipAssessment.MakeSlotKey(first.OriginalStack.ContainerId, first.OriginalStack.SubContainerKey, first.OriginalStack.SlotIndex);

            recommendations.Add(new AdvisoryRecommendation
            {
                Category = AdvisoryCategory.Consolidation,
                SlotKey = slotKeyFirst,
                ItemId = first.OriginalStack.ItemId,
                ItemName = firstMeta?.Name ?? $"Item #{first.OriginalStack.ItemId}",
                Quantity = distinctStacks.Sum(p => p.OriginalStack.Quantity),
                ContainerId = first.SourceContainerId,
                ContainerName = firstSource?.DisplayName ?? first.SourceContainerId,
                SuggestedAction = "Consolidate",
                Reason = "Combine compatible stacks to free up storage slots.",
                DiagnosticExplanation = $"InventoryIdentityService stack compatibility; {distinctStacks.Count} stack(s) merge into {resultingSlots} slot(s) in {destName}.",
                EstimatedBenefit = slotsFreed > 0 ? $"Frees {slotsFreed} slot(s)" : "No slot change",
                StorageGroup = storageGroup,
                DestinationContainerId = targetId,
                DestinationContainerName = destLabel,
                RoleName = roleName,
                SlotsFreed = slotsFreed,
                SlotsConsumedAtDestination = resultingSlots,
                IsSlotImpactKnown = true,
                SlotImpactNote = slotsFreed > 0
                    ? $"{distinctStacks.Count} stacks become {resultingSlots}; frees {slotsFreed} slot(s)."
                    : null,
                AffectedStacks = affected,
                SafetyStatus = AdvisorySafetyStatus.Informational,
            });
        }
    }

    private static AdvisoryAffectedStack MakeAffectedStack(
        string slotKey,
        ItemStack item,
        string itemName,
        ItemMetadata? meta,
        ContainerSnapshot? source,
        string? destinationId,
        string? destinationName,
        string protectionState) => new()
    {
        SlotKey = slotKey,
        ItemId = item.ItemId,
        ItemName = itemName,
        IconId = meta?.IconId,
        Quantity = item.Quantity,
        IsHq = item.IsHq,
        SourceContainerId = item.ContainerId,
        SourceContainerName = source?.DisplayName ?? item.ContainerId,
        DestinationContainerId = destinationId,
        DestinationContainerName = destinationName,
        ProtectionState = protectionState,
    };

    private static string IdentityOf(ItemStack stack)
        => string.IsNullOrEmpty(stack.IdentityKey)
            ? $"item:{stack.ItemId}:{(stack.IsHq ? 1 : 0)}"
            : stack.IdentityKey;

    private static void RoleNameFor(string containerId, PlanningSettings? settings, out string? roleName)
    {
        roleName = null;
        if (settings is not null && settings.RetainerRoles.TryGetValue(containerId, out var role))
        {
            roleName = role.RoleName;
        }
    }

    private static string SourceSlotLabel(ContainerSnapshot? source) => source?.Type switch
    {
        ContainerType.PlayerInventory => "player inventory",
        ContainerType.ArmouryChest => "Armoury Chest",
        ContainerType.Retainer => "retainer",
        ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => "saddlebag",
        _ => "storage",
    };

    private static bool IsUnknownSafety(DestructiveSafetyStatus status)
        => status is DestructiveSafetyStatus.UnknownOwnership
            or DestructiveSafetyStatus.UnknownReacquisitionDifficulty
            or DestructiveSafetyStatus.RequiresManualReview;

    private static AdvisorySafetyStatus ToSafetyStatus(DestructiveSafetyStatus status) => status switch
    {
        DestructiveSafetyStatus.StoredCopyConfirmed => AdvisorySafetyStatus.StoredCopyConfirmed,
        DestructiveSafetyStatus.ReacquisitionVerified => AdvisorySafetyStatus.ReacquisitionVerified,
        DestructiveSafetyStatus.Protected => AdvisorySafetyStatus.Protected,
        DestructiveSafetyStatus.UnknownOwnership => AdvisorySafetyStatus.UnknownOwnership,
        DestructiveSafetyStatus.UnknownReacquisitionDifficulty => AdvisorySafetyStatus.UnknownReacquisition,
        DestructiveSafetyStatus.RequiresManualReview => AdvisorySafetyStatus.RequiresManualReview,
        DestructiveSafetyStatus.UnsupportedAction => AdvisorySafetyStatus.Deferred,
        _ => AdvisorySafetyStatus.SafeToReview,
    };
}
