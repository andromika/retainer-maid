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
/// Three-zone Assignments workspace:
/// Inventory navigation -> Assignment editor -> Live planning summary,
/// backed by local draft editing and a persistent sticky save bar.
/// </summary>
public sealed partial class AssignmentsWindow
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
    private string _newTemplateName = string.Empty;
    private bool _openTemplatesPopupPending;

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
        DrawTemplatesPopup(theme);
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

        ImGui.SameLine(0f, 10f * s.Scale);
        if (MaidButton.Small("Save / Load Templates##assignmentTemplatesBtn", theme))
        {
            _openTemplatesPopupPending = true;
        }
        if (ImGui.IsItemHovered())
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted("Save current assignments as a reusable template or load a saved template.");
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
}
