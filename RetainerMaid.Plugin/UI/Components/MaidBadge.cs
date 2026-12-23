using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Compact pill badge rendering an icon/symbol + label with semantic tinting.
/// </summary>
public static class MaidBadge
{
    public static void Draw(string text, Vector4 accentColor, MaidTheme theme, string? tooltip = null)
    {
        var s = theme.Style.Scale;
        var padX = 6f * s;
        var padY = 2f * s;
        var textSize = ImGui.CalcTextSize(text);
        var size = new Vector2(textSize.X + (padX * 2f), textSize.Y + (padY * 2f));
        var pos = ImGui.GetCursorScreenPos();

        ImGui.Dummy(size);
        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        var max = pos + size;

        drawList.AddRectFilled(
            pos,
            max,
            MaidColors.ToU32(MaidColors.WithAlpha(accentColor, 0.18f)),
            theme.Style.FrameRounding);
        drawList.AddRect(
            pos,
            max,
            MaidColors.ToU32(MaidColors.WithAlpha(accentColor, 0.65f)),
            theme.Style.FrameRounding);
        drawList.AddText(
            new Vector2(pos.X + padX, pos.Y + padY),
            MaidColors.ToU32(accentColor),
            text);

        if (hovered && !string.IsNullOrWhiteSpace(tooltip))
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(tooltip);
            }
        }
    }

    public static void Draw(FontAwesomeIcon icon, string text, Vector4 accentColor, MaidTheme theme, string? tooltip = null)
    {
        if (icon == FontAwesomeIcon.None)
        {
            Draw(text, accentColor, theme, tooltip);
            return;
        }

        var s = theme.Style.Scale;
        var padX = 6f * s;
        var padY = 2f * s;
        var gap = 5f * s;
        var iconSize = MaidIcon.CalcSize(icon);
        var textSize = ImGui.CalcTextSize(text);
        var size = new Vector2(iconSize.X + gap + textSize.X + (padX * 2f), MathF.Max(iconSize.Y, textSize.Y) + (padY * 2f));
        var pos = ImGui.GetCursorScreenPos();

        ImGui.Dummy(size);
        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        var max = pos + size;

        drawList.AddRectFilled(
            pos,
            max,
            MaidColors.ToU32(MaidColors.WithAlpha(accentColor, 0.18f)),
            theme.Style.FrameRounding);
        drawList.AddRect(
            pos,
            max,
            MaidColors.ToU32(MaidColors.WithAlpha(accentColor, 0.65f)),
            theme.Style.FrameRounding);

        var textPos = new Vector2(pos.X + padX, pos.Y + padY);
        MaidIcon.DrawAt(drawList, textPos, icon, accentColor);
        drawList.AddText(textPos + new Vector2(iconSize.X + gap, 0f), MaidColors.ToU32(accentColor), text);

        if (hovered && !string.IsNullOrWhiteSpace(tooltip))
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(tooltip);
            }
        }
    }
}
