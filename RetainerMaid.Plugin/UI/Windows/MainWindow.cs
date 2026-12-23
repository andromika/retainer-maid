using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// Unified Gothic Maid primary window ("MAID'S INVENTORY — Personal Storage Management")
/// combining collapsible ribbon navigation, character/world desk header, active section content,
/// and live snapshot/warning footer (Section 4).
/// </summary>
public sealed class MainWindow : Window
{
    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly OrganizerState _organizerState;
    private readonly DashboardWindow _dashboardView;
    private readonly OrganizerWindow _organizerView;
    private readonly AssignmentsWindow _assignmentsView;
    private readonly AdvisorWindow _advisorView;
    private readonly ExecutionWindow _executionView;
    private readonly SellingWindow _sellingView;
    private readonly SettingsWindow _settingsView;
    private readonly Action _onPersistSettings;
    private readonly Action _onGlobalEmergencyStop;

    private MaidNavSection _activeSection = MaidNavSection.Dashboard;
    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private int _advisoryCount;
    private int _saleCandidateCount;
    private IDisposable? _activeThemeScope;
    private Vector2 _lastWindowPos;
    private Vector2 _lastWindowSize;

    public MainWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        OrganizerState organizerState,
        DashboardWindow dashboardView,
        OrganizerWindow organizerView,
        AssignmentsWindow assignmentsView,
        AdvisorWindow advisorView,
        ExecutionWindow executionView,
        SellingWindow sellingView,
        SettingsWindow settingsView,
        Action onPersistSettings,
        Action onGlobalEmergencyStop)
        : base("MAID'S INVENTORY — Personal Storage Management###RetainerMaidMain")
    {
        _themeManager = themeManager;
        _assets = assets;
        _organizerState = organizerState;
        _dashboardView = dashboardView;
        _organizerView = organizerView;
        _assignmentsView = assignmentsView;
        _advisorView = advisorView;
        _executionView = executionView;
        _sellingView = sellingView;
        _settingsView = settingsView;
        _onPersistSettings = onPersistSettings;
        _onGlobalEmergencyStop = onGlobalEmergencyStop;

        Flags |= ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        var style = themeManager.Current.Style;
        var bagWidth = (5 * style.InventoryCellSize) + (4 * style.InventoryCellGap);
        var fiveBagWidth = (5 * bagWidth) + (4 * style.InventoryQuadrantGap);
        Size = new Vector2(MathF.Max(1280f, fiveBagWidth + style.SidebarExpandedWidth + (100f * style.Scale)), 780);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(680, 460),
            MaximumSize = new Vector2(3840, 2160),
        };
    }

    public MaidNavSection ActiveSection
    {
        get => _activeSection;
        set => SetActiveSection(value);
    }

    public void NavigateTo(MaidNavSection section)
    {
        SetActiveSection(section);
        IsOpen = true;
    }

    public override void OnClose()
    {
        _organizerView.OnLeavingPlanner();
    }

    private void SetActiveSection(MaidNavSection section)
    {
        if (_activeSection == MaidNavSection.Organizer && section != MaidNavSection.Organizer)
        {
            _organizerView.OnLeavingPlanner();
        }

        _activeSection = section;
    }

    public void UpdateSummary(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        int advisoryCount,
        int saleCandidateCount)
    {
        _state = state;
        _plan = plan;
        _advisoryCount = advisoryCount;
        _saleCandidateCount = saleCandidateCount;
    }

    public override void PreDraw()
    {
        _activeThemeScope = _themeManager.PushWindowThemeScope();

        // On the organizer tab, prevent content-area drags (area select / item drag) from
        // moving the window. Title bar dragging remains available.
        var onOrganizer = _activeSection == MaidNavSection.Organizer;
        var mouse = ImGui.GetMousePos();
        var inTitleBar = _lastWindowSize.X > 0f
            && mouse.Y >= _lastWindowPos.Y
            && mouse.Y < (_lastWindowPos.Y + ImGui.GetFrameHeight() + (ImGui.GetStyle().WindowPadding.Y * 0.5f))
            && mouse.X >= _lastWindowPos.X
            && mouse.X <= (_lastWindowPos.X + _lastWindowSize.X);
        var gestureActive = _organizerState.IsBoxSelectCandidate
            || _organizerState.IsBoxSelecting
            || _organizerState.IsDragActive
            || _organizerState.DragCandidateSlotKey != null;

        var lockWindowMove = onOrganizer && !inTitleBar && (gestureActive || ImGui.IsMouseDown(ImGuiMouseButton.Left));

        if (lockWindowMove)
            Flags |= ImGuiWindowFlags.NoMove;
        else
            Flags &= ~ImGuiWindowFlags.NoMove;
    }

    public override void PostDraw()
    {
        _activeThemeScope?.Dispose();
        _activeThemeScope = null;
    }

    public override void Draw()
    {
        _themeManager.ApplyCurrentWindowFontScale();
        try
        {
            _lastWindowPos = ImGui.GetWindowPos();
            _lastWindowSize = ImGui.GetWindowSize();
            var theme = _themeManager.Current;
            var s = theme.Style;

            // 1. Top Desk Header Bar
            DrawDeskHeader(theme);
            MaidPanel.DrawLaceSeparator(theme);

            // 2. Body: Sidebar Navigation + Main Content Pane
            var footerHeight = (s.Density == MaidUiDensity.Compact ? 26f : 30f) * s.Scale;
            var totalWidth = ImGui.GetContentRegionAvail().X;
            var autoCollapse = totalWidth < (760f * s.Scale);
            var isCollapsed = autoCollapse || theme.Settings.SidebarCollapsed;
            var sidebarWidth = isCollapsed ? s.SidebarCollapsedWidth : s.SidebarExpandedWidth;

            using (var body = ImRaii.Child("##MainDeskBody", new Vector2(0, -footerHeight), false))
            {
                if (body)
                {
                    using (var sideBg = ImRaii.PushColor(ImGuiCol.ChildBg, theme.Palette.SidebarBg))
                    using (var sidePad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(0f, s.WindowPadding.Y)))
                    using (var sideSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(s.ItemSpacing.X, MathF.Max(2f, s.ItemSpacing.Y * 0.5f))))
                    using (var sidebar = ImRaii.Child("##MaidSidebar", new Vector2(sidebarWidth, 0), true))
                    {
                        if (sidebar)
                        {
                            DrawSidebarNavigation(isCollapsed, autoCollapse, theme);
                        }
                    }

                    ImGui.SameLine();

                    // The Organizer and Assignments workspaces manage their own internal scroll
                    // regions and should never expose an outer scrollbar around their sticky footers.
                    var contentFlags = _activeSection is MaidNavSection.Organizer or MaidNavSection.Assignments
                        ? ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                        : ImGuiWindowFlags.None;
                    using (var content = ImRaii.Child("##MaidContentArea", new Vector2(0, 0), false, contentFlags))
                    {
                        if (content)
                        {
                            DrawActiveSectionContent();
                        }
                    }
                }
            }

            // 3. Bottom Snapshot & Warning Status Strip
            DrawFooterStatusStrip(theme);
        }
        finally
        {
            _themeManager.ResetWindowFontScale();
        }
    }

    private void DrawDeskHeader(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (theme.ShowDecorations)
        {
            MaidIcon.Draw(FontAwesomeIcon.Moon, p.AccentPrimary);
            ImGui.SameLine(0, 6f * s.Scale);
        }

        ImGui.TextColored(p.TextPrimary, "Retainer Maid");

        // Global Stop pill right in top header whenever automated movement or NPC sale is running!
        if (_executionView.IsAutomatedRunning || _sellingView.IsNpcSaleRunning)
        {
            ImGui.SameLine(0, 14f * s.Scale);
            if (MaidButton.Danger(FontAwesomeIcon.Stop, "STOP", theme, id: "emergencyStop"))
            {
                _onGlobalEmergencyStop();
            }
        }

        // Right-aligned Character / World + Quick Theme Variant Toggle
        var charInfo = _state is not null && _state.CharacterContentId != 0
            ? $"{_state.CharacterName} @ {_state.HomeWorld}"
            : "Not Logged In";
        var isNight = theme.Settings.Variant == MaidThemeVariant.NightMaid;
        var themeToggleLabel = isNight ? "Night" : "Day";
        var themeToggleIcon = isNight ? FontAwesomeIcon.Moon : FontAwesomeIcon.Sun;

        var rightW = ImGui.CalcTextSize(charInfo).X + ImGui.CalcTextSize(themeToggleLabel).X + (56f * s.Scale);
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > rightW + 16f)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - rightW);
        }
        else
        {
            ImGui.SameLine();
        }

        ImGui.TextColored(p.AccentGold, charInfo);
        ImGui.SameLine(0, 8f * s.Scale);
        if (MaidButton.Small(themeToggleIcon, themeToggleLabel, theme, id: "quickTheme"))
        {
            var next = theme.Settings.Variant == MaidThemeVariant.NightMaid
                ? MaidThemeVariant.DayMaid
                : MaidThemeVariant.NightMaid;
            _themeManager.SetVariant(next);
            _onPersistSettings();
        }
    }

    private void DrawSidebarNavigation(bool isCollapsed, bool autoCollapse, MaidTheme theme)
    {
        var orgMoves = (_plan?.Layout.PhysicalMoveCount ?? 0) + (_plan?.Layout.ConsolidationCount ?? 0);
        var execOps = _organizerState.FreshExecutionPlan?.Plan.MoveGraph.Operations.Count ?? 0;

        if (MaidButton.NavItem("dashboard", FontAwesomeIcon.Gauge, "DASHBOARD", _activeSection == MaidNavSection.Dashboard, isCollapsed, theme))
        {
            SetActiveSection(MaidNavSection.Dashboard);
        }

        if (MaidButton.NavItem("organizer", FontAwesomeIcon.ThLarge, "PLANNER", _activeSection == MaidNavSection.Organizer, isCollapsed, theme, orgMoves > 0 ? orgMoves.ToString() : null))
        {
            SetActiveSection(MaidNavSection.Organizer);
        }

        if (MaidButton.NavItem("assignments", FontAwesomeIcon.Tasks, "ASSIGNMENTS", _activeSection == MaidNavSection.Assignments, isCollapsed, theme))
        {
            SetActiveSection(MaidNavSection.Assignments);
        }

        if (MaidButton.NavItem("advisor", FontAwesomeIcon.BookOpen, "ADVISOR", _activeSection == MaidNavSection.Advisor, isCollapsed, theme, _advisoryCount > 0 ? _advisoryCount.ToString() : null))
        {
            SetActiveSection(MaidNavSection.Advisor);
        }

        if (MaidButton.NavItem("execution", FontAwesomeIcon.Cog, "EXECUTION", _activeSection == MaidNavSection.Execution, isCollapsed, theme, execOps > 0 ? execOps.ToString() : null))
        {
            SetActiveSection(MaidNavSection.Execution);
        }

        if (MaidButton.NavItem("selling", FontAwesomeIcon.Coins, "SELLING", _activeSection == MaidNavSection.Selling, isCollapsed, theme, _saleCandidateCount > 0 ? _saleCandidateCount.ToString() : null))
        {
            SetActiveSection(MaidNavSection.Selling);
        }

        if (MaidButton.NavItem("settings", FontAwesomeIcon.SlidersH, "SETTINGS", _activeSection == MaidNavSection.Settings, isCollapsed, theme))
        {
            SetActiveSection(MaidNavSection.Settings);
        }

        if (!autoCollapse)
        {
            ImGui.Spacing();
            MaidPanel.DrawLaceSeparator(theme);
            if (MaidButton.Icon(
                    isCollapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronLeft,
                    theme,
                    "collapseNav",
                    isCollapsed ? "Expand navigation" : "Collapse navigation"))
            {
                theme.Settings.SidebarCollapsed = !theme.Settings.SidebarCollapsed;
                _onPersistSettings();
            }
        }

        if (!isCollapsed && theme.ShowSidebarMascot && _assets.TryGetFullbodySprite(out var fullbody) && fullbody is not null)
        {
            var s = theme.Style;
            var avail = ImGui.GetContentRegionAvail();
            if (avail.X > 20f && avail.Y > 60f * s.Scale)
            {
                var ratio = (float)fullbody.Width / MathF.Max(1, fullbody.Height);
                var maxHeight = avail.Y - (6f * s.Scale);
                var maxWidth = avail.X - (8f * s.Scale);
                var height = MathF.Min(maxHeight, maxWidth / ratio);
                var width = height * ratio;
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (avail.X - width) * 0.5f));
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, theme.SidebarMascotOpacity))
                {
                    ImGui.Image(fullbody.Handle, new Vector2(width, height));
                }
            }
        }

        _ = _organizerState;
    }

    private void DrawActiveSectionContent()
    {
        switch (_activeSection)
        {
            case MaidNavSection.Dashboard:
                _dashboardView.Draw();
                break;
            case MaidNavSection.Organizer:
                _organizerView.Draw();
                break;
            case MaidNavSection.Assignments:
                _assignmentsView.Draw();
                break;
            case MaidNavSection.Advisor:
                _advisorView.Draw();
                break;
            case MaidNavSection.Execution:
                _executionView.Draw();
                break;
            case MaidNavSection.Selling:
                _sellingView.Draw();
                break;
            case MaidNavSection.Settings:
                _settingsView.Draw();
                break;
        }
    }

    private void DrawFooterStatusStrip(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        ImGui.Separator();

        if (_state is null || _state.CharacterContentId == 0)
        {
            ImGui.TextColored(p.TextMuted, "No character loaded");
            if (ImGui.IsItemHovered())
            {
                using var tip = ImRaii.Tooltip();
                if (tip.Alive) ImGui.TextUnformatted("Commands: /rmaid, /rmaid plan, /rmaid dryrun, /rmaid guided, /rmaid auto, /rmaid sell, /rmaid settings");
            }
            return;
        }

        var supported = _state.Containers.Where(c => !c.Snapshot.ContainerId.StartsWith("unsupported:", StringComparison.Ordinal)).ToList();
        var fresh = supported.Count(c => c.Freshness == SnapshotFreshness.Fresh);
        var cached = supported.Count(c => c.Freshness == SnapshotFreshness.Cached);
        var stale = supported.Count(c => c.Freshness == SnapshotFreshness.Stale);

        StatusIndicator.DrawInline(MaidSemanticStatus.Fresh, $"{fresh} Fresh");
        ImGui.SameLine(0, 10f * s.Scale);
        StatusIndicator.DrawInline(MaidSemanticStatus.Cached, $"{cached} Cached");
        ImGui.SameLine(0, 10f * s.Scale);
        StatusIndicator.DrawInline(stale > 0 ? MaidSemanticStatus.Stale : MaidSemanticStatus.Unknown, $"{stale} Stale");
        ImGui.SameLine(0, 14f * s.Scale);
        ImGui.TextColored(p.TextMuted, $"Market: {_dashboardView.PriceFetchStatus}");

        var warnCount = (_plan?.Layout.Warnings.Count ?? 0) + (_plan?.SpaceBudget?.Issues.Count ?? 0);
        var rightText = $"Last scan: {_state.EvaluatedAtUtc:HH:mm:ss} UTC  •  {(warnCount == 0 ? "0 warnings" : $"{warnCount} notice(s)")}";
        var rw = ImGui.CalcTextSize(rightText).X;
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > rw + 12f)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - rw);
        }
        else
        {
            ImGui.SameLine();
        }

        var rightCol = (_plan?.SpaceBudget is { IsFeasible: false })
            ? MaidColors.StatusError
            : (warnCount > 0 ? MaidColors.StatusReview : p.TextSecondary);
        ImGui.TextColored(rightCol, rightText);
    }
}
