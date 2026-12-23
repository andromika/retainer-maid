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
/// Redesigned three-zone Assignments workspace:
/// Inventory navigation -> Assignment editor -> Live planning summary,
/// backed by local draft editing and a persistent sticky save bar.
/// </summary>
public sealed class AssignmentsWindow
{
    private enum AssignmentViewMode
    {
        StorageGroups = 0,
        LuminaCategories = 1,
        HeuristicRules = 2,
    }

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadata;
    private readonly OrganizerState _organizer;
    private readonly InventoryHeuristicEngine _heuristics;
    private readonly PlanningSettings _planningSettings;
    private readonly Action _onPersistSettings;
    private readonly Action _onSaveRetainerRoles;
    private readonly Action<RetainerTemplatePreset> _onApplyPreset;
    private readonly AssignmentsDraftState _draft = new();

    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private OwnershipAnalysisResult? _ownership;

    private string _selectedReceiverKey = "player-inventory";
    private string _inventorySearch = string.Empty;
    private string _categorySearch = string.Empty;
    private string _statusMessage = string.Empty;
    private AssignmentViewMode _viewMode = AssignmentViewMode.StorageGroups;
    private bool _showCompartmentSettings;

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
        var hasState = state is not null && state.CharacterContentId != 0;

        _draft.EnsureSynced(_planningSettings);

        var receivers = BuildReceivers(state);
        var categories = _heuristics.GetRefinedCategories();
        var selected = receivers.FirstOrDefault(r => string.Equals(r.Key, _selectedReceiverKey, StringComparison.Ordinal))
            ?? receivers[0];
        _selectedReceiverKey = selected.Key;

        var draftRole = selected.Snapshot is { } snap ? _draft.GetOrCreateDraftRole(snap) : null;
        var draftHeuristic = _draft.GetOrCreateDraftHeuristic(selected);
        var categoryMatches = GetHeuristicCategoryMatches(state, receivers);
        var liveSummary = _draft.BuildLiveSummary(
            selected,
            draftRole,
            draftHeuristic,
            state,
            _organizer.Plan,
            _metadata,
            _planningSettings);

        // 1. Top Header Bar (Stats, Quick Role Templates, Auto-fill toggle)
        DrawAssignmentsHeader(state, hasState, categories.Count, theme);
        ImGui.Spacing();

        // 2. Three-Zone Workspace (InventorySidebar | AssignmentEditor | PlanSummary)
        var footerHeight = 42f * s.Scale;
        var avail = ImGui.GetContentRegionAvail();
        var workspaceHeight = MathF.Max(180f * s.Scale, avail.Y - footerHeight - s.ItemSpacing.Y);
        var panelGap = 10f * s.Scale;
        var usableWidth = MathF.Max(300f * s.Scale, avail.X - (panelGap * 2f));

        var sidebarWidth = Math.Clamp(usableWidth * 0.19f, 150f * s.Scale, 210f * s.Scale);
        var summaryWidth = Math.Clamp(usableWidth * 0.25f, 195f * s.Scale, 275f * s.Scale);
        var editorWidth = MathF.Max(180f * s.Scale, usableWidth - sidebarWidth - summaryWidth);
        if (sidebarWidth + editorWidth + summaryWidth > usableWidth)
        {
            var scaleDown = usableWidth / (sidebarWidth + editorWidth + summaryWidth);
            sidebarWidth *= scaleDown;
            summaryWidth *= scaleDown;
            editorWidth = MathF.Max(100f, usableWidth - sidebarWidth - summaryWidth);
        }

        DrawInventorySidebar(receivers, sidebarWidth, workspaceHeight, theme);
        ImGui.SameLine(0f, panelGap);
        DrawAssignmentEditor(selected, draftRole, draftHeuristic, categories, categoryMatches, editorWidth, workspaceHeight, theme);
        ImGui.SameLine(0f, panelGap);
        DrawPlanSummary(selected, liveSummary, summaryWidth, workspaceHeight, theme);

        // Matching items popup (for Heuristic Rules)
        if (_openCategoryPopupPending && _activeCategoryRuleId is not null)
        {
            _openCategoryPopupPending = false;
            ImGui.PushID(_activeCategoryRuleId);
            ImGui.OpenPopup("##matchingHeuristicItems");
            ImGui.PopID();
        }
        DrawCategoryPopup(categoryMatches, theme);

        // 3. Persistent Sticky Save Bar
        DrawStickySaveBar(receivers, selected, hasState, footerHeight, theme);
    }

    private void DrawAssignmentsHeader(
        CharacterInventoryState? state,
        bool hasState,
        int engineCategoryCount,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var panel = MaidPanel.BeginSubtlePanel("##AssignmentsHeader", theme, border: true);
        if (!ImGui.BeginTable("##AssignmentsHeaderLayout", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoPadOuterX))
        {
            return;
        }

        ImGui.TableSetupColumn("Title", ImGuiTableColumnFlags.WidthStretch, 0.27f);
        ImGui.TableSetupColumn("Templates", ImGuiTableColumnFlags.WidthStretch, 0.55f);
        ImGui.TableSetupColumn("AutoFill", ImGuiTableColumnFlags.WidthStretch, 0.18f);
        ImGui.TableNextRow();

        // Left: Title & inventory stats
        ImGui.TableNextColumn();
        ImGui.TextColored(p.TextPrimary, "ASSIGNMENTS");
        if (hasState && state is not null)
        {
            var stackCount = state.Containers.Sum(c => c.Snapshot.Items.Count);
            ImGui.TextColored(p.TextMuted, $"{engineCategoryCount} engine categories · {stackCount:N0} stacks");
        }
        else
        {
            ImGui.TextColored(p.TextMuted, $"{engineCategoryCount} engine categories · Scan to load stacks");
        }

        // Center: Quick Role Templates
        ImGui.TableNextColumn();
        ImGui.TextColored(p.TextMuted, "Quick role templates");
        using (ImRaii.Disabled(!hasState))
        {
            var presets = Enum.GetValues<RetainerTemplatePreset>();
            for (var i = 0; i < presets.Length; i++)
            {
                var preset = presets[i];
                if (i > 0)
                {
                    ImGui.SameLine(0f, 6f * s.Scale);
                }

                if (MaidButton.Small($"{preset}##preset_{preset}", theme))
                {
                    var before = _draft.CaptureRoleSnapshot(_planningSettings);
                    _onApplyPreset(preset);
                    _draft.SyncFromSettings(_planningSettings);
                    _statusMessage = _draft.SummarizeTemplateDiff(preset.ToString(), before, _planningSettings);
                }

                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    using var tip = ImRaii.Tooltip();
                    if (tip.Alive)
                    {
                        ImGui.TextUnformatted(hasState
                            ? $"Apply the '{preset}' compartment template across scanned inventories and recalculate."
                            : "Scan containers first to apply Quick Role Templates.");
                    }
                }
            }
        }

        // Right: Auto-fill toggle button
        ImGui.TableNextColumn();
        var managed = _planningSettings.OrganizationMode == OrganizationMode.MaidManaged;
        var autoFillLabel = managed ? "Auto-fill: On" : "Auto-fill: Off";
        var buttonWidth = MathF.Min(ImGui.GetContentRegionAvail().X, 130f * s.Scale);
        var cursorOffset = MathF.Max(0f, ImGui.GetContentRegionAvail().X - buttonWidth);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 4f * s.Scale);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + cursorOffset);

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(10f * s.Scale, 6f * s.Scale)))
        using (ImRaii.PushColor(ImGuiCol.Button, managed ? MaidColors.WithAlpha(p.AccentPrimary, 0.28f) : p.ButtonBg))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, managed ? MaidColors.WithAlpha(p.AccentPrimary, 0.42f) : p.ButtonHovered))
        using (ImRaii.PushColor(ImGuiCol.Border, managed ? p.AccentPrimary : p.Border))
        {
            if (ImGui.Button($"{autoFillLabel}##autoFillToggle", new Vector2(buttonWidth, 28f * s.Scale)))
            {
                managed = !managed;
                _planningSettings.OrganizationMode = managed ? OrganizationMode.MaidManaged : OrganizationMode.UserDefined;
                _onPersistSettings();
                _statusMessage = managed
                    ? "Auto-fill enabled — the Maid will fill empty retainer roles automatically."
                    : "Auto-fill disabled — using your custom category assignments only.";
            }
        }

        if (ImGui.IsItemHovered())
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted("Let the Maid manage retainer categories automatically (only fills empty roles).");
            }
        }

        ImGui.EndTable();
    }

    private void DrawInventorySidebar(
        IReadOnlyList<ReceiverView> receivers,
        float width,
        float height,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, p.PanelBg);
        using var border = ImRaii.PushColor(ImGuiCol.Border, p.Border);
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * s.Scale, 10f * s.Scale));
        using var child = ImRaii.Child("##InventorySidebar", new Vector2(width, height), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!child)
        {
            return;
        }

        ImGui.TextColored(p.AccentPrimary, "INVENTORIES");
        ImGui.Spacing();

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##inventorySearch", "Search...", ref _inventorySearch, 64);
        ImGui.Spacing();

        var filter = _inventorySearch.Trim();
        using var list = ImRaii.Child("##InventorySidebarList", new Vector2(0f, 0f), false);
        if (!list)
        {
            return;
        }

        var itemHeight = (s.Density == MaidUiDensity.Compact ? 28f : 32f) * s.Scale;
        var matchedAny = false;

        foreach (var receiver in receivers)
        {
            var role = receiver.Snapshot is { } snap ? _draft.GetOrCreateDraftRole(snap) : null;
            var displayName = receiver.Snapshot is not null && !string.IsNullOrWhiteSpace(receiver.Snapshot.DisplayName)
                ? receiver.Snapshot.DisplayName
                : receiver.DisplayName;

            if (!string.IsNullOrEmpty(filter)
                && !displayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !(role?.RoleName.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            matchedAny = true;
            var isSelected = string.Equals(receiver.Key, _selectedReceiverKey, StringComparison.Ordinal);
            var isModified = _draft.IsReceiverModified(receiver, _planningSettings);
            var isExcluded = role?.ExcludedFromPlanning == true;

            var rowWidth = MathF.Max(24f, ImGui.GetContentRegionAvail().X);
            var pos = ImGui.GetCursorScreenPos();
            var clicked = ImGui.InvisibleButton($"##inv_{receiver.Key}", new Vector2(rowWidth, itemHeight));
            var hovered = ImGui.IsItemHovered();
            var drawList = ImGui.GetWindowDrawList();
            var max = new Vector2(pos.X + rowWidth, pos.Y + itemHeight);

            if (isSelected)
            {
                drawList.AddRectFilled(pos, max, MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.22f)), s.FrameRounding);
                drawList.AddRect(pos, max, MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.78f)), s.FrameRounding);
            }
            else if (hovered)
            {
                drawList.AddRectFilled(pos, max, MaidColors.ToU32(p.ButtonHovered), s.FrameRounding);
            }

            // Right-side compact status tag (occupancy % or Off) + dirty dot
            var rightEdge = max.X - (8f * s.Scale);
            var textY = pos.Y + ((itemHeight - ImGui.GetFontSize()) * 0.5f);

            if (isModified)
            {
                var dotRadius = 3.2f * s.Scale;
                drawList.AddCircleFilled(
                    new Vector2(rightEdge - dotRadius, pos.Y + (itemHeight * 0.5f)),
                    dotRadius,
                    MaidColors.ToU32(p.AccentPrimary));
                rightEdge -= (dotRadius * 2f) + (6f * s.Scale);
            }

            string? rightTag = null;
            var rightTagColor = p.TextMuted;
            if (isExcluded)
            {
                rightTag = "Off";
                rightTagColor = MaidColors.StatusStale;
            }
            else if (receiver.Snapshot is { Capacity: > 0 } snapMeta)
            {
                var pct = (int)Math.Round(100.0 * snapMeta.Items.Count / snapMeta.Capacity);
                rightTag = $"{pct}%";
                rightTagColor = pct >= 90 ? MaidColors.StatusStale : p.TextMuted;
            }

            if (!string.IsNullOrEmpty(rightTag))
            {
                var tagWidth = ImGui.CalcTextSize(rightTag).X;
                rightEdge -= tagWidth;
                drawList.AddText(new Vector2(rightEdge, textY), MaidColors.ToU32(rightTagColor), rightTag);
                rightEdge -= 6f * s.Scale;
            }

            var labelX = pos.X + (10f * s.Scale);
            var textColor = isSelected
                ? p.TextPrimary
                : isExcluded
                    ? p.TextMuted
                    : p.TextSecondary;

            var maxLabelWidth = MathF.Max(20f, rightEdge - labelX);
            var clippedLabel = TruncateText(displayName, maxLabelWidth);
            drawList.AddText(new Vector2(labelX, textY), MaidColors.ToU32(textColor), clippedLabel);

            if (clicked)
            {
                _selectedReceiverKey = receiver.Key;
            }

            if (hovered)
            {
                using var tip = ImRaii.Tooltip();
                if (tip.Alive)
                {
                    ImGui.TextColored(p.TextPrimary, displayName);
                    if (role is not null && !string.IsNullOrWhiteSpace(role.RoleName)
                        && !string.Equals(role.RoleName, displayName, StringComparison.Ordinal))
                    {
                        ImGui.TextColored(p.AccentSecondary, $"Role label: {role.RoleName}");
                    }

                    if (receiver.Snapshot is { } sSnap)
                    {
                        var free = Math.Max(0, sSnap.Capacity - sSnap.Items.Count);
                        ImGui.TextColored(p.TextSecondary, $"{sSnap.Items.Count} / {sSnap.Capacity} slots · {free} free · {sSnap.Access}");
                    }
                    else
                    {
                        ImGui.TextColored(p.TextMuted, "Template receiver (not scanned yet)");
                    }

                    if (isExcluded)
                    {
                        ImGui.TextColored(MaidColors.StatusStale, "Excluded from planning");
                    }

                    if (isModified)
                    {
                        ImGui.TextColored(p.AccentPrimary, "Has unsaved changes");
                    }
                }
            }
        }

        if (!matchedAny)
        {
            ImGui.TextColored(p.TextMuted, "No inventories match.");
        }
    }

    private void DrawAssignmentEditor(
        ReceiverView selected,
        RetainerRoleConfig? draftRole,
        HeuristicCategoryPriorities draftHeuristic,
        IReadOnlyList<RefinedHeuristicCategory> heuristicCategories,
        Dictionary<string, CategoryMatch> categoryMatches,
        float width,
        float height,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, p.PanelBg);
        using var border = ImRaii.PushColor(ImGuiCol.Border, p.Border);
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * s.Scale, 10f * s.Scale));
        using var child = ImRaii.Child("##AssignmentEditor", new Vector2(width, height), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!child)
        {
            return;
        }

        var canCustomizeRole = selected.Snapshot is { Type: ContainerType.Retainer or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag }
            && draftRole is not null;

        // Editor Header Row
        var displayNameUpper = selected.DisplayName.ToUpperInvariant();
        ImGui.TextColored(p.TextPrimary, displayNameUpper);
        ImGui.SameLine(0f, 6f * s.Scale);
        ImGui.TextColored(p.TextMuted, "/");
        ImGui.SameLine(0f, 6f * s.Scale);
        ImGui.TextColored(p.TextSecondary, "ASSIGNMENT EDITOR");

        if (canCustomizeRole)
        {
            var settingsLabel = _showCompartmentSettings ? "Hide Settings" : "Settings";
            var btnWidth = ImGui.CalcTextSize(settingsLabel).X + (36f * s.Scale);
            var excludedWidth = draftRole!.ExcludedFromPlanning ? (74f * s.Scale) : 0f;
            var rightEdge = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
            ImGui.SameLine(0f, 8f * s.Scale);
            var rightX = rightEdge - btnWidth - excludedWidth;
            if (rightX > ImGui.GetCursorPosX())
            {
                ImGui.SetCursorPosX(rightX);
            }

            if (draftRole.ExcludedFromPlanning)
            {
                MaidBadge.Draw("Excluded", MaidColors.StatusStale, theme, "This inventory is excluded from automatic planning.");
                ImGui.SameLine(0f, 6f * s.Scale);
            }

            if (MaidButton.Small(FontAwesomeIcon.SlidersH, settingsLabel, theme, active: _showCompartmentSettings, id: "toggleRoleSettings"))
            {
                _showCompartmentSettings = !_showCompartmentSettings;
            }
        }

        // Subtitle: Capacity & customized role metadata
        if (selected.Snapshot is { } snap)
        {
            var free = Math.Max(0, snap.Capacity - snap.Items.Count);
            var subtitle = $"{snap.Items.Count} / {snap.Capacity} slots occupied · {free} free";
            if (canCustomizeRole && draftRole is not null)
            {
                if (!string.IsNullOrWhiteSpace(draftRole.RoleName)
                    && !string.Equals(draftRole.RoleName, selected.DisplayName, StringComparison.Ordinal))
                {
                    subtitle += $" · Role: {draftRole.RoleName}";
                }

                if (Math.Abs(draftRole.MaxCategoryShare - 0.60) >= 0.005)
                {
                    subtitle += $" · Max share {draftRole.MaxCategoryShare:P0}";
                }
            }

            ImGui.TextColored(p.TextMuted, subtitle);
        }
        else
        {
            ImGui.TextColored(p.TextMuted, "Template receiver · Scan containers to load live slot capacity");
        }

        // Contextual Compartment Settings Panel (only shown on demand)
        if (_showCompartmentSettings && canCustomizeRole && draftRole is not null)
        {
            ImGui.Spacing();
            DrawContextualRoleSettings(draftRole, theme);
        }

        ImGui.Spacing();

        // Assignment Toolbar: View Mode Switcher + Category Filter
        DrawAssignmentToolbar(draftRole, draftHeuristic, theme);
        ImGui.Spacing();

        // Main Category Table (fills remaining height of the AssignmentEditor panel)
        switch (_viewMode)
        {
            case AssignmentViewMode.StorageGroups:
                DrawStorageGroupsTable(selected, draftRole, theme);
                break;
            case AssignmentViewMode.LuminaCategories:
                DrawLuminaCategoriesTable(selected, draftRole, theme);
                break;
            case AssignmentViewMode.HeuristicRules:
                DrawHeuristicRulesTable(selected, draftHeuristic, heuristicCategories, categoryMatches, theme);
                break;
        }
    }

    private void DrawContextualRoleSettings(RetainerRoleConfig draftRole, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var card = MaidPanel.BeginCard("##ContextualRoleSettings", theme, border: true);
        ImGui.TextColored(p.AccentSecondary, "Compartment Settings");
        ImGui.Spacing();

        var roleName = draftRole.RoleName;
        ImGui.SetNextItemWidth(190f * s.Scale);
        if (ImGui.InputText("Role Label##roleLabel", ref roleName, 64))
        {
            draftRole.RoleName = roleName;
        }

        ImGui.SameLine(0f, 14f * s.Scale);
        var maxCat = (float)draftRole.MaxCategoryShare;
        ImGui.SetNextItemWidth(130f * s.Scale);
        if (ImGui.SliderFloat("Max Share##maxCatShare", ref maxCat, 0.10f, 1.00f, "%.0f%%"))
        {
            draftRole.MaxCategoryShare = Math.Clamp(maxCat, 0.10, 1.0);
        }

        if (ImGui.IsItemHovered())
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted("Maximum share of this container that a single category may occupy.");
            }
        }

        ImGui.SameLine(0f, 14f * s.Scale);
        var excluded = draftRole.ExcludedFromPlanning;
        if (ImGui.Checkbox("Exclude from Planning##excludeContainer", ref excluded))
        {
            draftRole.ExcludedFromPlanning = excluded;
        }
    }

    private void DrawAssignmentToolbar(
        RetainerRoleConfig? draftRole,
        HeuristicCategoryPriorities draftHeuristic,
        MaidTheme theme)
    {
        var s = theme.Style;

        var sgCount = (draftRole?.PreferredStorageGroups.Count ?? 0) + (draftRole?.SecondaryStorageGroups.Count ?? 0);
        var luminaCount = (draftRole?.PreferredUiCategories.Count ?? 0) + (draftRole?.SecondaryCategories.Count ?? 0);
        var heurCount = draftHeuristic.PreferredRuleIds.Count + draftHeuristic.SecondaryRuleIds.Count;

        var sgLabel = sgCount > 0 ? $"Storage Groups ({sgCount})" : "Storage Groups";
        var luminaLabel = luminaCount > 0 ? $"Lumina ({luminaCount})" : "Lumina";
        var heurLabel = heurCount > 0 ? $"Heuristic ({heurCount})" : "Heuristic";

        if (MaidButton.Small($"{sgLabel}##mode_sg", theme, active: _viewMode == AssignmentViewMode.StorageGroups))
        {
            _viewMode = AssignmentViewMode.StorageGroups;
        }
        ImGui.SameLine(0f, 6f * s.Scale);
        if (MaidButton.Small($"{luminaLabel}##mode_lumina", theme, active: _viewMode == AssignmentViewMode.LuminaCategories))
        {
            _viewMode = AssignmentViewMode.LuminaCategories;
        }
        ImGui.SameLine(0f, 6f * s.Scale);
        if (MaidButton.Small($"{heurLabel}##mode_heur", theme, active: _viewMode == AssignmentViewMode.HeuristicRules))
        {
            _viewMode = AssignmentViewMode.HeuristicRules;
        }

        var remaining = ImGui.GetContentRegionAvail().X;
        var filterWidth = MathF.Min(195f * s.Scale, MathF.Max(110f * s.Scale, remaining - 10f * s.Scale));
        if (remaining >= 130f * s.Scale)
        {
            ImGui.SameLine(0f, MathF.Max(8f * s.Scale, remaining - filterWidth));
            ImGui.SetNextItemWidth(filterWidth);
            ImGui.InputTextWithHint("##categoryFilter", "Filter categories...", ref _categorySearch, 64);
        }
        else
        {
            ImGui.SetNextItemWidth(-1f);
            ImGui.InputTextWithHint("##categoryFilter", "Filter categories...", ref _categorySearch, 64);
        }
    }

    private void DrawStorageGroupsTable(ReceiverView selected, RetainerRoleConfig? role, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (selected.Snapshot is null || role is null)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextMuted, "Scan containers first to assign Storage Groups for this inventory, or switch to the Heuristic tab to configure pre-scan rules.");
            return;
        }

        var filter = _categorySearch.Trim();
        var tableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX;

        using var cellPad = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * s.Scale, 6f * s.Scale));
        if (!ImGui.BeginTable("##StorageGroupsTable", 4, tableFlags))
        {
            return;
        }

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthStretch, 0.52f);
        ImGui.TableSetupColumn("Main", ImGuiTableColumnFlags.WidthFixed, 86f * s.Scale);
        ImGui.TableSetupColumn("Secondary", ImGuiTableColumnFlags.WidthFixed, 92f * s.Scale);
        ImGui.TableSetupColumn("Stacks", ImGuiTableColumnFlags.WidthStretch, 0.22f);
        ImGui.TableHeadersRow();

        foreach (var group in Enum.GetValues<StorageGroup>())
        {
            if (group == StorageGroup.Miscellaneous)
            {
                continue;
            }

            var name = StorageGroupResolver.DisplayName(group);
            if (!string.IsNullOrEmpty(filter) && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            AlignTextInRow(s.Scale);
            ImGui.TextColored(p.TextPrimary, name);

            ImGui.TableNextColumn();
            var isMain = role.PreferredStorageGroups.Contains(group);
            if (DrawTogglePill($"sg_main_{group}", isMain, p.AccentPrimary, theme, "Set as Main (preferred) category"))
            {
                if (!isMain)
                {
                    role.PreferredStorageGroups.Add(group);
                    role.SecondaryStorageGroups.Remove(group);
                }
                else
                {
                    role.PreferredStorageGroups.Remove(group);
                }
            }

            ImGui.TableNextColumn();
            var isSecondary = role.SecondaryStorageGroups.Contains(group);
            if (DrawTogglePill($"sg_sec_{group}", isSecondary, p.AccentSecondary, theme, "Set as Secondary (overflow) category"))
            {
                if (!isSecondary)
                {
                    role.SecondaryStorageGroups.Add(group);
                    role.PreferredStorageGroups.Remove(group);
                }
                else
                {
                    role.SecondaryStorageGroups.Remove(group);
                }
            }

            ImGui.TableNextColumn();
            AlignTextInRow(s.Scale);
            var stackCount = _draft.GetTotalStacksForStorageGroup(group);
            if (stackCount > 0)
            {
                ImGui.TextColored(p.TextSecondary, $"{stackCount:N0}");
            }
            else
            {
                ImGui.TextColored(p.TextMuted, "—");
            }
        }

        ImGui.EndTable();
    }

    private void DrawLuminaCategoriesTable(ReceiverView selected, RetainerRoleConfig? role, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (selected.Snapshot is null || role is null)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextMuted, "Scan containers first to assign Lumina UI categories for this inventory.");
            return;
        }

        var filter = _categorySearch.Trim();
        var tableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX;

        using var cellPad = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * s.Scale, 5f * s.Scale));
        if (!ImGui.BeginTable("##LuminaCategoriesTable", 4, tableFlags))
        {
            return;
        }

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Lumina Category", ImGuiTableColumnFlags.WidthStretch, 0.52f);
        ImGui.TableSetupColumn("Main", ImGuiTableColumnFlags.WidthFixed, 86f * s.Scale);
        ImGui.TableSetupColumn("Secondary", ImGuiTableColumnFlags.WidthFixed, 92f * s.Scale);
        ImGui.TableSetupColumn("Stacks", ImGuiTableColumnFlags.WidthStretch, 0.22f);
        ImGui.TableHeadersRow();

        foreach (var cat in _metadata.GetAllUiCategoryNames())
        {
            if (!string.IsNullOrEmpty(filter) && !cat.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            AlignTextInRow(s.Scale);
            ImGui.TextColored(p.TextPrimary, cat);

            ImGui.TableNextColumn();
            var isMain = role.PreferredUiCategories.Contains(cat);
            if (DrawTogglePill($"lum_main_{cat}", isMain, p.AccentPrimary, theme, "Set as Main Lumina category"))
            {
                if (!isMain)
                {
                    role.PreferredUiCategories.Add(cat);
                    role.SecondaryCategories.Remove(cat);
                }
                else
                {
                    role.PreferredUiCategories.Remove(cat);
                }
            }

            ImGui.TableNextColumn();
            var isSecondary = role.SecondaryCategories.Contains(cat);
            if (DrawTogglePill($"lum_sec_{cat}", isSecondary, p.AccentSecondary, theme, "Set as Secondary Lumina category"))
            {
                if (!isSecondary)
                {
                    role.SecondaryCategories.Add(cat);
                    role.PreferredUiCategories.Remove(cat);
                }
                else
                {
                    role.SecondaryCategories.Remove(cat);
                }
            }

            ImGui.TableNextColumn();
            AlignTextInRow(s.Scale);
            var stackCount = _draft.GetTotalStacksForUiCategory(cat);
            if (stackCount > 0)
            {
                ImGui.TextColored(p.TextSecondary, $"{stackCount:N0}");
            }
            else
            {
                ImGui.TextColored(p.TextMuted, "—");
            }
        }

        ImGui.EndTable();
    }

    private void DrawHeuristicRulesTable(
        ReceiverView selected,
        HeuristicCategoryPriorities assignment,
        IReadOnlyList<RefinedHeuristicCategory> categories,
        Dictionary<string, CategoryMatch> categoryMatches,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var filter = _categorySearch.Trim();
        var tableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX;

        using var cellPad = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f * s.Scale, 6f * s.Scale));
        if (!ImGui.BeginTable("##HeuristicCategoriesTable", 4, tableFlags))
        {
            return;
        }

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Heuristic Rule", ImGuiTableColumnFlags.WidthStretch, 0.44f);
        ImGui.TableSetupColumn("Main", ImGuiTableColumnFlags.WidthFixed, 82f * s.Scale);
        ImGui.TableSetupColumn("Secondary", ImGuiTableColumnFlags.WidthFixed, 88f * s.Scale);
        ImGui.TableSetupColumn("Matched / Target", ImGuiTableColumnFlags.WidthStretch, 0.34f);
        ImGui.TableHeadersRow();

        foreach (var category in categories)
        {
            if (!string.IsNullOrEmpty(filter)
                && !category.SubCategory.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !category.MacroCategory.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextPrimary, category.SubCategory);
            ImGui.TextColored(p.TextMuted, category.MacroCategory);

            ImGui.TableNextColumn();
            var isMain = assignment.PreferredRuleIds.Contains(category.RuleId);
            if (DrawTogglePill($"heur_main_{category.RuleId}", isMain, p.AccentPrimary, theme, "Set as Main heuristic rule"))
            {
                if (!isMain)
                {
                    assignment.PreferredRuleIds.Add(category.RuleId);
                    assignment.SecondaryRuleIds.Remove(category.RuleId);
                }
                else
                {
                    assignment.PreferredRuleIds.Remove(category.RuleId);
                }
                _draft.SyncHeuristicToRole(selected, assignment);
            }

            ImGui.TableNextColumn();
            var isSecondary = assignment.SecondaryRuleIds.Contains(category.RuleId);
            if (DrawTogglePill($"heur_sec_{category.RuleId}", isSecondary, p.AccentSecondary, theme, "Set as Secondary heuristic rule"))
            {
                if (!isSecondary)
                {
                    assignment.SecondaryRuleIds.Add(category.RuleId);
                    assignment.PreferredRuleIds.Remove(category.RuleId);
                }
                else
                {
                    assignment.SecondaryRuleIds.Remove(category.RuleId);
                }
                _draft.SyncHeuristicToRole(selected, assignment);
            }

            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextSecondary, $"{category.TargetStorage} · {category.DefaultAction}");
            if (category.HardLocked)
            {
                ImGui.SameLine(0f, 6f * s.Scale);
                ImGui.TextColored(p.AccentGold, "Hard lock");
            }

            if (categoryMatches.TryGetValue(category.RuleId, out var match))
            {
                ImGui.TextColored(p.AccentSecondary, $"{match.Items.Count} stack(s) · {match.Quantity:N0} items");
                ImGui.SameLine(0f, 6f * s.Scale);
                ImGui.PushID(category.RuleId);
                if (MaidButton.Icon(FontAwesomeIcon.ThLarge, theme, "showMatchingItems", "Show items matched by this rule"))
                {
                    _activeCategoryRuleId = category.RuleId;
                    _openCategoryPopupPending = true;
                }
                ImGui.PopID();
            }
            else
            {
                ImGui.TextColored(p.TextMuted, "0 matching stacks");
            }
        }

        ImGui.EndTable();
    }

    private void DrawPlanSummary(
        ReceiverView selected,
        LivePlanSummary summary,
        float width,
        float height,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, p.PanelBg);
        using var border = ImRaii.PushColor(ImGuiCol.Border, p.Border);
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * s.Scale, 10f * s.Scale));
        using var child = ImRaii.Child("##PlanSummary", new Vector2(width, height), true);
        if (!child)
        {
            return;
        }

        ImGui.TextColored(p.AccentPrimary, "PLAN SUMMARY");
        ImGui.Spacing();

        // 1. Capacity Indicator (Planned + Current)
        if (summary.HasSnapshot)
        {
            if (summary.HasPlan)
            {
                ImGui.TextColored(p.TextSecondary, "Planned");
                ImGui.SetWindowFontScale(1.22f);
                ImGui.TextColored(p.TextPrimary, $"{summary.PlannedOccupiedSlots} / {summary.EffectiveCapacity} slots");
                ImGui.SetWindowFontScale(1.0f);

                MaidProgressBar.DrawCapacityBar(
                    summary.PlannedOccupiedSlots,
                    summary.EffectiveCapacity,
                    theme,
                    customOverlay: " ");

                var plannedPct = (int)Math.Round(summary.PlannedOccupancyFraction * 100f);
                var deltaText = summary.PlannedDelta == 0
                    ? "no change"
                    : summary.PlannedDelta > 0
                        ? $"+{summary.PlannedDelta} net"
                        : $"{summary.PlannedDelta} net";
                ImGui.TextColored(p.TextMuted, $"{plannedPct}% occupied · {summary.PlannedFreeSlots} free ({deltaText})");

                if (summary.IncomingCount > 0 || summary.OutgoingCount > 0)
                {
                    ImGui.TextColored(p.AccentSecondary, $"+{summary.IncomingCount} incoming · -{summary.OutgoingCount} outgoing");
                }

                ImGui.Spacing();
                ImGui.TextColored(p.TextSecondary, "Current");
                ImGui.TextColored(p.TextPrimary, $"{summary.CurrentOccupiedSlots} / {summary.CurrentCapacity} slots");
                MaidProgressBar.DrawCapacityBar(
                    summary.CurrentOccupiedSlots,
                    summary.CurrentCapacity,
                    theme,
                    customOverlay: " ");
                var currentPct = (int)Math.Round(summary.CurrentOccupancyFraction * 100f);
                ImGui.TextColored(p.TextMuted, $"{currentPct}% occupied · {summary.CurrentFreeSlots} free");
            }
            else
            {
                ImGui.TextColored(p.TextSecondary, "Current");
                ImGui.SetWindowFontScale(1.22f);
                ImGui.TextColored(p.TextPrimary, $"{summary.CurrentOccupiedSlots} / {summary.CurrentCapacity} slots");
                ImGui.SetWindowFontScale(1.0f);

                MaidProgressBar.DrawCapacityBar(
                    summary.CurrentOccupiedSlots,
                    summary.CurrentCapacity,
                    theme,
                    customOverlay: " ");

                var currentPct = (int)Math.Round(summary.CurrentOccupancyFraction * 100f);
                ImGui.TextColored(p.TextMuted, $"{currentPct}% occupied · {summary.CurrentFreeSlots} free");

                ImGui.Spacing();
                ImGui.TextColored(p.TextMuted, "Planned: not calculated yet");
            }
        }
        else
        {
            ImGui.TextColored(p.TextSecondary, "Capacity");
            ImGui.TextColored(p.TextMuted, "Not scanned yet");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // 2. Live Assignment Impact (updates immediately on every toggle)
        ImGui.TextColored(p.TextSecondary, "Active rules (live)");
        var mainTotal = summary.MainStorageGroupCount + summary.MainUiCategoryCount + summary.MainHeuristicCount;
        var secTotal = summary.SecondaryStorageGroupCount + summary.SecondaryUiCategoryCount + summary.SecondaryHeuristicCount;

        DrawKeyValueRow("Main categories", mainTotal.ToString(), mainTotal > 0 ? p.AccentPrimary : p.TextMuted);
        DrawKeyValueRow("Secondary categories", secTotal.ToString(), secTotal > 0 ? p.AccentSecondary : p.TextMuted);

        if (summary.HasSnapshot && (summary.EstimatedMainMatchingStacks > 0 || summary.EstimatedSecondaryMatchingStacks > 0))
        {
            DrawKeyValueRow("Est. main stacks", summary.EstimatedMainMatchingStacks.ToString("N0"), p.TextSecondary);
            if (summary.EstimatedSecondaryMatchingStacks > 0)
            {
                DrawKeyValueRow("Est. secondary stacks", summary.EstimatedSecondaryMatchingStacks.ToString("N0"), p.TextMuted);
            }
        }

        // 3. Validation Warnings
        if (summary.Warnings.Count > 0)
        {
            ImGui.Spacing();
            foreach (var warning in summary.Warnings)
            {
                var iconColor = warning.IsCaution ? MaidColors.StatusStale : p.AccentSecondary;
                var icon = warning.IsCaution ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.InfoCircle;
                MaidIcon.Draw(icon, iconColor);
                ImGui.SameLine(0f, 6f * s.Scale);
                ImGui.PushTextWrapPos(0f);
                ImGui.TextColored(warning.IsCaution ? MaidColors.StatusStale : p.TextMuted, warning.Message);
                ImGui.PopTextWrapPos();
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // 4. Category Distribution (Current vs Planned)
        ImGui.TextColored(p.TextSecondary, summary.HasPlan ? "Top categories" : "Top categories (current)");
        ImGui.Spacing();

        if (summary.TopCategories.Count == 0)
        {
            ImGui.TextColored(p.TextMuted, summary.HasSnapshot
                ? $"No items in {selected.DisplayName}."
                : "Scan containers to see category distribution.");
        }
        else if (summary.HasPlan)
        {
            if (ImGui.BeginTable("##PlanSummaryCategories", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoPadOuterX))
            {
                ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthStretch, 0.58f);
                ImGui.TableSetupColumn("Cur", ImGuiTableColumnFlags.WidthFixed, 34f * s.Scale);
                ImGui.TableSetupColumn("Plan", ImGuiTableColumnFlags.WidthFixed, 38f * s.Scale);
                ImGui.TableHeadersRow();

                foreach (var entry in summary.TopCategories)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    var colW = MathF.Max(24f, ImGui.GetContentRegionAvail().X);
                    ImGui.TextColored(p.TextPrimary, TruncateText(entry.Name, colW));

                    ImGui.TableNextColumn();
                    DrawRightAlignedText(entry.CurrentCount.ToString(), p.TextMuted);

                    ImGui.TableNextColumn();
                    var planColor = entry.PlannedCount > entry.CurrentCount
                        ? p.AccentPrimary
                        : entry.PlannedCount < entry.CurrentCount
                            ? MaidColors.StatusFresh
                            : p.TextSecondary;
                    DrawRightAlignedText(entry.PlannedCount.ToString(), planColor);
                }

                ImGui.EndTable();
            }
        }
        else
        {
            foreach (var entry in summary.TopCategories)
            {
                DrawKeyValueRow(entry.Name, entry.CurrentCount.ToString(), p.TextSecondary);
            }
        }
    }

    private void DrawStickySaveBar(
        IReadOnlyList<ReceiverView> receivers,
        ReceiverView selected,
        bool hasState,
        float height,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var modifiedCount = _draft.CountModifiedAssignments(_planningSettings);
        var isDirty = modifiedCount > 0;

        var barBg = isDirty ? MaidColors.WithAlpha(p.AccentPrimary, 0.14f) : p.PanelBg;
        var barBorder = isDirty ? MaidColors.WithAlpha(p.AccentPrimary, 0.72f) : p.Border;

        using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, barBg);
        using var border = ImRaii.PushColor(ImGuiCol.Border, barBorder);
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12f * s.Scale, 7f * s.Scale));
        using var bar = ImRaii.Child("##StickySaveBar", new Vector2(0f, height), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!bar)
        {
            return;
        }

        var startX = ImGui.GetCursorPosX();
        var availWidth = ImGui.GetContentRegionAvail().X;
        var textOffsetY = MathF.Max(0f, ((height - (14f * s.Scale)) - ImGui.GetFontSize()) * 0.5f);

        // Left status text
        var cursorY = ImGui.GetCursorPosY();
        ImGui.SetCursorPosY(cursorY + textOffsetY);
        if (isDirty)
        {
            var noun = modifiedCount == 1 ? "assignment" : "assignments";
            ImGui.TextColored(p.TextPrimary, $"Unsaved changes · {modifiedCount} {noun} modified");
        }
        else if (!string.IsNullOrWhiteSpace(_statusMessage))
        {
            ImGui.TextColored(MaidColors.StatusSuccess, _statusMessage);
        }
        else
        {
            ImGui.TextColored(p.TextMuted, "All assignments saved");
        }

        // Right action buttons
        var saveLabel = "Save & recalculate";
        var saveWidth = ImGui.CalcTextSize(saveLabel).X + (44f * s.Scale);
        var discardWidth = isDirty ? ImGui.CalcTextSize("Discard").X + (24f * s.Scale) : 0f;
        var totalButtonsWidth = saveWidth + (isDirty ? discardWidth + (8f * s.Scale) : 0f);

        ImGui.SameLine();
        ImGui.SetCursorPosY(cursorY);
        var buttonsX = MathF.Max(ImGui.GetCursorPosX() + (8f * s.Scale), startX + availWidth - totalButtonsWidth);
        ImGui.SetCursorPosX(buttonsX);

        if (isDirty)
        {
            if (MaidButton.Neutral("Discard##discardAssignmentChanges", theme, new Vector2(discardWidth, 26f * s.Scale)))
            {
                _draft.SyncFromSettings(_planningSettings);
                _statusMessage = "Discarded unsaved assignment changes.";
            }
            ImGui.SameLine(0f, 8f * s.Scale);
        }

        var saveClicked = isDirty
            ? MaidButton.Primary(FontAwesomeIcon.Save, saveLabel, theme, new Vector2(saveWidth, 26f * s.Scale), id: "saveHeuristicAssignments")
            : MaidButton.Secondary(FontAwesomeIcon.Save, saveLabel, theme, new Vector2(saveWidth, 26f * s.Scale), id: "saveHeuristicAssignments");

        if (saveClicked)
        {
            _draft.CommitToSettings(_planningSettings, receivers);
            _onPersistSettings();
            if (hasState)
            {
                _onSaveRetainerRoles();
            }
            _statusMessage = $"Saved assignments for {selected.DisplayName} and recalculated plan.";
        }
    }

    private static bool DrawTogglePill(string id, bool active, Vector4 accent, MaidTheme theme, string tooltip)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var pillWidth = 64f * s.Scale;
        var pillHeight = 24f * s.Scale;
        var colAvail = ImGui.GetContentRegionAvail().X;
        if (colAvail > pillWidth)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ((colAvail - pillWidth) * 0.5f));
        }

        var pos = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton($"##{id}", new Vector2(pillWidth, pillHeight));
        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        var max = new Vector2(pos.X + pillWidth, pos.Y + pillHeight);

        var fill = active
            ? MaidColors.WithAlpha(accent, hovered ? 0.38f : 0.26f)
            : hovered ? p.FrameBgHovered : p.FrameBg;
        var borderCol = active
            ? MaidColors.WithAlpha(accent, 0.80f)
            : p.BorderSubtle;

        drawList.AddRectFilled(pos, max, MaidColors.ToU32(fill), s.FrameRounding);
        drawList.AddRect(pos, max, MaidColors.ToU32(borderCol), s.FrameRounding);

        if (active)
        {
            var iconSize = MaidIcon.CalcSize(FontAwesomeIcon.Check);
            var iconPos = new Vector2(
                pos.X + ((pillWidth - iconSize.X) * 0.5f),
                pos.Y + ((pillHeight - iconSize.Y) * 0.5f));
            MaidIcon.DrawAt(drawList, iconPos, FontAwesomeIcon.Check, accent);
        }
        else
        {
            var dashHalf = 5f * s.Scale;
            var midX = pos.X + (pillWidth * 0.5f);
            var midY = pos.Y + (pillHeight * 0.5f);
            drawList.AddLine(
                new Vector2(midX - dashHalf, midY),
                new Vector2(midX + dashHalf, midY),
                MaidColors.ToU32(p.TextMuted),
                MathF.Max(1.2f, 1.5f * s.Scale));
        }

        if (hovered && !string.IsNullOrEmpty(tooltip))
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(tooltip);
            }
        }

        return clicked;
    }

    private static void AlignTextInRow(float scale)
    {
        var rowH = 24f * scale;
        var textH = ImGui.GetFontSize();
        var offset = MathF.Max(0f, (rowH - textH) * 0.5f);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + offset);
    }

    private static void DrawRightAlignedText(string text, Vector4 color)
    {
        var textWidth = ImGui.CalcTextSize(text).X;
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > textWidth)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (avail - textWidth));
        }
        ImGui.TextColored(color, text);
    }

    private static void DrawKeyValueRow(string label, string value, Vector4 valueColor)
    {
        var avail = ImGui.GetContentRegionAvail().X;
        var valueWidth = ImGui.CalcTextSize(value).X;
        var maxLabelWidth = MathF.Max(24f, avail - valueWidth - 10f);
        ImGui.TextUnformatted(TruncateText(label, maxLabelWidth));
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(4f, ImGui.GetContentRegionAvail().X - valueWidth));
        ImGui.TextColored(valueColor, value);
    }

    private static string TruncateText(string text, float maxWidth)
    {
        if (ImGui.CalcTextSize(text).X <= maxWidth || text.Length <= 3)
        {
            return text;
        }

        const string ellipsis = "…";
        var ellipsisWidth = ImGui.CalcTextSize(ellipsis).X;
        var lo = 1;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(text[..mid]).X + ellipsisWidth <= maxWidth)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return string.Concat(text.AsSpan(0, lo), ellipsis);
    }

    private IReadOnlyList<ReceiverView> BuildReceivers(CharacterInventoryState? state)
    {
        var receivers = new List<ReceiverView>();
        var snapshots = state?.Containers.Select(c => c.Snapshot).ToList() ?? [];
        AddSingleReceiver("player-inventory", "Player Inventory", ContainerType.PlayerInventory);
        AddSingleReceiver("saddlebag-free", "Chocobo Saddlebag", ContainerType.Saddlebag);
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

    private Dictionary<string, CategoryMatch> GetHeuristicCategoryMatches(
        CharacterInventoryState? state,
        IReadOnlyList<ReceiverView> receivers)
    {
        if (state is not null && ReferenceEquals(state, _cachedInventoryState) && _cachedCategoryMatches is not null)
        {
            return _cachedCategoryMatches;
        }

        var result = new Dictionary<string, CategoryMatch>(StringComparer.Ordinal);
        if (state is null)
        {
            return result;
        }

        var retainerSnapshots = receivers.Where(r => r.Snapshot?.Type == ContainerType.Retainer)
            .Select(r => r.Snapshot!)
            .ToList();
        var occupancy = retainerSnapshots.Select((s, i) => (s, index: i + 1))
            .Where(x => x.s.Capacity > 0)
            .ToDictionary(x => x.index, x => (double)x.s.Items.Count / x.s.Capacity);
        var hasPremium = receivers.Any(r => r.Snapshot?.Type == ContainerType.PremiumSaddlebag);
        var profile = new PlayerStorageProfile(Math.Max(2, retainerSnapshots.Count), hasPremium, 0, 0, occupancy);

        foreach (var entry in state.Containers)
        {
            foreach (var stack in entry.Snapshot.Items)
            {
                var meta = _metadata.GetItemMetadata(stack.ItemId);
                if (meta is null)
                {
                    continue;
                }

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
        }

        _cachedInventoryState = state;
        _cachedCategoryMatches = result;
        return result;
    }

    private void DrawCategoryPopup(Dictionary<string, CategoryMatch> matches, MaidTheme theme)
    {
        if (_activeCategoryRuleId is null)
        {
            return;
        }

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
                        if (i % cols > 0)
                        {
                            ImGui.SameLine();
                        }

                        var pos = ImGui.GetCursorScreenPos();
                        ImGui.InvisibleButton($"##matched_{item.Stack.ContainerId}_{item.Stack.SubContainerKey}_{item.Stack.SlotIndex}", new Vector2(cellSize, cellSize));
                        var draw = ImGui.GetWindowDrawList();
                        draw.AddRectFilled(pos, pos + new Vector2(cellSize), MaidColors.ToU32(theme.Palette.CellBg), theme.Style.CellRounding);
                        if (_assets.TryGetItemIcon(item.Metadata.IconId, item.Stack.IsHq, out var icon) && icon is not null)
                        {
                            draw.AddImage(icon.Handle, pos + new Vector2(4), pos + new Vector2(cellSize - 4));
                        }

                        draw.AddText(pos + new Vector2(4, cellSize - 16), MaidColors.ToU32(theme.Palette.TextPrimary), item.Stack.Quantity.ToString());
                        if (ImGui.IsItemHovered())
                        {
                            using var tip = ImRaii.Tooltip();
                            if (tip.Alive)
                            {
                                ImGui.TextUnformatted($"{item.Metadata.Name}\n{item.Container.DisplayName} · {item.Result.RecommendedAction}");
                            }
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

    private sealed record MatchingItem(
        ContainerSnapshot Container,
        ItemStack Stack,
        RetainerMaid.Core.Metadata.ItemMetadata Metadata,
        AssignmentResult Result);
}
