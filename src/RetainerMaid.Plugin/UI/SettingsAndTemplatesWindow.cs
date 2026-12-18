using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.UI;

public sealed class SettingsAndTemplatesWindow : Window
{
    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorCached = new(0.45f, 0.75f, 1.00f, 1.0f);
    private static readonly Vector4 ColorAmber = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorRed = new(1.00f, 0.35f, 0.35f, 1.0f);
    private static readonly Vector4 ColorGrey = new(0.70f, 0.70f, 0.70f, 1.0f);

    private readonly IMetadataService _metadataService;
    private readonly RuleSettings _ruleSettings;
    private readonly PlanningSettings _planningSettings;
    private readonly UsageTrackingSettings _usageSettings;
    private readonly Action<RetainerTemplatePreset> _onApplyPreset;
    private readonly Action _onSettingsChanged;
    private readonly Action _onSaveRetainerRoles;
    private readonly Action _onClearUsageData;
    private readonly Func<string> _onExportJson;
    private readonly Func<string, (bool Ok, string Message)> _onImportJson;

    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private IReadOnlyDictionary<uint, ItemUsageRecord> _usageStats = new Dictionary<uint, ItemUsageRecord>();
    private IReadOnlyDictionary<uint, ItemUsageProfile> _usageProfiles = new Dictionary<uint, ItemUsageProfile>();
    private string? _selectedRoleContainerId;
    private string _categorySearch = string.Empty;
    private string _jsonBuffer = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _statusIsError;

    public SettingsAndTemplatesWindow(
        IMetadataService metadataService,
        RuleSettings ruleSettings,
        PlanningSettings planningSettings,
        UsageTrackingSettings usageSettings,
        Action<RetainerTemplatePreset> onApplyPreset,
        Action onSettingsChanged,
        Action onSaveRetainerRoles,
        Action onClearUsageData,
        Func<string> onExportJson,
        Func<string, (bool Ok, string Message)> onImportJson)
        : base("Retainer Maid — Settings, Templates & Usage Insights (M9)###RetainerMaidSettings")
    {
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _ruleSettings = ruleSettings ?? throw new ArgumentNullException(nameof(ruleSettings));
        _planningSettings = planningSettings ?? throw new ArgumentNullException(nameof(planningSettings));
        _usageSettings = usageSettings ?? throw new ArgumentNullException(nameof(usageSettings));
        _onApplyPreset = onApplyPreset ?? throw new ArgumentNullException(nameof(onApplyPreset));
        _onSettingsChanged = onSettingsChanged ?? throw new ArgumentNullException(nameof(onSettingsChanged));
        _onSaveRetainerRoles = onSaveRetainerRoles ?? throw new ArgumentNullException(nameof(onSaveRetainerRoles));
        _onClearUsageData = onClearUsageData ?? throw new ArgumentNullException(nameof(onClearUsageData));
        _onExportJson = onExportJson ?? throw new ArgumentNullException(nameof(onExportJson));
        _onImportJson = onImportJson ?? throw new ArgumentNullException(nameof(onImportJson));

        Size = new Vector2(1140, 760);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void UpdateContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        IReadOnlyDictionary<uint, ItemUsageRecord> usageStats,
        IReadOnlyDictionary<uint, ItemUsageProfile> usageProfiles)
    {
        _state = state;
        _plan = plan;
        _usageStats = usageStats;
        _usageProfiles = usageProfiles;
    }

    public override void Draw()
    {
        if (!string.IsNullOrWhiteSpace(_statusMessage))
        {
            ImGui.TextColored(_statusIsError ? ColorRed : ColorFresh, _statusMessage);
            ImGui.Separator();
        }

        using var tabBar = ImRaii.TabBar("##SettingsM9Tabs");
        if (!tabBar)
        {
            return;
        }

        using (var t1 = ImRaii.TabItem("Retainer Templates & Categories"))
        {
            if (t1)
            {
                DrawTemplatesAndCategoriesTab();
            }
        }

        using (var t2 = ImRaii.TabItem("Thresholds & Planning"))
        {
            if (t2)
            {
                DrawThresholdsTab();
            }
        }

        using (var t3 = ImRaii.TabItem($"Usage Insights ({_usageProfiles.Count})"))
        {
            if (t3)
            {
                DrawUsageInsightsTab();
            }
        }

        using (var t4 = ImRaii.TabItem("Import / Export JSON"))
        {
            if (t4)
            {
                DrawImportExportTab();
            }
        }
    }

    private void DrawTemplatesAndCategoriesTab()
    {
        ImGui.TextColored(ColorCached, "Apply a preset template or configure Main/Secondary Lumina ItemUICategories and diversity caps per Retainer, Saddlebag, and Premium Saddlebag.");

        var hasState = _state is not null && _state.CharacterContentId != 0;
        using (ImRaii.Disabled(!hasState))
        {
            if (ImGui.Button("Balanced"))
            {
                _onApplyPreset(RetainerTemplatePreset.Balanced);
                _statusMessage = "Applied 'Balanced' retainer template, saved per-character roles, and recalculated plan.";
                _statusIsError = false;
            }
            ImGui.SameLine();
            if (ImGui.Button("Crafter / Gatherer"))
            {
                _onApplyPreset(RetainerTemplatePreset.CrafterGatherer);
                _statusMessage = "Applied 'Crafter / Gatherer' retainer template and recalculated plan.";
                _statusIsError = false;
            }
            ImGui.SameLine();
            if (ImGui.Button("Raider / Combat"))
            {
                _onApplyPreset(RetainerTemplatePreset.RaiderCombat);
                _statusMessage = "Applied 'Raider / Combat' retainer template and recalculated plan.";
                _statusIsError = false;
            }
            ImGui.SameLine();
            if (ImGui.Button("Market Seller"))
            {
                _onApplyPreset(RetainerTemplatePreset.MarketSeller);
                _statusMessage = "Applied 'Market Seller' retainer template and recalculated plan.";
                _statusIsError = false;
            }
        }

        if (!hasState)
        {
            ImGui.TextColored(ColorAmber, "Scan containers from the Dashboard first to discover retainers and saddlebags.");
            return;
        }

        ImGui.Separator();

        var configurableContainers = _state!.Containers
            .Select(c => c.Snapshot)
            .Where(s => s.Type is ContainerType.Retainer or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
            .ToList();

        if (configurableContainers.Count == 0)
        {
            ImGui.TextColored(ColorGrey, "No retainers or saddlebags discovered yet.");
            return;
        }

        if (_selectedRoleContainerId is null || !configurableContainers.Any(c => c.ContainerId == _selectedRoleContainerId))
        {
            _selectedRoleContainerId = configurableContainers[0].ContainerId;
        }

        // Container selector strip
        foreach (var c in configurableContainers)
        {
            var isSelected = string.Equals(c.ContainerId, _selectedRoleContainerId, StringComparison.Ordinal);
            var label = isSelected ? $"[{c.DisplayName}]" : c.DisplayName;
            if (ImGui.SmallButton($"{label}##cfg_{c.ContainerId}"))
            {
                _selectedRoleContainerId = c.ContainerId;
            }
            ImGui.SameLine();
        }
        ImGui.NewLine();
        ImGui.Separator();

        var selectedSnap = configurableContainers.First(c => c.ContainerId == _selectedRoleContainerId);
        if (!_planningSettings.RetainerRoles.TryGetValue(selectedSnap.ContainerId, out var role))
        {
            role = new RetainerRoleConfig
            {
                ContainerId = selectedSnap.ContainerId,
                RoleName = selectedSnap.DisplayName,
                Tier = selectedSnap.Type switch
                {
                    ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => StorageTier.Tier0_5_Saddlebag,
                    _ => selectedSnap.IsPaidRetainer == true ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
                },
                MaxCategoryShare = 0.60,
                MinSecondaryShare = 0.0,
            };
            _planningSettings.RetainerRoles[selectedSnap.ContainerId] = role;
        }

        var roleName = role.RoleName;
        ImGui.SetNextItemWidth(240);
        if (ImGui.InputText("Role Name", ref roleName, 64))
        {
            role.RoleName = roleName;
        }

        ImGui.SameLine();
        var maxCatShare = (float)role.MaxCategoryShare;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("Max Category Share", ref maxCatShare, 0.10f, 1.00f, "%.0f%%"))
        {
            role.MaxCategoryShare = Math.Clamp(maxCatShare, 0.10, 1.0);
        }

        ImGui.SameLine();
        var minSecShare = (float)role.MinSecondaryShare;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("Min Secondary Share", ref minSecShare, 0.00f, 0.50f, "%.0f%%"))
        {
            role.MinSecondaryShare = Math.Clamp(minSecShare, 0.0, 0.50);
        }

        if (ImGui.Button("Save Roles & Recalculate Plan"))
        {
            _onSaveRetainerRoles();
            _statusMessage = $"Saved category & balance config for '{selectedSnap.DisplayName}' and recalculated plan.";
            _statusIsError = false;
        }

        ImGui.SameLine();
        ImGui.TextUnformatted($"Main: {(role.PreferredUiCategories.Count > 0 ? string.Join(", ", role.PreferredUiCategories) : "Any")}");
        ImGui.TextUnformatted($"Secondary: {(role.SecondaryCategories.Count > 0 ? string.Join(", ", role.SecondaryCategories) : "None")}");

        ImGui.Separator();

        // Two-column layout: Left = Lumina ItemUICategory picker, Right = Live Planned Fill Preview
        if (ImGui.BeginTable("##RoleEditorSplit", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV))
        {
            ImGui.TableSetupColumn("Lumina ItemUICategory Picker", ImGuiTableColumnFlags.WidthStretch, 0.55f);
            ImGui.TableSetupColumn("Live Planned Fill Preview", ImGuiTableColumnFlags.WidthStretch, 0.45f);
            ImGui.TableHeadersRow();
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(220);
            ImGui.InputText("Filter Categories", ref _categorySearch, 64);
            var allCats = _metadataService.GetAllUiCategoryNames();
            var filter = _categorySearch.Trim();

            using (var catChild = ImRaii.Child("##CatPickerList", new Vector2(0, -1), true))
            {
                if (catChild)
                {
                    foreach (var cat in allCats)
                    {
                        if (!string.IsNullOrEmpty(filter) && !cat.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var isMain = role.PreferredUiCategories.Contains(cat);
                        if (ImGui.Checkbox($"M##m_{cat}", ref isMain))
                        {
                            if (isMain)
                            {
                                role.PreferredUiCategories.Add(cat);
                                role.SecondaryCategories.Remove(cat);
                            }
                            else
                            {
                                role.PreferredUiCategories.Remove(cat);
                            }
                        }
                        ImGui.SameLine();
                        var isSec = role.SecondaryCategories.Contains(cat);
                        if (ImGui.Checkbox($"S##s_{cat}", ref isSec))
                        {
                            if (isSec)
                            {
                                role.SecondaryCategories.Add(cat);
                                role.PreferredUiCategories.Remove(cat);
                            }
                            else
                            {
                                role.SecondaryCategories.Remove(cat);
                            }
                        }
                        ImGui.SameLine();
                        ImGui.TextUnformatted(cat);
                    }
                }
            }

            ImGui.TableNextColumn();
            DrawLivePlannedFillPreview(selectedSnap.ContainerId, role);

            ImGui.EndTable();
        }
    }

    private void DrawLivePlannedFillPreview(string containerId, RetainerRoleConfig role)
    {
        if (_plan is null)
        {
            ImGui.TextColored(ColorGrey, "Recalculate plan to see live planned fill preview.");
            return;
        }

        var summary = _plan.Layout.Containers.FirstOrDefault(c => c.ContainerId == containerId);
        if (summary is null)
        {
            return;
        }

        var effCap = Math.Max(1, summary.EffectiveCapacity);
        var fillPct = (float)summary.PlannedOccupiedSlots / effCap;
        ImGui.TextUnformatted($"Planned Slots: {summary.PlannedOccupiedSlots} / {summary.EffectiveCapacity} (Cap {summary.Capacity})");
        ImGui.ProgressBar(Math.Clamp(fillPct, 0f, 1f), new Vector2(-1, 18), $"{fillPct:P0}");

        var catCounts = _plan.Layout.Placements
            .Where(p => string.Equals(p.TargetContainerId, containerId, StringComparison.Ordinal))
            .GroupBy(p =>
            {
                var cat = _metadataService.GetItemMetadata(p.OriginalStack.ItemId)?.UiCategoryName;
                return string.IsNullOrWhiteSpace(cat) ? "Uncategorized" : cat;
            }, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Category: g.Key, Slots: g.Count()))
            .OrderByDescending(x => x.Slots)
            .ToList();

        if (catCounts.Count == 0)
        {
            ImGui.TextColored(ColorGrey, "No items currently planned for this container.");
            return;
        }

        using var previewTable = ImRaii.Table("##FillPreviewTable", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new Vector2(0, -1));
        if (!previewTable)
        {
            return;
        }

        ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Slots", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("Share", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableHeadersRow();

        foreach (var (cat, slots) in catCounts)
        {
            var share = (double)slots / effCap;
            var overCap = share > role.MaxCategoryShare + 0.001;
            var isSec = role.SecondaryCategories.Contains(cat);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(isSec ? $"[Sec] {cat}" : cat);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(slots.ToString());
            ImGui.TableNextColumn();
            ImGui.TextColored(overCap ? ColorRed : (isSec ? ColorFresh : ColorCached), $"{share:P0}");
        }
    }

    private void DrawThresholdsTab()
    {
        ImGui.TextColored(ColorCached, "Rule Classification Thresholds");
        var minMarket = _ruleSettings.MinMarketPriceGil;
        ImGui.SetNextItemWidth(180);
        if (ImGui.InputInt("Min Market Price (Gil, P5 Marketable Now)", ref minMarket))
        {
            _ruleSettings.MinMarketPriceGil = Math.Max(0, minMarket);
        }

        var minVelocity = (float)_ruleSettings.MinSaleVelocityPerDay;
        ImGui.SetNextItemWidth(180);
        if (ImGui.InputFloat("Min Sale Velocity / Day (P5)", ref minVelocity, 0.5f, 5f, "%.1f"))
        {
            _ruleSettings.MinSaleVelocityPerDay = Math.Max(0.0, minVelocity);
        }

        var maxTrashPrice = _ruleSettings.MaxNpcTrashMarketPriceGil;
        ImGui.SetNextItemWidth(180);
        if (ImGui.InputInt("Max Market Price for NPC Trash (P7)", ref maxTrashPrice))
        {
            _ruleSettings.MaxNpcTrashMarketPriceGil = Math.Max(0, maxTrashPrice);
        }

        var allowHqTrash = _ruleSettings.AllowHqNpcTrash;
        if (ImGui.Checkbox("Allow HQ items in P7 NPC Trash candidate rules", ref allowHqTrash))
        {
            _ruleSettings.AllowHqNpcTrash = allowHqTrash;
        }

        var allowIngTrash = _ruleSettings.AllowCraftingIngredientNpcTrash;
        if (ImGui.Checkbox("Allow crafting ingredients in P7 NPC Trash candidate rules", ref allowIngTrash))
        {
            _ruleSettings.AllowCraftingIngredientNpcTrash = allowIngTrash;
        }

        ImGui.Separator();
        ImGui.TextColored(ColorCached, "Layout Optimizer & Staging Settings");

        var freeReserve = _planningSettings.PlayerInventoryFreeSlotReserve;
        ImGui.SetNextItemWidth(180);
        if (ImGui.InputInt("Player Inventory Free Slot Reserve", ref freeReserve))
        {
            _planningSettings.PlayerInventoryFreeSlotReserve = Math.Clamp(freeReserve, 0, 140);
        }

        var maxUtil = (float)_planningSettings.DefaultMaxUtilization;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("Default Retainer Max Utilization", ref maxUtil, 0.50f, 1.00f, "%.2f"))
        {
            _planningSettings.DefaultMaxUtilization = Math.Clamp(maxUtil, 0.10, 1.0);
        }

        var allowFallback = _planningSettings.AllowPaidRetainerFallbackToFree;
        if (ImGui.Checkbox("Allow Paid Retainer fallback to Free Retainer when full", ref allowFallback))
        {
            _planningSettings.AllowPaidRetainerFallbackToFree = allowFallback;
        }

        ImGui.Spacing();
        if (ImGui.Button("Apply Settings & Recalculate Plan"))
        {
            _onSettingsChanged();
            _statusMessage = "Updated rule/planning settings and recalculated reorganization plan.";
            _statusIsError = false;
        }
    }

    private void DrawUsageInsightsTab()
    {
        var enabled = _usageSettings.Enabled;
        if (ImGui.Checkbox("Enable Item Usage Tracking (IGameInventory events)", ref enabled))
        {
            _usageSettings.Enabled = enabled;
            _statusMessage = enabled ? "Usage tracking enabled." : "Usage tracking paused.";
            _statusIsError = false;
        }

        ImGui.SameLine();
        var retentionDays = _usageSettings.RetentionDays;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Retention (days)", ref retentionDays))
        {
            _usageSettings.RetentionDays = Math.Clamp(retentionDays, 7, 365);
        }

        ImGui.SameLine();
        if (ImGui.Button("Clear Usage Data"))
        {
            _onClearUsageData();
            _statusMessage = "Cleared all recorded usage events and rollups for this character.";
            _statusIsError = false;
        }

        var rows = _usageProfiles.Values
            .OrderByDescending(p => p.UsageScore)
            .ThenByDescending(p => p.TotalEvents)
            .ToList();

        var freq = rows.Count(r => r.Tier == ItemUsageTier.Frequent);
        var occ = rows.Count(r => r.Tier == ItemUsageTier.Occasional);
        var dormant = rows.Count(r => r.Tier == ItemUsageTier.Dormant);
        ImGui.TextUnformatted($"Tracked Items: {rows.Count}   |   Frequent: {freq}   |   Occasional: {occ}   |   Dormant: {dormant}");
        ImGui.Separator();

        if (rows.Count == 0)
        {
            ImGui.TextColored(ColorGrey, "No usage history recorded yet. Usage events accumulate automatically during normal gameplay (plugin-automated moves are ignored).");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##UsageInsightsTable", 7, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Tier", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableSetupColumn("Score", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("Conf", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("Uses/Wk", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Last Used (UTC)", ImGuiTableColumnFlags.WidthFixed, 135);
        ImGui.TableSetupColumn("Evidence", ImGuiTableColumnFlags.WidthFixed, 280);
        ImGui.TableHeadersRow();

        foreach (var profile in rows)
        {
            var name = _metadataService.GetItemMetadata(profile.ItemId)?.Name ?? $"Item #{profile.ItemId}";
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);

            ImGui.TableNextColumn();
            var color = profile.Tier switch
            {
                ItemUsageTier.Frequent => ColorFresh,
                ItemUsageTier.Dormant => ColorAmber,
                _ => ColorCached,
            };
            ImGui.TextColored(color, profile.Tier.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{profile.UsageScore:0.00}");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{profile.Confidence:0.00}");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{profile.UsesPerWeek:0.0}");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(profile.LastUsedUtc?.ToString("yyyy-MM-dd HH:mm") ?? "-");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(profile.EvidenceSummary);
        }
    }

    private void DrawImportExportTab()
    {
        ImGui.TextColored(ColorCached, "Export or import validated JSON configuration bundles (RuleSettings, PlanningSettings including balanced retainer categories, and Item Overrides).");

        if (ImGui.Button("Export Current Config to Editor"))
        {
            _jsonBuffer = _onExportJson();
            _statusMessage = "Exported current rules, planning templates, and overrides to JSON.";
            _statusIsError = false;
        }
        ImGui.SameLine();
        if (ImGui.Button("Import JSON from Editor"))
        {
            var (ok, msg) = _onImportJson(_jsonBuffer);
            _statusMessage = msg;
            _statusIsError = !ok;
        }
        ImGui.SameLine();
        if (ImGui.Button("Clear Editor"))
        {
            _jsonBuffer = string.Empty;
        }

        ImGui.InputTextMultiline("##ConfigBundleJson", ref _jsonBuffer, 65536, new Vector2(-1, -1));
    }
}
