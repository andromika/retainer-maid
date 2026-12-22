using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// "The Maid's Dressing Room" — Settings interface organized into six strictly separated drawers:
/// Appearance, Organization, Rules, Market, Safety, and Data (Section 11).
/// Never mixes decorative theme options with safety-critical settings.
/// </summary>
public sealed class SettingsWindow
{
    private enum SettingsDrawer
    {
        Appearance = 0,
        Organization = 1,
        Rules = 2,
        Market = 3,
        Safety = 4,
        Data = 5,
    }

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly RuleSettings _ruleSettings;
    private readonly PlanningSettings _planningSettings;
    private readonly MarketDataSettings _marketSettings;
    private readonly FreshnessSettings _freshnessSettings;
    private readonly AutomatedExecutionSettings _automatedSettings;
    private readonly NpcSaleSettings _npcSaleSettings;
    private readonly UsageTrackingSettings _usageSettings;
    private readonly string _sqliteDbPath;

    private readonly Action _onPersistSettings;
    private readonly Action<RetainerTemplatePreset> _onApplyPreset;
    private readonly Action _onSettingsAndPlanChanged;
    private readonly Action _onSaveRetainerRoles;
    private readonly Action<uint, bool> _onToggleOffLimits;
    private readonly Action _onScanRequested;
    private readonly Action _onReloadFromDb;
    private readonly Action _onClearUsageData;
    private readonly Func<string> _onExportJson;
    private readonly Func<string, (bool Ok, string Message)> _onImportJson;

    private readonly IReadOnlyList<IRuleEvaluator> _builtInRules = ClassificationService.CreateDefaultBuiltInRules();

    private SettingsDrawer _activeDrawer = SettingsDrawer.Appearance;
    private readonly Dictionary<string, string> _curatedIdInputs = new(StringComparer.Ordinal);
    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private IReadOnlyDictionary<uint, UserItemOverride> _itemOverrides = new Dictionary<uint, UserItemOverride>();
    private IReadOnlyDictionary<string, StackLayoutOverride> _stackOverrides = new Dictionary<string, StackLayoutOverride>();
    private IReadOnlyDictionary<uint, ItemUsageProfile> _usageProfiles = new Dictionary<uint, ItemUsageProfile>();
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();

    private string? _selectedRoleContainerId;
    private string? _curatedInfoRuleId;
    private List<CuratedAffectedItem> _curatedInfoItems = [];
    private string _categorySearch = string.Empty;
    private int _newOffLimitsItemId;
    private string _customRuleName = string.Empty;
    private string _customRuleCategory = string.Empty;
    private string _customRuleTag = ClassificationTags.ActiveGoal;
    private string _jsonBuffer = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _statusIsError;

    public SettingsWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        RuleSettings ruleSettings,
        PlanningSettings planningSettings,
        MarketDataSettings marketSettings,
        FreshnessSettings freshnessSettings,
        AutomatedExecutionSettings automatedSettings,
        NpcSaleSettings npcSaleSettings,
        UsageTrackingSettings usageSettings,
        string sqliteDbPath,
        Action onPersistSettings,
        Action<RetainerTemplatePreset> onApplyPreset,
        Action onSettingsAndPlanChanged,
        Action onSaveRetainerRoles,
        Action<uint, bool> onToggleOffLimits,
        Action onScanRequested,
        Action onReloadFromDb,
        Action onClearUsageData,
        Func<string> onExportJson,
        Func<string, (bool Ok, string Message)> onImportJson)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadataService = metadataService;
        _ruleSettings = ruleSettings;
        _planningSettings = planningSettings;
        _marketSettings = marketSettings;
        _freshnessSettings = freshnessSettings;
        _automatedSettings = automatedSettings;
        _npcSaleSettings = npcSaleSettings;
        _usageSettings = usageSettings;
        _sqliteDbPath = sqliteDbPath;
        _onPersistSettings = onPersistSettings;
        _onApplyPreset = onApplyPreset;
        _onSettingsAndPlanChanged = onSettingsAndPlanChanged;
        _onSaveRetainerRoles = onSaveRetainerRoles;
        _onToggleOffLimits = onToggleOffLimits;
        _onScanRequested = onScanRequested;
        _onReloadFromDb = onReloadFromDb;
        _onClearUsageData = onClearUsageData;
        _onExportJson = onExportJson;
        _onImportJson = onImportJson;
    }

    public void OpenOrganizationDrawer()
    {
        _activeDrawer = SettingsDrawer.Organization;
    }

    public void UpdateContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        IReadOnlyDictionary<uint, UserItemOverride> itemOverrides,
        IReadOnlyDictionary<string, StackLayoutOverride> stackOverrides,
        IReadOnlyDictionary<uint, ItemUsageProfile> usageProfiles,
        IReadOnlyDictionary<string, DispositionDecision> dispositions)
    {
        _state = state;
        _plan = plan;
        _itemOverrides = itemOverrides;
        _stackOverrides = stackOverrides;
        _usageProfiles = usageProfiles;
        _dispositions = dispositions;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var s = theme.Style;

        // Drawer selector tabs
        (SettingsDrawer Drawer, FontAwesomeIcon Icon, string Label)[] drawers =
        [
            (SettingsDrawer.Appearance, FontAwesomeIcon.Palette, "Appearance"),
            (SettingsDrawer.Organization, FontAwesomeIcon.Boxes, "Organization"),
            (SettingsDrawer.Rules, FontAwesomeIcon.List, "Rules"),
            (SettingsDrawer.Market, FontAwesomeIcon.Coins, "Market"),
            (SettingsDrawer.Safety, FontAwesomeIcon.ShieldAlt, "Safety"),
            (SettingsDrawer.Data, FontAwesomeIcon.LayerGroup, "Data"),
        ];

        foreach (var (drawer, icon, label) in drawers)
        {
            var estimatedWidth = ImGui.CalcTextSize(label).X + MaidIcon.CalcSize(icon).X + (34f * s.Scale);
            if (ImGui.GetCursorPosX() > 0f
                && ImGui.GetCursorPosX() + estimatedWidth > ImGui.GetWindowContentRegionMax().X - (8f * s.Scale))
            {
                ImGui.NewLine();
            }
            var clicked = _activeDrawer == drawer
                ? MaidButton.Primary(icon, label, theme, id: $"drawer_{drawer}")
                : MaidButton.Neutral(icon, label, theme, id: $"drawer_{drawer}");
            if (clicked)
            {
                _activeDrawer = drawer;
            }
            ImGui.SameLine(0, 6f * s.Scale);
        }
        ImGui.NewLine();

        if (!string.IsNullOrWhiteSpace(_statusMessage))
        {
            ImGui.TextColored(_statusIsError ? MaidColors.StatusError : MaidColors.StatusFresh, _statusMessage);
        }

        MaidPanel.DrawLaceSeparator(theme);

        using var scroll = ImRaii.Child("##SettingsDrawerScroll", new Vector2(0, 0), false);
        if (!scroll)
        {
            return;
        }

        switch (_activeDrawer)
        {
            case SettingsDrawer.Appearance:
                DrawAppearanceDrawer(theme);
                break;
            case SettingsDrawer.Organization:
                DrawOrganizationDrawer(theme);
                break;
            case SettingsDrawer.Rules:
                DrawRulesDrawer(theme);
                break;
            case SettingsDrawer.Market:
                DrawMarketDrawer(theme);
                break;
            case SettingsDrawer.Safety:
                DrawSafetyDrawer(theme);
                break;
            case SettingsDrawer.Data:
                DrawDataDrawer(theme);
                break;
        }
    }

    private void DrawAppearanceDrawer(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var settings = _themeManager.Settings;

        using var card = MaidPanel.BeginCard("##AppDrawerCard", theme, Vector2.Zero, border: true);
        MaidPanel.DrawSectionHeader("APPEARANCE — THE MAID'S DRESSING ROOM", theme);
        MaidPanel.DrawLaceSeparator(theme);

        ImGui.TextColored(p.TextSecondary, "Theme Palette:");
        ImGui.SameLine();
        if (MaidButton.Small("Night Maid (Dark Gothic)", theme, active: settings.Variant == MaidThemeVariant.NightMaid))
        {
            _themeManager.SetVariant(MaidThemeVariant.NightMaid);
            _onPersistSettings();
        }
        ImGui.SameLine();
        if (MaidButton.Small("Day Maid (Apron Cream & Rose)", theme, active: settings.Variant == MaidThemeVariant.DayMaid))
        {
            _themeManager.SetVariant(MaidThemeVariant.DayMaid);
            _onPersistSettings();
        }

        ImGui.Spacing();
        var uiScale = settings.UiScale;
        ImGui.SetNextItemWidth(220f * s.Scale);
        if (ImGui.SliderFloat("UI Scale (80% – 150%)", ref uiScale, MaidThemeSettings.MinUiScale, MaidThemeSettings.MaxUiScale, "%.2fx"))
        {
            _themeManager.SetUiScale(uiScale);
            _onPersistSettings();
        }
        ImGui.SameLine();
        if (MaidButton.Small("Reset 1.00x", theme))
        {
            _themeManager.SetUiScale(1.00f);
            _onPersistSettings();
        }

        ImGui.Spacing();
        ImGui.TextColored(p.TextSecondary, "Cabinet & Layout Density:");
        ImGui.SameLine();
        if (MaidButton.Small("Comfortable", theme, active: settings.Density == MaidUiDensity.Comfortable))
        {
            _themeManager.SetDensity(MaidUiDensity.Comfortable);
            _onPersistSettings();
        }
        ImGui.SameLine();
        if (MaidButton.Small("Compact", theme, active: settings.Density == MaidUiDensity.Compact))
        {
            _themeManager.SetDensity(MaidUiDensity.Compact);
            _onPersistSettings();
        }

        ImGui.Spacing();
        var showMascot = settings.ShowMascot;
        if (ImGui.Checkbox("Show Maid Mascot in Dashboard, Advisor, and Empty States", ref showMascot))
        {
            settings.ShowMascot = showMascot;
            _themeManager.Rebuild();
            _onPersistSettings();
        }

        var showDecor = settings.ShowDecorativeElements;
        if (ImGui.Checkbox("Show Subtle Lace Dividers & Ribbon Flourishes", ref showDecor))
        {
            settings.ShowDecorativeElements = showDecor;
            _themeManager.Rebuild();
            _onPersistSettings();
        }

        var showRo = settings.ShowReadOnlyContainersInOrganizer;
        if (ImGui.Checkbox("Show Read-Only Compartments (Armoury Chest & Equipped Gear) in Organizer", ref showRo))
        {
            settings.ShowReadOnlyContainersInOrganizer = showRo;
            _onPersistSettings();
        }

        if (settings.ShowMascot)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextMuted, "Mascot Preview:");
            foreach (var expr in Enum.GetValues<MaidMascotExpression>())
            {
                ImGui.SameLine();
                if (_assets.TryGetMascotSprite(expr, out var wrap) && wrap is not null)
                {
                    ImGui.Image(wrap.Handle, new Vector2(28f * s.Scale, 28f * s.Scale));
                }
                else
                {
                    MaidIcon.Draw(MaidAssetProvider.GetMascotFallbackIcon(expr), p.AccentPrimary);
                }
            }
        }
    }

    private void DrawOrganizationDrawer(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidPanel.DrawSectionHeader("ORGANIZATION — COMPARTMENTS & CAPACITY RESERVES", theme);
        ImGui.TextColored(p.TextSecondary, "Configure player free-slot reserves, unavailable-retainer fallback, and per-retainer compartment roles.");
        ImGui.Spacing();

        var freeReserve = Math.Max(PlayerInventoryPolicy.MinimumVacantSlots, _planningSettings.PlayerInventoryFreeSlotReserve);
        ImGui.SetNextItemWidth(160f * s.Scale);
        if (ImGui.InputInt("Player Inventory Free-Slot Reserve", ref freeReserve))
        {
            _planningSettings.PlayerInventoryFreeSlotReserve = Math.Clamp(freeReserve, PlayerInventoryPolicy.MinimumVacantSlots, 140);
        }

        ImGui.SameLine(0, 16f * s.Scale);
        var maxUtil = (float)_planningSettings.DefaultMaxUtilization;
        ImGui.SetNextItemWidth(160f * s.Scale);
        if (ImGui.SliderFloat("Default Max Utilization", ref maxUtil, 0.50f, 1.00f, "%.0f%%"))
        {
            _planningSettings.DefaultMaxUtilization = Math.Clamp(maxUtil, 0.10, 1.0);
        }

        var currentIl = _planningSettings.CurrentItemLevel;
        ImGui.SetNextItemWidth(160f * s.Scale);
        if (ImGui.InputInt("Current Item Level", ref currentIl))
        {
            _planningSettings.CurrentItemLevel = Math.Clamp(currentIl, 0, 9999);
        }
        if (ImGui.IsItemHovered())
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                var materiaCutoff = Math.Max(0, _planningSettings.CurrentItemLevel - SpaceAllocationImportance.MateriaItemLevelMargin);
                ImGui.TextUnformatted($"Used for space allocation priority and Decision Limbo. Piety/Tenacity materia below iLvl {materiaCutoff} (Current IL - {SpaceAllocationImportance.MateriaItemLevelMargin}) are ranked as low-importance.");
            }
        }

        var allowFallback = _planningSettings.AllowPaidRetainerFallbackToFree;
        if (ImGui.Checkbox("Allow Paid Retainer items to fall back to Free Retainers when paid compartments are unavailable/full", ref allowFallback))
        {
            _planningSettings.AllowPaidRetainerFallbackToFree = allowFallback;
        }

        ImGui.Spacing();
        MaidPanel.DrawLaceSeparator(theme);
        DrawCuratedRules(theme);

        if (MaidButton.Secondary("Save Organization Policies & Recalculate Plan", theme))
        {
            _onPersistSettings();
            _onSettingsAndPlanChanged();
            SetStatus("Updated organization policies and recalculated plan.", isError: false);
        }

        ImGui.Spacing();
        MaidPanel.DrawLaceSeparator(theme);

        // Template Presets
        var hasState = _state is not null && _state.CharacterContentId != 0;
        ImGui.TextColored(p.TextSecondary, "Quick Role Templates:");
        ImGui.SameLine();
        using (ImRaii.Disabled(!hasState))
        {
            foreach (var preset in Enum.GetValues<RetainerTemplatePreset>())
            {
                if (MaidButton.Small($"{preset}##preset_{preset}", theme))
                {
                    _onApplyPreset(preset);
                    SetStatus($"Applied '{preset}' compartment template and recalculated plan.", isError: false);
                }
                ImGui.SameLine();
            }
        }
        ImGui.NewLine();

        if (!hasState)
        {
            ImGui.TextColored(p.TextMuted, "Scan containers on the Dashboard first to configure individual retainer and saddlebag compartments.");
            return;
        }

        var configurable = ContainerOrdering.OrderContainers(
            _state!.Containers
                .Select(c => c.Snapshot)
                .Where(sn => sn.Type is ContainerType.Retainer or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag));

        if (configurable.Count == 0)
        {
            ImGui.TextColored(p.TextMuted, "No retainers or saddlebags discovered yet.");
            return;
        }

        if (_selectedRoleContainerId is null || !configurable.Any(c => c.ContainerId == _selectedRoleContainerId))
        {
            _selectedRoleContainerId = configurable[0].ContainerId;
        }

        foreach (var c in configurable)
        {
            var sel = string.Equals(c.ContainerId, _selectedRoleContainerId, StringComparison.Ordinal);
            if (MaidButton.Small($"{c.DisplayName}##rc_{c.ContainerId}", theme, active: sel))
            {
                _selectedRoleContainerId = c.ContainerId;
            }
            ImGui.SameLine();
        }
        ImGui.NewLine();

        var managed = _planningSettings.OrganizationMode == OrganizationMode.MaidManaged;
        if (ImGui.Checkbox("Let the Maid manage retainer categories automatically (only fills empty roles)", ref managed))
        {
            _planningSettings.OrganizationMode = managed ? OrganizationMode.MaidManaged : OrganizationMode.UserDefined;
        }

        var snap = configurable.First(c => c.ContainerId == _selectedRoleContainerId);
        if (!_planningSettings.RetainerRoles.TryGetValue(snap.ContainerId, out var role))
        {
            role = new RetainerRoleConfig
            {
                ContainerId = snap.ContainerId,
                RoleName = snap.DisplayName,
                Tier = snap.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag
                    ? StorageTier.Tier0_5_Saddlebag
                    : (snap.IsPaidRetainer == true ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer),
            };
            _planningSettings.RetainerRoles[snap.ContainerId] = role;
        }

        var roleName = role.RoleName;
        ImGui.SetNextItemWidth(220f * s.Scale);
        if (ImGui.InputText("Compartment Role Label", ref roleName, 64))
        {
            role.RoleName = roleName;
        }

        ImGui.SameLine();
        var excluded = role.ExcludedFromPlanning;
        if (ImGui.Checkbox("Exclude from Planning", ref excluded))
        {
            role.ExcludedFromPlanning = excluded;
        }

        ImGui.SameLine();
        var maxCat = (float)role.MaxCategoryShare;
        ImGui.SetNextItemWidth(140f * s.Scale);
        if (ImGui.SliderFloat("Max Category Share", ref maxCat, 0.10f, 1.00f, "%.0f%%"))
        {
            role.MaxCategoryShare = Math.Clamp(maxCat, 0.10, 1.0);
        }

        if (MaidButton.Primary($"Save '{snap.DisplayName}' Role & Recalculate", theme))
        {
            _onSaveRetainerRoles();
            SetStatus($"Saved compartment role '{role.RoleName}' for {snap.DisplayName}.", isError: false);
        }

        // Category assignment + live preview split
        if (ImGui.BeginTable("##OrgRoleSplit", 2, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable))
        {
            ImGui.TableSetupColumn("Preferred / Secondary Categories", ImGuiTableColumnFlags.WidthStretch, 0.55f);
            ImGui.TableSetupColumn("Planned Compartment Fill", ImGuiTableColumnFlags.WidthStretch, 0.45f);
            ImGui.TableHeadersRow();
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextSecondary, "Storage Groups");
            foreach (var storageGroup in Enum.GetValues<StorageGroup>())
            {
                if (storageGroup == StorageGroup.Miscellaneous)
                {
                    continue;
                }

                var mainGroup = role.PreferredStorageGroups.Contains(storageGroup);
                if (ImGui.Checkbox($"Main##sg_m_{storageGroup}", ref mainGroup))
                {
                    if (mainGroup) { role.PreferredStorageGroups.Add(storageGroup); role.SecondaryStorageGroups.Remove(storageGroup); }
                    else { role.PreferredStorageGroups.Remove(storageGroup); }
                }
                ImGui.SameLine();
                var secGroup = role.SecondaryStorageGroups.Contains(storageGroup);
                if (ImGui.Checkbox($"Sec##sg_s_{storageGroup}", ref secGroup))
                {
                    if (secGroup) { role.SecondaryStorageGroups.Add(storageGroup); role.PreferredStorageGroups.Remove(storageGroup); }
                    else { role.SecondaryStorageGroups.Remove(storageGroup); }
                }
                ImGui.SameLine();
                ImGui.TextUnformatted(StorageGroupResolver.DisplayName(storageGroup));
            }
            ImGui.Spacing();
            ImGui.SetNextItemWidth(200f * s.Scale);
            ImGui.InputTextWithHint("##roleCatFilter", "Filter Lumina categories...", ref _categorySearch, 64);
            using (var catChild = ImRaii.Child("##RoleCatList", new Vector2(0, 220f * s.Scale), true))
            {
                if (catChild)
                {
                    var flt = _categorySearch.Trim();
                    foreach (var cat in _metadataService.GetAllUiCategoryNames())
                    {
                        if (!string.IsNullOrEmpty(flt) && !cat.Contains(flt, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var isMain = role.PreferredUiCategories.Contains(cat);
                        if (ImGui.Checkbox($"Main##m_{cat}", ref isMain))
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
                        if (ImGui.Checkbox($"Sec##s_{cat}", ref isSec))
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
            var summary = _plan?.Layout.Containers.FirstOrDefault(c => c.ContainerId == snap.ContainerId);
            if (summary is not null)
            {
                MaidProgressBar.DrawCapacityBar(summary.PlannedOccupiedSlots, summary.EffectiveCapacity, theme, originalSlots: summary.OriginalOccupiedSlots);
                var grouped = _plan!.Layout.Placements
                    .Where(pl => pl.TargetContainerId == snap.ContainerId)
                    .GroupBy(pl => _metadataService.GetItemMetadata(pl.OriginalStack.ItemId)?.UiCategoryName ?? "Uncategorized")
                    .OrderByDescending(g => g.Count())
                    .Take(8);
                foreach (var grp in grouped)
                {
                    ImGui.TextColored(p.TextSecondary, $"• {grp.Key}: {grp.Count()} slot(s)");
                }
            }

            ImGui.EndTable();
        }
    }

    private void DrawCuratedRules(MaidTheme theme)
    {
        var settings = _planningSettings.Curated;
        MaidPanel.DrawSectionHeader("Curated arrangement rules", theme);
        var enabled = settings.Enabled;
        if (ImGui.Checkbox("Enable curated rules", ref enabled)) settings.Enabled = enabled;
        if (!enabled) return;
        ImGui.TextWrapped("Rules run during intelligent organization. Targets are tried in order. You can reorder each rule's listed targets, but cannot add targets from other rules. Review actions never discard or sell automatically.");
        ImGui.TextWrapped("Market sale is a manual action. Market sale items are staged in main inventory.");
        ImGui.TextWrapped("Expired Ceremony Invitations are detected from the ceremony date on the item. If the date cannot be read, confirm the invitation from its item context menu. Confirmations clear when inventories are refreshed.");
        ImGui.TextWrapped("Green untradable gear is a possible dungeon candidate. Check the suggested GC turn-in in game.");
        var oldLevel = settings.OldContentMaxItemLevel;
        if (ImGui.InputInt("Old-content maximum item level", ref oldLevel))
            settings.OldContentMaxItemLevel = Math.Max(0, oldLevel);
        var tight = settings.TightSpaceFreeSlots;
        if (ImGui.InputInt("Tight-space free-slot threshold", ref tight))
            settings.TightSpaceFreeSlots = Math.Max(0, tight);

        var retainers = ContainerOrdering.OrderRetainersOldestFirst(
            (_state?.Containers ?? []).Select(c => c.Snapshot)
                .Where(c => c.Type == ContainerType.Retainer && c.IsAvailable));
        foreach (var target in new[] { CuratedTarget.OldContentRetainer, CuratedTarget.FieldOperationsRetainer, CuratedTarget.FutureMarketRetainer })
        {
            settings.RetainerTargets.TryGetValue(target, out var selected);
            var label = retainers.FirstOrDefault(r => r.ContainerId == selected)?.DisplayName ?? "Unassigned";
            using var combo = ImRaii.Combo($"##role_{target}", $"{CuratedTargetLabel(target)} · {label}");
            if (!combo) continue;
            if (ImGui.Selectable("Unassigned", selected is null)) settings.RetainerTargets.Remove(target);
            foreach (var retainer in retainers)
                if (ImGui.Selectable($"{retainer.DisplayName}##{retainer.ContainerId}", selected == retainer.ContainerId))
                    settings.RetainerTargets[target] = retainer.ContainerId;
        }

        var iconPadding = new Vector2(2f * theme.Style.Scale, (2f * theme.Style.Scale) + 2f);
        foreach (var rule in CuratedArrangementRules.Definitions)
        {
            using var id = ImRaii.PushId(rule.Id);
            var pref = settings.Preference(rule.Id);
            var active = pref.Enabled;
            if (ImGui.Checkbox("##enabled", ref active)) pref.Enabled = active;
            ImGui.SameLine();
            var open = ImGui.TreeNode(rule.Label);
            ImGui.SameLine();
            if (MaidButton.Icon(FontAwesomeIcon.InfoCircle, theme, "info", "Show items affected by this rule", framePadding: iconPadding))
            {
                _curatedInfoRuleId = rule.Id;
                _curatedInfoItems = CollectCuratedRuleItems(rule.Id);
                ImGui.OpenPopup("##curatedRuleItems");
            }
            if (_curatedInfoRuleId == rule.Id)
                DrawCuratedRulePopup(rule, theme);
            if (!open) continue;
            var targets = CuratedArrangementRules.Targets(rule.Id, settings).ToList();
            for (var i = 0; i < targets.Count; i++)
            {
                using var rowId = ImRaii.PushId(i);
                using (ImRaii.Disabled(i == 0))
                {
                    if (MaidButton.Icon(FontAwesomeIcon.ArrowUp, theme, "up", "Move up", framePadding: iconPadding))
                        (targets[i - 1], targets[i]) = (targets[i], targets[i - 1]);
                }
                ImGui.SameLine();
                using (ImRaii.Disabled(i == targets.Count - 1))
                {
                    if (MaidButton.Icon(FontAwesomeIcon.ArrowDown, theme, "down", "Move down", framePadding: iconPadding))
                        (targets[i + 1], targets[i]) = (targets[i], targets[i + 1]);
                }
                ImGui.SameLine();
                var removed = false;
                using (ImRaii.Disabled(targets.Count <= 1))
                {
                    if (MaidButton.Icon(FontAwesomeIcon.Times, theme, "remove", "Remove target", framePadding: iconPadding))
                    {
                        targets.RemoveAt(i);
                        removed = true;
                    }
                }
                if (removed) { i--; continue; }
                ImGui.SameLine();
                ImGui.TextUnformatted(CuratedTargetLabel(targets[i]));
            }
            var missing = rule.Targets.Where(t => !targets.Contains(t)).ToList();
            if (missing.Count > 0)
            {
                using var addCombo = ImRaii.Combo("##add_target", "Add target");
                if (addCombo)
                    foreach (var choice in missing)
                        if (ImGui.Selectable(CuratedTargetLabel(choice))) targets.Add(choice);
            }
            if (MaidButton.Small("Default targets", theme)) targets = rule.Targets.ToList();
            pref.Targets = targets;
            if (!_curatedIdInputs.TryGetValue(rule.Id, out var ids))
                _curatedIdInputs[rule.Id] = ids = string.Join(", ", pref.ItemIds.Order());
            if (ImGui.InputText("Additional item IDs", ref ids, 1024))
            {
                _curatedIdInputs[rule.Id] = ids;
                pref.ItemIds = ids.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => uint.TryParse(s, out var value) ? value : 0).Where(v => v > 0).ToHashSet();
            }
            ImGui.TreePop();
        }
    }

    private List<CuratedAffectedItem> CollectCuratedRuleItems(string ruleId)
    {
        var result = new List<CuratedAffectedItem>();
        var state = _state;
        if (state is null) return result;
        var stacks = state.Containers
            .SelectMany(c => c.Snapshot.Items.Select(item => (Container: c.Snapshot, Item: item)))
            .ToList();
        if (stacks.Count == 0) return result;
        var metadataById = _metadataService.GetItemMetadataBatch(stacks.Select(s => s.Item.ItemId).Distinct().ToList());
        var levels = CuratedArrangementRules.HighestLevels(metadataById.Values);
        var counts = stacks.GroupBy(s => s.Item.ItemId).ToDictionary(g => g.Key, g => g.Count());
        foreach (var (container, item) in stacks)
        {
            if (!metadataById.TryGetValue(item.ItemId, out var meta)) continue;
            var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
            _dispositions.TryGetValue(slotKey, out var decision);
            var ownedGlam = counts.GetValueOrDefault(item.ItemId) > 1
                || decision?.Classification.HasTag(ClassificationTags.AlreadyOwned) == true
                || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
            var expiredInvitation = CuratedArrangementRules.IsInvitationExpired(
                item,
                meta,
                DateTimeOffset.UtcNow,
                _planningSettings.Curated.IsExpired(state.CharacterContentId, slotKey));
            var match = CuratedArrangementRules.Match(
                meta,
                _planningSettings.Curated,
                levels.Food,
                levels.Medicine,
                ownedGlam,
                expiredInvitation);
            if (match != ruleId) continue;
            string? parsedDate = null;
            if (meta.ItemId == CuratedArrangementRules.CeremonyInvitationItemId
                && CuratedArrangementRules.TryGetCeremonyDate(item, out var ceremonyDate))
                parsedDate = ceremonyDate.ToString("yyyy-MM-dd");
            result.Add(new CuratedAffectedItem(meta.Name, item.Quantity, container.DisplayName, parsedDate));
        }
        return result.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Container, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void DrawCuratedRulePopup(CuratedRuleDefinition rule, MaidTheme theme)
    {
        var p = theme.Palette;
        var scale = theme.Style.Scale;
        ImGui.SetNextWindowSize(new Vector2(380f * scale, 300f * scale), ImGuiCond.Appearing);
        if (!ImGui.BeginPopup("##curatedRuleItems"))
        {
            _curatedInfoRuleId = null;
            return;
        }

        try
        {
            _curatedInfoItems = CollectCuratedRuleItems(rule.Id);
            ImGui.TextColored(p.TextPrimary, rule.Label);
            ImGui.Separator();
            if (_curatedInfoItems.Count == 0)
            {
                ImGui.TextColored(p.TextMuted, "No items in the current inventory match this rule.");
                return;
            }

            ImGui.TextColored(p.TextMuted, $"{_curatedInfoItems.Count} stacks · {_curatedInfoItems.Sum(i => i.Quantity):N0} items");
            using var list = ImRaii.Child("##curatedRuleItemList", new Vector2(0, 0), true);
            if (!list) return;
            foreach (var item in _curatedInfoItems)
            {
                ImGui.TextUnformatted($"{item.Name}  ×{item.Quantity}");
                var details = item.CeremonyDate is null
                    ? item.Container
                    : $"  {item.Container}  ·  Ceremony date: {item.CeremonyDate}";
                ImGui.TextColored(p.TextMuted, details);
            }
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private sealed record CuratedAffectedItem(string Name, int Quantity, string Container, string? CeremonyDate = null);

    private static string CuratedTargetLabel(CuratedTarget target) => target switch
    {
        CuratedTarget.MainInventory => "Main inventory",
        CuratedTarget.Saddlebag => "Chocobo Saddlebag",
        CuratedTarget.PremiumSaddlebag => "Premium Saddlebag",
        CuratedTarget.LastPaidRetainer => "Last paid retainer",
        CuratedTarget.LastRetainer => "Last retainer",
        CuratedTarget.Retainer => "Retainer",
        CuratedTarget.OldContentRetainer => "Old content retainer",
        CuratedTarget.FieldOperationsRetainer => "Field Operations retainer",
        CuratedTarget.FutureMarketRetainer => "Future market sale retainer",
        CuratedTarget.GrandCompanyReview => "Review GC turn-in",
        CuratedTarget.MarketReview => "Sell on Market Board",
        CuratedTarget.DesynthReview => "Review desynthesis",
        CuratedTarget.NpcSaleReview => "Review NPC sale",
        _ => "Review discard",
    };

    private void DrawRulesDrawer(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidPanel.DrawSectionHeader("RULES — CLASSIFICATION ENGINE & THRESHOLDS", theme);
        ImGui.TextColored(p.TextSecondary, "Enable/disable rules, adjust priorities and gil/velocity thresholds, and define custom category rules. P0 and P10 cannot be disabled.");
        ImGui.Spacing();

        // Built-in rule priority & enable table
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg;
        using (var tbl = ImRaii.Table("##BuiltInRulesTbl", 4, flags, new Vector2(0, 250f * s.Scale)))
        {
            if (tbl)
            {
                ImGui.TableSetupColumn("Enabled", ImGuiTableColumnFlags.WidthFixed, 68f * s.Scale);
                ImGui.TableSetupColumn("Rule ID", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Priority (Lower = Earlier)", ImGuiTableColumnFlags.WidthFixed, 175f * s.Scale);
                ImGui.TableSetupColumn("Safety Lock", ImGuiTableColumnFlags.WidthFixed, 120f * s.Scale);
                ImGui.TableHeadersRow();

                foreach (var rule in _builtInRules)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    var enabled = !rule.CanBeDisabled || (!_ruleSettings.RuleEnabledOverrides.TryGetValue(rule.Id, out var ov) || ov);
                    using (ImRaii.Disabled(!rule.CanBeDisabled))
                    {
                        if (ImGui.Checkbox($"##en_{rule.Id}", ref enabled))
                        {
                            _ruleSettings.RuleEnabledOverrides[rule.Id] = enabled;
                        }
                    }

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(rule.Id);

                    ImGui.TableNextColumn();
                    var prio = _ruleSettings.RulePriorityOverrides.GetValueOrDefault(rule.Id, rule.DefaultPriority);
                    using (ImRaii.Disabled(!rule.CanBeDisabled))
                    {
                        ImGui.SetNextItemWidth(110f * s.Scale);
                        if (ImGui.InputInt($"##pr_{rule.Id}", ref prio))
                        {
                            _ruleSettings.RulePriorityOverrides[rule.Id] = Math.Clamp(prio, 1, 999);
                        }
                    }

                    ImGui.TableNextColumn();
                    if (!rule.CanBeDisabled)
                    {
                        StatusIndicator.DrawInline(MaidSemanticStatus.Protected, "Mandatory");
                    }
                    else
                    {
                        ImGui.TextColored(p.TextMuted, "Configurable");
                    }
                }
            }
        }

        ImGui.Spacing();
        var minMkt = _ruleSettings.MinMarketPriceGil;
        ImGui.SetNextItemWidth(150f * s.Scale);
        if (ImGui.InputInt("P5 Min Market Price (Gil)", ref minMkt))
        {
            _ruleSettings.MinMarketPriceGil = Math.Max(0, minMkt);
        }
        ImGui.SameLine(0, 16f * s.Scale);
        var minVel = (float)_ruleSettings.MinSaleVelocityPerDay;
        ImGui.SetNextItemWidth(150f * s.Scale);
        if (ImGui.InputFloat("P5 Min Sale Velocity / Day", ref minVel, 0.5f, 5f, "%.1f"))
        {
            _ruleSettings.MinSaleVelocityPerDay = Math.Max(0.0, minVel);
        }

        var maxTrash = _ruleSettings.MaxNpcTrashMarketPriceGil;
        ImGui.SetNextItemWidth(150f * s.Scale);
        if (ImGui.InputInt("P7 Max NPC Trash Market Price (Gil)", ref maxTrash))
        {
            _ruleSettings.MaxNpcTrashMarketPriceGil = Math.Max(0, maxTrash);
        }
        ImGui.SameLine(0, 16f * s.Scale);
        var minComm = (int)_ruleSettings.MinCommodityVendorValue;
        ImGui.SetNextItemWidth(150f * s.Scale);
        if (ImGui.InputInt("P6 Min Commodity Vendor Gil", ref minComm))
        {
            _ruleSettings.MinCommodityVendorValue = (uint)Math.Max(0, minComm);
        }

        // Custom user category rule builder
        ImGui.Spacing();
        ImGui.TextColored(p.TextSecondary, $"Custom Category Rules ({_ruleSettings.CustomRules.Count}):");
        ImGui.SetNextItemWidth(160f * s.Scale);
        ImGui.InputTextWithHint("##crName", "Rule name...", ref _customRuleName, 48);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160f * s.Scale);
        ImGui.InputTextWithHint("##crCat", "Lumina category (e.g. Cloth)...", ref _customRuleCategory, 48);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150f * s.Scale);
        ImGui.InputTextWithHint("##crTag", "Emit tag...", ref _customRuleTag, 48);
        ImGui.SameLine();
        if (MaidButton.Small("Add Custom Rule", theme) && !string.IsNullOrWhiteSpace(_customRuleName) && !string.IsNullOrWhiteSpace(_customRuleCategory))
        {
            var id = $"custom.{Guid.NewGuid():N}"[..15];
            _ruleSettings.CustomRules.Add(new CustomRuleDefinition
            {
                Id = id,
                Name = _customRuleName.Trim(),
                Priority = 250,
                MatchUiCategoryNames = { _customRuleCategory.Trim() },
                EmitTags = [string.IsNullOrWhiteSpace(_customRuleTag) ? ClassificationTags.ActiveGoal : _customRuleTag.Trim()],
                Explanation = $"Custom rule '{_customRuleName.Trim()}' matched category '{_customRuleCategory.Trim()}'.",
            });
            _customRuleName = string.Empty;
            _customRuleCategory = string.Empty;
        }

        for (var i = 0; i < _ruleSettings.CustomRules.Count; i++)
        {
            var cr = _ruleSettings.CustomRules[i];
            ImGui.TextColored(p.AccentSecondary, $"  • [{cr.Id} | P{cr.Priority}] {cr.Name} ({string.Join(", ", cr.MatchUiCategoryNames)}) to {string.Join(", ", cr.EmitTags)}");
            ImGui.SameLine();
            if (MaidButton.Small($"Remove##rmcr_{i}", theme))
            {
                _ruleSettings.CustomRules.RemoveAt(i);
                break;
            }
        }

        ImGui.Spacing();
        if (MaidButton.Primary("Apply Rules & Recalculate Dispositions", theme))
        {
            _onPersistSettings();
            _onSettingsAndPlanChanged();
            SetStatus("Saved rule settings and recalculated classifications and layout.", isError: false);
        }
    }

    private void DrawMarketDrawer(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var card = MaidPanel.BeginCard("##MarketDrawerCard", theme, Vector2.Zero, border: true);
        MaidPanel.DrawSectionHeader("MARKET — UNIVERSALIS API V2 & CACHE", theme);
        MaidPanel.DrawLaceSeparator(theme);

        var worldText = _state is not null && !string.IsNullOrWhiteSpace(_state.HomeWorld)
            ? $"{_state.HomeWorld} (Data Center: {(_state.DataCenter is { Length: > 0 } dc ? dc : "Auto")})"
            : "Detected automatically from logged-in character";
        ImGui.TextColored(p.TextSecondary, $"Active Home World Scope: {worldText}");

        var dcFallback = _marketSettings.AllowDataCenterFallback;
        if (ImGui.Checkbox("Allow Data Center fallback when Home World has no recent listings", ref dcFallback))
        {
            _marketSettings.AllowDataCenterFallback = dcFallback;
        }

        var hiTtlHours = (int)_marketSettings.HighVelocityCacheTtl.TotalHours;
        ImGui.SetNextItemWidth(140f * s.Scale);
        if (ImGui.InputInt("High-Velocity Cache Duration (hours)", ref hiTtlHours))
        {
            _marketSettings.HighVelocityCacheTtl = TimeSpan.FromHours(Math.Clamp(hiTtlHours, 1, 72));
        }

        var loTtlHours = (int)_marketSettings.LowVelocityCacheTtl.TotalHours;
        ImGui.SetNextItemWidth(140f * s.Scale);
        if (ImGui.InputInt("Low-Velocity Cache Duration (hours)", ref loTtlHours))
        {
            _marketSettings.LowVelocityCacheTtl = TimeSpan.FromHours(Math.Clamp(loTtlHours, 1, 168));
        }

        var batchSize = _marketSettings.MaxBatchSize;
        ImGui.SetNextItemWidth(140f * s.Scale);
        if (ImGui.SliderInt("Max Batch Size (IDs / request)", ref batchSize, 20, 100))
        {
            _marketSettings.MaxBatchSize = batchSize;
        }

        var rps = _marketSettings.MaxRequestsPerSecond;
        ImGui.SetNextItemWidth(140f * s.Scale);
        if (ImGui.SliderInt("Client Rate Cap (requests / sec)", ref rps, 1, 8))
        {
            _marketSettings.MaxRequestsPerSecond = rps;
        }

        if (MaidButton.Primary("Save Market Settings", theme))
        {
            _onPersistSettings();
            SetStatus("Saved Universalis market cache and rate-limit settings.", isError: false);
        }
    }

    private void DrawSafetyDrawer(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidPanel.DrawSectionHeader("SAFETY — PROTECTED ITEMS, EXECUTION & DOUBLE CONFIRMATION", theme);
        ImGui.TextColored(p.TextSecondary, "Safety invariants (P0 protection, live pre/post slot verification, and two-stage SELL confirmation) are always enforced.");
        ImGui.Spacing();

        var autoOptIn = _automatedSettings.EnableAutomatedMode;
        if (ImGui.Checkbox("Allow Automated Movement Execution Mode (opt-in)", ref autoOptIn))
        {
            _automatedSettings.EnableAutomatedMode = autoOptIn;
            _onPersistSettings();
        }

        var allowHqTrash = _ruleSettings.AllowHqNpcTrash;
        if (ImGui.Checkbox("Allow HQ items to enter P7 NPC Trash candidate rules", ref allowHqTrash))
        {
            _ruleSettings.AllowHqNpcTrash = allowHqTrash;
        }

        var allowIngTrash = _ruleSettings.AllowCraftingIngredientNpcTrash;
        if (ImGui.Checkbox("Allow crafting ingredients to enter P7 NPC Trash candidate rules", ref allowIngTrash))
        {
            _ruleSettings.AllowCraftingIngredientNpcTrash = allowIngTrash;
        }

        var allowHqSale = _npcSaleSettings.AllowHqItems;
        if (ImGui.Checkbox("Allow HQ items at NPC Vendor Appraisal Counter (still requires Stage 1 + SELL)", ref allowHqSale))
        {
            _npcSaleSettings.AllowHqItems = allowHqSale;
        }

        var allowRareSale = _npcSaleSettings.AllowRareItems;
        if (ImGui.Checkbox("Allow Rare items at NPC Vendor Appraisal Counter (still requires Stage 1 + SELL)", ref allowRareSale))
        {
            _npcSaleSettings.AllowRareItems = allowRareSale;
        }

        MaidIcon.DrawInline(
            FontAwesomeIcon.ShieldAlt,
            MaidColors.StatusProtected,
            "Mandatory Invariants: Double confirmation (Review + typed SELL) and Emergency Stop halting are permanently enabled.");

        if (MaidButton.Secondary("Save Safety Preferences & Recalculate", theme))
        {
            _onPersistSettings();
            _onSettingsAndPlanChanged();
            SetStatus("Updated safety preferences and recalculated plan.", isError: false);
        }

        ImGui.Spacing();
        MaidPanel.DrawLaceSeparator(theme);
        ImGui.TextColored(p.TextPrimary, "Protected / Off-Limits Item List:");

        ImGui.SetNextItemWidth(130f * s.Scale);
        ImGui.InputInt("Item ID##addOffLimits", ref _newOffLimitsItemId);
        ImGui.SameLine();
        if (MaidButton.Small("Add Off-Limits Item ID", theme) && _newOffLimitsItemId > 0)
        {
            _onToggleOffLimits((uint)_newOffLimitsItemId, true);
            _newOffLimitsItemId = 0;
        }

        var offLimitsItems = _itemOverrides.Values.Where(o => o.IsOffLimits).OrderBy(o => o.ItemId).ToList();
        var lockedStacks = _stackOverrides.Values.Where(o => o.IsProtectedOverride == true).ToList();
        ImGui.TextColored(p.TextMuted, $"Off-Limits Item Types (destructive safety only): {offLimitsItems.Count}   |   User-Protected Stacks: {lockedStacks.Count}");

        foreach (var ov in offLimitsItems)
        {
            var meta = _metadataService.GetItemMetadata(ov.ItemId);
            var name = meta?.Name ?? $"Item #{ov.ItemId}";
            MaidIcon.DrawInline(FontAwesomeIcon.ShieldAlt, MaidColors.StatusProtected, $"#{ov.ItemId} — {name}");
            ImGui.SameLine();
            if (MaidButton.Small($"Remove##rmol_{ov.ItemId}", theme))
            {
                _onToggleOffLimits(ov.ItemId, false);
                break;
            }
        }
    }

    private void DrawDataDrawer(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidPanel.DrawSectionHeader("DATA — SQLITE PERSISTENCE, SNAPSHOTS & JSON BUNDLES", theme);

        var fileExists = File.Exists(_sqliteDbPath);
        var sizeKb = fileExists ? new FileInfo(_sqliteDbPath).Length / 1024.0 : 0.0;
        ImGui.TextColored(p.TextSecondary, $"SQLite Database: {_sqliteDbPath} ({(fileExists ? $"{sizeKb:N1} KB, WAL v8" : "Pending initialization")})");

        var retFreshHours = (int)_freshnessSettings.RetainerMaxAge.TotalHours;
        ImGui.SetNextItemWidth(130f * s.Scale);
        if (ImGui.InputInt("Retainer Snapshot Freshness Threshold (hours)", ref retFreshHours))
        {
            var span = TimeSpan.FromHours(Math.Clamp(retFreshHours, 1, 168));
            _freshnessSettings.RetainerMaxAge = span;
            _freshnessSettings.SaddlebagMaxAge = span;
            _onPersistSettings();
        }

        if (MaidButton.Secondary("Scan Live Containers Now", theme))
        {
            _onScanRequested();
        }
        ImGui.SameLine();
        if (MaidButton.Neutral("Reload Cached Snapshots from SQLite", theme))
        {
            _onReloadFromDb();
        }

        ImGui.Spacing();
        var usageEnabled = _usageSettings.Enabled;
        if (ImGui.Checkbox($"Enable Gameplay Usage Tracking ({_usageProfiles.Count} profiled items)", ref usageEnabled))
        {
            _usageSettings.Enabled = usageEnabled;
            _onPersistSettings();
        }
        ImGui.SameLine();
        if (MaidButton.Small("Clear Character Usage History", theme))
        {
            _onClearUsageData();
            SetStatus("Cleared recorded usage history for current character.", isError: false);
        }

        ImGui.Spacing();
        MaidPanel.DrawLaceSeparator(theme);
        ImGui.TextColored(p.TextSecondary, "Configuration Backup / JSON Import & Export (Rules, Retainer Roles & Overrides):");

        if (MaidButton.Secondary("Export Current Bundle to Editor", theme))
        {
            _jsonBuffer = _onExportJson();
            SetStatus("Exported configuration bundle to JSON editor.", isError: false);
        }
        ImGui.SameLine();
        if (MaidButton.Primary("Import Bundle from Editor", theme))
        {
            var (ok, msg) = _onImportJson(_jsonBuffer);
            SetStatus(msg, isError: !ok);
        }
        ImGui.SameLine();
        if (MaidButton.Neutral("Clear Editor", theme))
        {
            _jsonBuffer = string.Empty;
        }

        ImGui.InputTextMultiline("##DataConfigJson", ref _jsonBuffer, 65536, new Vector2(-1, 220f * s.Scale));
    }

    private void SetStatus(string message, bool isError)
    {
        _statusMessage = message;
        _statusIsError = isError;
    }
}
