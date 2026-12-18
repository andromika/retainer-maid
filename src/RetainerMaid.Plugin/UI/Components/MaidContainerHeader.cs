using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Theme;
using RetainerMaid.Plugin.UI.Windows;

namespace RetainerMaid.Plugin.UI.Components;

public sealed record ContainerHeaderResult(
    bool ToggleCollapseClicked,
    bool TogglePopOutClicked,
    bool DroppedOnHeader);

/// <summary>
/// Reusable Gothic Maid container compartment header displaying name, configured retainer role,
/// availability, snapshot freshness, occupied/available slot counts, capacity bar, collapse/pop-out controls,
/// and header-level drag-and-drop auto-slot assignment (Sections 6.2 &amp; 6.4).
/// </summary>
public static class MaidContainerHeader
{
    public const string DragPayloadType = "RMAID_STACKS";

    public static ContainerHeaderResult Draw(
        ContainerGridViewModel container,
        MaidTheme theme,
        bool isCollapsed,
        bool isPoppedOut,
        bool isInsidePopOutWindow,
        bool hasActiveDrag)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var toggleCollapse = false;
        var togglePopOut = false;
        var droppedOnHeader = false;

        var titleColor = !container.IsAvailable
            ? MaidColors.StatusUnavailable
            : p.TextPrimary;

        using var idScope = ImRaii.PushId($"hdr_{container.ContainerId}");

        // Top row: Collapse toggle + Flourish + Name + Role + Badges + Right controls
        if (!isInsidePopOutWindow)
        {
            var arrow = isCollapsed ? "▸" : "▾";
            if (MaidButton.Small($"{arrow}##col", theme))
            {
                toggleCollapse = true;
            }
            ImGui.SameLine(0, 6f * s.Scale);
        }

        if (theme.ShowDecorations)
        {
            ImGui.TextColored(container.IsAvailable ? p.AccentPrimary : MaidColors.StatusUnavailable, "♡");
            ImGui.SameLine(0, 5f * s.Scale);
        }

        var headerTitle = !string.IsNullOrWhiteSpace(container.RoleName)
            ? $"{container.DisplayName.ToUpperInvariant()} — {container.RoleName.ToUpperInvariant()}"
            : container.DisplayName.ToUpperInvariant();

        ImGui.TextColored(titleColor, headerTitle);

        // Allow clicking the title text to expand/collapse in docked view
        if (!isInsidePopOutWindow && ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            toggleCollapse = true;
        }

        ImGui.SameLine(0, 8f * s.Scale);
        StatusIndicator.DrawBadge(
            StatusIndicator.FromFreshness(container.Freshness),
            theme,
            tooltip: $"Snapshot freshness for {container.DisplayName}: {container.Freshness}");

        if (!container.IsAvailable)
        {
            ImGui.SameLine(0, 6f * s.Scale);
            StatusIndicator.DrawBadge(
                MaidSemanticStatus.Unavailable,
                theme,
                tooltip: "Unavailable container (e.g. lapsed paid retainer). Excluded from incoming and outgoing moves.");
        }
        else if (container.IsReadOnlyType)
        {
            ImGui.SameLine(0, 6f * s.Scale);
            StatusIndicator.DrawBadge(
                MaidSemanticStatus.Locked,
                theme,
                "READ-ONLY",
                tooltip: "Read-only game compartment shown for inventory and ownership visibility.");
        }

        // Right-aligned slot availability + Pop-out / Dock control
        var freeSlots = Math.Max(0, container.Capacity - container.DisplayedOccupiedSlots);
        var slotSummary = container.Capacity > 0
            ? $"{container.DisplayedOccupiedSlots}/{container.Capacity} ({freeSlots} free)"
            : $"{container.DisplayedOccupiedSlots} items";
        var popLabel = isInsidePopOutWindow || isPoppedOut ? "↙ Dock" : "↗ Pop Out";

        var rightWidth = ImGui.CalcTextSize(slotSummary).X + ImGui.CalcTextSize(popLabel).X + (36f * s.Scale);
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > rightWidth + 10f)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - rightWidth);
        }
        else
        {
            ImGui.SameLine();
        }

        ImGui.TextColored(p.TextSecondary, slotSummary);
        ImGui.SameLine(0, 8f * s.Scale);
        if (MaidButton.Small($"{popLabel}##pop", theme, active: isPoppedOut && !isInsidePopOutWindow))
        {
            togglePopOut = true;
        }

        // Capacity bar row — also acts as generous header drop target for auto-slot assignment!
        var barStartPos = ImGui.GetCursorScreenPos();
        MaidProgressBar.DrawCapacityBar(
            container.DisplayedOccupiedSlots,
            container.Capacity,
            theme,
            originalSlots: container.OriginalOccupiedSlots);

        if (container.IsEditable)
        {
            if (ImGui.BeginDragDropTarget())
            {
                try
                {
                    var barEndMax = ImGui.GetItemRectMax();
                    ImGui.GetWindowDrawList().AddRect(
                        barStartPos,
                        barEndMax,
                        MaidColors.ToU32(p.AccentPrimary),
                        s.FrameRounding,
                        ImDrawFlags.None,
                        2f);

                    var payload = ImGui.AcceptDragDropPayload(DragPayloadType, ImGuiDragDropFlags.None);
                    if (!payload.IsNull && payload.Delivery)
                    {
                        droppedOnHeader = true;
                    }
                }
                finally
                {
                    ImGui.EndDragDropTarget();
                }
            }
            else if (hasActiveDrag)
            {
                var barEndMax = ImGui.GetItemRectMax();
                ImGui.GetWindowDrawList().AddRect(
                    barStartPos,
                    barEndMax,
                    MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.45f)),
                    s.FrameRounding);
            }
        }

        return new ContainerHeaderResult(toggleCollapse, togglePopOut, droppedOnHeader);
    }
}
