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

public sealed partial class AssignmentsWindow
{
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

    private void DrawTemplatesPopup(MaidTheme theme)
    {
        if (_openTemplatesPopupPending)
        {
            ImGui.OpenPopup("Assignment Templates##AssignmentTemplatesPopup");
            _openTemplatesPopupPending = false;
        }

        var p = theme.Palette;
        var s = theme.Style;
        var open = true;
        ImGui.SetNextWindowSize(new Vector2(460f * s.Scale, 0f), ImGuiCond.Appearing);
        if (!ImGui.BeginPopupModal("Assignment Templates##AssignmentTemplatesPopup", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            return;
        }

        ImGui.TextColored(p.TextPrimary, "Save Current Assignments");
        ImGui.SetNextItemWidth(300f * s.Scale);
        ImGui.InputTextWithHint("##newTemplateName", "Template name (e.g. Crafting Setup)...", ref _newTemplateName, 64);
        ImGui.SameLine(0f, 8f * s.Scale);
        var trimmedName = _newTemplateName.Trim();
        using (ImRaii.Disabled(string.IsNullOrEmpty(trimmedName)))
        {
            if (MaidButton.Primary("Save##saveTemplate", theme))
            {
                SaveCurrentTemplate(trimmedName);
                _newTemplateName = string.Empty;
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextColored(p.TextPrimary, $"Saved Templates ({_planningSettings.SavedAssignmentTemplates.Count})");
        if (_planningSettings.SavedAssignmentTemplates.Count == 0)
        {
            ImGui.TextColored(p.TextMuted, "No saved templates yet.");
        }
        else
        {
            SavedAssignmentTemplate? toLoad = null;
            SavedAssignmentTemplate? toDelete = null;

            foreach (var tpl in _planningSettings.SavedAssignmentTemplates)
            {
                ImGui.PushID(tpl.Name);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(p.TextPrimary, tpl.Name);
                ImGui.SameLine();
                ImGui.TextColored(p.TextMuted, $"({tpl.SavedAtUtc:yyyy-MM-dd})");
                ImGui.SameLine();
                if (MaidButton.Small("Load", theme))
                {
                    toLoad = tpl;
                }
                ImGui.SameLine(0f, 6f * s.Scale);
                if (MaidButton.Small("Delete", theme))
                {
                    toDelete = tpl;
                }
                ImGui.PopID();
            }

            if (toLoad is not null)
            {
                LoadSavedTemplate(toLoad);
                ImGui.CloseCurrentPopup();
            }
            else if (toDelete is not null)
            {
                _planningSettings.SavedAssignmentTemplates.Remove(toDelete);
                _onPersistSettings();
                _statusMessage = $"Deleted template '{toDelete.Name}'.";
            }
        }

        ImGui.Spacing();
        if (MaidButton.Neutral("Close##closeTemplatesPopup", theme))
        {
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private void SaveCurrentTemplate(string name)
    {
        var template = new SavedAssignmentTemplate
        {
            Name = name,
            SavedAtUtc = DateTimeOffset.UtcNow,
        };

        foreach (var (id, role) in _planningSettings.RetainerRoles)
        {
            template.RetainerRoles[id] = CloneRoleConfig(role);
        }

        foreach (var (key, prio) in _planningSettings.HeuristicCategoryPrioritiesByReceiver)
        {
            template.HeuristicCategoryPrioritiesByReceiver[key] = new HeuristicCategoryPriorities
            {
                PreferredRuleIds = new HashSet<string>(prio.PreferredRuleIds, StringComparer.Ordinal),
                SecondaryRuleIds = new HashSet<string>(prio.SecondaryRuleIds, StringComparer.Ordinal),
            };
        }

        var existingIdx = _planningSettings.SavedAssignmentTemplates
            .FindIndex(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            _planningSettings.SavedAssignmentTemplates[existingIdx] = template;
        }
        else
        {
            _planningSettings.SavedAssignmentTemplates.Add(template);
        }

        _onPersistSettings();
        _statusMessage = $"Saved template '{name}'.";
    }

    private void LoadSavedTemplate(SavedAssignmentTemplate template)
    {
        _planningSettings.RetainerRoles.Clear();
        foreach (var (id, role) in template.RetainerRoles)
        {
            _planningSettings.RetainerRoles[id] = CloneRoleConfig(role);
        }

        _planningSettings.HeuristicCategoryPrioritiesByReceiver.Clear();
        foreach (var (key, prio) in template.HeuristicCategoryPrioritiesByReceiver)
        {
            _planningSettings.HeuristicCategoryPrioritiesByReceiver[key] = new HeuristicCategoryPriorities
            {
                PreferredRuleIds = new HashSet<string>(prio.PreferredRuleIds, StringComparer.Ordinal),
                SecondaryRuleIds = new HashSet<string>(prio.SecondaryRuleIds, StringComparer.Ordinal),
            };
        }

        _draft.SyncFromSettings(_planningSettings);
        _onSaveRetainerRoles();
        _onPersistSettings();
        _statusMessage = $"Loaded template '{template.Name}'.";
    }

    private static RetainerRoleConfig CloneRoleConfig(RetainerRoleConfig role) => new()
    {
        ContainerId = role.ContainerId,
        RoleName = role.RoleName,
        Tier = role.Tier,
        Priority = role.Priority,
        ExcludedFromPlanning = role.ExcludedFromPlanning,
        MaxUtilization = role.MaxUtilization,
        MaxCategoryShare = role.MaxCategoryShare,
        MinSecondaryShare = role.MinSecondaryShare,
        PreferredHeuristicCategories = new HashSet<string>(role.PreferredHeuristicCategories, StringComparer.Ordinal),
        SecondaryHeuristicCategories = new HashSet<string>(role.SecondaryHeuristicCategories, StringComparer.Ordinal),
        PreferredDispositions = [.. role.PreferredDispositions],
        PreferredUiCategories = new HashSet<string>(role.PreferredUiCategories, StringComparer.OrdinalIgnoreCase),
        SecondaryCategories = new HashSet<string>(role.SecondaryCategories, StringComparer.OrdinalIgnoreCase),
        PreferredStorageGroups = [.. role.PreferredStorageGroups],
        SecondaryStorageGroups = [.. role.SecondaryStorageGroups],
    };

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
