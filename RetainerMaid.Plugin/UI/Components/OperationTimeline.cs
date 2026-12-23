using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Technical, safety-focused operation timeline and 5-stage verification checklist
/// for Dry Run, Guided Mode, and Automated Mode execution views (Section 9).
/// </summary>
public static class OperationTimeline
{
    public static void DrawCurrentOperationCard(
        ExecutionJournalEntry? currentEntry,
        int completedCount,
        int totalCount,
        IReadOnlyDictionary<string, string> containerNames,
        IMetadataService metadataService,
        MaidAssetProvider assets,
        MaidTheme theme,
        string modeLabel,
        bool preconditionsOk,
        bool sourceVerified,
        bool retainerConfirmed,
        bool operationIssued,
        bool postVerified)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var card = MaidPanel.BeginCard("##ExecCurrentOpCard", theme, Vector2.Zero, border: true);
        MaidPanel.DrawSectionHeader("CURRENT OPERATION", theme, modeLabel);

        if (currentEntry is null)
        {
            var allVerified = completedCount > 0 && completedCount >= totalCount;
            if (allVerified)
            {
                MaidIcon.DrawInline(
                    FontAwesomeIcon.CheckCircle,
                    MaidColors.StatusSuccess,
                    "All planned operations in this work order have been verified.");
            }
            else
            {
                ImGui.TextColored(
                    p.TextSecondary,
                    "No active operation queued. Select a valid plan and start Dry Run, Guided, or Automated mode.");
            }
            MaidProgressBar.DrawOperationProgress(completedCount, totalCount, theme);
            return;
        }

        var meta = metadataService.GetItemMetadata(currentEntry.ItemId);
        var itemName = meta?.Name ?? $"Item #{currentEntry.ItemId}";
        var srcName = containerNames.GetValueOrDefault(currentEntry.SourceContainerId, currentEntry.SourceContainerId);
        var dstName = containerNames.GetValueOrDefault(currentEntry.DestinationContainerId, currentEntry.DestinationContainerId);

        if (meta is not null && assets.TryGetItemIcon(meta.IconId, isHq: false, out var tex) && tex is not null)
        {
            ImGui.Image(tex.Handle, new Vector2(28f * s.Scale, 28f * s.Scale));
            ImGui.SameLine(0, 8f * s.Scale);
        }

        using (ImRaii.Group())
        {
            var verb = currentEntry.Kind switch
            {
                MoveOperationKind.StageToPlayer => "Stage to Player Inventory",
                MoveOperationKind.DepositFromPlayer => "Deposit from Player Inventory",
                MoveOperationKind.ConsolidateMerge => "Consolidate Stack",
                _ => "Move Stack",
            };
            ImGui.TextColored(p.TextPrimary, $"[{currentEntry.OperationId} • Wave {currentEntry.WaveIndex}] {verb}: {itemName} ×{currentEntry.Quantity}");
            MaidIcon.DrawInline(
                FontAwesomeIcon.ArrowRight,
                p.AccentSecondary,
                $"{srcName} ({currentEntry.SourceSubContainerKey}:{currentEntry.SourceSlotIndex})   {dstName}");
        }

        MaidProgressBar.DrawOperationProgress(completedCount, totalCount, theme, $"{completedCount} / {totalCount} operations verified");

        // 5-stage operation lifecycle checklist (Section 9)
        DrawStepBadge("Validate source", sourceVerified || preconditionsOk, theme);
        ImGui.SameLine();
        DrawStepBadge("Verify capacity", preconditionsOk, theme);
        ImGui.SameLine();
        DrawStepBadge("Confirm retainer", retainerConfirmed, theme);
        ImGui.SameLine();
        DrawStepBadge("Execute move", operationIssued, theme);
        ImGui.SameLine();
        DrawStepBadge("Verify result", postVerified, theme);
    }

    public static void DrawJournalTimelineTable(
        string tableId,
        IReadOnlyList<ExecutionJournalEntry> entries,
        IReadOnlyDictionary<string, string> containerNames,
        IMetadataService metadataService,
        MaidAssetProvider assets,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;

        using var table = ImRaii.Table(tableId, 7, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Op", ImGuiTableColumnFlags.WidthFixed, 68f * s.Scale);
        ImGui.TableSetupColumn("Wave", ImGuiTableColumnFlags.WidthFixed, 44f * s.Scale);
        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 125f * s.Scale);
        ImGui.TableSetupColumn("Item & Identity", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Route", ImGuiTableColumnFlags.WidthFixed, 235f * s.Scale);
        ImGui.TableSetupColumn("Verification", ImGuiTableColumnFlags.WidthFixed, 115f * s.Scale);
        ImGui.TableSetupColumn("Journal Detail", ImGuiTableColumnFlags.WidthFixed, 220f * s.Scale);
        ImGui.TableHeadersRow();

        foreach (var entry in entries.OrderBy(e => e.SequenceOrder))
        {
            var meta = metadataService.GetItemMetadata(entry.ItemId);
            var itemName = meta?.Name ?? $"Item #{entry.ItemId}";
            var srcName = containerNames.GetValueOrDefault(entry.SourceContainerId, entry.SourceContainerId);
            var dstName = containerNames.GetValueOrDefault(entry.DestinationContainerId, entry.DestinationContainerId);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextMuted, entry.OperationId);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.WaveIndex.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Kind.ToString());

            ImGui.TableNextColumn();
            if (meta is not null && assets.TryGetItemIcon(meta.IconId, isHq: false, out var tex) && tex is not null)
            {
                ImGui.Image(tex.Handle, new Vector2(s.SmallIconSize, s.SmallIconSize));
                ImGui.SameLine(0, 5f * s.Scale);
            }
            ImGui.TextUnformatted($"{itemName} ×{entry.Quantity}");

            ImGui.TableNextColumn();
            MaidIcon.DrawInline(FontAwesomeIcon.ArrowRight, p.TextSecondary, $"{srcName}  {dstName}");

            ImGui.TableNextColumn();
            var sem = entry.Status switch
            {
                OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Reconciled => MaidSemanticStatus.Successful,
                OperationJournalStatus.Failed => MaidSemanticStatus.Failed,
                OperationJournalStatus.VerifiedBefore or OperationJournalStatus.Executed => MaidSemanticStatus.Pending,
                OperationJournalStatus.Skipped => MaidSemanticStatus.Cached,
                _ => MaidSemanticStatus.Unknown,
            };
            StatusIndicator.DrawInline(sem, entry.Status.ToString());

            ImGui.TableNextColumn();
            var note = !string.IsNullOrWhiteSpace(entry.ErrorMessage)
                ? entry.ErrorMessage
                : (!string.IsNullOrWhiteSpace(entry.AfterState) ? entry.AfterState : entry.BeforeState);
            ImGui.TextColored(!string.IsNullOrWhiteSpace(entry.ErrorMessage) ? MaidColors.StatusError : p.TextMuted, note ?? "-");
        }
    }

    private static void DrawStepBadge(string label, bool completed, MaidTheme theme)
    {
        var icon = completed ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.QuestionCircle;
        var col = completed ? MaidColors.StatusSuccess : theme.Palette.TextMuted;
        MaidBadge.Draw(icon, label, col, theme);
    }
}
