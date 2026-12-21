using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

public sealed class PlannerWizardPanel
{
    public bool IsOpen { get; set; }
    private PlannerWizardGoal _goal;
    private int _retainerCount = 2;
    private bool _keepExceedingInNextUnlockableRetainer = true;
    private PremiumSaddlebagReductionMode _premiumSaddlebagMode = PremiumSaddlebagReductionMode.Excluded;
    private readonly Dictionary<string, HashSet<StorageGroup>> _groups = new(StringComparer.Ordinal);
    private PlannerWizardSuggestion? _suggestion;
    private bool _chooseTypes;

    public void Draw(DesiredLayoutService planner, OrganizerState state, MaidTheme theme, Action publish)
    {
        if (!IsOpen)
        {
            state.SetWizardNonMainContainers(null);
            return;
        }
        using var panel = MaidPanel.BeginSubtlePanel("##PlannerWizard", theme, Vector2.Zero, border: true);
        ImGui.TextColored(theme.Palette.TextPrimary, "Planning wizard");
        var goals = new[] { "Organize items", "Reduce retainers", "Review trash" };
        var goalIndex = (int)_goal;
        if (ImGui.Combo("Goal", ref goalIndex, goals, goals.Length))
        {
            _goal = (PlannerWizardGoal)goalIndex;
            _chooseTypes = false;
            _suggestion = null;
        }
        var inventories = planner.PlannerInventories;
        var retainers = PlannerWizard.OrderRetainersByRegistrationOrder(inventories);
        var hasPremiumSaddlebag = inventories.Any(c => c.Type == ContainerType.PremiumSaddlebag);
        RetainerReductionSelection? reductionSelection = null;
        HashSet<string>? keptRetainerIds = null;

        if (_goal == PlannerWizardGoal.ReduceRetainers)
        {
            if (retainers.Count < 2)
            {
                state.SetWizardNonMainContainers(null);
                ImGui.TextWrapped("At least two available retainers are required for this goal.");
                return;
            }
            if (ImGui.InputInt("Retainers to keep", ref _retainerCount))
            {
                _retainerCount = Math.Clamp(_retainerCount, 2, retainers.Count);
                _premiumSaddlebagMode = PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, _retainerCount);
                _chooseTypes = false;
                _suggestion = null;
            }
            _retainerCount = Math.Clamp(_retainerCount, 2, retainers.Count);
            _premiumSaddlebagMode = PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, _retainerCount);

            reductionSelection = PlannerWizard.SelectRetainersForReduction(inventories, _retainerCount);
            keptRetainerIds = reductionSelection.KeptRetainers
                .Select(c => c.ContainerId)
                .ToHashSet(StringComparer.Ordinal);

            ImGui.TextColored(theme.Palette.TextSecondary,
                $"Retainers to keep (oldest registered): {string.Join(", ", reductionSelection.KeptRetainers.Select(c => c.DisplayName))}");

            var nextRetainer = reductionSelection.NextUnlockableRetainer;
            var offloadRetainerCount = reductionSelection.OffloadRetainers?.Count ?? 0;
            var nextLabel = nextRetainer is not null
                ? offloadRetainerCount > 1
                    ? $"Keep exceeding items in dropped retainers (starting with {nextRetainer.DisplayName})"
                    : $"Keep exceeding items in next unlockable retainer ({nextRetainer.DisplayName})"
                : "Keep exceeding items in next unlockable retainer (all retainers kept)";
            using (ImRaii.Disabled(nextRetainer is null))
            {
                if (ImGui.Checkbox(nextLabel, ref _keepExceedingInNextUnlockableRetainer))
                {
                    _suggestion = null;
                }
            }
            if (_keepExceedingInNextUnlockableRetainer && nextRetainer is not null)
            {
                ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
                ImGui.PushStyleColor(ImGuiCol.Text, theme.Palette.TextMuted);
                ImGui.TextWrapped("Notice: Exceeding items fill the next unlockable retainer first and may bleed into other available dropped retainers in registration order. They will be unretrievable while those retainer subscriptions are inactive, but never lost.");
                ImGui.PopStyleColor();
            }

            var canKeepPremiumActive = hasPremiumSaddlebag && _retainerCount >= 3;
            var keepPremiumActive = _premiumSaddlebagMode == PremiumSaddlebagReductionMode.KeepActive;
            using (ImRaii.Disabled(!canKeepPremiumActive))
            {
                if (ImGui.Checkbox("Keep Premium Saddlebag considered as active (3+ retainers)", ref keepPremiumActive))
                {
                    _premiumSaddlebagMode = keepPremiumActive
                        ? PremiumSaddlebagReductionMode.KeepActive
                        : PremiumSaddlebagReductionMode.Excluded;
                    _suggestion = null;
                }
            }

            var offloadPremium = _premiumSaddlebagMode == PremiumSaddlebagReductionMode.OffloadArchive;
            using (ImRaii.Disabled(!hasPremiumSaddlebag))
            {
                if (ImGui.Checkbox("Use Premium Saddlebag as offloading area for items not needed soon", ref offloadPremium))
                {
                    _premiumSaddlebagMode = offloadPremium
                        ? PremiumSaddlebagReductionMode.OffloadArchive
                        : PremiumSaddlebagReductionMode.Excluded;
                    _suggestion = null;
                }
            }
            if (offloadPremium && hasPremiumSaddlebag)
            {
                ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
                ImGui.PushStyleColor(ImGuiCol.Text, theme.Palette.TextMuted);
                ImGui.TextWrapped("Notice: Items offloaded to the Premium Saddlebag will be unretrievable while the Companion App subscription is not active, but they will never be lost.");
                ImGui.PopStyleColor();
            }
            else if (!hasPremiumSaddlebag)
            {
                ImGui.SetCursorPosX(ImGui.GetCursorStartPos().X);
                ImGui.PushStyleColor(ImGuiCol.Text, theme.Palette.TextMuted);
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
        }
        else
        {
            state.SetWizardNonMainContainers(null);
        }
        if (_goal != PlannerWizardGoal.ReviewTrash && MaidButton.Secondary(_chooseTypes ? "Hide item types" : "Choose item types per inventory", theme))
            _chooseTypes = !_chooseTypes;
        if (_chooseTypes && _goal != PlannerWizardGoal.ReviewTrash)
        {
            ImGui.TextWrapped("Select the storage groups each inventory should receive. Unmatched items stay in place when space allows.");
            using var scroll = ImRaii.Child("##WizardGroups", new Vector2(0, 180f * theme.Style.Scale), true);
            if (scroll)
                foreach (var c in inventories.Where(c =>
                    _goal != PlannerWizardGoal.ReduceRetainers
                    || (c.Type == ContainerType.Retainer
                        ? keptRetainerIds?.Contains(c.ContainerId) == true
                        : c.Type != ContainerType.PremiumSaddlebag
                          || (_premiumSaddlebagMode == PremiumSaddlebagReductionMode.KeepActive && _retainerCount >= 3))))
                {
                    if (!_groups.TryGetValue(c.ContainerId, out var selected)) _groups[c.ContainerId] = selected = [];
                    using var id = ImRaii.PushId(c.ContainerId);
                    using var combo = ImRaii.Combo("##groups", $"{c.DisplayName} ({selected.Count} groups)");
                    if (!combo) continue;
                    foreach (var group in Enum.GetValues<StorageGroup>())
                    {
                        var chosen = selected.Contains(group);
                        if (ImGui.Checkbox(StorageGroupResolver.DisplayName(group), ref chosen))
                        {
                            if (chosen) selected.Add(group); else selected.Remove(group);
                            _suggestion = null;
                        }
                    }
                }
        }
        if (MaidButton.Primary("Preview suggestions", theme))
        {
            var reduceOptions = _goal == PlannerWizardGoal.ReduceRetainers
                ? new ReduceRetainersOptions(
                    _retainerCount,
                    _keepExceedingInNextUnlockableRetainer,
                    PlannerWizard.NormalizePremiumSaddlebagMode(_premiumSaddlebagMode, _retainerCount))
                : null;
            _suggestion = planner.SuggestWizardPlan(_goal, _groups, reduceOptions);
        }
        if (_suggestion is null) return;
        ImGui.TextWrapped($"{_suggestion.Destinations.Count} assigned stacks · {_suggestion.UnassignedKeys.Count} unassigned · {_suggestion.TrashReviewKeys.Count} potential trash stacks");
        if (_goal != PlannerWizardGoal.ReviewTrash && _suggestion.UnassignedKeys.Count > 0)
        {
            ImGui.TextColored(MaidColors.StatusReview,
                $"{_suggestion.UnassignedKeys.Count} leftover stack(s) could not fit and will be placed in the Planner's Decision Limbo Area to resolve.");
        }
        if (_goal == PlannerWizardGoal.ReviewTrash)
        {
            var keys = _suggestion.TrashReviewKeys.ToHashSet(StringComparer.Ordinal);
            foreach (var stack in state.InventoryState?.Containers.SelectMany(c => c.Snapshot.Items) ?? [])
                if (keys.Contains($"{stack.ContainerId}|{stack.SubContainerKey}|{stack.SlotIndex}"))
                    ImGui.TextUnformatted($"{state.GetItemName(stack.ItemId)} × {stack.Quantity}");
            ImGui.TextWrapped("Trash suggestions require review. Nothing is sold or discarded by this wizard.");
        }
        else
        {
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
                ImGui.TextUnformatted($"{displayName}{suffix} · {group.Count()} stacks");
            }
        }
        if (MaidButton.Primary("Apply suggestions to draft", theme))
        {
            var limboKeys = _goal != PlannerWizardGoal.ReviewTrash && _suggestion.UnassignedKeys.Count > 0
                ? _suggestion.UnassignedKeys
                : null;
            var nonMainIds = _goal == PlannerWizardGoal.ReduceRetainers
                ? _suggestion.NonMainContainerIds
                : null;
            var result = planner.ApplyPlannerAssignments(
                _suggestion.Destinations,
                DateTimeOffset.UtcNow,
                limboSlotKeys: limboKeys,
                nonMainContainerIds: nonMainIds);
            state.SetFeedback(result.Message, !result.Accepted);
            if (result.Accepted)
            {
                // Auto-sort all containers when finishing the planner (handled in ApplyPlannerAssignments).
                state.SetWizardNonMainContainers(null);
                publish();
                IsOpen = false;
                _suggestion = null;
            }
        }
        ImGui.SameLine();
        if (MaidButton.Neutral("Close wizard", theme))
        {
            state.SetWizardNonMainContainers(null);
            IsOpen = false;
        }
    }
}
