using System.Text.Json;
using System.Text.Json.Serialization;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Configuration;

public enum RetainerTemplatePreset
{
    Balanced = 0,
    CrafterGatherer = 1,
    RaiderCombat = 2,
    MarketSeller = 3,
}

public sealed class ConfigurationExportBundle
{
    public int FormatVersion { get; init; } = 1;
    public required RuleSettings Rules { get; init; }
    public required PlanningSettings Planning { get; init; }
    public List<UserItemOverride> Overrides { get; init; } = [];
}

public sealed class RetainerTemplateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public void ApplyPreset(
        RetainerTemplatePreset preset,
        CharacterInventoryState state,
        PlanningSettings settings)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settings);

        var retainers = state.Containers
            .Select(c => c.Snapshot)
            .Where(s => s.Type == ContainerType.Retainer && s.IsAvailable)
            .OrderBy(s => s.IsPaidRetainer == true ? 1 : 0)
            .ThenBy(s => s.ContainerId, StringComparer.Ordinal)
            .ToList();

        settings.RetainerRoles.Clear();

        switch (preset)
        {
            case RetainerTemplatePreset.Balanced:
                settings.PlayerInventoryFreeSlotReserve = PlayerInventoryPolicy.MinimumVacantSlots;
                settings.DefaultMaxUtilization = 0.95;
                settings.AllowPaidRetainerFallbackToFree = true;
                for (var i = 0; i < retainers.Count; i++)
                {
                    var r = retainers[i];
                    var isPaid = r.IsPaidRetainer == true;
                    settings.RetainerRoles[r.ContainerId] = new RetainerRoleConfig
                    {
                        ContainerId = r.ContainerId,
                        RoleName = i == 0 ? "Active & Market Staging" : (isPaid ? "Long-Term Archive" : "General Materials"),
                        Tier = isPaid ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
                        Priority = (i + 1) * 10,
                        MaxUtilization = settings.DefaultMaxUtilization,
                        PreferredDispositions = i == 0
                            ? [ItemDisposition.PrepareForMarketBoard, ItemDisposition.MoveToFreeRetainer, ItemDisposition.Consolidate]
                            : (isPaid ? [ItemDisposition.MoveToPaidRetainer, ItemDisposition.Keep] : [ItemDisposition.MoveToFreeRetainer, ItemDisposition.KeepAccessible]),
                    };
                }
                break;

            case RetainerTemplatePreset.CrafterGatherer:
                settings.PlayerInventoryFreeSlotReserve = PlayerInventoryPolicy.MinimumVacantSlots;
                settings.DefaultMaxUtilization = 0.95;
                settings.AllowPaidRetainerFallbackToFree = true;
                for (var i = 0; i < retainers.Count; i++)
                {
                    var r = retainers[i];
                    var isPaid = r.IsPaidRetainer == true;
                    var roleName = (i % 3) switch
                    {
                        0 => "Crafting Metals & Lumber",
                        1 => "Cloth, Leather & Stone",
                        _ => "Alchemy, Food & Market",
                    };
                    var categories = (i % 3) switch
                    {
                        0 => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Metal", "Lumber", "Parts" },
                        1 => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Cloth", "Leather", "Stone", "Bone" },
                        _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Reagent", "Ingredient", "Catalyst", "Meal", "Medicine" },
                    };
                    settings.RetainerRoles[r.ContainerId] = new RetainerRoleConfig
                    {
                        ContainerId = r.ContainerId,
                        RoleName = roleName,
                        Tier = isPaid ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
                        Priority = (i + 1) * 10,
                        MaxUtilization = settings.DefaultMaxUtilization,
                        PreferredDispositions = [ItemDisposition.MoveToFreeRetainer, ItemDisposition.PrepareForMarketBoard, ItemDisposition.MoveToPaidRetainer],
                        PreferredUiCategories = categories,
                        PreferredStorageGroups = (i % 3) switch
                        {
                            0 => [StorageGroup.CraftingMetals, StorageGroup.Lumber],
                            1 => [StorageGroup.ClothAndLeather],
                            _ => [StorageGroup.Reagents, StorageGroup.Ingredients, StorageGroup.MarketStaging],
                        },
                    };
                }
                break;

            case RetainerTemplatePreset.RaiderCombat:
                settings.PlayerInventoryFreeSlotReserve = PlayerInventoryPolicy.MinimumVacantSlots;
                settings.DefaultMaxUtilization = 0.90;
                settings.AllowPaidRetainerFallbackToFree = true;
                for (var i = 0; i < retainers.Count; i++)
                {
                    var r = retainers[i];
                    var isPaid = r.IsPaidRetainer == true;
                    settings.RetainerRoles[r.ContainerId] = new RetainerRoleConfig
                    {
                        ContainerId = r.ContainerId,
                        RoleName = i == 0 ? "Raid Consumables & Materia" : (isPaid ? "Relic & Glamour Vault" : "Tokens, Totems & Gear"),
                        Tier = isPaid ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
                        Priority = (i + 1) * 10,
                        MaxUtilization = settings.DefaultMaxUtilization,
                        PreferredDispositions = i == 0
                            ? [ItemDisposition.KeepAccessible, ItemDisposition.MoveToFreeRetainer]
                            : [ItemDisposition.MoveToPaidRetainer, ItemDisposition.Keep, ItemDisposition.PrepareForMarketBoard],
                        PreferredUiCategories = i == 0
                            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Medicine", "Meal", "Materia" }
                            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Miscellany", "Body", "Head", "Hands", "Legs", "Feet" },
                        PreferredStorageGroups = i == 0
                            ? [StorageGroup.Consumables, StorageGroup.Materia]
                            : [StorageGroup.BattleTotems, StorageGroup.GearAndGlamour, StorageGroup.RelicMaterials],
                    };
                }
                break;

            case RetainerTemplatePreset.MarketSeller:
                settings.PlayerInventoryFreeSlotReserve = PlayerInventoryPolicy.MinimumVacantSlots;
                settings.DefaultMaxUtilization = 0.95;
                settings.AllowPaidRetainerFallbackToFree = true;
                for (var i = 0; i < retainers.Count; i++)
                {
                    var r = retainers[i];
                    var isPaid = r.IsPaidRetainer == true;
                    settings.RetainerRoles[r.ContainerId] = new RetainerRoleConfig
                    {
                        ContainerId = r.ContainerId,
                        RoleName = i == 0 ? "Primary Market Board Seller" : (isPaid ? "Overflow Stock Vault" : "Secondary Market & Mats"),
                        Tier = isPaid ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
                        Priority = (i + 1) * 10,
                        MaxUtilization = settings.DefaultMaxUtilization,
                        PreferredDispositions = i == 0
                            ? [ItemDisposition.PrepareForMarketBoard, ItemDisposition.Consolidate]
                            : [ItemDisposition.MoveToFreeRetainer, ItemDisposition.MoveToPaidRetainer],
                    };
                }
                break;
        }
    }

    public string ExportBundleJson(
        RuleSettings ruleSettings,
        PlanningSettings planningSettings,
        IReadOnlyDictionary<uint, UserItemOverride> overrides)
    {
        ArgumentNullException.ThrowIfNull(ruleSettings);
        ArgumentNullException.ThrowIfNull(planningSettings);
        ArgumentNullException.ThrowIfNull(overrides);

        var bundle = new ConfigurationExportBundle
        {
            Rules = ruleSettings,
            Planning = planningSettings,
            Overrides = overrides.Values.OrderBy(o => o.ItemId).ToList(),
        };

        return JsonSerializer.Serialize(bundle, JsonOptions);
    }

    public ConfigurationExportBundle ImportBundleJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Configuration bundle JSON cannot be empty.", nameof(json));
        }

        var imported = JsonSerializer.Deserialize<ConfigurationExportBundle>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize configuration bundle.");

        if (imported.Rules is null || imported.Planning is null)
        {
            throw new InvalidOperationException("Configuration bundle must contain 'Rules' and 'Planning' objects.");
        }

        // Enforce mandatory safety invariants via RuleConfigurationSerializer logic.
        imported.Rules.RuleEnabledOverrides.Remove(RuleSettings.ProtectedRuleId);
        imported.Rules.RuleEnabledOverrides.Remove(RuleSettings.UnknownRuleId);

        if (imported.Planning.DefaultMaxUtilization is <= 0.0 or > 1.0)
        {
            imported.Planning.DefaultMaxUtilization = 0.95;
        }

        if (imported.Planning.PlayerInventoryFreeSlotReserve < PlayerInventoryPolicy.MinimumVacantSlots)
        {
            imported.Planning.PlayerInventoryFreeSlotReserve = PlayerInventoryPolicy.MinimumVacantSlots;
        }

        return imported;
    }
}
