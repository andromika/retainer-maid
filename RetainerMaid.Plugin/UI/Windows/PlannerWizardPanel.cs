using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

public enum SmartPlannerMode
{
    Organizer = 0,
    ReduceRetainers = 1,
}

public sealed class PlannerWizardPanel
{
    public bool IsOpen { get; private set; }
    public SmartPlannerMode Mode { get; private set; } = SmartPlannerMode.Organizer;

    private int _retainerCount = 2;
    private bool _keepExceedingInNextUnlockableRetainer = true;
    private PremiumSaddlebagReductionMode _premiumSaddlebagMode = PremiumSaddlebagReductionMode.Excluded;
    private readonly Dictionary<string, HashSet<StorageGroup>> _groups = new(StringComparer.Ordinal);
    private PlannerWizardSuggestion? _suggestion;
    private bool _chooseTypes;

    public static string ModeDisplayName(SmartPlannerMode mode) => mode switch
    {
        SmartPlannerMode.ReduceRetainers => "Reduce Retainers",
        _ => "Organizer",
    };

    public void Toggle(OrganizerState state)
    {
        IsOpen = !IsOpen;
        if (!IsOpen)
        {
            state.SetWizardNonMainContainers(null);
        }
    }

    public void SelectModeAndOpen(SmartPlannerMode mode, OrganizerState state)
    {
        if (Mode != mode)
        {
            Mode = mode;
            state.SetWizardNonMainContainers(null);
        }

        IsOpen = true;
    }

    public void Close(OrganizerState state)
    {
        IsOpen = false;
        state.SetWizardNonMainContainers(null);
    }

    public void OnLeavingPlanner(OrganizerState state)
    {
        state.SetWizardNonMainContainers(null);
    }

    public void RunAction(
        DesiredLayoutService planner,
        OrganizerState state,
        Action onRecalculatePlan,
        Action publish)
    {
        if (Mode == SmartPlannerMode.Organizer)
        {
            if (!state.IsOrganizing)
            {
                onRecalculatePlan();
            }

            return;
        }

        var inventories = planner.PlannerInventories;
        var retainers = PlannerWizard.OrderRetainersByRegistrationOrder(inventories);
        if (retainers.Count < 2)
        {
            state.SetFeedback("At least two available retainers are required to reduce retainers.", isError: true);
            return;
        }

        _retainerCount = Math.Clamp(_retainerCount, 2, retainers.Count);
        _premiumSaddlebagMode = PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, _retainerCount);

        var suggestion = _suggestion ?? planner.SuggestWizardPlan(
            PlannerWizardGoal.ReduceRetainers,
            _groups,
            new ReduceRetainersOptions(
                _retainerCount,
                _keepExceedingInNextUnlockableRetainer,
                _premiumSaddlebagMode));

        if (suggestion is null)
        {
            state.SetFeedback("Unable to generate a Reduce Retainers plan for the current snapshot.", isError: true);
            return;
        }

        ApplySuggestion(planner, state, suggestion, publish);
    }

    private void ApplySuggestion(
        DesiredLayoutService planner,
        OrganizerState state,
        PlannerWizardSuggestion suggestion,
        Action publish)
    {
        var limboKeys = suggestion.UnassignedKeys.Count > 0
            ? suggestion.UnassignedKeys
            : null;
        var result = planner.ApplyPlannerAssignments(
            suggestion.Destinations,
            DateTimeOffset.UtcNow,
            limboSlotKeys: limboKeys,
            nonMainContainerIds: suggestion.NonMainContainerIds);
        state.SetFeedback(result.Message, !result.Accepted);
        if (result.Accepted)
        {
            state.SetWizardNonMainContainers(null);
            publish();
            IsOpen = false;
            _suggestion = null;
        }
    }

    public void DrawPane(
        float height,
        DesiredLayoutService planner,
        OrganizerState state,
        MaidTheme theme,
        Action onRecalculatePlan,
        Action onOpenOrganizationPreferences,
        Action publish)
    {
        if (!IsOpen)
        {
            state.SetWizardNonMainContainers(null);
            return;
        }

        var p = theme.Palette;
        var s = theme.Style;

        using var pane = ImRaii.Child(
            "##SmartPlannerPane",
            new Vector2(0, height),
            true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!pane)
        {
            return;
        }

        // Header row: Title + Close X
        var rightEdge = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(p.TextPrimary, $"Smart Planner · {ModeDisplayName(Mode)}");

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

        if (MaidButton.Icon(FontAwesomeIcon.Times, theme, "closeSmartPlanner", "Close"))
        {
            Close(state);
            return;
        }

        MaidPanel.DrawLaceSeparator(theme);

        // Measure footer height so scroll region fills exact remaining vertical space.
        // Reserve separator + confirm button + spacing with a small safety margin to avoid
        // a clipped footer / unnecessary scrollbar in the pane.
        var sepHeight = (theme.ShowDecorations ? 10f : 4f) * s.Scale;
        var confirmBtnHeight = MathF.Max(
            MaidButton.MinButtonHeight * s.Scale,
            ImGui.GetFrameHeightWithSpacing());
        var footerReserve = sepHeight + confirmBtnHeight + (5f * s.ItemSpacing.Y) + (12f * s.Scale);

        var inventories = planner.PlannerInventories;
        var retainers = PlannerWizard.OrderRetainersByRegistrationOrder(inventories);

        using (var scroll = ImRaii.Child("##SmartPlannerScroll", new Vector2(0, -footerReserve), false))
        {
            if (scroll)
            {
                if (Mode == SmartPlannerMode.Organizer)
                {
                    state.SetWizardNonMainContainers(null);
                    DrawOrganizerContent(theme, onOpenOrganizationPreferences);
                }
                else
                {
                    DrawReduceRetainersContent(planner, state, theme, inventories, retainers);
                }
            }
        }

        // Footer: separator + Confirm and Apply to Planner
        MaidPanel.DrawLaceSeparator(theme);
        var confirmSize = new Vector2(MathF.Max(60f * s.Scale, ImGui.GetContentRegionAvail().X), 0);

        if (Mode == SmartPlannerMode.Organizer)
        {
            var isOrganizing = state.IsOrganizing;
            using (ImRaii.Disabled(isOrganizing))
            {
                if (MaidButton.Primary(
                        isOrganizing ? "Organizing..." : "Confirm and Apply to Planner",
                        theme,
                        confirmSize))
                {
                    onRecalculatePlan();
                }
            }
        }
        else
        {
            var canConfirm = retainers.Count >= 2 && _suggestion is not null;
            using (ImRaii.Disabled(!canConfirm))
            {
                if (MaidButton.Primary("Confirm and Apply to Planner", theme, confirmSize)
                    && _suggestion is not null)
                {
                    ApplySuggestion(planner, state, _suggestion, publish);
                }
            }

            if (!canConfirm && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                using var tip = ImRaii.Tooltip();
                if (tip.Alive)
                {
                    ImGui.TextUnformatted(
                        retainers.Count < 2
                            ? "At least two available retainers are required."
                            : "Preview suggestions first before applying to the planner.");
                }
            }
        }
    }

    private static void DrawOrganizerContent(MaidTheme theme, Action onOpenOrganizationPreferences)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;

        ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
        ImGui.TextWrapped("Automatically arranges unlocked stacks across your available compartments using your configured compartment roles, capacity reserves, and curated rules.");
        ImGui.PopStyleColor();

        ImGui.Spacing();
        if (DrawLink("Organization preferences", theme, s))
        {
            onOpenOrganizationPreferences();
        }
    }

    private static bool DrawLink(string label, MaidTheme theme, float scale)
    {
        var p = theme.Palette;
        var startPos = ImGui.GetCursorScreenPos();
        var iconSize = MaidIcon.CalcSize(FontAwesomeIcon.SlidersH);
        var gap = 5f * scale;
        var textSize = ImGui.CalcTextSize(label);
        var totalSize = new Vector2(iconSize.X + gap + textSize.X, MathF.Max(iconSize.Y, textSize.Y));

        var clicked = ImGui.InvisibleButton($"##link_{label}", totalSize);
        var hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        var color = hovered ? p.AccentPrimaryHover : p.AccentPrimary;
        var drawList = ImGui.GetWindowDrawList();
        var iconPos = new Vector2(startPos.X, startPos.Y + ((totalSize.Y - iconSize.Y) * 0.5f));
        var textPos = new Vector2(startPos.X + iconSize.X + gap, startPos.Y + ((totalSize.Y - textSize.Y) * 0.5f));
        MaidIcon.DrawAt(drawList, iconPos, FontAwesomeIcon.SlidersH, color);
        drawList.AddText(textPos, MaidColors.ToU32(color), label);
        drawList.AddLine(
            new Vector2(textPos.X, textPos.Y + textSize.Y),
            new Vector2(textPos.X + textSize.X, textPos.Y + textSize.Y),
            MaidColors.ToU32(color),
            1f);
        return clicked;
    }

    private void DrawReduceRetainersContent(
        DesiredLayoutService planner,
        OrganizerState state,
        MaidTheme theme,
        IReadOnlyList<ContainerSnapshot> inventories,
        IReadOnlyList<ContainerSnapshot> retainers)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (retainers.Count < 2)
        {
            state.SetWizardNonMainContainers(null);
            _suggestion = null;
            ImGui.TextWrapped("At least two available retainers are required for this goal.");
            return;
        }

        var hasPremiumSaddlebag = inventories.Any(c => c.Type == ContainerType.PremiumSaddlebag);

        ImGui.SetNextItemWidth(110f * s.Scale);
        if (ImGui.InputInt("Retainers to keep", ref _retainerCount))
        {
            _retainerCount = Math.Clamp(_retainerCount, 2, retainers.Count);
            _premiumSaddlebagMode = PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, _retainerCount);
            _chooseTypes = false;
            _suggestion = null;
        }

        var clampedCount = Math.Clamp(_retainerCount, 2, retainers.Count);
        var normalizedMode = PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, clampedCount);
        if (clampedCount != _retainerCount || normalizedMode != _premiumSaddlebagMode)
        {
            _retainerCount = clampedCount;
            _premiumSaddlebagMode = normalizedMode;
            _suggestion = null;
        }

        var reductionSelection = PlannerWizard.SelectRetainersForReduction(inventories, _retainerCount);
        var keptRetainerIds = reductionSelection.KeptRetainers
            .Select(c => c.ContainerId)
            .ToHashSet(StringComparer.Ordinal);

        ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
        ImGui.TextWrapped($"Retainers to keep (oldest registered): {string.Join(", ", reductionSelection.KeptRetainers.Select(c => c.DisplayName))}");
        ImGui.PopStyleColor();

        var nextRetainer = reductionSelection.NextUnlockableRetainer;
        var offloadRetainerCount = reductionSelection.OffloadRetainers?.Count ?? 0;
        var nextLabel = nextRetainer is not null
            ? offloadRetainerCount > 1
                ? $"Keep exceeding items in dropped retainers (starting with {nextRetainer.DisplayName})"
                : $"Keep exceeding items in next unlockable retainer ({nextRetainer.DisplayName})"
            : "Keep exceeding items in next unlockable retainer (all retainers kept)";
        if (WrappedCheckbox("keepExceeding", nextLabel, ref _keepExceedingInNextUnlockableRetainer, disabled: nextRetainer is null))
        {
            _suggestion = null;
        }

        if (_keepExceedingInNextUnlockableRetainer && nextRetainer is not null)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
            ImGui.PushStyleColor(ImGuiCol.Text, p.TextMuted);
            ImGui.TextWrapped("Notice: Exceeding items fill the next unlockable retainer first and may bleed into other available dropped retainers in registration order. They will be unretrievable while those retainer subscriptions are inactive, but never lost.");
            ImGui.PopStyleColor();
        }

        var canKeepPremiumActive = hasPremiumSaddlebag && _retainerCount >= 3;
        var keepPremiumActive = _premiumSaddlebagMode == PremiumSaddlebagReductionMode.KeepActive;
        if (WrappedCheckbox("keepPremiumActive", "Keep Premium Saddlebag considered as active (3+ retainers)", ref keepPremiumActive, disabled: !canKeepPremiumActive))
        {
            _premiumSaddlebagMode = keepPremiumActive
                ? PremiumSaddlebagReductionMode.KeepActive
                : PremiumSaddlebagReductionMode.Excluded;
            _suggestion = null;
        }

        var offloadPremium = _premiumSaddlebagMode == PremiumSaddlebagReductionMode.OffloadArchive;
        if (WrappedCheckbox("offloadPremium", "Use Premium Saddlebag as offloading area for items not needed soon", ref offloadPremium, disabled: !hasPremiumSaddlebag))
        {
            _premiumSaddlebagMode = offloadPremium
                ? PremiumSaddlebagReductionMode.OffloadArchive
                : PremiumSaddlebagReductionMode.Excluded;
            _suggestion = null;
        }

        if (offloadPremium && hasPremiumSaddlebag)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
            ImGui.PushStyleColor(ImGuiCol.Text, p.TextMuted);
            ImGui.TextWrapped("Notice: Items offloaded to the Premium Saddlebag will be unretrievable while the Companion App subscription is not active, but they will never be lost.");
            ImGui.PopStyleColor();
        }
        else if (!hasPremiumSaddlebag)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
            ImGui.PushStyleColor(ImGuiCol.Text, p.TextMuted);
            ImGui.TextWrapped("Premium Saddlebag is not available in the current snapshot.");
            ImGui.PopStyleColor();
        }

        var previewNonMain = PlannerWizard.ComputeNonMainContainerIds(
            inventories,
            new ReduceRetainersOptions(
                _retainerCount,
                _keepExceedingInNextUnlockableRetainer,
                PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, _retainerCount)));
        state.SetWizardNonMainContainers(previewNonMain);

        ImGui.Spacing();
        if (MaidButton.Secondary(_chooseTypes ? "Hide item types" : "Choose item types per inventory", theme))
        {
            _chooseTypes = !_chooseTypes;
        }

        if (_chooseTypes)
        {
            ImGui.TextWrapped("Select the storage groups each inventory should receive. Unmatched items stay in place when space allows.");
            using var groupsScroll = ImRaii.Child("##WizardGroups", new Vector2(0, 180f * s.Scale), true);
            if (groupsScroll)
            {
                foreach (var c in inventories.Where(c =>
                    c.Type == ContainerType.Retainer
                        ? keptRetainerIds.Contains(c.ContainerId)
                        : c.Type != ContainerType.PremiumSaddlebag
                          || (_premiumSaddlebagMode == PremiumSaddlebagReductionMode.KeepActive && _retainerCount >= 3)))
                {
                    if (!_groups.TryGetValue(c.ContainerId, out var selected))
                    {
                        _groups[c.ContainerId] = selected = [];
                    }

                    using var id = ImRaii.PushId(c.ContainerId);
                    ImGui.SetNextItemWidth(-1);
                    using var combo = ImRaii.Combo("##groups", $"{c.DisplayName} ({selected.Count} groups)");
                    if (!combo)
                    {
                        continue;
                    }

                    foreach (var group in Enum.GetValues<StorageGroup>())
                    {
                        var chosen = selected.Contains(group);
                        if (ImGui.Checkbox(StorageGroupResolver.DisplayName(group), ref chosen))
                        {
                            if (chosen) selected.Add(group);
                            else selected.Remove(group);
                            _suggestion = null;
                        }
                    }
                }
            }
        }

        ImGui.Spacing();
        if (MaidButton.Secondary("Preview suggestions", theme))
        {
            var reduceOptions = new ReduceRetainersOptions(
                _retainerCount,
                _keepExceedingInNextUnlockableRetainer,
                PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, _retainerCount));
            _suggestion = planner.SuggestWizardPlan(PlannerWizardGoal.ReduceRetainers, _groups, reduceOptions);
        }

        if (_suggestion is null)
        {
            return;
        }

        ImGui.Spacing();
        ImGui.TextWrapped($"{_suggestion.Destinations.Count} assigned stacks · {_suggestion.UnassignedKeys.Count} unassigned · {_suggestion.TrashReviewKeys.Count} potential trash stacks");
        if (_suggestion.UnassignedKeys.Count > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, MaidColors.StatusReview);
            ImGui.TextWrapped($"{_suggestion.UnassignedKeys.Count} leftover stack(s) could not fit and will be placed in the Planner's Decision Limbo Area to resolve.");
            ImGui.PopStyleColor();
        }

        var containerRank = inventories
            .Select((c, idx) => (c.ContainerId, idx))
            .ToDictionary(x => x.ContainerId, x => x.idx, StringComparer.Ordinal);
        foreach (var group in _suggestion.Destinations.Values
                     .GroupBy(id => id)
                     .OrderBy(g => containerRank.TryGetValue(g.Key, out var idx) ? idx : int.MaxValue)
                     .ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var displayName = inventories.FirstOrDefault(c => c.ContainerId == group.Key)?.DisplayName ?? group.Key;
            var suffix = string.Equals(group.Key, _suggestion.NextUnlockableRetainerId, StringComparison.Ordinal)
                ? " (next unlockable · overflow)"
                : _suggestion.OffloadRetainerIds?.Contains(group.Key, StringComparer.Ordinal) == true
                    ? " (offload retainer · overflow)"
                    : string.Equals(group.Key, _suggestion.OffloadPremiumSaddlebagId, StringComparison.Ordinal)
                        ? " (offload archive)"
                        : string.Empty;
            ImGui.TextWrapped($"{displayName}{suffix} · {group.Count()} stacks");
        }
    }

    private static bool WrappedCheckbox(string id, string label, ref bool value, bool disabled)
    {
        using var dis = ImRaii.Disabled(disabled);
        var changed = ImGui.Checkbox($"##{id}", ref value);
        ImGui.SameLine();
        ImGui.TextWrapped(label);
        if (!disabled && ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            value = !value;
            changed = true;
        }

        return changed;
    }
}
