using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Plugin.UI.Theme;
using RetainerMaid.Plugin.UI.Windows;

namespace RetainerMaid.Plugin.UI.Components;

public sealed record ContainerHeaderResult(
    bool ToggleCollapseClicked,
    bool TogglePopOutClicked,
    bool IsDropHovered);

/// <summary>
/// Reusable Gothic Maid container compartment header displaying name, configured retainer role,
/// availability, snapshot freshness, occupied/available slot counts, capacity bar, collapse/pop-out controls,
/// and pointer-based full-header drag-and-drop auto-slot assignment (Sections 6.2 &amp; 6.4).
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
        bool hasActiveDrag,
        bool canSort,
        Action<string> onSortContainer,
        bool isNavigationHighlighted = false,
        bool isNavigationDestination = false)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var toggleCollapse = false;
        var togglePopOut = false;

        var titleColor = !container.IsAvailable
            ? MaidColors.StatusUnavailable
            : p.TextPrimary;

        using var idScope = ImRaii.PushId($"hdr_{container.ContainerId}");

        var headerStartPos = ImGui.GetCursorScreenPos();
        ImGui.BeginGroup();

        // Top row: Collapse toggle + Flourish + Name + Role + Badges + Right controls
        if (!isInsidePopOutWindow)
        {
            if (MaidButton.Icon(
                    isCollapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronDown,
                    theme,
                    "##col",
                    isCollapsed ? "Expand compartment" : "Collapse compartment"))
            {
                toggleCollapse = true;
            }
            ImGui.SameLine(0, 6f * s.Scale);
        }

        if (theme.ShowDecorations)
        {
            MaidIcon.Draw(FontAwesomeIcon.Heart, container.IsAvailable ? p.AccentPrimary : MaidColors.StatusUnavailable);
            ImGui.SameLine(0, 5f * s.Scale);
        }

        ImGui.TextColored(titleColor, container.DisplayName);
        var titleClicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);

        if (!string.IsNullOrWhiteSpace(container.RoleName))
        {
            ImGui.SameLine(0, 6f * s.Scale);
            ImGui.TextColored(p.TextMuted, "•");
            ImGui.SameLine(0, 6f * s.Scale);
            ImGui.TextColored(p.TextMuted, container.RoleName);
            titleClicked |= ImGui.IsItemClicked(ImGuiMouseButton.Left);
        }

        if (!isInsidePopOutWindow && !hasActiveDrag && titleClicked)
        {
            toggleCollapse = true;
        }

        if (isNavigationHighlighted)
        {
            ImGui.SameLine(0, 8f * s.Scale);
            MaidBadge.Draw(
                FontAwesomeIcon.Star,
                isNavigationDestination ? "RECOMMENDED DESTINATION" : "RECOMMENDED SOURCE",
                isNavigationDestination ? MaidColors.NavigationHighlight : MaidColors.NavigationHighlightSurround,
                theme);
        }

        // Fresh/Cached pills are hidden to keep retainer headers clean; only warn on stale or unknown snapshots.
        if (container.Freshness is not (SnapshotFreshness.Fresh or SnapshotFreshness.Cached))
        {
            ImGui.SameLine(0, 8f * s.Scale);
            StatusIndicator.DrawBadge(
                StatusIndicator.FromFreshness(container.Freshness),
                theme,
                tooltip: $"Snapshot freshness for {container.DisplayName}: {container.Freshness}");
        }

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
        else if (container.IsDimmedNonMain)
        {
            ImGui.SameLine(0, 6f * s.Scale);
            MaidBadge.Draw(
                FontAwesomeIcon.Archive,
                "NON-MAIN",
                p.TextMuted,
                theme,
                tooltip: "Not part of main availability in the current retainer reduction plan.");
        }
        else if (hasActiveDrag && container.IsEditable)
        {
            ImGui.SameLine(0, 8f * s.Scale);
            MaidBadge.Draw(FontAwesomeIcon.ArrowDown, "Drop here to assign", p.AccentPrimary, theme);
        }

        // Right-aligned slot availability + Pop-out / Dock control
        var freeSlots = Math.Max(0, container.Capacity - container.DisplayedOccupiedSlots);
        var slotSummary = container.Capacity > 0
            ? $"{container.DisplayedOccupiedSlots}/{container.Capacity} ({freeSlots} free)"
            : $"{container.DisplayedOccupiedSlots} items";
        var popLabel = isInsidePopOutWindow || isPoppedOut ? "Dock" : "Pop Out";
        var showSort = canSort && container.IsEditable;

        var rightWidth = ImGui.CalcTextSize(slotSummary).X + ImGui.CalcTextSize(popLabel).X + (36f * s.Scale);
        if (showSort)
        {
            rightWidth += ImGui.CalcTextSize("Sort").X + (16f * s.Scale) + (8f * s.Scale);
        }
        var avail = MaidPanel.GetContentWidth(theme);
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
        if (showSort)
        {
            if (MaidButton.Small("Sort##sort", theme))
                onSortContainer(container.ContainerId);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Sort this planned container by game sort category and subcategory");
            ImGui.SameLine(0, 8f * s.Scale);
        }
        if (MaidButton.Small($"{popLabel}##pop", theme, active: isPoppedOut && !isInsidePopOutWindow))
        {
            togglePopOut = true;
        }

        // Capacity bar row
        MaidProgressBar.DrawCapacityBar(
            container.DisplayedOccupiedSlots,
            container.Capacity,
            theme,
            originalSlots: container.OriginalOccupiedSlots);

        ImGui.EndGroup();

        // Pointer-based hit-test across the ENTIRE header block (works across scroll & pop-out windows!)
        var headerEndMax = ImGui.GetItemRectMax();
        var isDropHovered = false;

        if (isNavigationHighlighted)
        {
            var navDrawList = ImGui.GetWindowDrawList();
            navDrawList.AddRectFilled(
                headerStartPos - new Vector2(4f, 4f),
                headerEndMax + new Vector2(4f, 4f),
                MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.NavigationHighlight, 0.18f)),
                s.FrameRounding);
            navDrawList.AddRect(
                headerStartPos - new Vector2(4f, 4f),
                headerEndMax + new Vector2(4f, 4f),
                MaidColors.ToU32(isNavigationDestination ? MaidColors.NavigationHighlight : MaidColors.NavigationHighlightSurround),
                s.FrameRounding,
                ImDrawFlags.None,
                isNavigationDestination ? 3f : 2f);
        }

        if (hasActiveDrag && container.IsEditable)
        {
            var drawList = ImGui.GetWindowDrawList();
            isDropHovered = ImGui.IsMouseHoveringRect(headerStartPos - new Vector2(2f, 2f), headerEndMax + new Vector2(2f, 2f), clip: true);
            if (isDropHovered)
            {
                drawList.AddRectFilled(
                    headerStartPos - new Vector2(2f, 2f),
                    headerEndMax + new Vector2(2f, 2f),
                    MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.16f)),
                    s.FrameRounding);
                drawList.AddRect(
                    headerStartPos - new Vector2(2f, 2f),
                    headerEndMax + new Vector2(2f, 2f),
                    MaidColors.ToU32(p.AccentPrimary),
                    s.FrameRounding,
                    ImDrawFlags.None,
                    2f);
            }
            else
            {
                drawList.AddRect(
                    headerStartPos - new Vector2(2f, 2f),
                    headerEndMax + new Vector2(2f, 2f),
                    MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.35f)),
                    s.FrameRounding);
            }
        }

        return new ContainerHeaderResult(toggleCollapse, togglePopOut, isDropHovered);
    }
}
