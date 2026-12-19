using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Gothic Maid icon helpers backed by Dalamud's FontAwesome 5 icon font.
/// All icon glyphs are pushed with the icon font so they never render as emoji/tofu.
/// </summary>
public static class MaidIcon
{
    public static string Glyph(FontAwesomeIcon icon) => icon.ToIconString();

    /// <summary>
    /// Measures the icon at the current text line height so icons never tower over labels or buttons.
    /// </summary>
    public static Vector2 CalcSize(FontAwesomeIcon icon)
    {
        var targetFontSize = ImGui.GetFontSize();
        ImGui.PushFont(UiBuilder.IconFont);
        try
        {
            var nativeSize = ImGui.CalcTextSize(Glyph(icon));
            var iconFontSize = ImGui.GetFontSize();
            if (iconFontSize > 0f && MathF.Abs(iconFontSize - targetFontSize) > 0.01f)
            {
                var scale = targetFontSize / iconFontSize;
                return new Vector2(nativeSize.X * scale, targetFontSize);
            }

            return nativeSize;
        }
        finally
        {
            ImGui.PopFont();
        }
    }

    public static void Draw(FontAwesomeIcon icon, Vector4 color)
    {
        ImGui.PushFont(UiBuilder.IconFont);
        try
        {
            ImGui.TextColored(color, Glyph(icon));
        }
        finally
        {
            ImGui.PopFont();
        }
    }

    /// <summary>
    /// Draws an icon followed by normal-font label text. The icon uses FontAwesome; the text does not.
    /// </summary>
    public static void DrawInline(FontAwesomeIcon icon, Vector4 color, string text, float gap = 5f)
    {
        Draw(icon, color);
        ImGui.SameLine(0, gap);
        ImGui.TextColored(color, text);
    }

    public static void DrawAt(ImDrawListPtr drawList, Vector2 pos, FontAwesomeIcon icon, Vector4 color)
    {
        // Draw with an explicit font + size so the glyph matches MaidIcon.CalcSize and the current text line.
        drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), pos, MaidColors.ToU32(color), Glyph(icon));
    }
}
