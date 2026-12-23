using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Classification;

public sealed class ProtectedRuleEvaluator : IRuleEvaluator
{
    public string Id => RuleSettings.ProtectedRuleId;
    public int DefaultPriority => 0;
    public bool CanBeDisabled => false;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var tags = new List<string>();
        var reasons = new List<string>();
        var stack = context.ItemStack;
        var meta = context.Metadata;

        // Materia is never Off-Limits / Protected in storage containers.
        if (StorageGroupResolver.IsMateriaItem(meta)
            && context.Container.Type is not (ContainerType.Equipped or ContainerType.RetainerEquipped or ContainerType.RetainerMarket))
        {
            return null;
        }

        if (context.UserOverride?.IsOffLimits == true)
        {
            tags.Add(ClassificationTags.OffLimits);
            reasons.Add("marked Off-Limits by user");
        }

        if (context.Container.Type is ContainerType.Equipped or ContainerType.RetainerEquipped or ContainerType.RetainerMarket)
        {
            tags.Add(ClassificationTags.Protected);
            reasons.Add($"in protected container ({context.Container.Type})");
        }

        if (context.Ownership?.Flags.HasFlag(OwnershipFlags.Protected) == true)
        {
            tags.Add(ClassificationTags.Protected);
            reasons.Add("equipped or member of an active gearset");
        }

        if (stack.Flags.HasFlag(ItemFlags.Relic))
        {
            tags.Add(ClassificationTags.Protected);
            reasons.Add("Relic item flag");
        }

        if (meta?.IsIndisposable == true)
        {
            tags.Add(ClassificationTags.Protected);
            reasons.Add("marked indisposable in Lumina");
        }

        if (IsModifiedEquipment(stack, meta))
        {
            tags.Add(ClassificationTags.Protected);
            tags.Add(ClassificationTags.ModifiedEquipment);
            reasons.Add("modified equipment (materia, dyes, glamour, or spiritbond)");
        }

        var protection = ProtectionCatalog.Evaluate(stack.ItemId, meta, context.Settings.ProtectedItems);
        if (protection == ProtectionKind.SpecialAccessory)
        {
            tags.Add(ClassificationTags.Protected);
            reasons.Add("special accessory protected by the catalog");
        }
        else if (protection == ProtectionKind.UserProtected)
        {
            tags.Add(ClassificationTags.Protected);
            reasons.Add("protected by user catalog");
        }
        else if (protection == ProtectionKind.FieldOperationEquipment)
        {
            // Field Operation gear must not be sold/turned in/desynthed, but it may still be relocated.
            tags.Add(ClassificationTags.FieldOperationEquipment);
            reasons.Add("Field Operation equipment");
        }

        if (tags.Count == 0)
        {
            return null;
        }

        if (!tags.Contains(ClassificationTags.Protected))
        {
            tags.Insert(0, ClassificationTags.Protected);
        }

        return new RuleEvaluation
        {
            RuleId = Id,
            Priority = DefaultPriority,
            Tags = tags.Distinct(StringComparer.Ordinal).ToList(),
            Confidence = 1.0f,
            Explanation = $"Protected ({string.Join("; ", reasons)}).",
        };
    }

    internal static bool IsModifiedEquipment(ItemStack stack, ItemMetadata? meta)
    {
        var isEquipment = meta is not null
            && !meta.IsCollectable
            && !stack.Flags.HasFlag(ItemFlags.Collectable)
            && (meta.IsEquippable || meta.EquipLevel > 0);
        if (!isEquipment)
        {
            return false;
        }

        var hasMateria = stack.MateriaIds.Any(id => id != 0);
        var hasStains = stack.StainIds.Any(s => s != 0);
        return hasMateria
            || hasStains
            || stack.GlamourId != 0
            || stack.SpiritbondOrCollectability > 0
            || stack.Flags.HasFlag(ItemFlags.CompanyCrestApplied);
    }
}

public sealed class ImmediatelyUsefulRuleEvaluator : IRuleEvaluator
{
    public string Id => "p1.immediately_useful";
    public int DefaultPriority => 100;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var settings = context.Settings;
        var itemId = context.ItemStack.ItemId;
        var meta = context.Metadata;

        if (settings.ImmediatelyUsefulItemIds.Contains(itemId))
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.ImmediatelyUseful],
                Confidence = 0.95f,
                Explanation = "Item ID is listed in Immediately Useful items.",
            };
        }

        if (meta is not null
            && !string.IsNullOrWhiteSpace(meta.UiCategoryName)
            && settings.ImmediatelyUsefulUiCategories.Contains(meta.UiCategoryName))
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.ImmediatelyUseful],
                Confidence = 0.85f,
                Explanation = $"UI category '{meta.UiCategoryName}' is configured as Immediately Useful.",
            };
        }

        if (meta is not null && context.UsageProfile is not { Confidence: >= 0.50f })
        {
            var itemGroup = StorageGroupResolver.Resolve(
                itemId,
                meta.Name,
                meta.UiCategoryName,
                meta.IsEquippable,
                context.StorageGroups,
                meta.SearchCategoryName);
            if (PlayerInventoryPolicy.IsCategoryQuickAccessSuitable(meta, itemGroup))
            {
                return new RuleEvaluation
                {
                    RuleId = Id,
                    Priority = DefaultPriority,
                    Tags = [ClassificationTags.ImmediatelyUseful],
                    Confidence = 0.80f,
                    Explanation = $"{meta.Name} is a quick-access item for the player bag.",
                };
            }
        }

        if (context.UsageProfile is { Confidence: >= 0.50f } usage
            && (usage.Tier == ItemUsageTier.Frequent || usage.UsageScore >= 0.70))
        {
            var group = StorageGroupResolver.Resolve(
                itemId,
                meta?.Name,
                meta?.UiCategoryName,
                meta?.IsEquippable == true,
                context.StorageGroups,
                meta?.SearchCategoryName);
            if (!PlayerInventoryPolicy.IsCategoryQuickAccessSuitable(meta, group))
            {
                return null;
            }

            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.ImmediatelyUseful],
                Confidence = Math.Clamp(usage.Confidence, 0.70f, 0.95f),
                Explanation = $"Learned frequent usage — {usage.EvidenceSummary}",
            };
        }

        return null;
    }
}

public sealed class ActiveGoalsRuleEvaluator : IRuleEvaluator
{
    public string Id => "p2.active_goals";
    public int DefaultPriority => 200;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        if (context.Settings.ActiveGoalItemIds.Contains(context.ItemStack.ItemId))
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.ActiveGoal],
                Confidence = 0.95f,
                Explanation = "Item ID is configured in user Active Goals.",
            };
        }

        if (context.Metadata?.IsCraftingIngredient == true
            && context.UsageProfile is { Confidence: >= 0.40f, UsageScore: >= 0.45 } usage)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.ActiveGoal],
                Confidence = Math.Clamp(usage.Confidence, 0.65f, 0.90f),
                Explanation = $"Active crafting material usage — {usage.EvidenceSummary}",
            };
        }

        return null;
    }
}

public sealed class OwnershipRedundancyRuleEvaluator : IRuleEvaluator
{
    public string Id => "p3.ownership_redundancy";
    public int DefaultPriority => 300;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var own = context.Ownership;
        if (own is null)
        {
            return null;
        }

        var tags = new List<string>();
        var reasons = new List<string>();

        if (own.Flags.HasFlag(OwnershipFlags.AlreadyOwned))
        {
            tags.Add(ClassificationTags.AlreadyOwned);
        }

        if (own.Flags.HasFlag(OwnershipFlags.TradableDuplicate) && ItemTradeability.CanSellOnMarket(context.ItemStack, context.Metadata))
        {
            tags.Add(ClassificationTags.TradableDuplicate);
            tags.Add(ClassificationTags.Redundant);
            reasons.Add("already owned/unlocked and tradable");
        }
        else if (own.Flags.HasFlag(OwnershipFlags.Redundant))
        {
            tags.Add(ClassificationTags.Redundant);
            reasons.Add(own.Summary);
        }

        if (own.Flags.HasFlag(OwnershipFlags.Reclaimable))
        {
            tags.Add(ClassificationTags.Reclaimable);
        }

        if (own.Flags.HasFlag(OwnershipFlags.Irreplaceable))
        {
            tags.Add(ClassificationTags.Irreplaceable);
        }

        if (own.OverallStatus == OwnershipStatus.NotOwned
            && own.HighestConfidence == OwnershipConfidence.Verified
            && context.Metadata?.ItemActionType > 0)
        {
            tags.Add(ClassificationTags.UnownedCollectible);
            reasons.Add("collectible not yet unlocked by character");
        }

        if (tags.Count == 0)
        {
            return null;
        }

        var conf = own.HighestConfidence switch
        {
            OwnershipConfidence.Verified => 0.95f,
            OwnershipConfidence.Cached => 0.70f,
            _ => 0.40f,
        };

        return new RuleEvaluation
        {
            RuleId = Id,
            Priority = DefaultPriority,
            Tags = tags.Distinct(StringComparer.Ordinal).ToList(),
            Confidence = conf,
            Explanation = reasons.Count > 0
                ? $"Ownership check ({own.HighestConfidence}): {string.Join("; ", reasons)}."
                : $"Ownership check ({own.HighestConfidence}): {own.Summary}.",
        };
    }
}

public sealed class StorageOptimizationRuleEvaluator : IRuleEvaluator
{
    public string Id => "p4.storage_optimization";
    public int DefaultPriority => 400;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var meta = context.Metadata;
        var tags = new List<string>();
        var reasons = new List<string>();

        if (meta is { IsArmoireEligible: true } && context.Container.Type != ContainerType.Armoire)
        {
            tags.Add(ClassificationTags.ArmoireEligible);
            tags.Add(ClassificationTags.AdvisoryCandidate);
            reasons.Add("eligible for Armoire storage");
        }

        if (meta is { IsEquippable: true, EquipLevel: > 1 }
            && context.Ownership?.Evidences.Any(e => e.Source == OwnershipSource.GlamourDresser && e.Status == OwnershipStatus.Owned) == true
            && context.Container.Type != ContainerType.GlamourDresser)
        {
            tags.Add(ClassificationTags.GlamourDresserDuplicate);
            tags.Add(ClassificationTags.AdvisoryCandidate);
            reasons.Add("item already exists in Glamour Dresser");
        }

        if (meta is { EquipLevel: > 0 }
            && context.Container.Type is ContainerType.PlayerInventory or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
        {
            tags.Add(ClassificationTags.EquipmentOutsideArmoury);
            reasons.Add($"equippable gear sitting in {context.Container.DisplayName}");
        }

        if (meta is { StackSize: > 1 }
            && context.SameIdentityStackCount > 1
            && context.ItemStack.Quantity < meta.StackSize)
        {
            tags.Add(ClassificationTags.SplitStack);
            tags.Add(ClassificationTags.ConsolidationCandidate);
            reasons.Add($"partial stack ({context.ItemStack.Quantity}/{meta.StackSize}) across {context.SameIdentityStackCount} stacks");
        }

        if (tags.Count == 0)
        {
            return null;
        }

        return new RuleEvaluation
        {
            RuleId = Id,
            Priority = DefaultPriority,
            Tags = tags.Distinct(StringComparer.Ordinal).ToList(),
            Confidence = 0.85f,
            Explanation = $"Storage optimization: {string.Join("; ", reasons)}.",
        };
    }
}

public sealed class MarketableNowRuleEvaluator : IRuleEvaluator
{
    public string Id => "p5.marketable_now";
    public int DefaultPriority => 500;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var meta = context.Metadata;
        var price = context.MarketPrice;
        if (!ItemTradeability.CanSellOnMarket(context.ItemStack, meta) || meta is null || price is null)
        {
            return null;
        }

        if (price.Reliability is not (MarketDataReliability.Fresh or MarketDataReliability.Cached) || price.Record is null)
        {
            return null;
        }

        var unitPrice = price.Record.GetPreferredUnitPrice(context.ItemStack.IsHq);
        if (!unitPrice.HasValue)
        {
            return null;
        }

        var settings = context.Settings;
        var netUnitPrice = unitPrice.Value * (1.0 - settings.MarketTaxRate);
        var velocity = price.Record.EffectiveVelocity;

        if (netUnitPrice >= settings.MinMarketPriceGil
            && velocity >= settings.MinSaleVelocityPerDay
            && netUnitPrice > meta.VendorSellPrice)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.MarketableNow, ClassificationTags.HighLiquidity],
                Confidence = price.Reliability == MarketDataReliability.Fresh ? 0.90f : 0.75f,
                Explanation = $"Marketable ({price.ScopeName} {price.Reliability}): net {netUnitPrice:N0}g >= {settings.MinMarketPriceGil:N0}g and {velocity:0.0}/day >= {settings.MinSaleVelocityPerDay:0.0}/day.",
            };
        }

        return null;
    }
}

public sealed class CommoditiesRuleEvaluator : IRuleEvaluator
{
    public string Id => "p6.commodities";
    public int DefaultPriority => 600;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var meta = context.Metadata;
        if (meta is null)
        {
            return null;
        }

        if (context.Settings.CommodityItemIds.Contains(meta.ItemId))
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.Commodity, ClassificationTags.DomanEnclaveCandidate, ClassificationTags.AdvisoryCandidate],
                Confidence = 0.90f,
                Explanation = $"Configured commodity item (vendor value {meta.VendorSellPrice:N0}g).",
            };
        }

        if (meta.StackSize > 1
            && meta.VendorSellPrice >= context.Settings.MinCommodityVendorValue
            && !meta.IsCraftingIngredient
            && meta.IsUntradable)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.Commodity, ClassificationTags.DomanEnclaveCandidate, ClassificationTags.AdvisoryCandidate],
                Confidence = 0.75f,
                Explanation = $"High-value untradable vendor commodity ({meta.VendorSellPrice:N0}g).",
            };
        }

        return null;
    }
}

public sealed class NpcTrashCandidateRuleEvaluator : IRuleEvaluator
{
    public string Id => "p7.npc_trash";
    public int DefaultPriority => 700;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var stack = context.ItemStack;
        var meta = context.Metadata;
        var settings = context.Settings;

        if (meta is null || meta.VendorSellPrice == 0)
        {
            return null;
        }

        var npcProtection = ProtectionCatalog.Evaluate(stack.ItemId, meta, settings.ProtectedItems);
        if (npcProtection != ProtectionKind.None)
        {
            return null;
        }

        // Strict conservative safety exclusions
        if (context.UserOverride?.IsOffLimits == true
            || context.Container.Type is ContainerType.Equipped or ContainerType.RetainerEquipped or ContainerType.RetainerMarket
            || context.Ownership?.Flags.HasFlag(OwnershipFlags.Protected) == true
            || meta.IsIndisposable
            || meta.IsUnique
            || meta.IsArmoireEligible
            || ProtectedRuleEvaluator.IsModifiedEquipment(stack, meta))
        {
            return null;
        }

        if (stack.IsHq && !settings.AllowHqNpcTrash)
        {
            return null;
        }

        if (meta.Rarity > settings.MaxNpcTrashRarity)
        {
            return null;
        }

        if (meta.IsCraftingIngredient && !settings.AllowCraftingIngredientNpcTrash)
        {
            return null;
        }

        // Never recommend selling a collectible whose unlock status is unknown or not owned
        if (meta.ItemActionType > 0)
        {
            var unlockEv = context.Ownership?.Evidences.FirstOrDefault(e => e.Source == OwnershipSource.UnlockState);
            if (unlockEv is null || unlockEv.Status != OwnershipStatus.Owned || unlockEv.Confidence != OwnershipConfidence.Verified)
            {
                return null;
            }
        }

        if (!meta.IsUntradable)
        {
            var price = context.MarketPrice;
            if (price is null || price.Reliability is not (MarketDataReliability.Fresh or MarketDataReliability.Cached) || price.Record is null)
            {
                return null;
            }

            var unitPrice = price.Record.GetPreferredUnitPrice(stack.IsHq);
            if (!unitPrice.HasValue)
            {
                return null;
            }

            var velocity = price.Record.EffectiveVelocity;
            if (unitPrice.Value > settings.MaxNpcTrashMarketPriceGil || velocity > settings.MaxNpcTrashSaleVelocityPerDay)
            {
                return null;
            }

            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.NpcTrashCandidate, ClassificationTags.LowValue],
                Confidence = price.Reliability == MarketDataReliability.Fresh ? 0.85f : 0.70f,
                Explanation = $"Verified low-value item: market {unitPrice.Value:N0}g <= {settings.MaxNpcTrashMarketPriceGil:N0}g, velocity {velocity:0.0}/day <= {settings.MaxNpcTrashSaleVelocityPerDay:0.0}/day, vendor {meta.VendorSellPrice:N0}g.",
            };
        }

        // Untradable non-unique common junk (non-equipment, non-ingredient, non-collectible/already-verified)
        if (meta.EquipLevel == 0)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.NpcTrashCandidate, ClassificationTags.LowValue],
                Confidence = 0.70f,
                Explanation = $"Untradable common item (rarity {meta.Rarity}) with vendor value {meta.VendorSellPrice:N0}g.",
            };
        }

        return null;
    }
}

public sealed class ShortTermStorageRuleEvaluator : IRuleEvaluator
{
    public string Id => "p8.short_term";
    public int DefaultPriority => 800;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var meta = context.Metadata;
        if (meta is null)
        {
            return null;
        }

        if (context.UsageProfile is { Confidence: >= 0.35f, UsageScore: >= 0.25 } usage)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.ShortTermUseful],
                Confidence = Math.Clamp(usage.Confidence, 0.65f, 0.90f),
                Explanation = $"Recent/occasional usage — {usage.EvidenceSummary}",
            };
        }

        if (meta.IsCraftingIngredient || meta.IsCollectable)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.ShortTermUseful],
                Confidence = 0.75f,
                Explanation = meta.IsCraftingIngredient
                    ? "Crafting ingredient suited for short-term free retainer storage."
                    : "Collectable item suited for short-term storage.",
            };
        }

        return null;
    }
}

public sealed class LongTermStorageRuleEvaluator : IRuleEvaluator
{
    public string Id => "p9.long_term";
    public int DefaultPriority => 900;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        var meta = context.Metadata;
        if (meta is null)
        {
            return null;
        }

        if (context.UsageProfile is { Confidence: >= 0.40f, Tier: ItemUsageTier.Dormant } usage)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.LongTermStorage],
                Confidence = Math.Clamp(usage.Confidence, 0.65f, 0.90f),
                Explanation = $"Dormant item suited for long-term storage — {usage.EvidenceSummary}",
            };
        }

        var unitPrice = context.MarketPrice?.Record?.GetPreferredUnitPrice(context.ItemStack.IsHq);
        if (ItemTradeability.CanSellOnMarket(context.ItemStack, meta)
            && context.MarketPrice?.Reliability is MarketDataReliability.Fresh or MarketDataReliability.Cached
            && unitPrice is >= 1000)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.LongTermStorage],
                Confidence = 0.70f,
                Explanation = $"Valuable item ({unitPrice.Value:N0}g) with lower velocity; retain in long-term storage.",
            };
        }

        if (meta.EquipLevel > 0 || meta.Rarity > 1 || meta.IsUnique)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.LongTermStorage],
                Confidence = 0.65f,
                Explanation = "Equipment, rare, or unique item suited for long-term storage.",
            };
        }

        return null;
    }
}

public sealed class UnknownItemRuleEvaluator : IRuleEvaluator
{
    public string Id => RuleSettings.UnknownRuleId;
    public int DefaultPriority => 1000;
    public bool CanBeDisabled => false;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        if (context.Metadata is null)
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.Unknown, ClassificationTags.NeedsReview],
                Confidence = 1.0f,
                Explanation = "Missing Lumina metadata; preserve until resolved.",
            };
        }

        if (ItemTradeability.CanSellOnMarket(context.ItemStack, context.Metadata)
            && (context.MarketPrice is null || context.MarketPrice.Reliability is MarketDataReliability.Missing or MarketDataReliability.Stale))
        {
            return new RuleEvaluation
            {
                RuleId = Id,
                Priority = DefaultPriority,
                Tags = [ClassificationTags.Unknown, ClassificationTags.NeedsReview],
                Confidence = 0.90f,
                Explanation = $"Tradable item with {context.MarketPrice?.Reliability.ToString() ?? "Missing"} market data; preserve pending price check.",
            };
        }

        return null;
    }
}

public sealed class CustomRuleEvaluator : IRuleEvaluator
{
    private readonly CustomRuleDefinition _definition;

    public CustomRuleEvaluator(CustomRuleDefinition definition)
    {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
    }

    public string Id => $"custom.{_definition.Id}";
    public int DefaultPriority => _definition.Priority;
    public bool CanBeDisabled => true;

    public RuleEvaluation? Evaluate(ItemEvaluationContext context)
    {
        if (!_definition.Enabled || _definition.EmitTags.Count == 0)
        {
            return null;
        }

        var stack = context.ItemStack;
        var meta = context.Metadata;

        if (_definition.MatchItemIds.Count > 0 && !_definition.MatchItemIds.Contains(stack.ItemId))
        {
            return null;
        }

        if (_definition.MatchUiCategoryNames.Count > 0
            && (meta is null || !_definition.MatchUiCategoryNames.Contains(meta.UiCategoryName)))
        {
            return null;
        }

        if (_definition.MatchMinItemLevel.HasValue && (meta is null || meta.ItemLevel < _definition.MatchMinItemLevel.Value))
        {
            return null;
        }

        if (_definition.MatchMaxItemLevel.HasValue && (meta is null || meta.ItemLevel > _definition.MatchMaxItemLevel.Value))
        {
            return null;
        }

        if (_definition.MatchIsHq.HasValue && stack.IsHq != _definition.MatchIsHq.Value)
        {
            return null;
        }

        if (_definition.MatchIsUntradable.HasValue && (meta is null || meta.IsUntradable != _definition.MatchIsUntradable.Value))
        {
            return null;
        }

        var explanation = string.IsNullOrWhiteSpace(_definition.Explanation)
            ? $"Matched custom rule '{_definition.Name}'."
            : _definition.Explanation;

        return new RuleEvaluation
        {
            RuleId = Id,
            Priority = DefaultPriority,
            Tags = _definition.EmitTags.Distinct(StringComparer.Ordinal).ToList(),
            Confidence = 0.90f,
            Explanation = explanation,
        };
    }
}
