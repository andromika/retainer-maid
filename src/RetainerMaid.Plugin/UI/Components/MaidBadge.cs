using System.Numerics;
using Dalamud.Bindings.ImGui;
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
}
