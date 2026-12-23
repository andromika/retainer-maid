using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Heuristics;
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
/// Single source of truth for per-inventory organization: Quick Role Templates,
/// compartment role customization, refined heuristic categories, preferred/secondary
/// storage groups &amp; Lumina categories, and planned compartment fill.
/// </summary>
public sealed class AssignmentsWindow
{
    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadata;
    private readonly OrganizerState _organizer;
    private readonly InventoryHeuristicEngine _heuristics;
    private readonly PlanningSettings _planningSettings;
    private readonly Action _onPersistSettings;
    private readonly Action _onSaveRetainerRoles;
    private readonly Action<RetainerTemplatePreset> _onApplyPreset;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private OwnershipAnalysisResult? _ownership;
    private string _selectedReceiverKey = "player-inventory";
    private string _categorySearch = string.Empty;
    private string _statusMessage = string.Empty;
    private CharacterInventoryState? _cachedInventoryState;
    private Dictionary<string, CategoryMatch>? _cachedCategoryMatches;
    private string? _activeCategoryRuleId;
    private bool _openCategoryPopupPending;

    public AssignmentsWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadata,
        OrganizerState organizer,
        InventoryHeuristicEngine heuristics,
        PlanningSettings planningSettings,
        Action onPersistSettings,
        Action onSaveRetainerRoles,
        Action<RetainerTemplatePreset> onApplyPreset)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadata = metadata;
        _organizer = organizer;
        _heuristics = heuristics;
        _planningSettings = planningSettings;
        _onPersistSettings = onPersistSettings;
        _onSaveRetainerRoles = onSaveRetainerRoles;
        _onApplyPreset = onApplyPreset;
    }

    public void UpdateHeuristicContext(
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        OwnershipAnalysisResult? ownership)
    {
        _prices = prices;
        _ownership = ownership;
        _cachedInventoryState = null;
        _cachedCategoryMatches = null;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var p = theme.Palette;
        var s = theme.Style;
        var state = _organizer.InventoryState;
        var receivers = BuildReceivers(state);
        var categories = _heuristics.GetRefinedCategories();

        MaidPanel.DrawSectionHeader("ASSIGNMENTS — ROLES, CATEGORIES & PLANNED FILL", theme);
        ImGui.TextColored(p.TextSecondary,
            "Single source of truth for Quick Role Templates, per-inventory roles, preferred/secondary categories, and planned compartment fill.");
        ImGui.Spacing();

        var hasState = state is not null && state.CharacterContentId != 0;
        if (!hasState)
        {
            ImGui.TextColored(p.TextMuted,
                "Priority assignments can be edited before a scan. Scan containers to apply Quick Role Templates and view Planned Compartment Fill.");
        }
        else
        {
            var stackCount = state!.Containers.Sum(c => c.Snapshot.Items.Count);
            ImGui.TextColored(p.TextMuted, $"Current inventory: {stackCount} stacks · {categories.Count} engine categories");
        }

        // Quick Role Templates + Maid-Managed toggle
        ImGui.TextColored(p.TextSecondary, "Quick Role Templates:");
        ImGui.SameLine();
        using (ImRaii.Disabled(!hasState))
        {
            foreach (var preset in Enum.GetValues<RetainerTemplatePreset>())
            {
                if (MaidButton.Small($"{preset}##preset_{preset}", theme))
                {
                    _onApplyPreset(preset);
                    _statusMessage = $"Applied '{preset}' compartment template and recalculated plan.";
                }
                ImGui.SameLine();
            }
        }
        ImGui.NewLine();

        var managed = _planningSettings.OrganizationMode == OrganizationMode.MaidManaged;
        if (ImGui.Checkbox("Let the Maid manage retainer categories automatically (only fills empty roles)", ref managed))
        {
            _planningSettings.OrganizationMode = managed ? OrganizationMode.MaidManaged : OrganizationMode.UserDefined;
            _onPersistSettings();
        }

        if (!string.IsNullOrWhiteSpace(_statusMessage))
        {
            ImGui.SameLine(0, 12f * s.Scale);
            ImGui.TextColored(MaidColors.StatusSuccess, _statusMessage);
        }

        ImGui.Spacing();
        DrawReceiverPicker(receivers, theme);
        MaidPanel.DrawLaceSeparator(theme);

        var selected = receivers.FirstOrDefault(r => string.Equals(r.Key, _selectedReceiverKey, StringComparison.Ordinal))
            ?? receivers[0];
        var assignment = GetAssignment(selected);
        ImGui.TextColored(p.TextPrimary, selected.DisplayName);
        ImGui.SameLine();
        ImGui.TextColored(p.TextMuted, selected.Snapshot is null ? "Template receiver" : $"{selected.Snapshot.Items.Count}/{selected.Snapshot.Capacity} slots occupied");

        // Per-inventory compartment role customization (Label, Exclude, Max Category Share)
        RetainerRoleConfig? selectedRole = null;
        if (selected.Snapshot is { } snap)
        {
            selectedRole = GetOrCreateRole(snap);
            if (snap.Type is ContainerType.Retainer or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
            {
                var roleName = selectedRole.RoleName;
                ImGui.SetNextItemWidth(210f * s.Scale);
                if (ImGui.InputText("Compartment Role Label", ref roleName, 64))
                {
                    selectedRole.RoleName = roleName;
                }

                ImGui.SameLine();
                var excluded = selectedRole.ExcludedFromPlanning;
                if (ImGui.Checkbox("Exclude from Planning", ref excluded))
                {
                    selectedRole.ExcludedFromPlanning = excluded;
                }

                ImGui.SameLine();
                var maxCat = (float)selectedRole.MaxCategoryShare;
                ImGui.SetNextItemWidth(130f * s.Scale);
                if (ImGui.SliderFloat("Max Category Share", ref maxCat, 0.10f, 1.00f, "%.0f%%"))
                {
                    selectedRole.MaxCategoryShare = Math.Clamp(maxCat, 0.10, 1.0);
                }
            }
        }

        ImGui.Spacing();

        var categoryMatches = GetHeuristicCategoryMatches(state, receivers);

        using (var body = ImRaii.Child("##AssignmentUnifiedBody", new Vector2(0, -48f * s.Scale), false))
        {
            if (body)
            {
                if (ImGui.BeginTabBar("##AssignmentsTabBar"))
                {
                    if (ImGui.BeginTabItem("Preferred / Secondary Categories & Planned Fill"))
                    {
                        DrawRoleCategoriesAndPlannedFill(selected, selectedRole, theme);
                        ImGui.EndTabItem();
                    }

                    if (ImGui.BeginTabItem("Refined Heuristic Categories"))
                    {
                        DrawHeuristicCategoriesTable(selected, assignment, categories, categoryMatches, theme);
                        ImGui.EndTabItem();
                    }

                    ImGui.EndTabBar();
                }
            }
        }

        if (_openCategoryPopupPending && _activeCategoryRuleId is not null)
        {
            _openCategoryPopupPending = false;
            ImGui.PushID(_activeCategoryRuleId);
            ImGui.OpenPopup("##matchingHeuristicItems");
            ImGui.PopID();
        }
        DrawCategoryPopup(categoryMatches, theme);

        if (MaidButton.Primary(FontAwesomeIcon.Save, "Save Assignments & Recalculate Plan", theme, id: "saveHeuristicAssignments"))
        {
            ApplyTemplatePrioritiesToLoadedReceivers(receivers);
            _onPersistSettings();
            if (hasState)
            {
                _onSaveRetainerRoles();
            }
            _statusMessage = $"Saved assignments for {selected.DisplayName} and recalculated plan.";
        }
    }

    private void DrawHeuristicCategoriesTable(
        ReceiverView selected,
        HeuristicCategoryPriorities assignment,
        IReadOnlyList<RefinedHeuristicCategory> categories,
        Dictionary<string, CategoryMatch> categoryMatches,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (ImGui.BeginTable("##HeuristicCategories", 4,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY))
        {
            ImGui.TableSetupColumn("Priority", ImGuiTableColumnFlags.WidthFixed, 72f * s.Scale);
            ImGui.TableSetupColumn("Secondary", ImGuiTableColumnFlags.WidthFixed, 82f * s.Scale);
            ImGui.TableSetupColumn("Refined heuristic category", ImGuiTableColumnFlags.WidthStretch, 0.58f);
            ImGui.TableSetupColumn("Engine destination", ImGuiTableColumnFlags.WidthStretch, 0.42f);
            ImGui.TableHeadersRow();

            foreach (var category in categories)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var preferred = assignment.PreferredRuleIds.Contains(category.RuleId);
                if (ImGui.Checkbox($"##preferred_{category.RuleId}", ref preferred))
                {
                    if (preferred)
                    {
                        assignment.PreferredRuleIds.Add(category.RuleId);
                        assignment.SecondaryRuleIds.Remove(category.RuleId);
                    }
                    else assignment.PreferredRuleIds.Remove(category.RuleId);
                    SaveAssignmentChange(selected, assignment);
                }

                ImGui.TableNextColumn();
                var secondary = assignment.SecondaryRuleIds.Contains(category.RuleId);
                if (ImGui.Checkbox($"##secondary_{category.RuleId}", ref secondary))
                {
                    if (secondary)
                    {
                        assignment.SecondaryRuleIds.Add(category.RuleId);
                        assignment.PreferredRuleIds.Remove(category.RuleId);
                    }
                    else assignment.SecondaryRuleIds.Remove(category.RuleId);
                    SaveAssignmentChange(selected, assignment);
                }

                ImGui.TableNextColumn();
                ImGui.TextColored(p.TextPrimary, category.SubCategory);
                ImGui.TextColored(p.TextMuted, $"{category.MacroCategory} · {category.RuleId}");
                if (categoryMatches.TryGetValue(category.RuleId, out var match))
                {
                    ImGui.SameLine();
                    ImGui.TextColored(p.AccentSecondary, $"· {match.Items.Count} stack(s), {match.Quantity:N0} items");
                }
                ImGui.SameLine();
                ImGui.PushID(category.RuleId);
                if (MaidButton.Icon(FontAwesomeIcon.ThLarge, theme, "showMatchingItems", "Show items matched by this rule"))
                {
                    _activeCategoryRuleId = category.RuleId;
                    _openCategoryPopupPending = true;
                }
                ImGui.PopID();

                ImGui.TableNextColumn();
                ImGui.TextColored(p.TextSecondary, $"{category.TargetStorage} · {category.DefaultAction}");
                if (category.HardLocked)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(p.AccentGold, "Hard lock");
                }
            }

            ImGui.EndTable();
        }
    }

    private void DrawRoleCategoriesAndPlannedFill(
        ReceiverView selected,
        RetainerRoleConfig? role,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (selected.Snapshot is null || role is null)
        {
            ImGui.TextColored(p.TextMuted, "Scan containers first to customize storage groups, Lumina categories, and view Planned Compartment Fill for this inventory.");
            return;
        }

        var snap = selected.Snapshot;
        if (ImGui.BeginTable("##AssignmentsRoleSplit", 2, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable))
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
            ImGui.InputTextWithHint("##assignRoleCatFilter", "Filter Lumina categories...", ref _categorySearch, 64);
            using (var catChild = ImRaii.Child("##AssignRoleCatList", new Vector2(0, 220f * s.Scale), true))
            {
                if (catChild)
                {
                    var flt = _categorySearch.Trim();
                    foreach (var cat in _metadata.GetAllUiCategoryNames())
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
            var plan = _organizer.Plan;
            var summary = plan?.Layout.Containers.FirstOrDefault(c => string.Equals(c.ContainerId, snap.ContainerId, StringComparison.Ordinal));
            if (summary is not null)
            {
                MaidProgressBar.DrawCapacityBar(summary.PlannedOccupiedSlots, summary.EffectiveCapacity, theme, originalSlots: summary.OriginalOccupiedSlots);
                ImGui.Spacing();
                var grouped = plan!.Layout.Placements
                    .Where(pl => string.Equals(pl.TargetContainerId, snap.ContainerId, StringComparison.Ordinal))
                    .GroupBy(pl => _metadata.GetItemMetadata(pl.OriginalStack.ItemId)?.UiCategoryName ?? "Uncategorized")
                    .OrderByDescending(g => g.Count())
                    .Take(12);
                foreach (var grp in grouped)
                {
                    ImGui.TextColored(p.TextSecondary, $"• {grp.Key}: {grp.Count()} slot(s)");
                }
            }
            else
            {
                ImGui.TextColored(p.TextMuted, "No planned layout available yet. Scan containers to view planned compartment fill.");
            }

            ImGui.EndTable();
        }
    }

    private void DrawReceiverPicker(IReadOnlyList<ReceiverView> receivers, MaidTheme theme)
    {
        var scale = theme.Style.Scale;
        using var picker = ImRaii.Child("##AssignmentReceivers", new Vector2(0, 116f * scale), true);
        if (!picker) return;

        var columns = 4;
        if (ImGui.BeginTable("##AssignmentReceiverGrid", columns, ImGuiTableFlags.SizingStretchSame))
        {
            for (var i = 0; i < receivers.Count; i++)
            {
                ImGui.TableNextColumn();
                var receiver = receivers[i];
                var label = receiver.Snapshot is not null && !string.IsNullOrWhiteSpace(receiver.Snapshot.DisplayName)
                    ? receiver.Snapshot.DisplayName
                    : receiver.DisplayName;
                if (MaidButton.Small($"{label}##receiver_{receiver.Key}", theme,
                        active: string.Equals(receiver.Key, _selectedReceiverKey, StringComparison.Ordinal)))
                {
                    _selectedReceiverKey = receiver.Key;
                }
                if (ImGui.IsItemHovered() && receiver.Snapshot is not null)
                {
                    using var tip = ImRaii.Tooltip();
                    if (tip.Alive)
                        ImGui.TextUnformatted($"{receiver.Snapshot.Items.Count}/{receiver.Snapshot.Capacity} slots · {receiver.Snapshot.Access}");
                }
            }
            ImGui.EndTable();
        }
    }

    private IReadOnlyList<ReceiverView> BuildReceivers(CharacterInventoryState? state)
    {
        var receivers = new List<ReceiverView>();
        var snapshots = state?.Containers.Select(c => c.Snapshot).ToList() ?? [];
        AddSingleReceiver("player-inventory", "Player Inventory", ContainerType.PlayerInventory);
        AddSingleReceiver("saddlebag-free", "Free Saddlebag", ContainerType.Saddlebag);
        AddSingleReceiver("saddlebag-premium", "Premium Saddlebag", ContainerType.PremiumSaddlebag);

        var retainers = ContainerOrdering.OrderRetainersOldestFirst(snapshots);
        for (var index = 1; index <= Math.Max(10, retainers.Count); index++)
        {
            var snapshot = index <= retainers.Count ? retainers[index - 1] : null;
            var key = state is not null && snapshot is not null
                ? HeuristicReceiverKey.ForContainer(state, snapshot)
                : $"retainer:{index}";
            receivers.Add(new ReceiverView(
                key,
                snapshot?.DisplayName ?? $"Retainer {index}",
                snapshot));
        }

        return receivers;

        void AddSingleReceiver(string key, string label, ContainerType type)
        {
            var snapshot = snapshots.FirstOrDefault(s => s.Type == type);
            receivers.Add(new ReceiverView(key, snapshot?.DisplayName ?? label, snapshot));
        }
    }

    private HeuristicCategoryPriorities GetAssignment(ReceiverView receiver)
    {
        if (!_planningSettings.HeuristicCategoryPrioritiesByReceiver.TryGetValue(receiver.Key, out var assignment))
        {
            if (receiver.Snapshot is not null
                && _planningSettings.RetainerRoles.TryGetValue(receiver.Snapshot.ContainerId, out var role))
            {
                assignment = new HeuristicCategoryPriorities
                {
                    PreferredRuleIds = new HashSet<string>(role.PreferredHeuristicCategories, StringComparer.Ordinal),
                    SecondaryRuleIds = new HashSet<string>(role.SecondaryHeuristicCategories, StringComparer.Ordinal),
                };
            }
            else
            {
                assignment = new HeuristicCategoryPriorities();
            }
            _planningSettings.HeuristicCategoryPrioritiesByReceiver[receiver.Key] = assignment;
        }
        return assignment;
    }

    private void SaveAssignmentChange(ReceiverView receiver, HeuristicCategoryPriorities assignment)
    {
        _planningSettings.HeuristicCategoryPrioritiesByReceiver[receiver.Key] = new HeuristicCategoryPriorities
        {
            PreferredRuleIds = new HashSet<string>(assignment.PreferredRuleIds, StringComparer.Ordinal),
            SecondaryRuleIds = new HashSet<string>(assignment.SecondaryRuleIds, StringComparer.Ordinal),
        };
        if (receiver.Snapshot is not null)
        {
            var role = GetOrCreateRole(receiver.Snapshot);
            role.PreferredHeuristicCategories.Clear();
            role.PreferredHeuristicCategories.UnionWith(assignment.PreferredRuleIds);
            role.SecondaryHeuristicCategories.Clear();
            role.SecondaryHeuristicCategories.UnionWith(assignment.SecondaryRuleIds);
        }
        _onPersistSettings();
    }

    private void ApplyTemplatePrioritiesToLoadedReceivers(IReadOnlyList<ReceiverView> receivers)
    {
        foreach (var receiver in receivers.Where(r => r.Snapshot is not null))
        {
            var assignment = GetAssignment(receiver);
            var role = GetOrCreateRole(receiver.Snapshot!);
            role.PreferredHeuristicCategories.Clear();
            role.PreferredHeuristicCategories.UnionWith(assignment.PreferredRuleIds);
            role.SecondaryHeuristicCategories.Clear();
            role.SecondaryHeuristicCategories.UnionWith(assignment.SecondaryRuleIds);
        }
    }

    private RetainerRoleConfig GetOrCreateRole(ContainerSnapshot snapshot)
    {
        if (_planningSettings.RetainerRoles.TryGetValue(snapshot.ContainerId, out var role))
            return role;

        role = new RetainerRoleConfig
        {
            ContainerId = snapshot.ContainerId,
            RoleName = snapshot.DisplayName,
            Tier = snapshot.Type switch
            {
                ContainerType.PlayerInventory => StorageTier.Tier0_PlayerInventory,
                ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => StorageTier.Tier0_5_Saddlebag,
                _ => snapshot.IsPaidRetainer == true ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
            },
        };
        _planningSettings.RetainerRoles[snapshot.ContainerId] = role;
        return role;
    }

    private Dictionary<string, CategoryMatch> GetHeuristicCategoryMatches(
        CharacterInventoryState? state,
        IReadOnlyList<ReceiverView> receivers)
    {
        if (state is not null && ReferenceEquals(state, _cachedInventoryState) && _cachedCategoryMatches is not null)
            return _cachedCategoryMatches;

        var result = new Dictionary<string, CategoryMatch>(StringComparer.Ordinal);
        if (state is null) return result;
        var retainerSnapshots = receivers.Where(r => r.Snapshot?.Type == ContainerType.Retainer)
            .Select(r => r.Snapshot!)
            .ToList();
        var occupancy = retainerSnapshots.Select((s, i) => (s, index: i + 1))
            .Where(x => x.s.Capacity > 0)
            .ToDictionary(x => x.index, x => (double)x.s.Items.Count / x.s.Capacity);
        var hasPremium = receivers.Any(r => r.Snapshot?.Type == ContainerType.PremiumSaddlebag);
        var profile = new PlayerStorageProfile(Math.Max(2, retainerSnapshots.Count), hasPremium, 0, 0, occupancy);

        foreach (var entry in state.Containers)
        foreach (var stack in entry.Snapshot.Items)
        {
            var meta = _metadata.GetItemMetadata(stack.ItemId);
            if (meta is null) continue;
            var slotKey = OwnershipAssessment.MakeSlotKey(stack.ContainerId, stack.SubContainerKey, stack.SlotIndex);
            var ownership = _ownership?.AssessmentsBySlotKey.GetValueOrDefault(slotKey);
            var inGearset = ownership?.Evidences.Any(e => e.Source == OwnershipSource.Gearset && e.Status == OwnershipStatus.Owned) == true;
            UniversalisMetrics? market = null;
            if (_prices.TryGetValue(stack.ItemId, out var price)
                && price.Record is not null
                && price.Reliability is MarketDataReliability.Fresh or MarketDataReliability.Cached)
            {
                market = new UniversalisMetrics(
                    (uint)Math.Max(0, price.Record.MinPriceNq ?? 0),
                    (uint)Math.Max(0, price.Record.MinPriceHq ?? 0),
                    price.Record.EffectiveVelocity);
            }

            var decision = _heuristics.Evaluate(meta, stack, market, profile, inGearset,
                ownership?.Flags.HasFlag(OwnershipFlags.AlreadyOwned) == true);
            if (!result.TryGetValue(decision.MatchedRuleId, out var match))
            {
                match = new CategoryMatch();
                result[decision.MatchedRuleId] = match;
            }
            match.Items.Add(new MatchingItem(entry.Snapshot, stack, meta, decision));
            match.Quantity += stack.Quantity;
        }

        _cachedInventoryState = state;
        _cachedCategoryMatches = result;
        return result;
    }

    private void DrawCategoryPopup(Dictionary<string, CategoryMatch> matches, MaidTheme theme)
    {
        if (_activeCategoryRuleId is null) return;
        var ruleId = _activeCategoryRuleId;
        ImGui.SetNextWindowSize(new Vector2(560f * theme.Style.Scale, 430f * theme.Style.Scale), ImGuiCond.Appearing);
        ImGui.PushID(ruleId);
        if (!ImGui.BeginPopup("##matchingHeuristicItems"))
        {
            ImGui.PopID();
            _activeCategoryRuleId = null;
            return;
        }

        try
        {
            var category = _heuristics.GetRefinedCategories().FirstOrDefault(c => c.RuleId == ruleId);
            ImGui.TextColored(theme.Palette.TextPrimary, category?.SubCategory ?? ruleId);
            ImGui.Separator();
            var items = matches.GetValueOrDefault(ruleId)?.Items ?? [];
            if (items.Count == 0)
            {
                ImGui.TextColored(theme.Palette.TextMuted, "No items in the current inventory match this rule.");
            }
            else
            {
                ImGui.TextColored(theme.Palette.TextMuted, $"{items.Count} stacks · {items.Sum(i => i.Stack.Quantity):N0} items");
                var cellSize = 58f * theme.Style.Scale;
                var cols = Math.Max(1, (int)(ImGui.GetContentRegionAvail().X / (cellSize + 8f)));
                using var grid = ImRaii.Child("##matchedHeuristicGrid", new Vector2(0, 0), true);
                if (grid)
                {
                    for (var i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        if (i % cols > 0) ImGui.SameLine();
                        var pos = ImGui.GetCursorScreenPos();
                        ImGui.InvisibleButton($"##matched_{item.Stack.ContainerId}_{item.Stack.SubContainerKey}_{item.Stack.SlotIndex}", new Vector2(cellSize, cellSize));
                        var draw = ImGui.GetWindowDrawList();
                        draw.AddRectFilled(pos, pos + new Vector2(cellSize), MaidColors.ToU32(theme.Palette.CellBg), theme.Style.CellRounding);
                        if (_assets.TryGetItemIcon(item.Metadata.IconId, item.Stack.IsHq, out var icon) && icon is not null)
                            draw.AddImage(icon.Handle, pos + new Vector2(4), pos + new Vector2(cellSize - 4));
                        draw.AddText(pos + new Vector2(4, cellSize - 16), MaidColors.ToU32(theme.Palette.TextPrimary), item.Stack.Quantity.ToString());
                        if (ImGui.IsItemHovered())
                        {
                            using var tip = ImRaii.Tooltip();
                            if (tip.Alive) ImGui.TextUnformatted($"{item.Metadata.Name}\n{item.Container.DisplayName} · {item.Result.RecommendedAction}");
                        }
                    }
                }
            }
        }
        finally
        {
            ImGui.EndPopup();
            ImGui.PopID();
        }
    }

    private sealed class CategoryMatch
    {
        public List<MatchingItem> Items { get; } = [];
        public int Quantity { get; set; }
    }

    private sealed record MatchingItem(ContainerSnapshot Container, ItemStack Stack, RetainerMaid.Core.Metadata.ItemMetadata Metadata, AssignmentResult Result);

    private sealed record ReceiverView(string Key, string DisplayName, ContainerSnapshot? Snapshot);
}
