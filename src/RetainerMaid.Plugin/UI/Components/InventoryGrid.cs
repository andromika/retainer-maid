using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;
using RetainerMaid.Plugin.UI.Windows;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Renders a container's logical sub-blocks with responsive wrapping, pointer-based
/// compartment-wide drop targets (covering gaps &amp; block headers), and viewport clipping (Sections 6.1 &amp; 19).
/// </summary>
public static class InventoryGrid
{
    public static void DrawSourceGrid(ContainerGridViewModel container, OrganizerState state, MaidTheme theme,
        MaidAssetProvider assets, InventoryGridCallbacks callbacks)
        => DrawSubBlocks(container, state, [], theme, assets, callbacks);

    private static readonly string[] ArmouryTabs =
    [
        "Occupied",
        "ArmoryMainHand",
        "ArmoryOffHand",
        "ArmoryHead",
        "ArmoryBody",
        "ArmoryHands",
        "ArmoryLegs",
        "ArmoryFeets",
        "ArmoryEar",
        "ArmoryNeck",
        "ArmoryWrist",
        "ArmoryRings",
        "ArmorySoulCrystal",
    ];

    public static void DrawContainerCompartment(
        ContainerGridViewModel container,
        OrganizerState organizerState,
        IReadOnlyList<ContainerGridViewModel> editableTargets,
        MaidTheme theme,
        MaidAssetProvider assets,
        InventoryGridCallbacks callbacks,
        bool isInsidePopOutWindow = false)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var isCollapsed = !isInsidePopOutWindow && organizerState.CollapsedContainerIds.Contains(container.ContainerId);
        var isPoppedOut = organizerState.PoppedOutContainerIds.Contains(container.ContainerId);
        var hasActiveDrag = organizerState.IsDragActive;

        var isNavigationHighlighted = organizerState.IsNavigationContainerHighlighted(container.ContainerId);
        var isNavigationDestination = organizerState.IsNavigationDestinationHighlighted(container.ContainerId);

        var headerRes = MaidContainerHeader.Draw(
            container,
            theme,
            isCollapsed,
            isPoppedOut,
            isInsidePopOutWindow,
            hasActiveDrag,
            organizerState.ViewMode == OrganizerViewMode.Planned,
            callbacks.OnSortContainer,
            isNavigationHighlighted,
            isNavigationDestination);

        if (headerRes.ToggleCollapseClicked)
        {
            if (!organizerState.CollapsedContainerIds.Remove(container.ContainerId))
            {
                organizerState.CollapsedContainerIds.Add(container.ContainerId);
            }
            isCollapsed = !isCollapsed;
        }

        if (headerRes.TogglePopOutClicked)
        {
            organizerState.SetPoppedOut(container.ContainerId, isInsidePopOutWindow ? false : !isPoppedOut);
            isPoppedOut = organizerState.PoppedOutContainerIds.Contains(container.ContainerId);
        }

        if (headerRes.IsDropHovered)
        {
            organizerState.HoverDropContainerId = container.ContainerId;
            organizerState.HoverDropLinearSlot = null;
        }

        if (!isInsidePopOutWindow && isPoppedOut)
        {
            ImGui.TextColored(p.AccentSecondary, "  Compartment detached into floating window (changes synchronize live).");
            ImGui.SameLine();
            if (MaidButton.Small($"Re-dock##redock_{container.ContainerId}", theme))
            {
                organizerState.SetPoppedOut(container.ContainerId, false);
            }
            return;
        }

        if (isCollapsed)
        {
            return;
        }

        if (container.Type == ContainerType.ArmouryChest)
        {
            DrawArmouryCategoryBar(organizerState, theme);
        }

        var gridMin = ImGui.GetCursorScreenPos();
        ImGui.BeginGroup();
        DrawSubBlocks(container, organizerState, editableTargets, theme, assets, callbacks);
        ImGui.EndGroup();
        var gridMax = ImGui.GetItemRectMax();

        if (isNavigationHighlighted)
        {
            var drawList = ImGui.GetWindowDrawList();
            var borderColor = isNavigationDestination ? MaidColors.NavigationHighlight : MaidColors.NavigationHighlightSurround;
            drawList.AddRect(
                gridMin - new Vector2(3f, 3f),
                gridMax + new Vector2(3f, 3f),
                MaidColors.ToU32(borderColor),
                s.FrameRounding,
                ImDrawFlags.None,
                isNavigationDestination ? 3f : 2f);
        }

        // Fallback compartment drop target: if hovering anywhere inside this compartment's grid
        // (e.g. gap between cells or block label) and no specific cell claimed the hover, assign to this container!
        if (hasActiveDrag
            && container.IsEditable
            && organizerState.HoverDropContainerId is null
            && ImGui.IsMouseHoveringRect(gridMin, gridMax, clip: true))
        {
            organizerState.HoverDropContainerId = container.ContainerId;
            organizerState.HoverDropLinearSlot = null;
        }
    }

    private static void DrawArmouryCategoryBar(OrganizerState organizerState, MaidTheme theme)
    {
        foreach (var tab in ArmouryTabs)
        {
            var label = OrganizerState.FormatArmouryCategory(tab);
            var active = string.Equals(organizerState.SelectedArmourySubKey, tab, StringComparison.Ordinal);
            if (MaidButton.Small($"{label}##arm_{tab}", theme, active))
            {
                organizerState.SelectedArmourySubKey = tab;
            }
            ImGui.SameLine();
        }
        ImGui.NewLine();
    }

    private static void DrawSubBlocks(
        ContainerGridViewModel container,
        OrganizerState organizerState,
        IReadOnlyList<ContainerGridViewModel> editableTargets,
        MaidTheme theme,
        MaidAssetProvider assets,
        InventoryGridCallbacks callbacks)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var cellSize = s.InventoryCellSize;
        var gap = s.InventoryCellGap;
        var quadGap = s.InventoryQuadrantGap;

        var availWidth = MathF.Max(cellSize * 5f, MaidPanel.GetContentWidth(theme));
        var sampleCols = container.Blocks.Count > 0 ? container.Blocks[0].Columns : 5;
        var singleBlockWidth = (sampleCols * cellSize) + (Math.Max(0, sampleCols - 1) * gap);
        var maxFitBlocksPerRow = Math.Max(1, (int)MathF.Floor((availWidth + quadGap) / (singleBlockWidth + quadGap)));
        // Keep saddlebag pockets together even when the window is narrow.
        var preferredBlocksPerRow = container.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag
            ? container.Blocks.Count
            : Math.Min(container.PreferredBlocksPerRow, maxFitBlocksPerRow);
        var blocksPerRow = Math.Clamp(preferredBlocksPerRow, 1, Math.Max(1, container.Blocks.Count));

        // Safe viewport clipping — pointer-based drag state lives in OrganizerState so clipping never aborts drags!
        var winMinY = ImGui.GetWindowPos().Y - 80f;
        var winMaxY = winMinY + ImGui.GetWindowHeight() + 160f;
        var forceDrawTarget = false;
        if (organizerState.PendingFocusSlotKey is not null
            && SlotKeyReference.TryParse(organizerState.PendingFocusSlotKey, out var focusRef)
            && string.Equals(focusRef.ContainerId, container.ContainerId, StringComparison.Ordinal))
        {
            // Never cull the navigation target block; the Organizer scrolls to it this frame.
            forceDrawTarget = true;
        }

        using var zeroSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(gap, gap));

        for (var bIdx = 0; bIdx < container.Blocks.Count; bIdx++)
        {
            var block = container.Blocks[bIdx];
            var colInRow = bIdx % blocksPerRow;
            if (colInRow > 0)
            {
                ImGui.SameLine(0, quadGap);
            }

            var blockW = (block.Columns * cellSize) + (Math.Max(0, block.Columns - 1) * gap);
            var labelH = ImGui.GetTextLineHeight() + (3f * s.Scale);
            var gridH = (block.Rows * cellSize) + (Math.Max(0, block.Rows - 1) * gap);
            var totalBlockH = labelH + gridH;
            var screenStartY = ImGui.GetCursorScreenPos().Y;

            if (!forceDrawTarget && (screenStartY + totalBlockH < winMinY || screenStartY > winMaxY))
            {
                ImGui.Dummy(new Vector2(blockW, totalBlockH));
                continue;
            }

            using (ImRaii.Group())
            {
                ImGui.TextColored(p.TextMuted, block.BlockLabel);

                for (var r = 0; r < block.Rows; r++)
                {
                    for (var c = 0; c < block.Columns; c++)
                    {
                        var offset = (r * block.Columns) + c;
                        if (offset >= block.SlotCount)
                        {
                            break;
                        }

                        if (c > 0)
                        {
                            ImGui.SameLine(0, gap);
                        }

                        var linear = block.StartLinearSlot + offset;
                        if (linear < container.Cells.Count)
                        {
                            InventoryItemCell.Draw(
                                container,
                                container.Cells[linear],
                                organizerState,
                                editableTargets,
                                theme,
                                assets,
                                callbacks);
                        }
                    }
                }
            }
        }
    }
}
