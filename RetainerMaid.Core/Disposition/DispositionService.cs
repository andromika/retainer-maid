using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Disposition;

public interface IDispositionService
{
    DispositionDecision Resolve(ItemEvaluationContext context, ClassificationResult classification);

    IReadOnlyDictionary<string, DispositionDecision> EvaluateInventory(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        OwnershipAnalysisResult? ownership,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        RuleSettings settings,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles = null,
        StorageGroupSettings? storageGroups = null);
}

public sealed class DispositionService : IDispositionService
{
    private readonly IClassificationService _classificationService;

    public DispositionService(IClassificationService classificationService)
    {
        _classificationService = classificationService ?? throw new ArgumentNullException(nameof(classificationService));
    }

    public IReadOnlyDictionary<string, DispositionDecision> EvaluateInventory(
        CharacterInventoryState state,
        IMetadataService metadataService,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        OwnershipAnalysisResult? ownership,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        RuleSettings settings,
        IReadOnlyDictionary<uint, ItemUsageProfile>? usageProfiles = null,
        StorageGroupSettings? storageGroups = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(prices);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(settings);

        var allStacks = state.Containers
            .SelectMany(c => c.Snapshot.Items.Select(item => (Entry: c, Item: item)))
            .ToList();

        var distinctIds = allStacks.Select(x => x.Item.ItemId).Distinct().ToList();
        var metadataById = metadataService.GetItemMetadataBatch(distinctIds);

        var stackCountByIdentity = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, item) in allStacks)
        {
            var key = string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
            stackCountByIdentity[key] = stackCountByIdentity.GetValueOrDefault(key) + 1;
        }

        var decisions = new Dictionary<string, DispositionDecision>(allStacks.Count, StringComparer.Ordinal);
        foreach (var (entry, item) in allStacks)
        {
            metadataById.TryGetValue(item.ItemId, out var meta);
            prices.TryGetValue(item.ItemId, out var priceEval);
            if (!ItemTradeability.CanSellOnMarket(item, meta))
                priceEval = null;

            var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
            OwnershipAssessment? own = null;
            ownership?.AssessmentsBySlotKey.TryGetValue(slotKey, out own);
            overrides.TryGetValue(item.ItemId, out var userOverride);
            ItemUsageProfile? usageProfile = null;
            usageProfiles?.TryGetValue(item.ItemId, out usageProfile);

            var idKey = string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
            var context = new ItemEvaluationContext
            {
                ItemStack = item,
                Container = entry.Snapshot,
                Freshness = entry.Freshness,
                Metadata = meta,
                MarketPrice = priceEval,
                Ownership = own,
                UserOverride = userOverride,
                Settings = settings,
                SameIdentityStackCount = stackCountByIdentity.GetValueOrDefault(idKey, 1),
                UsageProfile = usageProfile,
                StorageGroups = storageGroups ?? new StorageGroupSettings(),
            };

            var classification = _classificationService.Classify(context);
            decisions[slotKey] = Resolve(context, classification);
        }

        return decisions;
    }

    public DispositionDecision Resolve(ItemEvaluationContext context, ClassificationResult classification)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(classification);

        var rules = classification.Evaluations.Select(e => e.RuleId).Distinct(StringComparer.Ordinal).ToList();
        var topConfidence = classification.Evaluations.Count > 0
            ? classification.Evaluations.Max(e => e.Confidence)
            : 0.5f;

        if (!ItemTradeability.CanSellOnMarket(context.ItemStack, context.Metadata))
        {
            // Ignore stale market classifications and forced market dispositions for bound stacks.
            if (context.UserOverride?.ForcedDisposition == ItemDisposition.PrepareForMarketBoard
                || classification.HasTag(ClassificationTags.MarketableNow)
                || classification.HasTag(ClassificationTags.TradableDuplicate))
            {
                classification = new ClassificationResult
                {
                    ItemId = classification.ItemId, IdentityKey = classification.IdentityKey,
                    Tags = classification.Tags.Where(t => t != ClassificationTags.MarketableNow
                        && t != ClassificationTags.TradableDuplicate).ToHashSet(StringComparer.Ordinal),
                    Evaluations = classification.Evaluations,
                };
                if (context.UserOverride?.ForcedDisposition == ItemDisposition.PrepareForMarketBoard)
                    return new DispositionDecision
                    {
                        ItemId = classification.ItemId, IdentityKey = classification.IdentityKey,
                        Action = ItemDisposition.ReviewManually, Reason = "Market sale is unavailable for this stack.",
                        Confidence = 1, SupportingRules = rules, Classification = classification,
                    };
            }
        }

        var isMateria = StorageGroupResolver.IsMateriaItem(context.Metadata);

        // 1. Hard P0 Safety: Protected or Off-Limits items cannot enter automated selling or unapproved moves.
        // Materia is never Off-Limits.
        if (!isMateria && (classification.HasTag(ClassificationTags.OffLimits) || classification.HasTag(ClassificationTags.Protected)))
        {
            var protEval = classification.Evaluations.FirstOrDefault(e => e.RuleId == RuleSettings.ProtectedRuleId);
            return new DispositionDecision
            {
                ItemId = classification.ItemId,
                IdentityKey = classification.IdentityKey,
                Action = ItemDisposition.OffLimits,
                Reason = protEval?.Explanation ?? "Protected by P0 safety rules.",
                Confidence = 1.0f,
                SupportingRules = rules,
                SafetyRestrictions =
                [
                    "Protected from automatic movement and NPC selling.",
                ],
                SuggestedDestination = context.UserOverride?.PinnedContainerId ?? context.Container.DisplayName,
                Classification = classification,
            };
        }

        // 2. User Forced Disposition (only when not P0 protected; still blocks unsafe NPC sale of Unknown/Indisposable items)
        if (context.UserOverride?.ForcedDisposition is { } forced
            && !(isMateria && forced == ItemDisposition.OffLimits))
        {
            if (forced == ItemDisposition.PrepareForNpcSale
                && (classification.HasTag(ClassificationTags.Unknown) || context.Metadata is null || context.Metadata.IsIndisposable))
            {
                return new DispositionDecision
                {
                    ItemId = classification.ItemId,
                    IdentityKey = classification.IdentityKey,
                    Action = ItemDisposition.ReviewManually,
                    Reason = "Forced NPC sale blocked because item metadata/market status is uncertain or indisposable.",
                    Confidence = 1.0f,
                    SupportingRules = rules,
                    SafetyRestrictions = ["Uncertain items cannot be queued for NPC sale."],
                    SuggestedDestination = context.UserOverride.PinnedContainerId,
                    Classification = classification,
                };
            }

            return new DispositionDecision
            {
                ItemId = classification.ItemId,
                IdentityKey = classification.IdentityKey,
                Action = forced,
                Reason = string.IsNullOrWhiteSpace(context.UserOverride.Note)
                    ? $"User forced disposition: {forced}."
                    : $"User override ({context.UserOverride.Note}): {forced}.",
                Confidence = 1.0f,
                SupportingRules = [.. rules, "user.forced_disposition"],
                SafetyRestrictions = forced == ItemDisposition.PrepareForNpcSale
                    ? ["Requires explicit review and double confirmation (SELL)."]
                    : [],
                SuggestedDestination = context.UserOverride.PinnedContainerId,
                Classification = classification,
            };
        }

        // 2.5 Armoury Chest items stay in the Armoury Chest unless eligible for Armoire / Glamour Dresser,
        // or gray non-glamour gear (IL > 1) that is a candidate for desynthesis / NPC sale.
        if (context.Container.Type == ContainerType.ArmouryChest)
        {
            return ResolveArmouryChest(context, classification, topConfidence, rules);
        }

        var storageGroup = StorageGroupResolver.Resolve(
            context.ItemStack.ItemId,
            context.Metadata?.Name,
            context.Metadata?.UiCategoryName,
            context.Metadata?.IsEquippable == true,
            context.StorageGroups,
            context.Metadata?.SearchCategoryName,
            context.Metadata?.ExchangesForDyeableGear == true);

        // 3. P1 Immediately Useful -> Keep Accessible only when it is a genuine quick-access item
        if (classification.HasTag(ClassificationTags.ImmediatelyUseful))
        {
            if (PlayerInventoryPolicy.IsQuickAccessSuitable(context.Metadata, storageGroup, context.Settings, context.StorageGroups))
            {
                return BuildDecision(
                    classification,
                    ItemDisposition.KeepAccessible,
                    FindExplanation(classification, "p1.immediately_useful", "Immediately useful consumable/item."),
                    topConfidence,
                    rules,
                    [],
                    "Player Inventory / Saddlebag");
            }

            return BuildDecision(
                classification,
                ItemDisposition.MoveToFreeRetainer,
                "This item is not a quick-access item, so it belongs in storage.",
                topConfidence,
                rules,
                [],
                "Free Retainer");
        }

        // 4. P2 Active Goals -> Keep Accessible
        if (classification.HasTag(ClassificationTags.ActiveGoal))
        {
            return BuildDecision(
                classification,
                ItemDisposition.KeepAccessible,
                FindExplanation(classification, "p2.active_goals", "Active progression/crafting goal item."),
                topConfidence,
                rules,
                [],
                "Player Inventory / Free Retainer");
        }

        // 5. P3 Ownership / Redundancy
        if (classification.HasTag(ClassificationTags.TradableDuplicate))
        {
            if (classification.HasTag(ClassificationTags.MarketableNow))
            {
                return BuildDecision(
                    classification,
                    ItemDisposition.PrepareForMarketBoard,
                    FindExplanation(classification, "p3.ownership_redundancy", "Tradable duplicate with active market demand."),
                    topConfidence,
                    rules,
                    ["Do not auto-list on Market Board."],
                    "Free Retainer (Market Staging)");
            }

            return BuildDecision(
                classification,
                ItemDisposition.ReviewOwnership,
                FindExplanation(classification, "p3.ownership_redundancy", "Tradable duplicate already owned; review before selling/discarding."),
                topConfidence,
                rules,
                ["Verify character ownership before disposal."],
                null);
        }

        if (classification.HasTag(ClassificationTags.Redundant))
        {
            return BuildDecision(
                classification,
                ItemDisposition.ReviewOwnership,
                FindExplanation(classification, "p3.ownership_redundancy", "Potentially redundant item; review reclaimability."),
                topConfidence,
                rules,
                ["Never assume every duplicate is disposable."],
                null);
        }

        // 6. P4 Storage Optimization (Consolidation or Advisory)
        if (classification.HasTag(ClassificationTags.SplitStack))
        {
            return BuildDecision(
                classification,
                ItemDisposition.Consolidate,
                FindExplanation(classification, "p4.storage_optimization", "Partial stack can be consolidated with matching stack."),
                topConfidence,
                rules,
                [],
                null);
        }

        if (classification.HasTag(ClassificationTags.ArmoireEligible) || classification.HasTag(ClassificationTags.GlamourDresserDuplicate))
        {
            return BuildDecision(
                classification,
                ItemDisposition.AdvisoryOnly,
                FindExplanation(classification, "p4.storage_optimization", "Advisory glamour/Armoire storage opportunity."),
                topConfidence,
                rules,
                ["Armoire and Glamour Dresser manipulation is advisory only."],
                classification.HasTag(ClassificationTags.ArmoireEligible) ? "Armoire" : "Glamour Dresser");
        }

        // 7. P5 Marketable Now
        if (classification.HasTag(ClassificationTags.MarketableNow))
        {
            return BuildDecision(
                classification,
                ItemDisposition.PrepareForMarketBoard,
                FindExplanation(classification, "p5.marketable_now", "Tradable item meets market price and velocity thresholds."),
                topConfidence,
                rules,
                ["Market prices are advisory; manual listing required."],
                "Free Retainer (Market Staging)");
        }

        // 8. P6 Commodities
        if (classification.HasTag(ClassificationTags.Commodity))
        {
            return BuildDecision(
                classification,
                ItemDisposition.AdvisoryOnly,
                FindExplanation(classification, "p6.commodities", "Commodity item eligible for Doman Enclave or vendor turn-in."),
                topConfidence,
                rules,
                ["Advisory turn-in recommendation."],
                "Doman Enclave / Vendor");
        }

        // 9. P7 NPC Trash Candidate (strictly blocked if Unknown or NeedsReview)
        if (classification.HasTag(ClassificationTags.NpcTrashCandidate)
            && !classification.HasTag(ClassificationTags.Unknown)
            && !classification.HasTag(ClassificationTags.NeedsReview))
        {
            return BuildDecision(
                classification,
                ItemDisposition.PrepareForNpcSale,
                FindExplanation(classification, "p7.npc_trash", "Verified low-value item eligible for NPC sale review."),
                topConfidence,
                rules,
                ["Requires explicit review and double confirmation (SELL)."],
                "NPC Vendor");
        }

        // 10. P8 Short-Term Useful
        if (classification.HasTag(ClassificationTags.ShortTermUseful))
        {
            return BuildDecision(
                classification,
                ItemDisposition.MoveToFreeRetainer,
                FindExplanation(classification, "p8.short_term", "Short-term useful material/item."),
                topConfidence,
                rules,
                [],
                "Free Retainer");
        }

        // 11. P9 Long-Term Storage
        if (classification.HasTag(ClassificationTags.LongTermStorage))
        {
            return BuildDecision(
                classification,
                ItemDisposition.MoveToPaidRetainer,
                FindExplanation(classification, "p9.long_term", "Long-term retainable item."),
                topConfidence,
                rules,
                [],
                "Paid Retainer (or Free Fallback)");
        }

        // 11.5 Player inventory policy: keep the bag clean for quick-access essentials.
        if (context.Container.Type == ContainerType.PlayerInventory
            && context.Metadata is not null
            && context.UserOverride?.PinnedContainerId is null
            && !PlayerInventoryPolicy.IsQuickAccessSuitable(context.Metadata, storageGroup, context.Settings, context.StorageGroups))
        {
            return BuildDecision(
                classification,
                ItemDisposition.MoveToFreeRetainer,
                "This item does not belong in the quick-access bag, so it should move to storage.",
                topConfidence,
                rules,
                [],
                "Free Retainer / Saddlebag");
        }

        // 12. P10 Unknown / Fallback
        return BuildDecision(
            classification,
            ItemDisposition.Unknown,
            FindExplanation(classification, RuleSettings.UnknownRuleId, "Insufficient information to recommend movement or sale."),
            topConfidence,
            rules,
            ["Preserve pending clarification; never auto-sell or discard."],
            null);
    }

    private static DispositionDecision ResolveArmouryChest(
        ItemEvaluationContext context,
        ClassificationResult classification,
        float topConfidence,
        IReadOnlyList<string> rules)
    {
        var meta = context.Metadata;

        // 1. Armoire or Glamour Dresser opportunities are the only storage destinations outside the Armoury Chest.
        if (classification.HasTag(ClassificationTags.ArmoireEligible))
        {
            return BuildDecision(
                classification,
                ItemDisposition.AdvisoryOnly,
                FindExplanation(classification, "p4.storage_optimization", "Eligible for Armoire storage."),
                topConfidence,
                rules,
                ["Armoire and Glamour Dresser manipulation is advisory only."],
                "Armoire");
        }

        if (classification.HasTag(ClassificationTags.GlamourDresserDuplicate))
        {
            return BuildDecision(
                classification,
                ItemDisposition.AdvisoryOnly,
                FindExplanation(classification, "p4.storage_optimization", "Item already exists in the Glamour Dresser."),
                topConfidence,
                rules,
                ["Armoire and Glamour Dresser manipulation is advisory only."],
                "Glamour Dresser");
        }

        if (meta is { IsEquippable: true, IsArmoireEligible: false }
            && (meta.EquipLevel <= 1 || meta.ItemLevel <= 1))
        {
            return BuildDecision(
                classification,
                ItemDisposition.AdvisoryOnly,
                "Cosmetic glamour item in the Armoury Chest can be stored in the Glamour Dresser.",
                topConfidence,
                rules,
                ["Armoire and Glamour Dresser manipulation is advisory only."],
                "Glamour Dresser");
        }

        // 2. Gray non-glamour gear (IL > 1) in the Armoury Chest is likely for desynthesis or NPC sale.
        if (IsGrayNonGlamArmouryGear(context.ItemStack, meta, context.Settings.ProtectedItems) && meta is not null)
        {
            var canDesynth = meta.DesynthLevel > 0;
            var canVendor = meta.VendorSellPrice > 0;

            if (classification.HasTag(ClassificationTags.NpcTrashCandidate)
                && !classification.HasTag(ClassificationTags.Unknown)
                && !classification.HasTag(ClassificationTags.NeedsReview))
            {
                return BuildDecision(
                    classification,
                    ItemDisposition.PrepareForNpcSale,
                    canDesynth
                        ? "Gray non-glamour gear (IL > 1) in the Armoury Chest; review for desynthesis or NPC sale."
                        : FindExplanation(classification, "p7.npc_trash", "Gray non-glamour gear (IL > 1) in the Armoury Chest; eligible for NPC sale review."),
                    topConfidence,
                    rules,
                    ["Requires explicit review and double confirmation (SELL)."],
                    canDesynth ? "Desynthesis / NPC Vendor" : "NPC Vendor");
            }

            var destination = (canDesynth, canVendor) switch
            {
                (true, true) => "Desynthesis / NPC Vendor",
                (true, false) => "Desynthesis",
                _ => "NPC Vendor",
            };
            var reason = (canDesynth, canVendor) switch
            {
                (true, true) => "Gray non-glamour gear (IL > 1) in the Armoury Chest; likely for desynthesis or NPC sale.",
                (true, false) => "Gray non-glamour gear (IL > 1) in the Armoury Chest; likely for desynthesis.",
                _ => "Gray non-glamour gear (IL > 1) in the Armoury Chest; likely for NPC sale.",
            };
            return BuildDecision(
                classification,
                ItemDisposition.AdvisoryOnly,
                reason,
                topConfidence,
                rules,
                ["Review manually before desynthesizing or selling to an NPC."],
                destination);
        }

        // 2.5 Non-gearset accessories in Armoury Chest (excluding XP & special accessories) are staged for GC, desynth, or NPC sale.
        if (IsDisposableArmouryAccessory(context.ItemStack, meta, context.Settings.ProtectedItems) && meta is not null)
        {
            var isGc = meta.Rarity is 2 or 3;
            var canDesynth = meta.DesynthLevel > 0;
            var destination = isGc
                ? "Grand Company Expert Delivery"
                : canDesynth
                    ? "Desynthesis"
                    : "NPC Vendor";
            var reason = isGc
                ? "Non-gearset accessory in the Armoury Chest; remove for Grand Company turn-in."
                : canDesynth
                    ? "Non-gearset accessory in the Armoury Chest; remove for desynthesis."
                    : "Non-gearset accessory in the Armoury Chest; remove for NPC sale.";
            return BuildDecision(
                classification,
                isGc || canDesynth ? ItemDisposition.AdvisoryOnly : ItemDisposition.PrepareForNpcSale,
                reason,
                topConfidence,
                rules,
                ["Removed from Armoury Chest to Main Inventory (Inventory 3+) for disposal."],
                destination);
        }

        // 3. Otherwise, keep the item in the Armoury Chest; never recommend moving it to retainers or bags.
        return BuildDecision(
            classification,
            ItemDisposition.Keep,
            "Kept in the Armoury Chest; only move out to the Glamour Dresser or Armoire.",
            topConfidence,
            rules,
            [],
            context.Container.DisplayName);
    }

    internal static bool IsGrayNonGlamArmouryGear(
        ItemStack stack,
        ItemMetadata? meta,
        ProtectedItemSettings? protectedSettings = null)
    {
        if (meta is null || !meta.IsEquippable)
        {
            return false;
        }

        if (string.Equals(stack.SubContainerKey, SlotLinearMapper.ArmourySoulCrystalKey, StringComparison.Ordinal)
            || string.Equals(meta.UiCategoryName, "Soul Crystal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (meta.Rarity != 1 || meta.EquipLevel <= 1 || meta.ItemLevel <= 1)
        {
            return false;
        }

        if (meta.IsArmoireEligible || meta.IsIndisposable || meta.IsUnique)
        {
            return false;
        }

        if (ProtectedRuleEvaluator.IsModifiedEquipment(stack, meta))
        {
            return false;
        }

        if (protectedSettings is not null
            && ProtectionCatalog.Evaluate(stack.ItemId, meta, protectedSettings) != ProtectionKind.None)
        {
            return false;
        }

        return meta.DesynthLevel > 0 || meta.VendorSellPrice > 0;
    }

    internal static bool IsDisposableArmouryAccessory(
        ItemStack stack,
        ItemMetadata? meta,
        ProtectedItemSettings? protectedSettings = null)
    {
        if (meta is null || !meta.IsEquippable)
        {
            return false;
        }

        var isAccessorySlot = stack.SubContainerKey is "ArmoryEar" or "ArmoryNeck" or "ArmoryWrist" or "ArmoryRings"
            || string.Equals(meta.UiCategoryName, "Earrings", StringComparison.OrdinalIgnoreCase)
            || string.Equals(meta.UiCategoryName, "Necklace", StringComparison.OrdinalIgnoreCase)
            || string.Equals(meta.UiCategoryName, "Bracelets", StringComparison.OrdinalIgnoreCase)
            || string.Equals(meta.UiCategoryName, "Ring", StringComparison.OrdinalIgnoreCase);
        if (!isAccessorySlot)
        {
            return false;
        }

        if (meta.EquipLevel <= 1
            || meta.ItemLevel == 1
            || stack.IsHq
            || meta.IsCraftableResult
            || meta.IsArmoireEligible
            || meta.IsIndisposable
            || meta.Rarity == 4
            || stack.Flags.HasFlag(ItemFlags.Relic)
            || ProtectedRuleEvaluator.IsModifiedEquipment(stack, meta))
        {
            return false;
        }

        if (meta.Rarity == 3
            && (meta.IsDyeable
                || meta.Name.StartsWith("Augmented ", StringComparison.OrdinalIgnoreCase)
                || meta.Name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (ProtectionCatalog.Evaluate(stack.ItemId, meta, protectedSettings) != ProtectionKind.None)
        {
            return false;
        }

        return meta.Rarity is 2 or 3 || meta.DesynthLevel > 0 || meta.VendorSellPrice > 0;
    }

    private static DispositionDecision BuildDecision(
        ClassificationResult classification,
        ItemDisposition action,
        string reason,
        float confidence,
        IReadOnlyList<string> supportingRules,
        IReadOnlyList<string> safetyRestrictions,
        string? suggestedDestination)
    {
        return new DispositionDecision
        {
            ItemId = classification.ItemId,
            IdentityKey = classification.IdentityKey,
            Action = action,
            Reason = reason,
            Confidence = confidence,
            SupportingRules = supportingRules,
            SafetyRestrictions = safetyRestrictions,
            SuggestedDestination = suggestedDestination,
            Classification = classification,
        };
    }

    private static string FindExplanation(ClassificationResult classification, string ruleId, string fallback)
    {
        var eval = classification.Evaluations.FirstOrDefault(e => string.Equals(e.RuleId, ruleId, StringComparison.Ordinal));
        return eval?.Explanation ?? fallback;
    }
}
