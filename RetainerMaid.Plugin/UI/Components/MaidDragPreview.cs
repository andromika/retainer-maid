using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;
using RetainerMaid.Plugin.UI.Windows;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Draws a single, always-visible tooltip preview for the active Organizer drag.
/// Keeping this outside the source cell means the dragged item stays visible even when the
/// source cell is scrolled out of a virtualized grid or lives in a popped-out container window.
/// </summary>
public static class MaidDragPreview
{
    public static void Draw(MaidTheme theme, MaidAssetProvider assets, OrganizerState organizerState)
    {
        if (organizerState.DraggingSlotKeys.Count == 0 || !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            return;
        }

        var cell = organizerState.GetDraggedPreviewCell();
        if (cell?.Stack is null)
        {
            return;
        }

        var p = theme.Palette;
        var s = theme.Style;
        var batchCount = organizerState.DraggingSlotKeys.Count;
        var itemName = cell.Metadata?.Name ?? $"Item #{cell.Stack.ItemId}";
        var label = batchCount > 1
            ? $"Move {batchCount} selected stacks"
            : $"{itemName}  x{Math.Max(1, cell.DisplayQuantity)}";

        ImGui.SetNextWindowBgAlpha(0.97f);
        using var bgColor = ImRaii.PushColor(ImGuiCol.WindowBg, p.PopupBg);
        using var popupColor = ImRaii.PushColor(ImGuiCol.PopupBg, p.PopupBg);
        using var textColor = ImRaii.PushColor(ImGuiCol.Text, p.TextPrimary);

        ImGui.BeginTooltip();
        try
        {
            var iconSize = 30f * s.Scale;
            if (cell.Metadata is not null &&
                assets.TryGetItemIcon(cell.Metadata.IconId, cell.Stack.IsHq, out var tex) &&
                tex?.Handle != null)
            {
                ImGui.Image(tex.Handle, new Vector2(iconSize, iconSize));
                ImGui.SameLine(0, 7f * s.Scale);
            }
            else
            {
                ImGui.TextColored(p.AccentSecondary, BuildFallbackMonogram(itemName, cell.Stack.ItemId));
                ImGui.SameLine(0, 7f * s.Scale);
            }

            ImGui.TextColored(p.TextPrimary, label);
        }
        finally
        {
            ImGui.EndTooltip();
        }
    }

    private static string BuildFallbackMonogram(string? name, uint itemId)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return $"#{itemId % 100}";
        }

        var trimmed = name.Trim();
        return trimmed.Length <= 2
            ? trimmed.ToUpperInvariant()
            : $"{trimmed[0]}{trimmed[1]}".ToUpperInvariant();
    }
}
