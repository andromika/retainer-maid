using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Ownership;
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
    private readonly Action _onCalculateExecutionPlan;
    private readonly ExecutionPlanStepsWindow _executionPlanSteps;
    private readonly Action _onScanRequested;
    private readonly OriginalInventoryWindow _originalInventoryWindow;
    private readonly Action _onOpenOrganizationPreferences;
    private readonly Action _publishDraft;
    private readonly Func<bool> _isPlanLocked;
    private readonly PlannerWizardPanel _smartPlanner = new();
    private bool _splitView;
    private bool _showExecutionStepsPane;
    private bool _showReviewIssuesPane;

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
        Action onCalculateExecutionPlan,
        ExecutionPlanStepsWindow executionPlanSteps,
        Action onScanRequested,
        OriginalInventoryWindow originalInventoryWindow,
        Action onOpenOrganizationPreferences,
        Action publishDraft,
        Func<bool> isPlanLocked)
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
        _onCalculateExecutionPlan = onCalculateExecutionPlan;
        _executionPlanSteps = executionPlanSteps;
        _onScanRequested = onScanRequested;
        _originalInventoryWindow = originalInventoryWindow;
        _onOpenOrganizationPreferences = onOpenOrganizationPreferences;
        _publishDraft = publishDraft;
        _isPlanLocked = isPlanLocked;
    }

    public void OnLeavingPlanner() => _smartPlanner.OnLeavingPlanner(_organizerState);

    public void DockOriginalsToPane()
    {
        _originalInventoryWindow.IsOpen = false;
        _splitView = true;
    }

    public void KeepRemainingInPlace()
    {
        var result = _desiredLayout.KeepRemainingInPlace(DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(result.Message, !result.Accepted);
        if (result.Accepted)
        {
            _publishDraft();
        }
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
            _organizerState.SetWizardNonMainContainers(null);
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

        // Never show both the popped-out Original Inventories window and the left split pane.
        if (_originalInventoryWindow.IsOpen)
        {
            _splitView = false;
        }

        // Keyboard shortcuts for Undo (Ctrl+Z) / Redo (Ctrl+Y) when no text input is active
        HandleKeyboardShortcuts();
        _organizerState.TickNavigationHighlight();

        ImGui.TextColored(p.TextPrimary, "Planner");

        // 1. Top Bar: View switcher (Original Inventories / Resulting Plan / DIFF) + Global Search + Filter Icon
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
        if (_isPlanLocked())
        {
            using var lockBorder = ImRaii.PushColor(ImGuiCol.Border, MaidColors.StatusReview);
            using var lockPanel = MaidPanel.BeginSubtlePanel("##PlanLockedBanner", theme, Vector2.Zero, border: true);
            MaidBadge.Draw(FontAwesomeIcon.Lock, "PLAN LOCKED", MaidColors.StatusReview, theme);
            ImGui.SameLine(0, 8f * s.Scale);
            ImGui.TextColored(
                p.TextPrimary,
                "Destination plan is immutable while execution is active. Abort execution on the Execution screen to unlock and recalculate.");
        }
        DrawValidationAndFeedbackBanners(plan, theme);
        DrawPlanningProcessSummary(plan, theme);

        MaidPanel.DrawLaceSeparator(theme);

        // 3. Scrollable Cabinet Compartments (reserving space at bottom for persistent summary toolbar)
        // The toolbar is fixed below the flexible cabinet. Reserve its measured row
        // components (divider, summary, and actions) so the main window never needs to scroll.
        var toolbarButtonHeight = MathF.Max(
            MathF.Max(MaidButton.MinButtonHeight * s.Scale, ImGui.GetFrameHeight()),
            MathF.Max(
                ImGui.GetTextLineHeight() + (16f * s.Scale),
                MaidIcon.CalcSize(FontAwesomeIcon.Undo).Y + (14f * s.Scale)));
        // Reserve: status line + gap + button row + child trailing spacing + safety.
        // Keeping the same measure for the footer avoids overflowing the Organizer
        // content pane (which would bring back its outer scrollbar).
        var footerReserve = ImGui.GetTextLineHeight()
            + (2f * s.ItemSpacing.Y)
            + toolbarButtonHeight
            + (4f * s.Scale);
        var availRegion = ImGui.GetContentRegionAvail();
        var tableChrome = (s.CellPadding.Y * 2f) + (2f * s.Scale);
        var splitHeight = MathF.Max(100f * s.Scale, availRegion.Y - footerReserve - tableChrome);

        var hasLeftPane = _splitView;
        var hasRightPane = _smartPlanner.IsOpen || _showExecutionStepsPane || _showReviewIssuesPane;
        var colCount = 1 + (hasLeftPane ? 1 : 0) + (hasRightPane ? 1 : 0);

        _organizerState.BeginBoxSelectFrame();

        var splitTable = colCount > 1 && ImGui.BeginTable(
            $"##PlannerColumns_{hasLeftPane}_{hasRightPane}",
            colCount,
            ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV);
        if (splitTable)
        {
            if (hasLeftPane)
            {
                ImGui.TableSetupColumn("##ColOriginals", ImGuiTableColumnFlags.WidthStretch, hasRightPane ? 0.78f : 0.85f);
            }

            ImGui.TableSetupColumn("##ColCabinet", ImGuiTableColumnFlags.WidthStretch, 1.0f);

            if (hasRightPane)
            {
                var wideRight = _showExecutionStepsPane || _showReviewIssuesPane;
                var maxRightWidth = wideRight ? 400f * s.Scale : 340f * s.Scale;
                var minRightWidth = wideRight ? 260f * s.Scale : 220f * s.Scale;
                var rightWidth = MathF.Min(
                    maxRightWidth,
                    MathF.Max(minRightWidth, availRegion.X * (hasLeftPane ? 0.34f : 0.45f)));
                ImGui.TableSetupColumn("##ColRightSidebar", ImGuiTableColumnFlags.WidthFixed, rightWidth);
            }

            if (hasLeftPane)
            {
                ImGui.TableNextColumn();
                DrawLeftOriginalsPane(splitHeight, theme);
            }

            ImGui.TableNextColumn();
        }

        var cabinetChildSize = splitTable ? new Vector2(0, splitHeight) : new Vector2(0, -footerReserve);
        using (var cabinetScroll = ImRaii.Child("##OrganizerCabinetScroll", cabinetChildSize, splitTable))
        {
            if (cabinetScroll)
            {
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
                var editableTargets = _organizerState.GetMoveTargets();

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
        if (splitTable)
        {
            if (hasRightPane)
            {
                ImGui.TableNextColumn();
                if (_showReviewIssuesPane)
                {
                    _organizerState.SetWizardNonMainContainers(null);
                    DrawReviewIssuesPane(plan, splitHeight, theme);
                }
                else if (_showExecutionStepsPane)
                {
                    _organizerState.SetWizardNonMainContainers(null);
                    _executionPlanSteps.DrawPane(splitHeight, () => _showExecutionStepsPane = false);
                }
                else
                {
                    _smartPlanner.DrawPane(
                        splitHeight,
                        _desiredLayout,
                        _organizerState,
                        theme,
                        _onRecalculatePlan,
                        _onOpenOrganizationPreferences,
                        _publishDraft);
                }
            }

            ImGui.EndTable();
        }
        else if (!hasRightPane)
        {
            _organizerState.SetWizardNonMainContainers(null);
        }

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

        if (ImGui.IsKeyPressed(ImGuiKey.Z, repeat: false) && !_isPlanLocked() && _desiredLayout.CanUndo)
        {
            _onUndo();
        }
        else if (ImGui.IsKeyPressed(ImGuiKey.Y, repeat: false) && !_isPlanLocked() && _desiredLayout.CanRedo)
        {
            _onRedo();
        }
    }

    private void DrawLeftOriginalsPane(float height, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var sources = ImRaii.Child(
            "##PlannerSplitSources",
            new Vector2(0, height),
            true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!sources)
        {
            return;
        }

        var rightEdge = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(p.TextPrimary, "Original Inventories");

        var popIconSize = MaidIcon.CalcSize(FontAwesomeIcon.ExternalLinkAlt);
        var popTextSize = ImGui.CalcTextSize("Pop Out");
        var popBtnWidth = popIconSize.X + (4f * s.Scale) + popTextSize.X + (16f * s.Scale);
        ImGui.SameLine();
        var popX = rightEdge - popBtnWidth;
        if (popX > ImGui.GetCursorPosX())
        {
            ImGui.SetCursorPosX(popX);
        }

        if (MaidButton.Small(FontAwesomeIcon.ExternalLinkAlt, "Pop Out", theme, id: "popOutOriginals"))
        {
            _splitView = false;
            _originalInventoryWindow.IsOpen = true;
            _originalInventoryWindow.BringToFront();
            return;
        }

        MaidPanel.DrawLaceSeparator(theme);

        using var scroll = ImRaii.Child("##PlannerSplitSourcesScroll", Vector2.Zero, false);
        if (scroll)
        {
            OriginalInventoryWindow.DrawSources(_organizerState, theme, _assets, _gridCallbacks, KeepRemainingInPlace);
        }
    }

    private void DrawTopViewAndSearchStrip(ReorganizationPlan plan, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var mode = _organizerState.ViewMode;

        var isOriginalsPoppedOut = _originalInventoryWindow.IsOpen;
        var isOriginalsActive = _splitView || isOriginalsPoppedOut;
        var originalsClicked = isOriginalsActive
            ? MaidButton.Secondary("Original Inventories", theme)
            : MaidButton.Neutral("Original Inventories", theme);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(isOriginalsPoppedOut
                    ? "Focus the popped-out Original Inventories window"
                    : _splitView
                        ? "Hide the Original Inventories split pane"
                        : "Show the Original Inventories split pane");
            }
        }
        if (originalsClicked)
        {
            if (isOriginalsPoppedOut)
            {
                _splitView = false;
                _originalInventoryWindow.BringToFront();
            }
            else
            {
                _splitView = !_splitView;
            }
        }
        ImGui.SameLine(0, 6f * s.Scale);

        if (DrawModeTab("Resulting Plan", mode == OrganizerViewMode.Planned, theme, "Interactive desired-layout cabinet (drag stacks to reorganize)"))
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
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(10f * s.Scale, 8f * s.Scale)))
        {
            if (ImGui.InputTextWithHint("##OrgGlobalSearch", "Search items, category, tag, #ID...", ref query, 128))
            {
                _organizerState.Filters.SearchQuery = query;
                _organizerState.Filters.ExactSearch = null;
                _organizerState.MarkDirty();
            }
        }

        ImGui.SameLine(0, 6f * s.Scale);
        var activeFilters = _organizerState.Filters.ActiveFilterCount;
        var filterIconPad = new Vector2(7f * s.Scale, 7f * s.Scale);
        if (MaidButton.Icon(
                FontAwesomeIcon.Filter,
                theme,
                "toggleFilters",
                $"Filters ({activeFilters})",
                active: _showFilterDrawer || activeFilters > 0,
                framePadding: filterIconPad))
        {
            _showFilterDrawer = !_showFilterDrawer;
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
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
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

        // Surface layout capacity conflicts while preserving the editable draft.
        if (plan.SpaceBudget is { IsFeasible: false })
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.TimesCircle,
                MaidColors.StatusError,
                $"Plan Conflict (Draft Preserved): {plan.SpaceBudget.Issues.FirstOrDefault() ?? "Layout capacity check failed."}");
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
            $"{moveGroups} grouped destination action(s) · {plan.Layout.RetainerVisitCount} retainer stop(s) · {(plan.SpaceBudget?.IsFeasible != false ? "Layout ready · open the plan to calculate execution" : "Needs review before moving")}");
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

    private void DrawExpandCollapseControls(MaidTheme theme)
    {
        var s = theme.Style;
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
    }

    private static float CalcExpandCollapseWidth(MaidTheme theme)
    {
        var s = theme.Style.Scale;
        var padX = 16f * s;
        var gap = 4f * s;
        return ImGui.CalcTextSize("Expand All").X + padX + gap + ImGui.CalcTextSize("Collapse All").X + padX;
    }

    private void DrawPlanningProcessSummary(ReorganizationPlan plan, MaidTheme theme)
    {
        var p = theme.Palette;
        var rightEdge = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        var controlsWidth = CalcExpandCollapseWidth(theme);

        if (plan.HasUnresolvedLimbo)
        {
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), rightEdge - controlsWidth));
            DrawExpandCollapseControls(theme);

            using var limboPanel = MaidPanel.BeginSubtlePanel("##LimboSummaryBanner", theme, Vector2.Zero, border: true);
            MaidIcon.DrawInline(
                FontAwesomeIcon.ExclamationTriangle,
                MaidColors.StatusReview,
                $"Decision Limbo Area: {plan.DecisionLimboSlotKeys.Count} leftover stack(s) must be resolved before execution.");
            return;
        }
        if (!plan.IsComplete)
        {
            // Status text is shown in the bottom toolbar (same place as "Plan ready").
            // Keep only expand/collapse controls here to avoid duplicate text and extra height.
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), rightEdge - controlsWidth));
            DrawExpandCollapseControls(theme);
            return;
        }

        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), rightEdge - controlsWidth));
        DrawExpandCollapseControls(theme);

        var ready = plan.SpaceBudget?.IsFeasible != false;
        using var panel = MaidPanel.BeginSubtlePanel("##PlanAnalysisSummary", theme, Vector2.Zero, border: true);
        MaidIcon.DrawInline(
            ready ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.ExclamationTriangle,
            ready ? MaidColors.StatusFresh : MaidColors.StatusReview,
            ready ? "Layout analysis complete" : "Layout analysis found items to review");
        if (!ready)
        {
            var btnLabel = "Review Problematic Items";
            ImGui.SameLine(0, 8f * theme.Style.Scale);
            if (MaidButton.Small(
                FontAwesomeIcon.Search,
                btnLabel,
                theme,
                active: _showReviewIssuesPane,
                id: "reviewProblematicItemsBtn"))
            {
                _showReviewIssuesPane = !_showReviewIssuesPane;
                if (_showReviewIssuesPane)
                {
                    _showExecutionStepsPane = false;
                    _smartPlanner.Close(_organizerState);
                }
            }
        }
        ImGui.SameLine(0, 8f * theme.Style.Scale);
        ImGui.TextColored(p.TextMuted, "Protected items checked → categories matched → duplicates grouped → space balanced → move order checked");
        ImGui.TextColored(p.TextSecondary,
            ready
                ? "The layout follows your receiver priorities where space and safety allow. Open the plan to calculate execution."
                : plan.SpaceBudget?.Issues.FirstOrDefault() ?? "Review the notices below before starting.");
    }

    private void DrawReviewIssuesPane(ReorganizationPlan plan, float height, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var pane = ImRaii.Child(
            "##ReviewIssuesPane",
            new Vector2(0, height),
            true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!pane)
        {
            return;
        }

        var rightEdge = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        MaidIcon.DrawInline(FontAwesomeIcon.ExclamationTriangle, MaidColors.StatusReview, "Problematic Items");

        var closeIconSize = MaidIcon.CalcSize(FontAwesomeIcon.Times);
        var closeSide = MathF.Max(
            MaidButton.MinButtonHeight * s.Scale,
            MathF.Max(closeIconSize.X + (16f * s.Scale), closeIconSize.Y + (8f * s.Scale)));
        ImGui.SameLine();
        var closeX = rightEdge - closeSide;
        if (closeX > ImGui.GetCursorPosX())
        {
            ImGui.SetCursorPosX(closeX);
        }

        if (MaidButton.Icon(FontAwesomeIcon.Times, theme, "closeReviewIssuesPane", "Close"))
        {
            _showReviewIssuesPane = false;
            return;
        }

        MaidPanel.DrawLaceSeparator(theme);

        using var scroll = ImRaii.Child("##ReviewIssuesScroll", new Vector2(0, -1), false);
        if (!scroll)
        {
            return;
        }

        var deadlock = plan.MoveGraph.Deadlock;
        if (deadlock is not null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, MaidColors.StatusError);
            ImGui.TextWrapped(deadlock.Reason);
            ImGui.PopStyleColor();
            ImGui.Spacing();
        }

        var layoutIssues = plan.SpaceBudget?.Issues ?? [];
        if (layoutIssues.Count > 0)
        {
            foreach (var err in layoutIssues)
            {
                if (deadlock is not null && string.Equals(err, deadlock.Reason, StringComparison.Ordinal))
                {
                    continue;
                }
                ImGui.PushStyleColor(ImGuiCol.Text, MaidColors.StatusError);
                ImGui.TextWrapped($"• {err}");
                ImGui.PopStyleColor();
            }
            ImGui.Spacing();
        }

        var blockedItems = deadlock?.BlockedItems ?? [];
        if (blockedItems.Count == 0)
        {
            if (plan.Validation.IsValid && plan.MoveGraph.IsFeasible && plan.SpaceBudget?.IsFeasible != false)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, MaidColors.StatusSuccess);
                ImGui.TextWrapped("All deadlock and validation issues have been resolved.");
                ImGui.PopStyleColor();
            }
            else
            {
                ImGui.PushStyleColor(ImGuiCol.Text, p.TextMuted);
                ImGui.TextWrapped("No specific blocked items were reported. Check the errors above.");
                ImGui.PopStyleColor();
            }
            return;
        }

        ImGui.TextColored(p.TextSecondary, $"{blockedItems.Count} item(s) causing deadlock — click an item to locate and highlight it:");
        ImGui.Spacing();

        for (var i = 0; i < blockedItems.Count; i++)
        {
            var item = blockedItems[i];
            using var idScope = ImRaii.PushId(i);
            using var borderCol = ImRaii.PushColor(
                ImGuiCol.Border,
                item.IsUniqueConflict ? MaidColors.StatusReview : MaidColors.StatusError);
            using var card = MaidPanel.BeginSubtlePanel($"##BlockedItemCard_{i}", theme, Vector2.Zero, border: true);

            var meta = _metadataService.GetItemMetadata(item.ItemId);
            var itemName = meta?.Name ?? $"Item #{item.ItemId}";

            if (meta is not null && _assets.TryGetItemIcon(meta.IconId, isHq: false, out var tex) && tex is not null)
            {
                ImGui.Image(tex.Handle, new Vector2(s.SmallIconSize, s.SmallIconSize));
                ImGui.SameLine(0, 6f * s.Scale);
            }

            if (ImGui.Selectable($"{itemName} ×{item.Quantity}##locateBlocked_{i}", false, ImGuiSelectableFlags.None))
            {
                FocusProblematicSlot(item.OriginSlotKey, item.DestinationContainerId);
            }

            MaidBadge.Draw(
                item.IsUniqueConflict ? FontAwesomeIcon.Clone : FontAwesomeIcon.Ban,
                item.IsUniqueConflict ? "Unique Conflict" : "Capacity Blocked",
                item.IsUniqueConflict ? MaidColors.StatusReview : MaidColors.StatusError,
                theme);

            ImGui.PushStyleColor(ImGuiCol.Text, p.TextMuted);
            ImGui.TextWrapped($"{item.SourceContainerName} → {item.DestinationContainerName}");
            ImGui.PopStyleColor();

            ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
            ImGui.TextWrapped(item.Reason);
            ImGui.PopStyleColor();

            if (!string.IsNullOrWhiteSpace(item.ConflictingSlotKey) && !string.IsNullOrWhiteSpace(item.ConflictingScopeContainerName))
            {
                if (MaidButton.Small(
                    FontAwesomeIcon.Crosshairs,
                    $"Locate copy in {item.ConflictingScopeContainerName}",
                    theme,
                    id: $"locateDup_{i}"))
                {
                    FocusProblematicSlot(item.ConflictingSlotKey, null);
                }
            }

            ImGui.Dummy(new Vector2(0, 4f * s.Scale));
        }
    }

    private void FocusProblematicSlot(string slotKey, string? destinationContainerId)
    {
        if (!SlotKeyReference.TryParse(slotKey, out var slotRef))
        {
            return;
        }

        // Ensure both source and planned destination containers are expanded so the cell is visible
        // regardless of whether the user is viewing Original, Planned, or Diff mode.
        _organizerState.CollapsedContainerIds.Remove(slotRef.ContainerId);
        _organizerState.PoppedOutContainerIds.Remove(slotRef.ContainerId);
        if (!string.IsNullOrWhiteSpace(destinationContainerId))
        {
            _organizerState.CollapsedContainerIds.Remove(destinationContainerId);
            _organizerState.PoppedOutContainerIds.Remove(destinationContainerId);
        }

        var targetView = _organizerState.ViewMode == OrganizerViewMode.Original
            ? OrganizerViewMode.Original
            : OrganizerViewMode.Planned;
        _organizerState.FocusSlotKey(slotRef, destinationContainerId, targetView);
    }

    private void DrawSummaryToolbar(ReorganizationPlan plan, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var toolbarIconPad = new Vector2(7f * s.Scale, 7f * s.Scale);

        var layoutIssues = plan.SpaceBudget?.Issues ?? [];
        var warningCount = plan.Layout.Warnings.Count + layoutIssues.Count + _desiredLayout.AmbiguousOverrideCount;
        var warnColor = plan.SpaceBudget is { IsFeasible: false }
            ? MaidColors.StatusError
            : (warningCount > 0 ? MaidColors.StatusReview : MaidColors.StatusFresh);

        var groupedActions = plan.Layout.Placements
            .Where(x => x.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated)
            .Select(x => (x.TargetContainerId, x.ChangeKind))
            .Distinct()
            .Count();
        var statusPrefix = plan.HasUnresolvedLimbo
            ? $"Decision Limbo - {plan.DecisionLimboSlotKeys.Count} stack(s) to resolve"
            : !plan.IsComplete
                ? $"Draft - {plan.UnassignedStackCount} stacks remaining"
                : plan.SpaceBudget?.IsFeasible != false
                    ? "Layout ready"
                    : "Review layout";
        ImGui.TextColored(p.TextPrimary, $"{statusPrefix} - {groupedActions} grouped actions");
        if (plan.IsComplete)
        {
            ImGui.SameLine();
            ImGui.TextColored(warnColor, warningCount == 0 ? "No issues found" : "Some details need review");
        }

        // Buttons on their own row (no text on this row).
        using (ImRaii.Disabled(_isPlanLocked() || !_desiredLayout.CanUndo))
        {
            if (MaidButton.Icon(
                    FontAwesomeIcon.Undo,
                    theme,
                    "undo",
                    $"Undo ({_desiredLayout.UndoCount})",
                    framePadding: toolbarIconPad))
            {
                _onUndo();
            }
        }

        ImGui.SameLine(0, 6f * s.Scale);
        using (ImRaii.Disabled(_isPlanLocked() || !_desiredLayout.CanRedo))
        {
            if (MaidButton.Icon(
                    FontAwesomeIcon.Redo,
                    theme,
                    "redo",
                    $"Redo ({_desiredLayout.RedoCount})",
                    framePadding: toolbarIconPad))
            {
                _onRedo();
            }
        }

        ImGui.SameLine(0, 6f * s.Scale);
        var ctrlHeld = ImGui.GetIO().KeyCtrl;
        using (ImRaii.Disabled(!ctrlHeld || _isPlanLocked()))
        {
            if (MaidButton.Icon(
                    FontAwesomeIcon.Trash,
                    theme,
                    "clearDraft",
                    "Clear Draft (hold Ctrl)",
                    framePadding: toolbarIconPad,
                    danger: true))
            {
                _onResetToProposal();
            }
        }

        ImGui.SameLine(0, 6f * s.Scale);
        using (ImRaii.Disabled(_isPlanLocked()))
        {
            DrawSmartPlannerSplitButton(theme);
        }

        ImGui.SameLine(0, 6f * s.Scale);
        using (ImRaii.Disabled(!plan.IsComplete))
        {
            var stepsClicked = _showExecutionStepsPane
                ? MaidButton.Secondary(FontAwesomeIcon.ListOl, "Show Execution Plan Steps", theme, id: "showExecutionSteps")
                : MaidButton.Neutral(FontAwesomeIcon.ListOl, "Show Execution Plan Steps", theme, id: "showExecutionSteps");
            if (stepsClicked)
            {
                _showExecutionStepsPane = !_showExecutionStepsPane;
                if (_showExecutionStepsPane)
                {
                    _showReviewIssuesPane = false;
                    _smartPlanner.Close(_organizerState);
                    _onCalculateExecutionPlan();
                }
            }
        }

        ImGui.SameLine(0, 12f * s.Scale);
        using (ImRaii.Disabled(!plan.IsComplete))
        if (MaidButton.Primary(FontAwesomeIcon.ArrowRight, "Review Execution Plan", theme, id: "reviewPlan"))
        {
            _onCalculateExecutionPlan();
            _onNavigateToExecution();
        }
    }

    private void DrawSmartPlannerSplitButton(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        var isOrganizing = _smartPlanner.Mode == SmartPlannerMode.Organizer && _organizerState.IsOrganizing;
        var modeLabel = isOrganizing
            ? "Organizing..."
            : PlannerWizardPanel.ModeDisplayName(_smartPlanner.Mode);
        var mainLabel = $"Smart Planner ({modeLabel})##smartPlannerRun";

        bool mainClicked;
        using (ImRaii.Disabled(isOrganizing))
        {
            mainClicked = _smartPlanner.IsOpen
                ? MaidButton.Secondary(mainLabel, theme)
                : MaidButton.Neutral(mainLabel, theme);
        }
        var mainHeight = ImGui.GetItemRectSize().Y;
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(isOrganizing
                    ? "Organizing..."
                    : $"Run Smart Planner ({PlannerWizardPanel.ModeDisplayName(_smartPlanner.Mode)})");
            }
        }
        if (mainClicked)
        {
            _smartPlanner.RunAction(_desiredLayout, _organizerState, _onRecalculatePlan, _publishDraft);
        }

        ImGui.SameLine(0, 2f * s);
        var arrowSize = new Vector2(MathF.Max(24f * s, mainHeight * 0.85f), mainHeight);
        var arrowClicked = _smartPlanner.IsOpen
            ? MaidButton.Secondary("##smartPlannerDropdown", theme, arrowSize)
            : MaidButton.Neutral("##smartPlannerDropdown", theme, arrowSize);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var caretSize = MaidIcon.CalcSize(FontAwesomeIcon.CaretDown);
        MaidIcon.DrawAt(
            ImGui.GetWindowDrawList(),
            new Vector2(
                min.X + ((max.X - min.X - caretSize.X) * 0.5f),
                min.Y + ((max.Y - min.Y - caretSize.Y) * 0.5f)),
            FontAwesomeIcon.CaretDown,
            p.TextPrimary);

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted("Select Smart Planner mode");
            }
        }

        if (arrowClicked)
        {
            ImGui.OpenPopup("##SmartPlannerModePopup");
        }

        using var popup = ImRaii.Popup("##SmartPlannerModePopup");
        if (popup)
        {
            if (ImGui.Selectable("Organizer", _smartPlanner.Mode == SmartPlannerMode.Organizer))
            {
                _showExecutionStepsPane = false;
                _showReviewIssuesPane = false;
                _smartPlanner.SelectModeAndOpen(SmartPlannerMode.Organizer, _organizerState);
            }

            if (ImGui.Selectable("Reduce Retainers", _smartPlanner.Mode == SmartPlannerMode.ReduceRetainers))
            {
                _showExecutionStepsPane = false;
                _showReviewIssuesPane = false;
                _smartPlanner.SelectModeAndOpen(SmartPlannerMode.ReduceRetainers, _organizerState);
            }
        }
    }
}
