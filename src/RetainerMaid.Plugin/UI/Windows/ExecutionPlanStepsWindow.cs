using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.Services;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// Displays the high-level per-inventory macro steps for the current execution plan
/// (e.g. Go to Retainer A: deposit X items, grab Y items -> Go to Retainer B: ...).
/// </summary>
public sealed class ExecutionPlanStepsWindow : Window
{
    private readonly ThemeManager _theme;
    private readonly OrganizerState _organizerState;
    private readonly IMetadataService _metadataService;
    private readonly MaidAssetProvider _assets;
    private readonly IGameUiStepHighlightService _highlightService;
    private IDisposable? _scope;

    public ExecutionPlanStepsWindow(
        ThemeManager theme,
        OrganizerState organizerState,
        IMetadataService metadataService,
        MaidAssetProvider assets,
        IGameUiStepHighlightService highlightService)
        : base("Execution Plan Steps###RetainerMaidExecutionPlanSteps")
    {
        _theme = theme;
        _organizerState = organizerState;
        _metadataService = metadataService;
        _assets = assets;
        _highlightService = highlightService;
        Size = new Vector2(620, 560);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void Open() => IsOpen = true;

    public override void PreDraw() => _scope = _theme.PushWindowThemeScope();
    public override void PostDraw() { _scope?.Dispose(); _scope = null; }

    public override void Draw()
    {
        _theme.ApplyCurrentWindowFontScale();
        try
        {
            DrawContent(_theme.Current, isSidebarPane: false);
        }
        finally
        {
            _theme.ResetWindowFontScale();
        }
    }

    public void DrawPane(
        float height,
        Action onClose,
        CharacterInventoryState? overrideState = null,
        ReorganizationPlan? overridePlan = null,
        bool useOverridePlan = false,
        string? unavailableMessage = null)
    {
        var theme = _theme.Current;
        var p = theme.Palette;
        var s = theme.Style;

        using var pane = ImRaii.Child(
            "##ExecutionPlanStepsPane",
            new Vector2(0, height),
            true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!pane)
        {
            return;
        }

        // Header row: Title + Close X (matches PlannerWizardPanel)
        var rightEdge = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(p.TextPrimary, "Execution Plan Steps");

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

        if (MaidButton.Icon(FontAwesomeIcon.Times, theme, "closeExecutionSteps", "Close"))
        {
            onClose();
            return;
        }

        MaidPanel.DrawLaceSeparator(theme);
        DrawContent(theme, isSidebarPane: true, overrideState, overridePlan, useOverridePlan, unavailableMessage);
    }

    private void DrawContent(
        MaidTheme theme,
        bool isSidebarPane,
        CharacterInventoryState? overrideState = null,
        ReorganizationPlan? overridePlan = null,
        bool useOverridePlan = false,
        string? unavailableMessage = null)
    {
        var p = theme.Palette;
        var s = theme.Style;
        CharacterInventoryState? state;
        ReorganizationPlan? plan;
        var message = unavailableMessage;
        if (useOverridePlan)
        {
            state = overrideState;
            plan = overridePlan;
        }
        else
        {
            var calc = _organizerState.FreshExecutionPlan;
            if (calc is not null)
            {
                state = calc.InventoryState;
                plan = calc.Plan;
            }
            else
            {
                state = _organizerState.InventoryState;
                plan = null;
                message = _organizerState.ExecutionPlanStatus == ExecutionPlanStatus.Invalidated
                    ? (_organizerState.ExecutionPlanInvalidationReason
                        ?? "Planner changed. Execution was reset. Open the plan to calculate a new execution plan.")
                    : "No execution plan calculated yet. Open the plan to calculate it from the current planner state.";
            }
        }

        if (state is null || state.CharacterContentId == 0 || plan is null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, p.TextMuted);
            ImGui.TextWrapped(message ?? "No reorganization plan loaded. Scan containers and create a plan first.");
            ImGui.PopStyleColor();
            return;
        }

        if (!plan.IsComplete)
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.ExclamationTriangle,
                MaidColors.StatusReview,
                plan.HasUnresolvedLimbo
                    ? $"Resolve {plan.DecisionLimboSlotKeys.Count} stack(s) in Decision Limbo before viewing execution steps."
                    : $"Draft incomplete · {plan.UnassignedStackCount} stack(s) remaining.");
            return;
        }

        var isValid = plan.Validation.IsValid && plan.MoveGraph.IsFeasible;
        StatusIndicator.DrawBadge(
            isValid ? MaidSemanticStatus.Successful : MaidSemanticStatus.Error,
            theme,
            isValid ? "READY" : "BLOCKED");

        var steps = ExecutionPlanMacroStepsService.BuildSteps(state, plan.MoveGraph);
        var distinctContainers = steps.Select(x => x.ContainerId).Distinct(StringComparer.Ordinal).Count();
        var waveCount = steps.Count > 0 ? steps.Max(x => x.LastWaveIndex) + 1 : 0;

        var summaryText = $"{steps.Count} macro step(s)  ·  {distinctContainers} inventory stop(s)  ·  {plan.MoveGraph.Operations.Count} item op(s)  ·  {waveCount} wave(s)";
        if (isSidebarPane)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
            ImGui.TextWrapped(summaryText);
            ImGui.PopStyleColor();
        }
        else
        {
            ImGui.SameLine(0, 8f * s.Scale);
            ImGui.TextColored(p.TextSecondary, summaryText);
        }

        if (!isValid)
        {
            var err = plan.Validation.Errors.FirstOrDefault() ?? plan.MoveGraph.InfeasibilityReason;
            if (!string.IsNullOrWhiteSpace(err))
            {
                MaidIcon.DrawInline(FontAwesomeIcon.TimesCircle, MaidColors.StatusError, err);
            }
        }

        // Surface priority GC turn-in notice if present in move graph warnings
        var gcNotice = plan.MoveGraph.Warnings.FirstOrDefault(w =>
            w.Contains("Grand Company", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(gcNotice))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, p.AccentSecondary);
            ImGui.TextWrapped(gcNotice);
            ImGui.PopStyleColor();
        }

        if (_highlightService.ActiveHighlight is { } activeHighlight)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, p.AccentPrimary);
            ImGui.TextWrapped($"Highlighting: {activeHighlight.Label} (Purple = Grab, Green = Deposit)");
            ImGui.PopStyleColor();
            if (MaidButton.Small("Clear Highlight##clearStepHighlight", theme))
            {
                _highlightService.Clear();
            }
        }

        MaidPanel.DrawLaceSeparator(theme);

        if (steps.Count == 0 && isValid)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, MaidColors.StatusSuccess);
            ImGui.TextWrapped("No movement steps needed — all items are already in their target inventories.");
            ImGui.PopStyleColor();
            return;
        }

        var containerNames = state.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal);

        using var scroll = ImRaii.Child("##ExecMacroStepsScroll", new Vector2(0, -1), false);
        if (!scroll)
        {
            return;
        }

        foreach (var step in steps)
        {
            using var idScope = ImRaii.PushId(step.StepNumber);
            using (var panel = MaidPanel.BeginSubtlePanel($"##MacroStepCard_{step.StepNumber}", theme, Vector2.Zero, border: true))
            {
                // Step badge + Container icon + Name + Wave tag
                MaidBadge.Draw(FontAwesomeIcon.ListOl, $"Step {step.StepNumber}", p.AccentPrimary, theme);
                ImGui.SameLine(0, 8f * s.Scale);

                var containerIcon = step.ContainerType switch
                {
                    ContainerType.Retainer => FontAwesomeIcon.UserTie,
                    ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => FontAwesomeIcon.Suitcase,
                    ContainerType.ArmouryChest => FontAwesomeIcon.ShieldAlt,
                    _ => FontAwesomeIcon.Briefcase,
                };
                MaidIcon.DrawInline(containerIcon, p.TextPrimary, step.ContainerName);

                ImGui.SameLine(0, 6f * s.Scale);
                var waveLabel = step.FirstWaveIndex == step.LastWaveIndex
                    ? $"Wave {step.FirstWaveIndex + 1}"
                    : $"Waves {step.FirstWaveIndex + 1}–{step.LastWaveIndex + 1}";
                ImGui.TextColored(p.TextMuted, $"({waveLabel})");

                var drewTag = false;
                if (step.IncludesGcTurnIn)
                {
                    if (!isSidebarPane) ImGui.SameLine(0, 6f * s.Scale);
                    MaidBadge.Draw(FontAwesomeIcon.Coins, "GC Turn-In", MaidColors.DiffNpcSale, theme);
                    drewTag = true;
                }

                if (step.IncludesTemporaryParking)
                {
                    if (!isSidebarPane || drewTag) ImGui.SameLine(0, 6f * s.Scale);
                    MaidBadge.Draw(FontAwesomeIcon.ExchangeAlt, "Temp Parking", MaidColors.StatusReview, theme);
                    drewTag = true;
                }

                // Highlight Step toggle button
                var stepReq = StepHighlightRequest.FromMacroStep(state, step);
                var isStepHighlighted = _highlightService.IsHighlighted(stepReq.Key);
                if (!isSidebarPane || drewTag)
                {
                    ImGui.SameLine(0, 8f * s.Scale);
                }
                if (MaidButton.Small(
                    FontAwesomeIcon.Highlighter,
                    isStepHighlighted ? "Highlighting (Clear)" : "Highlight Step",
                    theme,
                    active: isStepHighlighted,
                    id: $"highlightStep_{step.StepNumber}"))
                {
                    _highlightService.Toggle(stepReq);
                }

                // Macro action summary line
                ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
                ImGui.TextWrapped(step.Summary);
                ImGui.PopStyleColor();

                // Compact count pills
                var drewPill = false;
                if (step.ConsolidateCount > 0)
                {
                    MaidBadge.Draw(FontAwesomeIcon.Compress, $"Merge {step.ConsolidateCount}", MaidColors.DiffConsolidation, theme);
                    drewPill = true;
                }
                if (step.DepositCount > 0)
                {
                    if (drewPill) ImGui.SameLine(0, 6f * s.Scale);
                    MaidBadge.Draw(FontAwesomeIcon.ArrowDown, $"Deposit {step.DepositCount}", MaidColors.StatusFresh, theme);
                    drewPill = true;
                }
                if (step.GrabCount > 0)
                {
                    if (drewPill) ImGui.SameLine(0, 6f * s.Scale);
                    MaidBadge.Draw(FontAwesomeIcon.ArrowUp, $"Grab {step.GrabCount}", p.AccentSecondary, theme);
                }

                // Optional collapsible item breakdown
                if (ImGui.TreeNode($"Show items ({step.TotalOperations})##stepOps_{step.StepNumber}"))
                {
                    var playerId = state.Containers
                        .Select(c => c.Snapshot)
                        .FirstOrDefault(c => c.Type == ContainerType.PlayerInventory)
                        ?.ContainerId ?? "player:inventory";

                    foreach (var op in step.Operations)
                    {
                        var meta = _metadataService.GetItemMetadata(op.ItemId);
                        var itemName = meta?.Name ?? $"Item #{op.ItemId}";
                        var verb = op.SourceContainerId == op.DestinationContainerId
                            ? "Merge"
                            : string.Equals(op.SourceContainerId, playerId, StringComparison.Ordinal)
                                ? "Deposit"
                                : "Grab";

                        if (meta is not null && _assets.TryGetItemIcon(meta.IconId, isHq: false, out var tex) && tex is not null)
                        {
                            ImGui.Image(tex.Handle, new Vector2(s.SmallIconSize, s.SmallIconSize));
                            ImGui.SameLine(0, 5f * s.Scale);
                        }

                        var srcName = containerNames.GetValueOrDefault(op.SourceContainerId, op.SourceContainerId);
                        var dstName = containerNames.GetValueOrDefault(op.DestinationContainerId, op.DestinationContainerId);
                        if (isSidebarPane)
                        {
                            ImGui.PushStyleColor(ImGuiCol.Text, p.TextPrimary);
                            ImGui.TextWrapped($"{verb}: {itemName} ×{op.Quantity}");
                            ImGui.PopStyleColor();
                            ImGui.PushStyleColor(ImGuiCol.Text, p.TextMuted);
                            ImGui.TextWrapped($"   {srcName} → {dstName}");
                            ImGui.PopStyleColor();
                        }
                        else
                        {
                            ImGui.TextColored(p.TextPrimary, $"{verb}: {itemName} ×{op.Quantity}");
                            ImGui.SameLine(0, 8f * s.Scale);
                            ImGui.TextColored(p.TextMuted, $"{srcName} → {dstName}");
                        }
                    }

                    ImGui.TreePop();
                }
            }

            ImGui.Dummy(new Vector2(0, 4f * s.Scale));
        }

        if (!plan.MoveGraph.IsFeasible)
        {
            DrawDeadlockCard(plan.MoveGraph, steps.Count, theme);
        }
    }

    private static void DrawDeadlockCard(MoveGraph moveGraph, int completedStepCount, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var deadlock = moveGraph.Deadlock;

        using var borderCol = ImRaii.PushColor(ImGuiCol.Border, MaidColors.StatusError);
        using var panel = MaidPanel.BeginSubtlePanel("##ExecDeadlockCard", theme, Vector2.Zero, border: true);

        MaidBadge.Draw(FontAwesomeIcon.ExclamationTriangle, "DEADLOCK", MaidColors.StatusError, theme);
        ImGui.SameLine(0, 8f * s.Scale);
        var stallLabel = completedStepCount == 0
            ? $"Stalled before Step 1 (Wave {(deadlock?.StalledAtWaveIndex ?? 0) + 1})"
            : $"Stalled after Step {completedStepCount} (Wave {(deadlock?.StalledAtWaveIndex ?? 0) + 1})";
        ImGui.TextColored(MaidColors.StatusError, stallLabel);

        var reason = deadlock?.Reason ?? moveGraph.InfeasibilityReason ?? "Execution cannot proceed due to a capacity deadlock.";
        ImGui.PushStyleColor(ImGuiCol.Text, p.TextPrimary);
        ImGui.TextWrapped(reason);
        ImGui.PopStyleColor();

        if (deadlock is null)
        {
            return;
        }

        ImGui.Spacing();
        ImGui.TextColored(
            p.TextSecondary,
            $"Player Inventory at deadlock: {deadlock.PlayerFreeSlotsAtDeadlock} free slot(s)  ·  {deadlock.PlayerStagedItemsAtDeadlock} staged item(s) waiting to deposit");

        if (deadlock.BlockedTransfers.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextPrimary, "Blocked transfers:");
            foreach (var transfer in deadlock.BlockedTransfers)
            {
                var srcLabel = transfer.IsStagedInPlayer
                    ? $"{transfer.SourceContainerName} (staged)"
                    : transfer.SourceContainerName;
                var itemLabel = transfer.ItemCount == 1 ? "1 item" : $"{transfer.ItemCount} items";
                MaidIcon.DrawInline(
                    FontAwesomeIcon.Ban,
                    MaidColors.StatusError,
                    $"{srcLabel} → {transfer.DestinationContainerName}: {itemLabel} blocked");
            }
        }

        if (deadlock.InvolvedContainers.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextPrimary, "Involved inventories at stall point:");
            foreach (var container in deadlock.InvolvedContainers)
            {
                var isFull = container.FreeSlots <= 0;
                var statusColor = isFull ? MaidColors.StatusError : p.TextSecondary;
                var statusText = isFull
                    ? $"{container.ContainerName}: {container.OccupiedSlots}/{container.Capacity} (FULL)"
                    : $"{container.ContainerName}: {container.OccupiedSlots}/{container.Capacity} ({container.FreeSlots} free)";
                MaidIcon.DrawInline(
                    isFull ? FontAwesomeIcon.TimesCircle : FontAwesomeIcon.CheckCircle,
                    statusColor,
                    statusText);
            }
        }
    }
}
