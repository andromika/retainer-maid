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
    public static void HandleBoxSelection(OrganizerState state, Vector2 areaMin, Vector2 areaMax, MaidTheme theme)
    {
        var mouse = ImGui.GetMousePos();
        var scrollbarMargin = ImGui.GetStyle().ScrollbarSize + 4f;
        var inContentArea = mouse.X >= areaMin.X && mouse.X <= areaMax.X - scrollbarMargin
            && mouse.Y >= areaMin.Y && mouse.Y <= areaMax.Y;

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)
            && !state.IsDragActive
            && state.DragCandidateSlotKey is null
            && !ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId)
            && inContentArea
            && ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
        {
            var io = ImGui.GetIO();
            state.IsBoxSelectCandidate = true;
            state.IsBoxSelecting = false;
            state.BoxSelectStartPos = mouse;
            state.BoxSelectCurrentPos = mouse;
            state.BoxSelectAdditive = io.KeyCtrl || io.KeyShift;
            state.BoxSelectBaseKeys.Clear();
            if (state.BoxSelectAdditive)
            {
                state.BoxSelectBaseKeys.UnionWith(state.SelectedSlotKeys);
            }
        }

        if (state.IsBoxSelectCandidate && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            if (state.IsDragActive || state.DragCandidateSlotKey is not null)
            {
                state.IsBoxSelectCandidate = false;
                state.IsBoxSelecting = false;
            }
            else if ((mouse - state.BoxSelectStartPos).LengthSquared() >= 25f)
            {
                state.IsBoxSelecting = true;
                state.UpdateBoxSelect(mouse);

                var rectMin = Vector2.Clamp(Vector2.Min(state.BoxSelectStartPos, mouse), areaMin, areaMax);
                var rectMax = Vector2.Clamp(Vector2.Max(state.BoxSelectStartPos, mouse), areaMin, areaMax);
                var drawList = ImGui.GetForegroundDrawList();
                drawList.AddRectFilled(rectMin, rectMax, MaidColors.ToU32(MaidColors.WithAlpha(theme.Palette.AccentPrimary, 0.18f)), 2f);
                drawList.AddRect(rectMin, rectMax, MaidColors.ToU32(MaidColors.WithAlpha(theme.Palette.AccentPrimary, 0.85f)), 2f, ImDrawFlags.None, 1.5f);
            }
        }

        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            if (state.IsBoxSelectCandidate && !state.IsBoxSelecting && !state.BoxSelectAdditive)
            {
                state.SelectedSlotKeys.Clear();
                state.LastClickedSlotKey = null;
            }
            state.IsBoxSelectCandidate = false;
            state.IsBoxSelecting = false;
            state.BoxSelectBaseKeys.Clear();

            if (!string.IsNullOrWhiteSpace(state.PendingSingleSelectSlotKey) && !state.IsDragActive)
            {
                var clickedKey = state.PendingSingleSelectSlotKey;
                state.SelectedSlotKeys.Clear();
                state.SelectedSlotKeys.Add(clickedKey);
                state.LastClickedSlotKey = clickedKey;
                state.PendingSingleSelectSlotKey = null;
            }
        }
    }

    public static void DrawSourceGrid(ContainerGridViewModel container, OrganizerState state, MaidTheme theme,
        MaidAssetProvider assets, InventoryGridCallbacks callbacks,
        IReadOnlyList<ContainerGridViewModel>? editableTargets = null)
        => DrawSubBlocks(container, state, editableTargets ?? [], theme, assets, callbacks);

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
        using var nonMainAlpha = container.IsDimmedNonMain
            ? ImRaii.PushStyle(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * 0.45f)
            : null;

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
        // Decision Limbo may use the entire width available to draw its item grid.
        IReadOnlyList<ContainerSubBlockGeometry> blocks = container.Blocks;
        if (container.ContainerId == OrganizerState.DecisionLimboContainerId)
        {
            var cols = Math.Max(10, (int)MathF.Floor((availWidth + gap) / (cellSize + gap)));
            cols = Math.Clamp(cols, 10, Math.Max(10, container.Cells.Count));
            var rows = container.Cells.Count == 0 ? 1 : (container.Cells.Count + cols - 1) / cols;
            var label = container.Blocks.Count > 0 ? container.Blocks[0].BlockLabel : $"Awaiting decision ({container.Cells.Count})";
            blocks = [new ContainerSubBlockGeometry
            {
                BlockLabel = label,
                Columns = cols,
                Rows = rows,
                StartLinearSlot = 0,
                SlotCount = container.Cells.Count,
            }];
        }
        var sampleCols = blocks.Count > 0 ? blocks[0].Columns : 5;
        var singleBlockWidth = (sampleCols * cellSize) + (Math.Max(0, sampleCols - 1) * gap);
        var maxFitBlocksPerRow = Math.Max(1, (int)MathF.Floor((availWidth + quadGap) / (singleBlockWidth + quadGap)));
        // Keep saddlebag pockets together even when the window is narrow.
        var preferredBlocksPerRow = container.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag
            ? blocks.Count
            : Math.Min(container.PreferredBlocksPerRow, maxFitBlocksPerRow);
        var blocksPerRow = Math.Clamp(preferredBlocksPerRow, 1, Math.Max(1, blocks.Count));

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

        var useBlockRows = container.Type == ContainerType.ArmouryChest;
        var lastRowIndex = -1;
        var colInBlockRow = 0;

        for (var bIdx = 0; bIdx < blocks.Count; bIdx++)
        {
            var block = blocks[bIdx];
            if (useBlockRows)
            {
                if (block.RowIndex != lastRowIndex)
                {
                    lastRowIndex = block.RowIndex;
                    colInBlockRow = 0;
                }

                if (colInBlockRow > 0)
                {
                    ImGui.SameLine(0, quadGap);
                }
                colInBlockRow++;
            }
            else if (bIdx % blocksPerRow > 0)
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
