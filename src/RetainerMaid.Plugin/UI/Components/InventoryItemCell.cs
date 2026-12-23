using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;
using RetainerMaid.Plugin.UI.Windows;

namespace RetainerMaid.Plugin.UI.Components;

public sealed class InventoryGridCallbacks
{
    public required Action<IReadOnlyList<string>, string, int?> OnDropStacks { get; init; }
    public required Action<IReadOnlyList<string>, bool> OnSetStacksProtected { get; init; }
    public required Action<IReadOnlyList<string>> OnRevertStacks { get; init; }
    public required Action<uint, bool> OnToggleItemTypeOffLimits { get; init; }
    public required Action<string> OnSortContainer { get; init; }
    public required Action<string, string?> OnResolveAmbiguousOverride { get; init; }
    public required Action<uint, bool> OnSearchItem { get; init; }
    public Action<string, bool>? OnConfirmInvitationExpiry { get; init; }
    public Func<ulong, string?>? ResolveCharacterName { get; init; }
    public Action<IReadOnlyList<string>, ItemMarkKind, bool>? OnSetStacksMarked { get; init; }
    public Action<uint, bool>? OnLinkItem { get; init; }
    public Action<uint, bool>? OnTryOnItem { get; init; }
}

/// <summary>
/// Renders a single FFXIV inventory slot cell with real Lumina item texture, HQ sheen/badge,
/// stack quantity, game rarity trim, protection lock, movement/diff indicator, search highlight,
/// reliable pointer-based drag-and-drop, context menu, and rich tooltip (Sections 6.3 &amp; 6.4).
/// </summary>
public static class InventoryItemCell
{
    public static void Draw(
        ContainerGridViewModel container,
        InventoryCellViewModel cell,
        OrganizerState organizerState,
        IReadOnlyList<ContainerGridViewModel> editableTargets,
        MaidTheme theme,
        MaidAssetProvider assets,
        InventoryGridCallbacks callbacks)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var size = new Vector2(s.InventoryCellSize, s.InventoryCellSize);
        var pos = ImGui.GetCursorScreenPos();
        var max = pos + size;

        var isEmpty = cell.VisualKind == InventoryCellVisualKind.Empty || cell.Stack is null;
        var isSelected = !isEmpty && !string.IsNullOrWhiteSpace(cell.OriginSlotKey) && organizerState.SelectedSlotKeys.Contains(cell.OriginSlotKey);

        ImGui.InvisibleButton($"##cell_{container.ContainerId}_{cell.LinearSlotIndex}", size);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var leftClicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);

        if (!isEmpty && !string.IsNullOrWhiteSpace(cell.OriginSlotKey))
        {
            organizerState.RegisterRenderedSelectableCell(cell.OriginSlotKey!, pos, max);
        }

        if (string.Equals(organizerState.PendingFocusSlotKey, cell.OriginSlotKey, StringComparison.Ordinal))
        {
            // Record the exact cell bounds. OrganizerWindow scrolls only its cabinet child to this rect.
            organizerState.ReportFocusCellRect(cell.OriginSlotKey!, pos.Y, max.Y);
        }

        if (leftClicked)
        {
            var io = ImGui.GetIO();
            if (!isEmpty)
            {
                organizerState.IsBoxSelectCandidate = false;
                if (!io.KeyCtrl && !io.KeyShift && isSelected && organizerState.SelectedSlotKeys.Count > 1)
                {
                    // Keep multi-selection intact on mouse-down so dragging moves the whole batch;
                    // collapse to this single item on mouse-release only if no drag occurred.
                    organizerState.PendingSingleSelectSlotKey = cell.OriginSlotKey;
                }
                else
                {
                    organizerState.PendingSingleSelectSlotKey = null;
                    organizerState.HandleCellSelectionClick(container, cell, io.KeyCtrl, io.KeyShift);
                }
            }
        }

        // Pointer-based Drag Source: raw mouse tracking so it never depends on ImGui item activation.
        if (!isEmpty && cell.IsDraggable && !organizerState.IsDragActive && !organizerState.IsBoxSelecting)
        {
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && ImGui.IsMouseHoveringRect(pos, max, clip: true))
            {
                organizerState.DragCandidateSlotKey = cell.OriginSlotKey;
                organizerState.DragCandidateStartPos = ImGui.GetMousePos();
                organizerState.IsBoxSelectCandidate = false;
            }
            else if (organizerState.DragCandidateSlotKey == cell.OriginSlotKey
                     && ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var delta = ImGui.GetMousePos() - organizerState.DragCandidateStartPos;
                if (delta.LengthSquared() >= 16f)
                {
                    var batch = organizerState.GetDragBatchForCell(cell);
                    if (batch.Count > 0)
                    {
                        organizerState.DraggingSlotKeys = batch.ToList();
                    }
                    organizerState.DragCandidateSlotKey = null;
                    organizerState.PendingSingleSelectSlotKey = null;
                }
            }
        }

        // Pointer-based Drop Target: works across containers, scrolling, and popped-out ContainerWindows!
        var isDropHovered = false;
        if (organizerState.IsDragActive && container.IsEditable && ImGui.IsMouseHoveringRect(pos, max, clip: true))
        {
            isDropHovered = true;
            organizerState.HoverDropContainerId = container.ContainerId;

            // Single-stack drops always retain the exact hovered destination slot. The planner
            // handles occupied cells as a merge or position swap; multi-stack drops target only
            // the container so their relative layout remains deterministic.
            organizerState.HoverDropLinearSlot = organizerState.DraggingSlotKeys.Count == 1
                ? cell.LinearSlotIndex
                : null;
        }

        var drawList = ImGui.GetWindowDrawList();
        var isOutgoingGhost = organizerState.ViewMode == OrganizerViewMode.Diff
            && cell.VisualKind == InventoryCellVisualKind.OutgoingGhost;

        // 1. Cell background
        var bgCol = !container.IsAvailable
            ? p.CellUnavailableBg
            : isEmpty || isOutgoingGhost
                ? (hovered && container.IsEditable ? p.CellHoverBg : p.CellEmptyBg)
                : (hovered ? p.CellHoverBg : p.CellBg);
        drawList.AddRectFilled(pos, max, MaidColors.ToU32(bgCol), s.CellRounding);
        var diffTint = isEmpty || isOutgoingGhost || organizerState.ViewMode != OrganizerViewMode.Diff ? (Vector4?)null
            : cell.IsDisposalSuggested ? MaidColors.DiffNpcSale
            : cell.IsConsolidated ? MaidColors.DiffConsolidation
            : cell.IsDiffMoved ? MaidColors.DiffMovingOut : null;

        if (!isEmpty)
        {
            var stack = cell.Stack!;
            var meta = cell.Metadata;
            var isBeingDragged = organizerState.IsDragActive
                && !string.IsNullOrWhiteSpace(cell.OriginSlotKey)
                && organizerState.DraggingSlotKeys.Contains(cell.OriginSlotKey);

            var alpha = !container.IsAvailable
                ? 0.42f
                : isBeingDragged
                    ? 0.35f
                    : cell.IsLocked
                        ? 0.24f
                        : !cell.MatchesActiveFilter
                            ? 0.24f
                            : cell.VisualKind == InventoryCellVisualKind.OutgoingGhost
                                ? (isOutgoingGhost ? 0.18f : 0.45f)
                                : 1.0f;

            var pad = MathF.Max(2f, 2.5f * s.Scale);
            var iconMin = new Vector2(pos.X + pad, pos.Y + pad);
            var iconMax = new Vector2(max.X - pad, max.Y - pad);
            // 2. Real FFXIV item icon via ITextureProvider (with clean monogram fallback if headless)
            if (meta is not null && assets.TryGetItemIcon(meta.IconId, stack.IsHq, out var tex) && tex is not null)
            {
                var color = diffTint.HasValue
                    ? Vector4.Lerp(Vector4.One, diffTint.Value, 0.75f)
                    : cell.IsLocked
                        ? new Vector4(0.62f, 0.62f, 0.68f, 1f)
                        : Vector4.One;
                color.W = alpha;
                var tint = MaidColors.ToU32(color);
                drawList.AddImageRounded(tex.Handle, iconMin, iconMax, Vector2.Zero, Vector2.One, tint, MathF.Max(1f, s.CellRounding - 1f));
            }
            else
            {
                var fallbackLabel = BuildFallbackMonogram(meta?.Name, stack.ItemId);
                var ts = ImGui.CalcTextSize(fallbackLabel);
                var tx = pos.X + ((size.X - ts.X) * 0.5f);
                var ty = pos.Y + ((size.Y - ts.Y) * 0.5f);
                drawList.AddText(new Vector2(tx, ty), MaidColors.ToU32(MaidColors.WithAlpha(diffTint ?? p.TextSecondary, alpha)), fallbackLabel);
            }

            // 3. Game rarity trim along bottom inner edge
            if (meta is not null && meta.Rarity > 1)
            {
                var rarCol = MaidColors.WithAlpha(MaidColors.GetRarityColor(meta.Rarity), 0.85f * alpha);
                drawList.AddRectFilled(
                    new Vector2(pos.X + 2f, max.Y - MathF.Max(2f, 2.5f * s.Scale)),
                    new Vector2(max.X - 2f, max.Y - 1f),
                    MaidColors.ToU32(rarCol));
            }

            // 4. HQ marker at top-left (FontAwesome Star, never tofu)
            if (stack.IsHq)
            {
                var hqPos = new Vector2(pos.X + (2.5f * s.Scale), pos.Y + (2f * s.Scale));
                var hqBadgeSz = new Vector2(13f * s.Scale, 12f * s.Scale);
                drawList.AddRectFilled(
                    hqPos,
                    hqPos + hqBadgeSz,
                    MaidColors.ToU32(new Vector4(0.10f, 0.09f, 0.13f, 0.82f * alpha)),
                    2f);
                MaidIcon.DrawAt(drawList, hqPos + new Vector2(1.5f * s.Scale, 0.5f * s.Scale), FontAwesomeIcon.Star, MaidColors.WithAlpha(p.AccentGold, alpha));
            }

            // 5. Top-right state indicator
            if (!isOutgoingGhost)
                DrawTopRightStateMarker(drawList, cell, pos, max, s.Scale, alpha,
                    organizerState.ViewMode != OrganizerViewMode.Diff || cell.IsDiffMoved);

            if (!isOutgoingGhost && cell.StackOverride is { HasAnyMark: true } markOverride)
            {
                DrawItemMarkMarkers(drawList, markOverride, pos, max, s.Scale, alpha);
            }

            // 6. Stack quantity overlay at bottom-right
            if (cell.DisplayQuantity > 1 || cell.IsConsolidated)
            {
                var qtyStr = FormatCompactQuantity(cell.DisplayQuantity);
                var qSize = ImGui.CalcTextSize(qtyStr);
                var qx = max.X - qSize.X - (3f * s.Scale);
                var qy = max.Y - qSize.Y - (2.5f * s.Scale);

                drawList.AddRectFilled(
                    new Vector2(qx - 2f, qy),
                    new Vector2(max.X - 1.5f, max.Y - 1.5f),
                    MaidColors.ToU32(new Vector4(0.08f, 0.08f, 0.11f, 0.78f * alpha)),
                    2f);

                var qtyColor = cell.IsConsolidated ? MaidColors.DiffConsolidation : MaidColors.Apron;
                drawList.AddText(new Vector2(qx, qy), MaidColors.ToU32(MaidColors.WithAlpha(qtyColor, alpha)), qtyStr);
            }
        }

        var isNavigationTarget = !isEmpty && organizerState.IsNavigationTarget(cell.OriginSlotKey);

        // 7. Cell frame border: Navigation target > Drop Target > Selected > User protection > Search Match > Default.
        if (isOutgoingGhost)
        {
            // Outgoing stacks remain visible as a faint trace of their original slot.
        }
        else if (isNavigationTarget)
        {
            drawList.AddRectFilled(pos - new Vector2(3f, 3f), max + new Vector2(3f, 3f), MaidColors.ToU32(MaidColors.NavigationHighlightFill), s.CellRounding + 2f);
            drawList.AddRect(pos - new Vector2(3f, 3f), max + new Vector2(3f, 3f), MaidColors.ToU32(MaidColors.NavigationHighlightSurround), s.CellRounding + 2f, ImDrawFlags.None, 5f);
            drawList.AddRect(pos, max, MaidColors.ToU32(MaidColors.NavigationHighlight), s.CellRounding, ImDrawFlags.None, 3f);
            var targetLabel = "TARGET";
            var targetSize = ImGui.CalcTextSize(targetLabel);
            var labelPos = new Vector2(pos.X + MathF.Max(0f, (size.X - targetSize.X) * 0.5f), pos.Y + size.Y - targetSize.Y - 1f);
            drawList.AddRectFilled(labelPos - new Vector2(2f, 0f), labelPos + targetSize + new Vector2(2f, 1f), MaidColors.ToU32(MaidColors.NavigationHighlightSurround), 2f);
            drawList.AddText(labelPos, MaidColors.ToU32(MaidColors.NavigationHighlight), targetLabel);
        }
        else if (isDropHovered)
        {
            drawList.AddRectFilled(pos, max, MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.22f)), s.CellRounding);
            drawList.AddRect(pos, max, MaidColors.ToU32(p.AccentPrimary), s.CellRounding, ImDrawFlags.None, s.SelectedCellBorderThickness);
        }
        else if (isSelected)
        {
            drawList.AddRect(pos, max, MaidColors.ToU32(MaidColors.Rose), s.CellRounding, ImDrawFlags.None, s.SelectedCellBorderThickness);
        }
        else if (!isEmpty && cell.IsProtected)
        {
            // User protection uses an outline plus the shield badge, not color alone.
            drawList.AddRect(pos, max, MaidColors.ToU32(MaidColors.StatusProtected), s.CellRounding, ImDrawFlags.None, MathF.Max(2f, s.SelectedCellBorderThickness));
        }
        else if (!isEmpty && cell.IsSearchHighlight)
        {
            drawList.AddRect(pos, max, MaidColors.ToU32(MaidColors.Lavender), s.CellRounding, ImDrawFlags.None, s.SelectedCellBorderThickness);
        }
        else
        {
            drawList.AddRect(pos, max, MaidColors.ToU32(p.BorderSubtle), s.CellRounding, ImDrawFlags.None, 1f);
        }

        if (diffTint.HasValue)
        {
            var inset = new Vector2(1.5f * s.Scale);
            drawList.AddRect(pos + inset, max - inset, MaidColors.ToU32(diffTint.Value),
                MathF.Max(1f, s.CellRounding - 1f), ImDrawFlags.None, MathF.Max(3f, 3.5f * s.Scale));
        }

        // 8. Tooltip & Context Menu for occupied cells (suppress tooltip while actively dragging)
        if (!isEmpty)
        {
            if (hovered && !organizerState.IsDragActive)
            {
                var names = organizerState.ContainerDisplayNames;
                var currentName = names.GetValueOrDefault(cell.Stack!.ContainerId, cell.Stack.ContainerId);
                string? plannedName = null;
                if (cell.Placement is not null)
                {
                    plannedName = cell.IsProposedNpcSale
                        ? "NPC Vendor (Appraisal Review)"
                        : names.GetValueOrDefault(cell.Placement.TargetContainerId, cell.Placement.TargetContainerId);
                }

                var signerName = cell.Stack.CrafterContentId != 0
                    ? callbacks.ResolveCharacterName?.Invoke(cell.Stack.CrafterContentId)
                    : null;
                MaidTooltip.DrawItemTooltip(
                    theme,
                    assets,
                    cell.Stack,
                    cell.Metadata,
                    currentName,
                    plannedName,
                    cell.Placement,
                    cell.StackOverride,
                    cell.ItemOverride,
                    cell.PriceEvaluation,
                    cell.Ownership,
                    cell.Disposition,
                    cell.DisplayQuantity,
                    signerName,
                    cell.IsLocked,
                    cell.Supercategory);
            }

            if (!organizerState.IsDragActive)
            {
                DrawCellContextMenu(container, cell, organizerState, editableTargets, callbacks);
            }
        }
    }

    private static void DrawTopRightStateMarker(
        ImDrawListPtr drawList,
        InventoryCellViewModel cell,
        Vector2 pos,
        Vector2 max,
        float scale,
        float alpha,
        bool showMovement)
    {
        var cornerSize = MathF.Max(7f, 9f * scale);
        var p1 = new Vector2(max.X - cornerSize, pos.Y + 1f);
        var p2 = new Vector2(max.X - 1f, pos.Y + 1f);
        var p3 = new Vector2(max.X - 1f, pos.Y + cornerSize);

        if (cell.IsProtected)
        {
            var badgeMin = new Vector2(max.X - (15f * scale), pos.Y + 1f);
            var badgeMax = new Vector2(max.X - 1f, pos.Y + (14f * scale));
            drawList.AddRectFilled(badgeMin, badgeMax, MaidColors.ToU32(new Vector4(0.09f, 0.11f, 0.18f, 0.94f * alpha)), 2f);
            drawList.AddRect(badgeMin, badgeMax, MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.StatusProtected, alpha)), 2f, ImDrawFlags.None, 1f);
            MaidIcon.DrawAt(drawList, badgeMin + new Vector2(2f * scale, 1f * scale), FontAwesomeIcon.ShieldAlt, MaidColors.WithAlpha(MaidColors.StatusProtected, alpha));
            return;
        }

        if (cell.IsLocked)
        {
            var badgeAlpha = MathF.Max(alpha, 0.45f);
            var badgeMin = new Vector2(max.X - (15f * scale), pos.Y + 1f);
            var badgeMax = new Vector2(max.X - 1f, pos.Y + (14f * scale));
            drawList.AddRectFilled(badgeMin, badgeMax, MaidColors.ToU32(new Vector4(0.09f, 0.11f, 0.18f, 0.94f * badgeAlpha)), 2f);
            drawList.AddRect(badgeMin, badgeMax, MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.StatusLocked, badgeAlpha)), 2f, ImDrawFlags.None, 1f);
            MaidIcon.DrawAt(drawList, badgeMin + new Vector2(2f * scale, 1f * scale), FontAwesomeIcon.Lock, MaidColors.WithAlpha(MaidColors.StatusLocked, badgeAlpha));
            return;
        }

        if (cell.IsUserPinned)
        {
            drawList.AddTriangleFilled(p1, p2, p3, MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.Rose, 0.95f * alpha)));
            return;
        }

        if (cell.IsProposedNpcSale)
        {
            drawList.AddTriangleFilled(p1, p2, p3, MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.DiffNpcSale, 0.92f * alpha)));
            return;
        }

        if (showMovement && cell.IsMovingOut)
        {
            drawList.AddTriangleFilled(p1, p2, p3, MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.DiffMovingOut, 0.92f * alpha)));
            return;
        }

        if (cell.IsConsolidated)
        {
            drawList.AddTriangleFilled(p1, p2, p3, MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.DiffConsolidation, 0.92f * alpha)));
            return;
        }

        if (showMovement && cell.IsNewlyAssigned)
        {
            drawList.AddTriangleFilled(p1, p2, p3, MaidColors.ToU32(MaidColors.WithAlpha(MaidColors.DiffNewlyAssigned, 0.92f * alpha)));
        }
    }

    private static void DrawItemMarkMarkers(
        ImDrawListPtr drawList,
        StackLayoutOverride stackOverride,
        Vector2 pos,
        Vector2 max,
        float scale,
        float alpha)
    {
        var marks = new List<(FontAwesomeIcon Icon, Vector4 Color)>(3);
        if (stackOverride.MarkedForGcTurnIn)
        {
            marks.Add((FontAwesomeIcon.Gift, MaidColors.Gold));
        }
        if (stackOverride.MarkedForNpcSale)
        {
            marks.Add((FontAwesomeIcon.Coins, MaidColors.DiffNpcSale));
        }
        if (stackOverride.MarkedForDesynth)
        {
            marks.Add((FontAwesomeIcon.Hammer, MaidColors.Lavender));
        }

        if (marks.Count == 0)
        {
            return;
        }

        var badgeSize = MathF.Max(8f, 10f * scale);
        var gap = 1.5f * scale;
        var startX = pos.X + (2.5f * scale);
        var y = max.Y - badgeSize - (2f * scale);
        for (var i = 0; i < marks.Count; i++)
        {
            var badgeMin = new Vector2(startX + (i * (badgeSize + gap)), y);
            var badgeMax = badgeMin + new Vector2(badgeSize, badgeSize);
            drawList.AddRectFilled(badgeMin, badgeMax, MaidColors.ToU32(new Vector4(0.08f, 0.08f, 0.11f, 0.88f * alpha)), 2f);
            drawList.AddRect(badgeMin, badgeMax, MaidColors.ToU32(MaidColors.WithAlpha(marks[i].Color, 0.9f * alpha)), 2f, ImDrawFlags.None, 1f);
            MaidIcon.DrawAt(drawList, badgeMin + new Vector2(1.5f * scale, 0.5f * scale), marks[i].Icon, MaidColors.WithAlpha(marks[i].Color, alpha));
        }
    }

    private static void DrawCellContextMenu(
        ContainerGridViewModel container,
        InventoryCellViewModel cell,
        OrganizerState organizerState,
        IReadOnlyList<ContainerGridViewModel> editableTargets,
        InventoryGridCallbacks callbacks)
    {
        if (string.IsNullOrWhiteSpace(cell.OriginSlotKey) || cell.Stack is null)
        {
            return;
        }

        using var popup = ImRaii.ContextPopupItem($"ctx_{container.ContainerId}_{cell.LinearSlotIndex}");
        if (!popup)
        {
            return;
        }

        var itemName = cell.Metadata?.Name ?? $"Item #{cell.Stack.ItemId}";
        var targetKeys = organizerState.SelectedSlotKeys.Contains(cell.OriginSlotKey) && organizerState.SelectedSlotKeys.Count > 1
            ? organizerState.SelectedSlotKeys.ToList()
            : new List<string> { cell.OriginSlotKey };

        var batchLabel = targetKeys.Count > 1 ? $"{targetKeys.Count} Selected Stacks" : itemName;
        ImGui.TextDisabled(batchLabel);
        ImGui.Separator();

        var movableKeys = organizerState.GetMovableBatchForCell(cell);
        if (movableKeys.Count > 0 && editableTargets.Count > 0)
        {
            var moveLabel = movableKeys.Count > 1 ? $"{movableKeys.Count} Selected Stacks" : itemName;
            using var moveMenu = ImRaii.Menu($"Move {moveLabel} to Compartment");
            if (moveMenu)
            {
                foreach (var target in editableTargets)
                {
                    var label = !string.IsNullOrWhiteSpace(target.RoleName)
                        ? $"{target.DisplayName} — {target.RoleName} ({target.PlannedOccupiedSlots}/{target.Capacity})###move_{target.ContainerId}"
                        : $"{target.DisplayName} ({target.PlannedOccupiedSlots}/{target.Capacity})###move_{target.ContainerId}";
                    if (ImGui.MenuItem(label))
                    {
                        callbacks.OnDropStacks(movableKeys, target.ContainerId, null);
                    }
                }
            }
        }

        if (container.ContainerId == OrganizerState.DecisionLimboContainerId && !cell.IsLocked)
        {
            var origName = organizerState.ContainerDisplayNames.GetValueOrDefault(cell.Stack.ContainerId, cell.Stack.ContainerId);
            if (ImGui.MenuItem($"Keep in original inventory ({origName})"))
            {
                callbacks.OnDropStacks([cell.OriginSlotKey], cell.Stack.ContainerId, null);
            }
        }

        if (!string.IsNullOrWhiteSpace(cell.StackOverride?.TargetContainerId) && ImGui.MenuItem("Return stack to original inventory list"))
        {
            callbacks.OnRevertStacks(targetKeys);
        }

        // Item protection applies to this exact item identity/stack and persists.
        if (!container.IsReadOnlyType && !cell.IsLocked)
        {
            var isProtected = cell.IsProtected;
            if (ImGui.MenuItem(isProtected ? "Remove protection" : "Protect item"))
            {
                callbacks.OnSetStacksProtected(targetKeys, !isProtected);
            }
        }

        ImGui.Separator();

        using (var selectAllMenu = ImRaii.Menu("Select all"))
        {
            if (selectAllMenu)
            {
                var uiCategory = !string.IsNullOrWhiteSpace(cell.Metadata?.UiCategoryName)
                    ? cell.Metadata!.UiCategoryName
                    : "Uncategorized";
                if (ImGui.MenuItem($"Same UI category ({uiCategory})"))
                {
                    var count = organizerState.SelectAllSameUiCategory(cell);
                    organizerState.SetFeedback(
                        count > 0 ? $"Selected {count} stack(s) in UI category '{uiCategory}'." : "No other stacks found in this UI category.",
                        isError: count == 0);
                }

                if (cell.Supercategory != ItemSupercategory.None)
                {
                    var superLabel = ItemSupercategoryResolver.DisplayName(cell.Supercategory);
                    if (ImGui.MenuItem($"Same supercategory ({superLabel})"))
                    {
                        var count = organizerState.SelectAllSameSupercategory(cell);
                        organizerState.SetFeedback(
                            count > 0 ? $"Selected {count} stack(s) in '{superLabel}'." : $"No stacks found in '{superLabel}'.",
                            isError: count == 0);
                    }
                }

                if (ImGui.MenuItem("Occurrences of this same item in all bags"))
                {
                    var count = organizerState.SelectAllSameItemOccurrences(cell);
                    organizerState.SetFeedback(
                        count > 0 ? $"Selected {count} stack(s) of {itemName} across all bags." : $"No occurrences of {itemName} found.",
                        isError: count == 0);
                }
            }
        }

        if (callbacks.OnSetStacksMarked is not null)
        {
            var isGcMarked = cell.StackOverride?.IsMarked(ItemMarkKind.GcTurnIn) == true;
            if (ImGui.MenuItem("Mark for GC Turn in", "", isGcMarked))
            {
                callbacks.OnSetStacksMarked(targetKeys, ItemMarkKind.GcTurnIn, !isGcMarked);
            }

            var isNpcSaleMarked = cell.StackOverride?.IsMarked(ItemMarkKind.NpcSale) == true;
            if (ImGui.MenuItem("Mark for NPC sale", "", isNpcSaleMarked))
            {
                callbacks.OnSetStacksMarked(targetKeys, ItemMarkKind.NpcSale, !isNpcSaleMarked);
            }

            var isDesynthMarked = cell.StackOverride?.IsMarked(ItemMarkKind.Desynth) == true;
            if (ImGui.MenuItem("Mark for Desynth", "", isDesynthMarked))
            {
                callbacks.OnSetStacksMarked(targetKeys, ItemMarkKind.Desynth, !isDesynthMarked);
            }
        }

        if (callbacks.OnLinkItem is not null && ImGui.MenuItem("Link"))
        {
            callbacks.OnLinkItem(cell.Stack.ItemId, cell.Stack.IsHq);
        }

        if (callbacks.OnTryOnItem is not null
            && ItemSupercategoryResolver.CanTryOn(cell.Metadata)
            && ImGui.MenuItem("Try on"))
        {
            callbacks.OnTryOnItem(cell.Stack.ItemId, cell.Stack.IsHq);
        }

        if (ImGui.MenuItem("Search item"))
        {
            callbacks.OnSearchItem(cell.Stack.ItemId, cell.Stack.IsHq);
        }

        if (string.Equals(cell.Metadata?.Name, "Ceremony Invitation", StringComparison.OrdinalIgnoreCase))
        {
            var expired = organizerState.IsInvitationConfirmedExpired(cell.OriginSlotKey);
            if (ImGui.MenuItem(expired ? "Remove expired confirmation" : "Confirm invitation has expired"))
                callbacks.OnConfirmInvitationExpiry?.Invoke(cell.OriginSlotKey, !expired);
        }

        if (cell.StackOverride?.IsAmbiguous == true)
        {
            ImGui.Separator();
            if (ImGui.MenuItem("Confirm Override on This Stack"))
            {
                callbacks.OnResolveAmbiguousOverride(cell.StackOverride.OriginSlotKey, cell.OriginSlotKey);
            }
            if (ImGui.MenuItem("Dismiss Ambiguous Override"))
            {
                callbacks.OnResolveAmbiguousOverride(cell.StackOverride.OriginSlotKey, null);
            }
        }
    }

    private static string BuildFallbackMonogram(string? name, uint itemId)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return $"#{itemId % 100}";
        }

        var trimmed = name.Trim();
        return trimmed.Length <= 2 ? trimmed.ToUpperInvariant() : trimmed[..2].ToUpperInvariant();
    }

    private static string FormatCompactQuantity(int quantity)
    {
        if (quantity >= 10_000)
        {
            return $"{quantity / 1000}k";
        }
        return quantity.ToString();
    }
}
