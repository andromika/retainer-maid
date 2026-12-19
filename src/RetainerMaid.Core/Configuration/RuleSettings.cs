using System.Text.Json;
using System.Text.Json.Serialization;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Configuration;

public sealed class CustomRuleDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int Priority { get; init; } = 450;
    public bool Enabled { get; init; } = true;
    public HashSet<uint> MatchItemIds { get; init; } = [];
    public HashSet<string> MatchUiCategoryNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public uint? MatchMinItemLevel { get; init; }
    public uint? MatchMaxItemLevel { get; init; }
    public bool? MatchIsHq { get; init; }
    public bool? MatchIsUntradable { get; init; }
    public List<string> EmitTags { get; init; } = [];
    public string Explanation { get; init; } = string.Empty;
}

public sealed class RuleSettings
{
    public const string ProtectedRuleId = "p0.protected";
    public const string UnknownRuleId = "p10.unknown";

    public Dictionary<string, bool> RuleEnabledOverrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> RulePriorityOverrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    // P5 Marketable Now thresholds
    public int MinMarketPriceGil { get; set; } = 1000;
    public double MinSaleVelocityPerDay { get; set; } = 10.0;
    public double MarketTaxRate { get; set; } = 0.05;

    // P7 NPC Trash thresholds
    public int MaxNpcTrashMarketPriceGil { get; set; } = 500;
    public double MaxNpcTrashSaleVelocityPerDay { get; set; } = 2.0;
    public byte MaxNpcTrashRarity { get; set; } = 1;
    public bool AllowHqNpcTrash { get; set; }
    public bool AllowCraftingIngredientNpcTrash { get; set; }

    // P6 Commodities
    public uint MinCommodityVendorValue { get; set; } = 500;

    public HashSet<uint> ImmediatelyUsefulItemIds { get; init; } = [];
    public HashSet<uint> EssentialItemIds { get; init; } = [];
    public HashSet<uint> ActiveGoalItemIds { get; init; } = [];
    public HashSet<uint> CommodityItemIds { get; init; } = [];
    public HashSet<string> ImmediatelyUsefulUiCategories { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Medicine",
        "Meal",
    };

    public List<CustomRuleDefinition> CustomRules { get; init; } = [];

    /// <summary>Special accessory and Field Operation protection catalog additions.</summary>
    public ProtectedItemSettings ProtectedItems { get; init; } = new();

    /// <summary>ItemIds verified as easy (or not easy) to reacquire for destructive preflight.</summary>
    public ReacquisitionSettings Reacquisition { get; init; } = new();
}

public static class RuleConfigurationSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string ExportJson(RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return JsonSerializer.Serialize(settings, JsonOptions);
    }

    public static RuleSettings ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Rule configuration JSON cannot be empty.", nameof(json));
        }

        var imported = JsonSerializer.Deserialize<RuleSettings>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize RuleSettings.");

        // Mandatory safety invariant: imported configs cannot disable P0 protection or P10 unknown handling.
        imported.RuleEnabledOverrides.Remove(RuleSettings.ProtectedRuleId);
        imported.RuleEnabledOverrides.Remove(RuleSettings.UnknownRuleId);

        return imported;
    }
}
