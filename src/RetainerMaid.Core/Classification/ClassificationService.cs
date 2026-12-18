using RetainerMaid.Core.Configuration;

namespace RetainerMaid.Core.Classification;

public interface IClassificationService
{
    ClassificationResult Classify(ItemEvaluationContext context);
}

public sealed class ClassificationService : IClassificationService
{
    private readonly IReadOnlyList<IRuleEvaluator> _builtInRules;

    public ClassificationService(IEnumerable<IRuleEvaluator>? customBuiltInRules = null)
    {
        _builtInRules = customBuiltInRules?.ToList() ?? CreateDefaultBuiltInRules();
    }

    public static IReadOnlyList<IRuleEvaluator> CreateDefaultBuiltInRules() =>
    [
        new ProtectedRuleEvaluator(),
        new ImmediatelyUsefulRuleEvaluator(),
        new ActiveGoalsRuleEvaluator(),
        new OwnershipRedundancyRuleEvaluator(),
        new StorageOptimizationRuleEvaluator(),
        new MarketableNowRuleEvaluator(),
        new CommoditiesRuleEvaluator(),
        new NpcTrashCandidateRuleEvaluator(),
        new ShortTermStorageRuleEvaluator(),
        new LongTermStorageRuleEvaluator(),
        new UnknownItemRuleEvaluator(),
    ];

    public ClassificationResult Classify(ItemEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = context.Settings;
        var allRules = _builtInRules
            .Concat(settings.CustomRules.Select(r => new CustomRuleEvaluator(r)))
            .Where(rule => IsRuleEnabled(rule, settings))
            .Select(rule => (Rule: rule, EffectivePriority: GetEffectivePriority(rule, settings)))
            .OrderBy(x => x.EffectivePriority)
            .ThenBy(x => x.Rule.Id, StringComparer.Ordinal)
            .ToList();

        var tags = new HashSet<string>(StringComparer.Ordinal);
        var evaluations = new List<RuleEvaluation>();

        if (!string.IsNullOrWhiteSpace(context.UserOverride?.CustomTag))
        {
            tags.Add(context.UserOverride.CustomTag);
            tags.Add(ClassificationTags.UserOverride);
            evaluations.Add(new RuleEvaluation
            {
                RuleId = "user.custom_tag",
                Priority = 10,
                Tags = [context.UserOverride.CustomTag, ClassificationTags.UserOverride],
                Confidence = 1.0f,
                Explanation = $"User-assigned tag '{context.UserOverride.CustomTag}'.",
            });
        }

        foreach (var (rule, effectivePriority) in allRules)
        {
            // P10 Unknown only acts as a conservative safeguard if item has missing metadata/price OR no substantive non-P4 classification matched.
            if (rule.Id == RuleSettings.UnknownRuleId && evaluations.Count > 0 && !NeedsUnknownSafeguard(tags, context))
            {
                continue;
            }

            var eval = rule.Evaluate(context);
            if (eval is null)
            {
                continue;
            }

            var normalizedEval = eval.Priority == effectivePriority
                ? eval
                : new RuleEvaluation
                {
                    RuleId = eval.RuleId,
                    Priority = effectivePriority,
                    Tags = eval.Tags,
                    Confidence = eval.Confidence,
                    Explanation = eval.Explanation,
                };

            evaluations.Add(normalizedEval);
            foreach (var tag in normalizedEval.Tags)
            {
                tags.Add(tag);
            }
        }

        if (evaluations.Count == 0)
        {
            tags.Add(ClassificationTags.Unknown);
            tags.Add(ClassificationTags.NeedsReview);
            evaluations.Add(new RuleEvaluation
            {
                RuleId = RuleSettings.UnknownRuleId,
                Priority = 1000,
                Tags = [ClassificationTags.Unknown, ClassificationTags.NeedsReview],
                Confidence = 1.0f,
                Explanation = "No classification rule matched; preserving for manual review.",
            });
        }

        return new ClassificationResult
        {
            ItemId = context.ItemStack.ItemId,
            IdentityKey = context.ItemStack.IdentityKey,
            Tags = tags,
            Evaluations = evaluations,
        };
    }

    private static bool IsRuleEnabled(IRuleEvaluator rule, RuleSettings settings)
    {
        if (!rule.CanBeDisabled)
        {
            return true;
        }

        return !settings.RuleEnabledOverrides.TryGetValue(rule.Id, out var enabled) || enabled;
    }

    private static int GetEffectivePriority(IRuleEvaluator rule, RuleSettings settings)
    {
        return settings.RulePriorityOverrides.TryGetValue(rule.Id, out var prio)
            ? prio
            : rule.DefaultPriority;
    }

    private static bool NeedsUnknownSafeguard(HashSet<string> tags, ItemEvaluationContext context)
    {
        if (context.Metadata is null)
        {
            return true;
        }

        // If protected, immediately useful, active goal, or already has a clear non-unknown disposition tag, don't force Unknown unless market data is missing on an otherwise unclassified tradable item.
        if (tags.Contains(ClassificationTags.Protected)
            || tags.Contains(ClassificationTags.ImmediatelyUseful)
            || tags.Contains(ClassificationTags.ActiveGoal)
            || tags.Contains(ClassificationTags.ShortTermUseful)
            || tags.Contains(ClassificationTags.LongTermStorage)
            || tags.Contains(ClassificationTags.Commodity))
        {
            return false;
        }

        return true;
    }
}
