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
    private readonly HashSet<string> _retained = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<StorageGroup>> _groups = new(StringComparer.Ordinal);
    private PlannerWizardSuggestion? _suggestion;
    private bool _chooseTypes;

    public void Draw(DesiredLayoutService planner, OrganizerState state, MaidTheme theme, Action publish)
    {
        if (!IsOpen) return;
        using var panel = MaidPanel.BeginSubtlePanel("##PlannerWizard", theme, Vector2.Zero, border: true);
        ImGui.TextColored(theme.Palette.TextPrimary, "Planning wizard");
        var goals = new[] { "Organize items", "Reduce retainers", "Review trash" };
        var goalIndex = (int)_goal;
        if (ImGui.Combo("Goal", ref goalIndex, goals, goals.Length))
        {
            _goal = (PlannerWizardGoal)goalIndex; _chooseTypes = false; _suggestion = null; _retained.Clear();
        }
        var inventories = planner.PlannerInventories;
        var retainers = inventories.Where(c => c.Type == ContainerType.Retainer)
            .OrderBy(c => c.DisplayName, StringComparer.Ordinal).ToList();
        if (_goal == PlannerWizardGoal.ReduceRetainers)
        {
            _retained.IntersectWith(retainers.Select(c => c.ContainerId));
            if (retainers.Count < 2)
            {
                ImGui.TextWrapped("At least two available retainers are required for this goal.");
                return;
            }
            if (ImGui.InputInt("Retainers to keep", ref _retainerCount))
            {
                _retainerCount = Math.Clamp(_retainerCount, 2, retainers.Count);
                _retained.Clear(); _chooseTypes = false; _suggestion = null;
            }
            _retainerCount = Math.Clamp(_retainerCount, 2, retainers.Count);
            if (_retained.Count == 0)
                foreach (var c in retainers.Take(_retainerCount)) _retained.Add(c.ContainerId);
            foreach (var c in retainers)
            {
                var keep = _retained.Contains(c.ContainerId);
                if (ImGui.Checkbox($"Keep {c.DisplayName}##{c.ContainerId}", ref keep))
                {
                    if (keep && _retained.Count < _retainerCount) _retained.Add(c.ContainerId);
                    else if (!keep) _retained.Remove(c.ContainerId);
                    _suggestion = null;
                }
            }
        }
        if (_goal != PlannerWizardGoal.ReviewTrash && MaidButton.Secondary(_chooseTypes ? "Hide item types" : "Choose item types per inventory", theme))
            _chooseTypes = !_chooseTypes;
        if (_chooseTypes && _goal != PlannerWizardGoal.ReviewTrash)
        {
            ImGui.TextWrapped("Select the storage groups each inventory should receive. Unmatched items stay in place when space allows.");
            using var scroll = ImRaii.Child("##WizardGroups", new Vector2(0, 180f * theme.Style.Scale), true);
            if (scroll)
                foreach (var c in inventories.Where(c => c.Type != ContainerType.Retainer || _goal != PlannerWizardGoal.ReduceRetainers || _retained.Contains(c.ContainerId)))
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
        var valid = _goal != PlannerWizardGoal.ReduceRetainers || _retained.Count == _retainerCount;
        using (ImRaii.Disabled(!valid))
            if (MaidButton.Primary("Preview suggestions", theme))
                _suggestion = planner.SuggestWizardPlan(_goal, _groups, _retained);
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
            foreach (var group in _suggestion.Destinations.Values.GroupBy(id => id))
                ImGui.TextUnformatted($"{inventories.FirstOrDefault(c => c.ContainerId == group.Key)?.DisplayName ?? group.Key} · {group.Count()} stacks");
        if (MaidButton.Primary("Apply suggestions to draft", theme))
        {
            var limboKeys = _goal != PlannerWizardGoal.ReviewTrash && _suggestion.UnassignedKeys.Count > 0
                ? _suggestion.UnassignedKeys
                : null;
            var result = planner.ApplyPlannerAssignments(_suggestion.Destinations, DateTimeOffset.UtcNow, limboSlotKeys: limboKeys);
            state.SetFeedback(result.Message, !result.Accepted);
            if (result.Accepted)
            {
                // Auto-sort all containers when finishing the planner (handled in ApplyPlannerAssignments).
                publish();
                IsOpen = false;
                _suggestion = null;
            }
        }
        ImGui.SameLine();
        if (MaidButton.Neutral("Close wizard", theme)) IsOpen = false;
    }
}
