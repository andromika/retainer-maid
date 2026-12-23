using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Classification;

public static class ClassificationTags
{
    public const string Protected = "Protected";
    public const string OffLimits = "OffLimits";
    public const string ModifiedEquipment = "ModifiedEquipment";
    public const string ImmediatelyUseful = "ImmediatelyUseful";
    public const string ActiveGoal = "ActiveGoal";
    public const string AlreadyOwned = "AlreadyOwned";
    public const string Redundant = "Redundant";
    public const string TradableDuplicate = "TradableDuplicate";
    public const string Reclaimable = "Reclaimable";
    public const string Irreplaceable = "Irreplaceable";
    public const string UnownedCollectible = "UnownedCollectible";
    public const string ArmoireEligible = "ArmoireEligible";
    public const string GlamourDresserDuplicate = "GlamourDresserDuplicate";
    public const string EquipmentOutsideArmoury = "EquipmentOutsideArmoury";
    public const string SplitStack = "SplitStack";
    public const string ConsolidationCandidate = "ConsolidationCandidate";
    public const string AdvisoryCandidate = "AdvisoryCandidate";
    public const string MarketableNow = "MarketableNow";
    public const string HighLiquidity = "HighLiquidity";
    public const string Commodity = "Commodity";
    public const string DomanEnclaveCandidate = "DomanEnclaveCandidate";
    public const string NpcTrashCandidate = "NpcTrashCandidate";
    public const string LowValue = "LowValue";
    public const string ShortTermUseful = "ShortTermUseful";
    public const string LongTermStorage = "LongTermStorage";
    public const string Unknown = "Unknown";
    public const string NeedsReview = "NeedsReview";
    public const string UserOverride = "UserOverride";
    public const string FieldOperationEquipment = "FieldOperationEquipment";
}

public sealed class ItemEvaluationContext
{
    public required ItemStack ItemStack { get; init; }
    public required ContainerSnapshot Container { get; init; }
    public SnapshotFreshness Freshness { get; init; } = SnapshotFreshness.Fresh;
    public ItemMetadata? Metadata { get; init; }
    public MarketPriceEvaluation? MarketPrice { get; init; }
    public OwnershipAssessment? Ownership { get; init; }
    public UserItemOverride? UserOverride { get; init; }
    public RuleSettings Settings { get; init; } = new();
    public int SameIdentityStackCount { get; init; } = 1;
    public ItemUsageProfile? UsageProfile { get; init; }
    public StorageGroupSettings StorageGroups { get; init; } = new();
}

public sealed class RuleEvaluation
{
    public required string RuleId { get; init; }
    public required int Priority { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public float Confidence { get; init; } = 1.0f;
    public required string Explanation { get; init; }
}

public sealed class ClassificationResult
{
    public required uint ItemId { get; init; }
    public required string IdentityKey { get; init; }
    public required IReadOnlySet<string> Tags { get; init; }
    public required IReadOnlyList<RuleEvaluation> Evaluations { get; init; }

    public bool HasTag(string tag) => Tags.Contains(tag);
}

public interface IRuleEvaluator
{
    string Id { get; }
    int DefaultPriority { get; }
    bool CanBeDisabled { get; }
    RuleEvaluation? Evaluate(ItemEvaluationContext context);
}

public static class RuleDisplayNames
{
    public static string Format(string ruleId) => ruleId switch
    {
        "p0.protected" => "Protected & Safety",
        "p1.immediately_useful" => "Immediately Useful",
        "p2.active_goals" => "Active Goals",
        "p3.ownership_redundancy" => "Ownership & Duplicates",
        "p4.storage_optimization" => "Storage Optimization",
        "p5.marketable_now" => "Market Board Candidates",
        "p6.commodities" => "Commodities & Bulk Materials",
        "p7.npc_trash" => "NPC Vendor Candidates",
        "p8.short_term" => "Short-Term Storage",
        "p9.long_term" => "Long-Term Storage",
        "p10.unknown" => "Unknown / Needs Review",
        "user.custom_tag" => "User Tag",
        _ when ruleId.StartsWith("custom.", StringComparison.Ordinal) => "Custom Rule",
        _ => ruleId,
    };
}
