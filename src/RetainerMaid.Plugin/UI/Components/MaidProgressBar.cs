using System.Numerics;
using Dalamud.Bindings.ImGui;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Capacity and progress bar component with semantic fill thresholds and crisp centered overlay text.
/// </summary>
public static class MaidProgressBar
{
    public static void DrawCapacityBar(
        int occupiedSlots,
        int capacitySlots,
        MaidTheme theme,
        float width = -1f,
        string? customOverlay = null,
        int? originalSlots = null)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var contentWidth = MaidPanel.GetContentWidth(theme);
        var availWidth = width <= 0f ? MathF.Max(40f, contentWidth + (width < -1f ? width : 0f)) : width;
        var height = MathF.Max(12f, s.CapacityBarHeight);
        var fraction = capacitySlots > 0 ? Math.Clamp((float)occupiedSlots / capacitySlots, 0f, 1f) : 0f;

        var fillColor = capacitySlots <= 0
            ? MaidColors.StatusUnknown
            : fraction >= 0.96f
                ? MaidColors.StatusError
                : fraction >= 0.85f
                    ? MaidColors.StatusStale
                    : p.AccentPrimary;

        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(availWidth, height));
        var drawList = ImGui.GetWindowDrawList();
        var max = new Vector2(pos.X + availWidth, pos.Y + height);

        drawList.AddRectFilled(pos, max, MaidColors.ToU32(p.FrameBg), s.FrameRounding);

        if (fraction > 0.005f)
        {
            var fillWidth = MathF.Max(s.FrameRounding * 2f, availWidth * fraction);
            fillWidth = MathF.Min(availWidth, fillWidth);
            drawList.AddRectFilled(
                pos,
                new Vector2(pos.X + fillWidth, max.Y),
                MaidColors.ToU32(MaidColors.WithAlpha(fillColor, 0.55f)),
                s.FrameRounding);
        }

        drawList.AddRect(pos, max, MaidColors.ToU32(p.BorderSubtle), s.FrameRounding);

        var overlay = customOverlay;
        if (string.IsNullOrEmpty(overlay))
        {
            if (capacitySlots <= 0)
            {
                overlay = $"{occupiedSlots} slots";
            }
            else if (originalSlots.HasValue && originalSlots.Value != occupiedSlots)
            {
                var delta = occupiedSlots - originalSlots.Value;
                var deltaStr = delta > 0 ? $"+{delta}" : delta.ToString();
                overlay = $"{occupiedSlots} / {capacitySlots} ({fraction:P0}, Δ {deltaStr})";
            }
            else
            {
                overlay = $"{occupiedSlots} / {capacitySlots} ({fraction:P0})";
            }
        }

        var textSize = ImGui.CalcTextSize(overlay);
        if (textSize.Y <= height + 2f && textSize.X <= availWidth - 4f)
        {
            var tx = pos.X + ((availWidth - textSize.X) * 0.5f);
            var ty = pos.Y + ((height - textSize.Y) * 0.5f);
            drawList.AddText(new Vector2(tx, ty), MaidColors.ToU32(p.TextPrimary), overlay);
        }
    }

    public static void DrawOperationProgress(int completed, int total, MaidTheme theme, string? label = null)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var availWidth = MathF.Max(60f, MaidPanel.GetContentWidth(theme));
        var height = MathF.Max(14f, s.CapacityBarHeight + (2f * s.Scale));
        var fraction = total > 0 ? Math.Clamp((float)completed / total, 0f, 1f) : 0f;

        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(availWidth, height));
        var drawList = ImGui.GetWindowDrawList();
        var max = new Vector2(pos.X + availWidth, pos.Y + height);

        drawList.AddRectFilled(pos, max, MaidColors.ToU32(p.FrameBg), s.FrameRounding);
        if (fraction > 0.005f)
        {
            var fillCol = completed >= total && total > 0 ? MaidColors.StatusSuccess : p.AccentSecondary;
            drawList.AddRectFilled(
                pos,
                new Vector2(pos.X + (availWidth * fraction), max.Y),
                MaidColors.ToU32(MaidColors.WithAlpha(fillCol, 0.55f)),
                s.FrameRounding);
        }
        drawList.AddRect(pos, max, MaidColors.ToU32(p.Border), s.FrameRounding);

        var text = label ?? $"{completed} / {total} operations";
        var textSize = ImGui.CalcTextSize(text);
        var tx = pos.X + ((availWidth - textSize.X) * 0.5f);
        var ty = pos.Y + ((height - textSize.Y) * 0.5f);
        drawList.AddText(new Vector2(tx, ty), MaidColors.ToU32(p.TextPrimary), text);
    }
}
