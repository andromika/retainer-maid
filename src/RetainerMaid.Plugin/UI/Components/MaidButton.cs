using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Reusable Gothic Maid button styles (Primary Rose, Secondary Lavender, Neutral, Emergency Danger, and Ribbon Nav).
/// </summary>
public static class MaidButton
{
    public static bool Primary(string label, MaidTheme theme, Vector2 size = default)
    {
        var p = theme.Palette;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, p.AccentPrimary);
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, p.AccentPrimaryHover);
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, p.AccentPrimaryActive);
        using var c4 = ImRaii.PushColor(ImGuiCol.Text, p.TextOnAccent);
        return ImGui.Button(label, size);
    }

    public static bool Secondary(string label, MaidTheme theme, Vector2 size = default)
    {
        var p = theme.Palette;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, MaidColors.WithAlpha(p.AccentSecondary, 0.25f));
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, MaidColors.WithAlpha(p.AccentSecondary, 0.40f));
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, MaidColors.WithAlpha(p.AccentSecondary, 0.55f));
        using var c4 = ImRaii.PushColor(ImGuiCol.Border, p.AccentSecondary);
        return ImGui.Button(label, size);
    }

    public static bool Neutral(string label, MaidTheme theme, Vector2 size = default)
    {
        _ = theme;
        return ImGui.Button(label, size);
    }

    public static bool Small(string label, MaidTheme theme, bool active = false)
    {
        var p = theme.Palette;
        if (!active)
        {
            return ImGui.SmallButton(label);
        }

        using var c1 = ImRaii.PushColor(ImGuiCol.Button, MaidColors.WithAlpha(p.AccentPrimary, 0.30f));
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, MaidColors.WithAlpha(p.AccentPrimary, 0.45f));
        using var c3 = ImRaii.PushColor(ImGuiCol.Border, p.AccentPrimary);
        return ImGui.SmallButton(label);
    }

    public static bool Danger(string label, MaidTheme theme, Vector2 size = default)
    {
        var p = theme.Palette;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, p.DangerBg);
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, p.DangerHovered);
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, p.DangerActive);
        using var c4 = ImRaii.PushColor(ImGuiCol.Text, MaidColors.Apron);
        return ImGui.Button(label, size);
    }

    /// <summary>
    /// Draws a sidebar navigation item with a subtle rose ribbon marker when selected.
    /// </summary>
    public static bool NavItem(
        string id,
        string iconGlyph,
        string label,
        bool isSelected,
        bool collapsed,
        MaidTheme theme,
        string? badgeText = null)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        var width = ImGui.GetContentRegionAvail().X;
        var height = (theme.Style.Density == MaidUiDensity.Compact ? 30f : 36f) * s;

        var pos = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton($"##nav_{id}", new Vector2(MathF.Max(24f, width), height));
        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();

        var min = pos;
        var max = new Vector2(pos.X + width, pos.Y + height);

        if (isSelected)
        {
            drawList.AddRectFilled(
                min,
                max,
                MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.20f)),
                theme.Style.FrameRounding);
            drawList.AddRect(
                min,
                max,
                MaidColors.ToU32(MaidColors.WithAlpha(p.AccentPrimary, 0.65f)),
                theme.Style.FrameRounding);

            // Subtle ribbon bar along left edge
            drawList.AddRectFilled(
                min,
                new Vector2(min.X + MathF.Max(3f, 3.5f * s), max.Y),
                MaidColors.ToU32(p.AccentPrimary),
                theme.Style.FrameRounding);
        }
        else if (hovered)
        {
            drawList.AddRectFilled(
                min,
                max,
                MaidColors.ToU32(p.ButtonHovered),
                theme.Style.FrameRounding);
        }

        var textColor = MaidColors.ToU32(isSelected ? p.AccentPrimary : p.TextPrimary);
        var fontSize = ImGui.GetFontSize();
        var textY = min.Y + ((height - fontSize) * 0.5f);

        if (collapsed)
        {
            var glyphWidth = ImGui.CalcTextSize(iconGlyph).X;
            drawList.AddText(new Vector2(min.X + ((width - glyphWidth) * 0.5f), textY), textColor, iconGlyph);
            if (hovered)
            {
                using var tip = ImRaii.Tooltip();
                if (tip.Alive)
                {
                    ImGui.TextUnformatted(string.IsNullOrWhiteSpace(badgeText) ? label : $"{label} ({badgeText})");
                }
            }
        }
        else
        {
            var prefix = isSelected && theme.ShowDecorations ? "♡ " : string.Empty;
            var display = $"{prefix}{iconGlyph}  {label}";
            drawList.AddText(new Vector2(min.X + (10f * s), textY), textColor, display);

            if (!string.IsNullOrWhiteSpace(badgeText))
            {
                var bw = ImGui.CalcTextSize(badgeText).X;
                var bx = max.X - bw - (10f * s);
                if (bx > min.X + (90f * s))
                {
                    drawList.AddText(new Vector2(bx, textY), MaidColors.ToU32(p.AccentSecondary), badgeText);
                }
            }
        }

        return clicked;
    }
}
