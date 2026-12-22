using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// Primary visual icon-grid cabinet Organizer supporting Original, Planned, and Diff views,
/// stack-identity drag-and-drop, multi-selection, rich filtering, pop-out drawers,
/// Undo/Redo, Reset to Proposal, and live MoveGraph + PlanValidation metrics (Sections 6 &amp; 7).
/// </summary>
public sealed class OrganizerWindow
{
    private static readonly string[] KnownClassificationTags =
    [
        ClassificationTags.Protected,
        ClassificationTags.ImmediatelyUseful,
        ClassificationTags.ActiveGoal,
        ClassificationTags.AlreadyOwned,
        ClassificationTags.Redundant,
        ClassificationTags.TradableDuplicate,
        ClassificationTags.MarketableNow,
        ClassificationTags.Commodity,
        ClassificationTags.NpcTrashCandidate,
        ClassificationTags.ShortTermUseful,
        ClassificationTags.LongTermStorage,
        ClassificationTags.NeedsReview,
    ];

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly OrganizerState _organizerState;
    private readonly DesiredLayoutService _desiredLayout;
    private readonly InventoryGridCallbacks _gridCallbacks;
    private readonly Action _onUndo;
    private readonly Action _onRedo;
    private readonly Action _onResetToProposal;
    private readonly Action _onRecalculatePlan;
    private readonly Action _onNavigateToExecution;
    private readonly Action _onShowExecutionSteps;
    private readonly Action _onScanRequested;
    private readonly Action _openOriginals;
    private readonly Action _publishDraft;
    private readonly Action _openWizard;
    private bool _splitView;

    private bool _showFilterDrawer;

    public OrganizerWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        OrganizerState organizerState,
        DesiredLayoutService desiredLayout,
        InventoryGridCallbacks gridCallbacks,
        Action onUndo,
        Action onRedo,
        Action onResetToProposal,
        Action onRecalculatePlan,
        Action onNavigateToExecution,
        Action onShowExecutionSteps,
        Action onScanRequested,
        Action openOriginals,
        Action openWizard,
        Action publishDraft)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadataService = metadataService;
        _organizerState = organizerState;
        _desiredLayout = desiredLayout;
        _gridCallbacks = gridCallbacks;
        _onUndo = onUndo;
        _onRedo = onRedo;
        _onResetToProposal = onResetToProposal;
        _onRecalculatePlan = onRecalculatePlan;
        _onNavigateToExecution = onNavigateToExecution;
        _onShowExecutionSteps = onShowExecutionSteps;
        _onScanRequested = onScanRequested;
        _openOriginals = openOriginals;
        _openWizard = openWizard;
        _publishDraft = publishDraft;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var p = theme.Palette;
        var s = theme.Style;
        var state = _organizerState.InventoryState;
        var plan = _organizerState.Plan;

        if (state is null || state.CharacterContentId == 0 || plan is null)
        {
            MaidPanel.DrawMascotCallout(
                "##OrgEmptyState",
                theme,
                _assets,
                MaidMascotExpression.Neutral,
                "The inventory cabinet awaits your inspection.",
                "Log into a character and scan accessible containers to populate your storage drawers.");
            ImGui.Spacing();
            if (MaidButton.Primary("Scan Accessible Containers", theme))
            {
                _onScanRequested();
            }
            return;
        }

        // Keyboard shortcuts for Undo (Ctrl+Z) / Redo (Ctrl+Y) when no text input is active
        HandleKeyboardShortcuts();
        _organizerState.TickNavigationHighlight();

        ImGui.TextColored(p.TextPrimary, "Planner");
        ImGui.SameLine();
        if (MaidButton.Secondary("Original Inventories", theme)) _openOriginals();
        ImGui.SameLine();
        ImGui.Checkbox("Split view", ref _splitView);
        ImGui.SameLine();
        if (MaidButton.Secondary("Planning Wizard", theme)) _openWizard();
        ImGui.SameLine();
        if (MaidButton.Small("Keep remaining in place", theme))
        {
            var result = _desiredLayout.KeepRemainingInPlace(DateTimeOffset.UtcNow);
            _organizerState.SetFeedback(result.Message, !result.Accepted);
            if (result.Accepted)
            {
                _publishDraft();
            }
        }
        // 1. Top Bar: View switcher (ORIGINAL / PLANNED / DIFF) + Global Search + Filter Drawer Toggle
        DrawTopViewAndSearchStrip(plan, theme);

        if (_showFilterDrawer)
        {
            DrawFilterDrawer(theme);
        }

        if (_organizerState.Filters.HasAnyActiveFilter)
        {
            DrawActiveFilterNotice(theme);
        }

        // 2. Status / Ambiguity / Validation Banners
        DrawValidationAndFeedbackBanners(plan, theme);
        DrawPlanningProcessSummary(plan, theme);

        MaidPanel.DrawLaceSeparator(theme);

        // 3. Scrollable Cabinet Compartments (reserving space at bottom for persistent summary toolbar)
        // The toolbar is fixed below the flexible cabinet. Reserve its measured row
        // components (divider, summary, and actions) so the main window never needs to scroll.
        var footerReserve = (theme.ShowDecorations ? 10f : 4f) * s.Scale
            + (2f * s.ItemSpacing.Y)
            + ImGui.GetTextLineHeightWithSpacing()
            + ImGui.GetFrameHeightWithSpacing()
            + (4f * s.Scale);
        var splitHeight = MathF.Max(100f * s.Scale, ImGui.GetContentRegionAvail().Y - footerReserve);
        var splitTable = _splitView && ImGui.BeginTable("##PlannerSplit", 2,
            ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV);
        if (splitTable)
        {
            ImGui.TableNextColumn();
            using (var sources = ImRaii.Child("##PlannerSplitSources", new Vector2(0, splitHeight), true))
            {
                if (sources)
                {
                    ImGui.TextColored(p.TextPrimary, "Original inventories");
                    OriginalInventoryWindow.DrawSources(_organizerState, theme, _assets, _gridCallbacks);
                }
            }
            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextPrimary, "Planner draft");
        }
        var cabinetChildSize = splitTable ? new Vector2(0, MathF.Max(60f * s.Scale, splitHeight - ImGui.GetTextLineHeightWithSpacing()))
            : new Vector2(0, -footerReserve);
        using (var cabinetScroll = ImRaii.Child("##OrganizerCabinetScroll", cabinetChildSize, splitTable))
        {
            if (cabinetScroll)
            {
                _organizerState.BeginBoxSelectFrame();
                // Auto-scroll cabinet smoothly when dragging near top or bottom edge
                if (_organizerState.IsDragActive)
                {
                    var winPos = ImGui.GetWindowPos();
                    var winSize = ImGui.GetWindowSize();
                    var mouse = ImGui.GetMousePos();
                    if (mouse.X >= winPos.X && mouse.X <= winPos.X + winSize.X)
                    {
                        var edgeZone = 36f * s.Scale;
                        if (mouse.Y >= winPos.Y && mouse.Y < winPos.Y + edgeZone)
                        {
                            ImGui.SetScrollY(MathF.Max(0f, ImGui.GetScrollY() - (10f * s.Scale)));
                        }
                        else if (mouse.Y <= winPos.Y + winSize.Y && mouse.Y > winPos.Y + winSize.Y - edgeZone)
                        {
                            ImGui.SetScrollY(MathF.Min(ImGui.GetScrollMaxY(), ImGui.GetScrollY() + (10f * s.Scale)));
                        }
                    }
                }
                if (_organizerState.ViewMode == OrganizerViewMode.Diff)
                {
                    DrawDiffLegendAndCapacitySummary(plan, theme);
                }

                var containers = _organizerState.GetContainers(theme.Settings.ShowReadOnlyContainersInOrganizer);
                var editableTargets = _organizerState.GetContainers(includeReadOnlyContainers: false)
                    .Where(c => c.IsEditable)
                    .ToList();

                DrawDecisionLimboArea(editableTargets, theme);

                if (containers.Count == 0)
                {
                    MaidPanel.DrawMascotCallout(
                        "##OrgNoDiff",
                        theme,
                        _assets,
                        MaidMascotExpression.Happy,
                        _organizerState.ViewMode == OrganizerViewMode.Diff
                            ? "No compartment differences to display!"
                            : "No containers match the current container filter.",
                        _organizerState.ViewMode == OrganizerViewMode.Diff
                            ? "Every item already resides in its desired compartment."
                            : "Clear the container filter above to view all accessible drawers.");
                }
                else
                {
                    for (var i = 0; i < containers.Count; i++)
                    {
                        if (i > 0)
                        {
                            ImGui.Dummy(new Vector2(0, (s.Density == MaidUiDensity.Compact ? 3f : 6f) * s.Scale));
                        }

                        // Display standard and premium saddlebags side by side while
                        // retaining each container's own header and interaction state.
                        if (containers[i].Type == ContainerType.Saddlebag
                            && i + 1 < containers.Count
                            && containers[i + 1].Type == ContainerType.PremiumSaddlebag
                            && ImGui.BeginTable("##OrganizerSaddlebags", 2, ImGuiTableFlags.SizingStretchSame))
                        {
                            for (var pocket = 0; pocket < 2; pocket++)
                            {
                                ImGui.TableNextColumn();
                                InventoryGrid.DrawContainerCompartment(
                                    containers[i + pocket], _organizerState, editableTargets,
                                    theme, _assets, _gridCallbacks, isInsidePopOutWindow: false);
                            }
                            ImGui.EndTable();
                            i++;
                            continue;
                        }

                        InventoryGrid.DrawContainerCompartment(
                            containers[i],
                            _organizerState,
                            editableTargets,
                            theme,
                            _assets,
                            _gridCallbacks,
                            isInsidePopOutWindow: false);
                    }
                }

                // Scroll only this cabinet child to the navigation target. The target block is forced
                // to draw even when far off-screen, so mouse-wheel scrolling stays free afterwards.
                var cabinetPos = ImGui.GetWindowPos();
                var cabinetSize = ImGui.GetWindowSize();
                InventoryGrid.HandleBoxSelection(_organizerState, cabinetPos, cabinetPos + cabinetSize, theme);
                _organizerState.ApplyPendingScrollFocus(
                    cabinetPos.Y,
                    cabinetPos.Y + cabinetSize.Y,
                    ImGui.GetScrollMaxY(),
                    18f * s.Scale);
            }
        }
        if (splitTable) ImGui.EndTable();

        // 4. Persistent Summary Toolbar (Section 7.4)
        DrawSummaryToolbar(plan, theme);

        // 5. Auto-fading Toast Notifications (replaces dismissable top-bar feedback banners)
        DrawFeedbackToasts(theme);
    }

    private void HandleKeyboardShortcuts()
    {
        var io = ImGui.GetIO();
        if (io.WantTextInput || !io.KeyCtrl)
        {
            return;
        }

        if (ImGui.IsKeyPressed(ImGuiKey.Z, repeat: false) && _desiredLayout.CanUndo)
        {
            _onUndo();
        }
        else if (ImGui.IsKeyPressed(ImGuiKey.Y, repeat: false) && _desiredLayout.CanRedo)
        {
            _onRedo();
        }
    }

    private void DrawTopViewAndSearchStrip(ReorganizationPlan plan, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var mode = _organizerState.ViewMode;

        if (DrawModeTab("PLANNED", mode == OrganizerViewMode.Planned, theme, "Interactive desired-layout cabinet (drag stacks to reorganize)"))
        {
            _organizerState.ViewMode = OrganizerViewMode.Planned;
        }
        ImGui.SameLine(0, 6f * s.Scale);

        var diffCount = plan.Layout.PhysicalMoveCount + plan.Layout.ConsolidationCount + plan.Layout.PlannedNpcSaleCount;
        using (ImRaii.Disabled(_organizerState.Plan?.IsComplete != true))
        if (DrawModeTab($"DIFF ({diffCount})", mode == OrganizerViewMode.Diff, theme, "Meaningful compartment changes, consolidations, and outgoing moves"))
        {
            _organizerState.ViewMode = OrganizerViewMode.Diff;
        }

        ImGui.SameLine(0, 14f * s.Scale);
        var query = _organizerState.Filters.SearchQuery;
        ImGui.SetNextItemWidth(220f * s.Scale);
        if (ImGui.InputTextWithHint("##OrgGlobalSearch", "Search items, category, tag, #ID...", ref query, 128))
        {
            _organizerState.Filters.SearchQuery = query;
            _organizerState.Filters.ExactSearch = null;
            _organizerState.MarkDirty();
        }

        ImGui.SameLine(0, 6f * s.Scale);
        var activeFilters = _organizerState.Filters.ActiveFilterCount;
        var filterBtnLabel = activeFilters > 0 ? $"Filters ({activeFilters})" : "Filters";
        if (MaidButton.Small($"{filterBtnLabel}##toggleFilters", theme, active: _showFilterDrawer || activeFilters > 0))
        {
            _showFilterDrawer = !_showFilterDrawer;
        }

        ImGui.SameLine(0, 6f * s.Scale);
        if (MaidButton.Small("Expand All", theme))
        {
            _organizerState.CollapsedContainerIds.Clear();
        }
        ImGui.SameLine(0, 4f * s.Scale);
        if (MaidButton.Small("Collapse All", theme))
        {
            foreach (var c in _organizerState.GetContainers(theme.Settings.ShowReadOnlyContainersInOrganizer))
            {
                _organizerState.CollapsedContainerIds.Add(c.ContainerId);
            }
        }

        if (_organizerState.SelectedSlotKeys.Count > 1)
        {
            ImGui.SameLine(0, 10f * s.Scale);
            MaidBadge.Draw(
                FontAwesomeIcon.Star,
                $"{_organizerState.SelectedSlotKeys.Count} stacks selected",
                p.AccentPrimary,
                theme,
                "Drag any selected cell to move all selected unlocked stacks together.");
        }
    }

    private static bool DrawModeTab(string label, bool active, MaidTheme theme, string tooltip)
    {
        var clicked = active
            ? MaidButton.Primary(label, theme)
            : MaidButton.Neutral(label, theme);
        if (ImGui.IsItemHovered())
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(tooltip);
            }
        }
        return clicked;
    }

    private void DrawFilterDrawer(MaidTheme theme)
    {
        var s = theme.Style;
        var f = _organizerState.Filters;

        using var panel = MaidPanel.BeginSubtlePanel("##OrgFilterDrawer", theme, Vector2.Zero, border: true);

        // Row 1: Category, Container, Rarity, Quality
        ImGui.SetNextItemWidth(155f * s.Scale);
        var catPreview = f.CategoryFilter ?? "All Categories";
        using (var catCombo = ImRaii.Combo("##fltCat", catPreview))
        {
            if (catCombo)
            {
                if (ImGui.Selectable("All Categories", f.CategoryFilter is null))
                {
                    f.CategoryFilter = null;
                    _organizerState.MarkDirty();
                }
                foreach (var cat in _metadataService.GetAllUiCategoryNames())
                {
                    if (ImGui.Selectable(cat, string.Equals(f.CategoryFilter, cat, StringComparison.OrdinalIgnoreCase)))
                    {
                        f.CategoryFilter = cat;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(165f * s.Scale);
        var names = _organizerState.ContainerDisplayNames;
        var contPreview = f.ContainerFilter is not null && names.TryGetValue(f.ContainerFilter, out var cn) ? cn : "All Compartments";
        using (var contCombo = ImRaii.Combo("##fltCont", contPreview))
        {
            if (contCombo)
            {
                if (ImGui.Selectable("All Compartments", f.ContainerFilter is null))
                {
                    f.ContainerFilter = null;
                    _organizerState.MarkDirty();
                }
                foreach (var (id, dispName) in names)
                {
                    if (ImGui.Selectable(dispName, string.Equals(f.ContainerFilter, id, StringComparison.Ordinal)))
                    {
                        f.ContainerFilter = id;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(125f * s.Scale);
        var rarPreview = f.RarityFilter switch
        {
            1 => "Common (White)",
            2 => "Uncommon (Green)",
            3 => "Rare (Blue)",
            4 => "Relic (Purple)",
            7 => "Aetherial (Pink)",
            _ => "All Rarities",
        };
        using (var rarCombo = ImRaii.Combo("##fltRar", rarPreview))
        {
            if (rarCombo)
            {
                (byte? Val, string Name)[] rarities = [(null, "All Rarities"), (1, "Common (White)"), (2, "Uncommon (Green)"), (3, "Rare (Blue)"), (4, "Relic (Purple)"), (7, "Aetherial (Pink)")];
                foreach (var (val, rName) in rarities)
                {
                    if (ImGui.Selectable(rName, f.RarityFilter == val))
                    {
                        f.RarityFilter = val;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(105f * s.Scale);
        using (var qualCombo = ImRaii.Combo("##fltQual", $"Quality: {f.QualityFilter}"))
        {
            if (qualCombo)
            {
                foreach (var q in Enum.GetValues<OrganizerQualityFilter>())
                {
                    if (ImGui.Selectable(q.ToString(), f.QualityFilter == q))
                    {
                        f.QualityFilter = q;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        // Row 2: Protection, Classification Tag, Disposition, Movement State, Show Read-Only
        ImGui.SetNextItemWidth(145f * s.Scale);
        using (var protCombo = ImRaii.Combo("##fltProt", $"Protection: {f.ProtectionFilter}"))
        {
            if (protCombo)
            {
                foreach (var pr in Enum.GetValues<OrganizerProtectionFilter>())
                {
                    if (ImGui.Selectable(pr.ToString(), f.ProtectionFilter == pr))
                    {
                        f.ProtectionFilter = pr;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(150f * s.Scale);
        using (var tagCombo = ImRaii.Combo("##fltTag", f.ClassificationTagFilter ?? "All Rule Tags"))
        {
            if (tagCombo)
            {
                if (ImGui.Selectable("All Rule Tags", f.ClassificationTagFilter is null))
                {
                    f.ClassificationTagFilter = null;
                    _organizerState.MarkDirty();
                }
                foreach (var tag in KnownClassificationTags)
                {
                    if (ImGui.Selectable(tag, string.Equals(f.ClassificationTagFilter, tag, StringComparison.OrdinalIgnoreCase)))
                    {
                        f.ClassificationTagFilter = tag;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(155f * s.Scale);
        using (var dispCombo = ImRaii.Combo("##fltDisp", f.DispositionFilter?.ToString() ?? "All Dispositions"))
        {
            if (dispCombo)
            {
                if (ImGui.Selectable("All Dispositions", !f.DispositionFilter.HasValue))
                {
                    f.DispositionFilter = null;
                    _organizerState.MarkDirty();
                }
                foreach (var d in Enum.GetValues<ItemDisposition>())
                {
                    if (ImGui.Selectable(d.ToString(), f.DispositionFilter == d))
                    {
                        f.DispositionFilter = d;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(145f * s.Scale);
        using (var movCombo = ImRaii.Combo("##fltMov", $"State: {f.MovementFilter}"))
        {
            if (movCombo)
            {
                foreach (var mv in Enum.GetValues<OrganizerMovementFilter>())
                {
                    if (ImGui.Selectable(mv.ToString(), f.MovementFilter == mv))
                    {
                        f.MovementFilter = mv;
                        _organizerState.MarkDirty();
                    }
                }
            }
        }

        ImGui.SameLine();
        var showRo = theme.Settings.ShowReadOnlyContainersInOrganizer;
        if (ImGui.Checkbox("Armoury/Equipped", ref showRo))
        {
            theme.Settings.ShowReadOnlyContainersInOrganizer = showRo;
        }
    }

    private void DrawActiveFilterNotice(MaidTheme theme)
    {
        var p = theme.Palette;
        var f = _organizerState.Filters;
        var containers = _organizerState.GetContainers(theme.Settings.ShowReadOnlyContainersInOrganizer);
        var matchTotal = containers.Sum(c => c.MatchingItemCount);
        var protTotal = containers.Sum(c => c.ProtectedItemCount);

        MaidIcon.DrawInline(
            FontAwesomeIcon.Filter,
            p.AccentSecondary,
            $"Active Filters ({f.ActiveFilterCount}): {matchTotal} matching slot(s) highlighted across drawers ({protTotal} protected item(s) remain visible in-slot).");
        ImGui.SameLine();
        if (MaidButton.Small("Clear Filters", theme))
        {
            f.Clear();
            _organizerState.MarkDirty();
        }
    }

    private void DrawValidationAndFeedbackBanners(ReorganizationPlan plan, MaidTheme theme)
    {
        if (!plan.IsComplete)
        {
            return;
        }

        // Surface snapshot-refresh identity ambiguities explicitly (Section 15)
        var ambiguousList = _desiredLayout.Overrides.Values.Where(o => o.IsAmbiguous).ToList();
        foreach (var amb in ambiguousList)
        {
            var itemName = _metadataService.GetItemMetadata(amb.ItemId)?.Name ?? $"Item #{amb.ItemId}";
            MaidIcon.DrawInline(
                FontAwesomeIcon.ExclamationTriangle,
                MaidColors.StatusReview,
                $"Ambiguous Override ({itemName}): {amb.AmbiguityReason}");
            ImGui.SameLine();
            if (MaidButton.Small($"Clear##amb_{amb.OriginSlotKey}", theme))
            {
                _gridCallbacks.OnResolveAmbiguousOverride(amb.OriginSlotKey, null);
            }
        }

        // Surface infeasible desired-layout conflicts while preserving user's editable draft (Section 6.4)
        if (!plan.Validation.IsValid || !plan.MoveGraph.IsFeasible)
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.TimesCircle,
                MaidColors.StatusError,
                $"Plan Conflict (Execution Blocked — Draft Preserved): {plan.Validation.Errors.FirstOrDefault() ?? plan.MoveGraph.InfeasibilityReason ?? "Validation failed."}");
        }
    }

    private static void DrawDiffLegendAndCapacitySummary(ReorganizationPlan plan, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidBadge.Draw(FontAwesomeIcon.ArrowRight, "Moved", MaidColors.DiffMovingOut, theme);
        ImGui.SameLine(0, 6f * s.Scale);
        MaidBadge.Draw(FontAwesomeIcon.Compress, "Consolidation", MaidColors.DiffConsolidation, theme);
        ImGui.SameLine(0, 6f * s.Scale);
        MaidBadge.Draw(FontAwesomeIcon.Coins, "GC / Sell / Desynth", MaidColors.DiffNpcSale, theme);
        ImGui.SameLine(0, 6f * s.Scale);
        MaidBadge.Draw(FontAwesomeIcon.Star, "Newly Assigned", MaidColors.DiffNewlyAssigned, theme);
        ImGui.SameLine(0, 6f * s.Scale);
        MaidBadge.Draw(FontAwesomeIcon.Heart, "User Selected", MaidColors.DiffUserSelected, theme);
        ImGui.SameLine(0, 6f * s.Scale);
        MaidBadge.Draw(FontAwesomeIcon.ShieldAlt, "Protected / Unchanged", MaidColors.DiffUnchanged, theme);

        ImGui.Spacing();
        var moveGroups = plan.Layout.Placements
            .Where(x => x.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated)
            .Select(x => (x.TargetContainerId, x.ChangeKind))
            .Distinct()
            .Count();
        ImGui.TextColored(
            p.TextSecondary,
            $"{moveGroups} grouped destination action(s) · {plan.MoveGraph.RetainersToVisit.Count} retainer stop(s) · {(plan.MoveGraph.IsFeasible && plan.Validation.IsValid ? "Move order is ready" : "Needs review before moving")}");
        ImGui.Spacing();
    }

    private void DrawDecisionLimboArea(IReadOnlyList<ContainerGridViewModel> editableTargets, MaidTheme theme)
    {
        var limbo = _organizerState.GetDecisionLimboContainer();
        if (limbo is null)
        {
            return;
        }

        var p = theme.Palette;
        var s = theme.Style;
        using (var borderCol = ImRaii.PushColor(ImGuiCol.Border, MaidColors.StatusReview))
        using (var panel = MaidPanel.BeginSubtlePanel("##DecisionLimboArea", theme, Vector2.Zero, border: true))
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.ExclamationTriangle,
                MaidColors.StatusReview,
                "Decision Limbo Area — Resolution Required");
            ImGui.SameLine(0, 8f * s.Scale);
            MaidBadge.Draw(
                FontAwesomeIcon.HourglassHalf,
                $"{limbo.DisplayedOccupiedSlots} stack(s) awaiting decision",
                MaidColors.StatusReview,
                theme,
                "All leftover stacks must be resolved before the plan can be executed.");
            ImGui.SameLine(0, 8f * s.Scale);
            if (MaidButton.Small("Keep all in original inventories##limboKeepAll", theme))
            {
                var result = _desiredLayout.KeepRemainingInPlace(DateTimeOffset.UtcNow);
                _organizerState.SetFeedback(result.Message, !result.Accepted);
                if (result.Accepted)
                {
                    _publishDraft();
                }
            }

            ImGui.TextColored(p.TextSecondary,
                "These leftover items could not be allocated to the kept retainers. Drag them into a compartment below, or right-click to move or keep them in their original inventory.");
            ImGui.Spacing();
            InventoryGrid.DrawSourceGrid(limbo, _organizerState, theme, _assets, _gridCallbacks, editableTargets);
        }

        ImGui.Dummy(new Vector2(0, 6f * s.Scale));
    }

    private void DrawFeedbackToasts(MaidTheme theme)
    {
        var now = DateTimeOffset.UtcNow;
        var toasts = _organizerState.GetActiveToasts(now);
        if (toasts.Count == 0)
        {
            return;
        }

        var p = theme.Palette;
        var s = theme.Style;
        var winPos = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        var pad = 12f * s.Scale;
        var toastWidth = MathF.Min(380f * s.Scale, MathF.Max(220f * s.Scale, winSize.X * 0.42f));
        var anchorX = winPos.X + winSize.X - toastWidth - pad;
        var cursorY = winPos.Y + winSize.Y - (76f * s.Scale);

        const ImGuiWindowFlags toastFlags = ImGuiWindowFlags.NoDecoration
            | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoNav
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.AlwaysAutoResize;

        for (var i = toasts.Count - 1; i >= 0; i--)
        {
            var toast = toasts[i];
            var remaining = (toast.Duration - (now - toast.CreatedAtUtc)).TotalSeconds;
            var alpha = remaining < 0.8 ? Math.Clamp((float)(remaining / 0.8), 0f, 1f) : 1f;
            var accent = toast.IsError ? MaidColors.StatusError : MaidColors.StatusFresh;
            var icon = toast.IsError ? FontAwesomeIcon.TimesCircle : FontAwesomeIcon.CheckCircle;

            ImGui.SetNextWindowPos(new Vector2(anchorX, cursorY), ImGuiCond.Always, new Vector2(0f, 1f));
            ImGui.SetNextWindowSizeConstraints(new Vector2(toastWidth, 0f), new Vector2(toastWidth, 160f * s.Scale));
            ImGui.SetNextWindowBgAlpha(0.94f * alpha);

            using var alphaStyle = ImRaii.PushStyle(ImGuiStyleVar.Alpha, alpha);
            using var rounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 6f * s.Scale);
            using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f * s.Scale, 8f * s.Scale));
            using var borderCol = ImRaii.PushColor(ImGuiCol.Border, accent);
            using var bgCol = ImRaii.PushColor(ImGuiCol.WindowBg, p.CardBg);

            if (ImGui.Begin($"##OrgToast_{toast.Id}", toastFlags))
            {
                MaidIcon.Draw(icon, accent);
                ImGui.SameLine(0, 6f * s.Scale);
                ImGui.PushStyleColor(ImGuiCol.Text, p.TextPrimary);
                ImGui.TextWrapped(toast.Message);
                ImGui.PopStyleColor();

                if (ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                {
                    _organizerState.DismissToast(toast.Id);
                }

                cursorY -= ImGui.GetWindowHeight() + (6f * s.Scale);
            }
            ImGui.End();
        }
    }

    private static void DrawPlanningProcessSummary(ReorganizationPlan plan, MaidTheme theme)
    {
        var p = theme.Palette;
        if (plan.HasUnresolvedLimbo)
        {
            using var limboPanel = MaidPanel.BeginSubtlePanel("##LimboSummaryBanner", theme, Vector2.Zero, border: true);
            MaidIcon.DrawInline(
                FontAwesomeIcon.ExclamationTriangle,
                MaidColors.StatusReview,
                $"Decision Limbo Area: {plan.DecisionLimboSlotKeys.Count} leftover stack(s) must be resolved before execution.");
            return;
        }
        if (!plan.IsComplete)
        {
            ImGui.TextColored(p.TextSecondary, $"Draft · {plan.UnassignedStackCount} stacks left to assign");
            return;
        }
        var ready = plan.Validation.IsValid && plan.MoveGraph.IsFeasible;
        using var panel = MaidPanel.BeginSubtlePanel("##PlanAnalysisSummary", theme, Vector2.Zero, border: true);
        MaidIcon.DrawInline(
            ready ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.ExclamationTriangle,
            ready ? MaidColors.StatusFresh : MaidColors.StatusReview,
            ready ? "Plan analysis complete" : "Plan analysis found items to review");
        ImGui.SameLine(0, 8f * theme.Style.Scale);
        ImGui.TextColored(p.TextMuted, "Protected items checked → categories matched → duplicates grouped → space balanced → move order checked");
        ImGui.TextColored(p.TextSecondary,
            ready
                ? "The plan follows your receiver priorities where space and safety allow. Review the highlighted changes before starting."
                : plan.Validation.Errors.FirstOrDefault() ?? plan.MoveGraph.InfeasibilityReason ?? "Review the notices below before starting.");
    }

    private void DrawSummaryToolbar(ReorganizationPlan plan, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidPanel.DrawLaceSeparator(theme);

        var warningCount = plan.Validation.Warnings.Count + plan.Validation.Errors.Count + _desiredLayout.AmbiguousOverrideCount;
        var warnColor = (!plan.Validation.IsValid || !plan.MoveGraph.IsFeasible)
            ? MaidColors.StatusError
            : (warningCount > 0 ? MaidColors.StatusReview : MaidColors.StatusFresh);

        var groupedActions = plan.Layout.Placements
            .Where(x => x.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated)
            .Select(x => (x.TargetContainerId, x.ChangeKind))
            .Distinct()
            .Count();
        var statusPrefix = plan.HasUnresolvedLimbo
            ? $"Decision Limbo · {plan.DecisionLimboSlotKeys.Count} stack(s) to resolve"
            : !plan.IsComplete
                ? $"Draft · {plan.UnassignedStackCount} stacks remaining"
                : plan.Validation.IsValid && plan.MoveGraph.IsFeasible
                    ? "Plan ready"
                    : "Review plan";
        ImGui.TextColored(p.TextPrimary, $"{statusPrefix} · {groupedActions} grouped actions");
        ImGui.SameLine();
        if (plan.IsComplete) ImGui.TextColored(warnColor, warningCount == 0 ? "No issues found" : "Some details need review");

        using (ImRaii.Disabled(!_desiredLayout.CanUndo))
        {
            if (MaidButton.Neutral($"Undo ({_desiredLayout.UndoCount})", theme))
            {
                _onUndo();
            }
        }

        ImGui.SameLine(0, 6f * s.Scale);
        using (ImRaii.Disabled(!_desiredLayout.CanRedo))
        {
            if (MaidButton.Neutral($"Redo ({_desiredLayout.RedoCount})", theme))
            {
                _onRedo();
            }
        }

        ImGui.SameLine(0, 6f * s.Scale);
        if (MaidButton.Secondary("Clear Draft", theme))
        {
            _onResetToProposal();
        }

        ImGui.SameLine(0, 6f * s.Scale);
        using (ImRaii.Disabled(_organizerState.IsOrganizing))
        {
            if (MaidButton.Neutral(FontAwesomeIcon.Sync, _organizerState.IsOrganizing ? "Organizing..." : "Organize Intelligently", theme, id: "recalculatePlan"))
            {
                _onRecalculatePlan();
            }
        }

        ImGui.SameLine(0, 6f * s.Scale);
        using (ImRaii.Disabled(!plan.IsComplete))
        {
            if (MaidButton.Secondary(FontAwesomeIcon.ListOl, "Show Execution Plan Steps", theme, id: "showExecutionSteps"))
            {
                _onShowExecutionSteps();
            }
        }

        ImGui.SameLine(0, 12f * s.Scale);
        using (ImRaii.Disabled(!plan.IsComplete || !plan.Validation.IsValid || !plan.MoveGraph.IsFeasible))
        if (MaidButton.Primary(FontAwesomeIcon.ArrowRight, "Review Execution Plan", theme, id: "reviewPlan"))
        {
            _onNavigateToExecution();
        }
    }
}
