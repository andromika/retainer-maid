using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Reusable Gothic Maid button styles (Primary Rose, Secondary Lavender, Neutral, Emergency Danger, and Ribbon Nav).
/// </summary>
public static class MaidButton
{
    public const float MinButtonHeight = 24f;

    private static Vector2 WithMinHeight(MaidTheme theme, string label, Vector2 size, Vector2 padding)
    {
        var minHeight = MinButtonHeight * theme.Style.Scale;
        var naturalHeight = ImGui.CalcTextSize(label).Y + (padding.Y * 2f);
        var height = size.Y > 0f ? MathF.Max(size.Y, minHeight) : MathF.Max(naturalHeight, minHeight);
        return new Vector2(size.X, height);
    }

    public static bool Primary(string label, MaidTheme theme, Vector2 size = default)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, p.AccentPrimary);
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, p.AccentPrimaryHover);
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, p.AccentPrimaryActive);
        using var c4 = ImRaii.PushColor(ImGuiCol.Text, p.TextOnAccent);
        
        // Adjust padding for consistent look
        var padding = new Vector2(12f * s, 8f * s);
        using var paddingScope = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding);
        return ImGui.Button(label, WithMinHeight(theme, label, size, padding));
    }

    public static bool Secondary(string label, MaidTheme theme, Vector2 size = default)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, MaidColors.WithAlpha(p.AccentSecondary, 0.25f));
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, MaidColors.WithAlpha(p.AccentSecondary, 0.40f));
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, MaidColors.WithAlpha(p.AccentSecondary, 0.55f));
        using var c4 = ImRaii.PushColor(ImGuiCol.Border, p.AccentSecondary);
        
        // Adjust padding for consistent look
        var padding = new Vector2(12f * s, 8f * s);
        using var paddingScope = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding);
        return ImGui.Button(label, WithMinHeight(theme, label, size, padding));
    }

    public static bool Neutral(string label, MaidTheme theme, Vector2 size = default)
    {
        var s = theme.Style.Scale;
        // Adjust padding for consistent look
        var padding = new Vector2(12f * s, 8f * s);
        using var paddingScope = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding);
        return ImGui.Button(label, WithMinHeight(theme, label, size, padding));
    }

    public static bool Small(string label, MaidTheme theme, bool active = false, Vector2? framePadding = null)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        var padding = framePadding ?? new Vector2(8f * s, 4f * s);
        using var paddingScope = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding);
        
        var buttonSize = WithMinHeight(theme, label, default, padding);
        if (!active)
        {
            return ImGui.Button(label, buttonSize);
        }

        using var c1 = ImRaii.PushColor(ImGuiCol.Button, MaidColors.WithAlpha(p.AccentPrimary, 0.30f));
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, MaidColors.WithAlpha(p.AccentPrimary, 0.45f));
        using var c3 = ImRaii.PushColor(ImGuiCol.Border, p.AccentPrimary);
        return ImGui.Button(label, buttonSize);
    }

    public static bool Danger(string label, MaidTheme theme, Vector2 size = default)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, p.DangerBg);
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, p.DangerHovered);
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, p.DangerActive);
        using var c4 = ImRaii.PushColor(ImGuiCol.Text, MaidColors.Apron);
        
        // Adjust padding for consistent look
        var padding = new Vector2(12f * s, 8f * s);
        using var paddingScope = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding);
        return ImGui.Button(label, WithMinHeight(theme, label, size, padding));
    }

    public static bool Primary(FontAwesomeIcon icon, string label, MaidTheme theme, Vector2 size = default, string? id = null)
        => WithIcon(icon, label, theme, MaidButtonVariant.Primary, size, id);

    public static bool Secondary(FontAwesomeIcon icon, string label, MaidTheme theme, Vector2 size = default, string? id = null)
        => WithIcon(icon, label, theme, MaidButtonVariant.Secondary, size, id);

    public static bool Neutral(FontAwesomeIcon icon, string label, MaidTheme theme, Vector2 size = default, string? id = null)
        => WithIcon(icon, label, theme, MaidButtonVariant.Neutral, size, id);

    public static bool Danger(FontAwesomeIcon icon, string label, MaidTheme theme, Vector2 size = default, string? id = null)
        => WithIcon(icon, label, theme, MaidButtonVariant.Danger, size, id);

    public static bool Small(FontAwesomeIcon icon, string label, MaidTheme theme, bool active = false, string? id = null)
        => WithIcon(icon, label, theme, MaidButtonVariant.Small, default, id, active);

    /// <summary>
    /// Icon-only button using Dalamud's FontAwesome icon font (never a default-font emoji glyph).
    /// </summary>
    public static bool Icon(
        FontAwesomeIcon icon,
        MaidTheme theme,
        string id,
        string? tooltip = null,
        bool active = false,
        Vector2? framePadding = null,
        bool danger = false)
    {
        bool clicked;
        var s = theme.Style.Scale;
        ImGui.PushFont(UiBuilder.IconFont);
        try
        {
            var padding = framePadding ?? new Vector2(8f * s, 4f * s);
            var glyph = MaidIcon.Glyph(icon);
            var glyphSize = ImGui.CalcTextSize(glyph);
            var side = MathF.Max(MinButtonHeight * s, MathF.Max(glyphSize.X + (padding.X * 2f), glyphSize.Y + (padding.Y * 2f)));
            clicked = SmallSized($"{glyph}##{id}", theme, new Vector2(side, side), active, padding, danger);
        }
        finally
        {
            ImGui.PopFont();
        }

        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(tooltip);
            }
        }

        return clicked;
    }

    private enum MaidButtonVariant
    {
        Primary,
        Secondary,
        Neutral,
        Danger,
        Small,
    }

    private static bool WithIcon(
        FontAwesomeIcon icon,
        string label,
        MaidTheme theme,
        MaidButtonVariant variant,
        Vector2 size,
        string? id,
        bool active = false)
    {
        var s = theme.Style.Scale;
        var isSmall = variant == MaidButtonVariant.Small;
        var iconSize = MaidIcon.CalcSize(icon);
        var labelSize = ImGui.CalcTextSize(label);
        var paddingX = (isSmall ? 8f : 12f) * s;
        var paddingY = (isSmall ? 4f : 8f) * s;
        var gap = (isSmall ? 4f : 6f) * s;
        var contentHeight = MathF.Max(iconSize.Y, labelSize.Y);
        var contentWidth = iconSize.X + gap + labelSize.X;
        var naturalSize = new Vector2(
            contentWidth + (paddingX * 2f),
            contentHeight + (paddingY * 2f));
        var buttonSize = new Vector2(
            size.X > 0f ? size.X : naturalSize.X,
            MathF.Max(size.Y > 0f ? size.Y : naturalSize.Y, MinButtonHeight * s));
        // Hidden ImGui label: the visible icon + text are drawn once below, never by ImGui itself.
        var buttonId = $"##{id ?? label}";

        var clicked = variant switch
        {
            MaidButtonVariant.Primary => Primary(buttonId, theme, buttonSize),
            MaidButtonVariant.Secondary => Secondary(buttonId, theme, buttonSize),
            MaidButtonVariant.Neutral => Neutral(buttonId, theme, buttonSize),
            MaidButtonVariant.Danger => Danger(buttonId, theme, buttonSize),
            MaidButtonVariant.Small => SmallSized(buttonId, theme, buttonSize, active),
            _ => SmallSized(buttonId, theme, buttonSize, active),
        };

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var p = theme.Palette;
        var textColor = variant switch
        {
            MaidButtonVariant.Primary => p.TextOnAccent,
            MaidButtonVariant.Danger => MaidColors.Apron,
            _ => p.TextPrimary,
        };

        var drawList = ImGui.GetWindowDrawList();
        var y = min.Y + ((max.Y - min.Y - contentHeight) * 0.5f);
        var x = min.X + MathF.Max(paddingX, (max.X - min.X - contentWidth) * 0.5f);
        MaidIcon.DrawAt(drawList, new Vector2(x, y + ((contentHeight - iconSize.Y) * 0.5f)), icon, textColor);
        drawList.AddText(
            new Vector2(x + iconSize.X + gap, y + ((contentHeight - labelSize.Y) * 0.5f)),
            MaidColors.ToU32(textColor),
            label);

        return clicked;
    }

    private static bool SmallSized(string id, MaidTheme theme, Vector2 size, bool active, Vector2? framePadding = null, bool danger = false)
    {
        var s = theme.Style.Scale;
        var padding = framePadding ?? new Vector2(8f * s, 4f * s);
        using var paddingScope = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, padding);

        if (danger)
        {
            var dp = theme.Palette;
            using var d1 = ImRaii.PushColor(ImGuiCol.Button, dp.DangerBg);
            using var d2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, dp.DangerHovered);
            using var d3 = ImRaii.PushColor(ImGuiCol.ButtonActive, dp.DangerActive);
            using var d4 = ImRaii.PushColor(ImGuiCol.Text, MaidColors.Apron);
            return ImGui.Button(id, size);
        }

        if (!active)
        {
            return ImGui.Button(id, size);
        }

        var p = theme.Palette;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, MaidColors.WithAlpha(p.AccentPrimary, 0.30f));
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, MaidColors.WithAlpha(p.AccentPrimary, 0.45f));
        using var c3 = ImRaii.PushColor(ImGuiCol.Border, p.AccentPrimary);
        return ImGui.Button(id, size);
    }

    /// <summary>
    /// Draws a sidebar navigation item with a subtle rose ribbon marker when selected.
    /// </summary>
    public static bool NavItem(
        string id,
        FontAwesomeIcon icon,
        string label,
        bool isSelected,
        bool collapsed,
        MaidTheme theme,
        string? badgeText = null)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        var width = MaidPanel.GetContentWidth(theme);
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

        var textColorValue = isSelected ? p.AccentPrimary : p.TextPrimary;
        var textColor = MaidColors.ToU32(textColorValue);
        var fontSize = ImGui.GetFontSize();
        var textY = min.Y + ((height - fontSize) * 0.5f);
        var iconSize = MaidIcon.CalcSize(icon);
        var iconY = min.Y + ((height - iconSize.Y) * 0.5f);

        if (collapsed)
        {
            MaidIcon.DrawAt(
                drawList,
                new Vector2(min.X + ((width - iconSize.X) * 0.5f), iconY),
                icon,
                textColorValue);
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
            var cursorX = min.X + (10f * s);
            MaidIcon.DrawAt(drawList, new Vector2(cursorX, iconY), icon, textColorValue);
            cursorX += iconSize.X + (8f * s);

            drawList.AddText(new Vector2(cursorX, textY), textColor, label);

            if (!string.IsNullOrWhiteSpace(badgeText))
            {
                var bw = ImGui.CalcTextSize(badgeText).X;
                var bx = max.X - bw - (10f * s);
                if (bx > min.X + (90f * s))
                {
                    var badgeSize = ImGui.CalcTextSize(badgeText);
                    drawList.AddRectFilled(new Vector2(bx - 4f * s, textY - 1f * s), new Vector2(bx + badgeSize.X + 4f * s, textY + fontSize + 1f * s), MaidColors.ToU32(MaidColors.WithAlpha(p.AccentSecondary, 0.20f)), theme.Style.FrameRounding);
                    drawList.AddText(new Vector2(bx, textY), MaidColors.ToU32(p.AccentSecondary), badgeText);
                }
            }
        }

        return clicked;
    }
}
