using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Reusable Gothic Maid cards, panels, subtle lace-inspired dividers, and mascot callouts.
/// </summary>
public static class MaidPanel
{
    public static IDisposable BeginCard(string id, MaidTheme theme, Vector2 size = default, bool border = true)
    {
        return new CardScope(id, theme, size, border, theme.Palette.CardBg);
    }

    public static IDisposable BeginSubtlePanel(string id, MaidTheme theme, Vector2 size = default, bool border = true)
    {
        return new CardScope(id, theme, size, border, theme.Palette.PanelBg);
    }

    /// <summary>
    /// Draws a restrained section header with an optional rose/gold emblem.
    /// </summary>
    public static void DrawSectionHeader(string title, MaidTheme theme, string? rightText = null, bool goldHighlight = false)
    {
        var p = theme.Palette;
        if (theme.ShowDecorations)
        {
            ImGui.TextColored(goldHighlight ? p.AccentGold : p.AccentPrimary, goldHighlight ? "❖" : "♡");
            ImGui.SameLine(0, 6f * theme.Style.Scale);
        }

        ImGui.TextColored(p.TextPrimary, title);

        if (!string.IsNullOrWhiteSpace(rightText))
        {
            var textWidth = ImGui.CalcTextSize(rightText).X;
            var avail = ImGui.GetContentRegionAvail().X;
            if (avail > textWidth + 16f)
            {
                ImGui.SameLine(ImGui.GetCursorPosX() + avail - textWidth);
                ImGui.TextColored(p.TextSecondary, rightText);
            }
        }
    }

    /// <summary>
    /// Draws a subtle Victorian lace-inspired scalloped hairline separator when decorations are enabled,
    /// or a clean hairline rule when disabled.
    /// </summary>
    public static void DrawLaceSeparator(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        var pos = ImGui.GetCursorScreenPos();
        var width = MathF.Max(24f, ImGui.GetContentRegionAvail().X);
        var height = theme.ShowDecorations ? 8f * s : 4f * s;

        ImGui.Dummy(new Vector2(width, height));
        var drawList = ImGui.GetWindowDrawList();
        var midY = pos.Y + (height * 0.5f);
        var lineCol = MaidColors.ToU32(p.Separator);

        if (!theme.ShowDecorations)
        {
            drawList.AddLine(new Vector2(pos.X, midY), new Vector2(pos.X + width, midY), lineCol, 1f);
            return;
        }

        var center = pos.X + (width * 0.5f);
        var gap = 14f * s;
        if (width > gap * 3f)
        {
            drawList.AddLine(new Vector2(pos.X, midY), new Vector2(center - gap, midY), lineCol, 1f);
            drawList.AddLine(new Vector2(center + gap, midY), new Vector2(pos.X + width, midY), lineCol, 1f);

            // Tiny diamond & scalloped lace dots at center
            var laceCol = MaidColors.ToU32(p.LaceAccent);
            var r = MathF.Max(1.5f, 2.2f * s);
            drawList.AddQuadFilled(
                new Vector2(center, midY - r),
                new Vector2(center + r, midY),
                new Vector2(center, midY + r),
                new Vector2(center - r, midY),
                laceCol);
            drawList.AddCircleFilled(new Vector2(center - (gap * 0.55f), midY), MathF.Max(1f, 1.2f * s), laceCol);
            drawList.AddCircleFilled(new Vector2(center + (gap * 0.55f), midY), MathF.Max(1f, 1.2f * s), laceCol);
        }
        else
        {
            drawList.AddLine(new Vector2(pos.X, midY), new Vector2(pos.X + width, midY), lineCol, 1f);
        }
    }

    /// <summary>
    /// Renders an optional maid mascot callout banner for welcome, empty-state, or advisor contexts.
    /// Never replaces actual system status; degrades cleanly when mascot display is turned off or headless.
    /// </summary>
    public static void DrawMascotCallout(
        string id,
        MaidTheme theme,
        MaidAssetProvider assets,
        MaidMascotExpression expression,
        string headline,
        string detail,
        Vector4? headlineColor = null)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var cardHeight = theme.ShowMascot
            ? MathF.Max(s.MascotSize + (s.CardPadding.Y * 2f), 62f * s.Scale)
            : 52f * s.Scale;

        using var card = BeginCard(id, theme, new Vector2(0, cardHeight), border: true);
        if (theme.ShowMascot)
        {
            if (assets.TryGetMascotSprite(expression, out var wrap) && wrap is not null)
            {
                ImGui.Image(wrap.Handle, new Vector2(s.MascotSize, s.MascotSize));
            }
            else
            {
                ImGui.TextColored(p.AccentPrimary, MaidAssetProvider.GetMascotFallbackEmblem(expression));
            }
            ImGui.SameLine(0, 10f * s.Scale);
        }

        using (ImRaii.Group())
        {
            ImGui.TextColored(headlineColor ?? p.TextPrimary, headline);
            ImGui.TextColored(p.TextSecondary, detail);
        }
    }

    private sealed class CardScope : IDisposable
    {
        private readonly IDisposable _bgColor;
        private readonly IDisposable _paddingStyle;
        private readonly IDisposable _child;

        public CardScope(string id, MaidTheme theme, Vector2 size, bool border, Vector4 bg)
        {
            _bgColor = ImRaii.PushColor(ImGuiCol.ChildBg, bg);
            _paddingStyle = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, theme.Style.CardPadding);
            _child = ImRaii.Child(id, size, border, ImGuiWindowFlags.None);
        }

        public void Dispose()
        {
            _child.Dispose();
            _paddingStyle.Dispose();
            _bgColor.Dispose();
        }
    }
}
