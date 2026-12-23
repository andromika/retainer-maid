using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Reusable Gothic Maid cards, panels, subtle lace-inspired dividers, and mascot callouts.
/// Cards use ImDrawList split-channel groups instead of BeginChild so they auto-size
/// cleanly to their content and never show unnecessary scrollbars.
/// </summary>
public static class MaidPanel
{
    [ThreadStatic]
    private static float _activeCardRightInset;

    /// <summary>Optional asset provider used for decorative divider images (e.g. ribbon.svg).</summary>
    public static MaidAssetProvider? DecorationAssets { get; set; }

    /// <summary>Available width after applying the right inset of the active card.</summary>
    public static float GetContentWidth(MaidTheme theme)
        => MathF.Max(24f, ImGui.GetContentRegionAvail().X - _activeCardRightInset);

    public static IDisposable BeginCard(string id, MaidTheme theme, Vector2 minSize = default, bool border = true)
    {
        return new AutoSizedCardScope(id, theme, minSize, border, theme.Palette.CardBg);
    }

    public static IDisposable BeginSubtlePanel(string id, MaidTheme theme, Vector2 minSize = default, bool border = true)
    {
        return new AutoSizedCardScope(id, theme, minSize, border, theme.Palette.PanelBg);
    }

    /// <summary>
    /// Draws a restrained section header with an optional rose/gold FontAwesome emblem.
    /// </summary>
    public static void DrawSectionHeader(string title, MaidTheme theme, string? rightText = null, bool goldHighlight = false)
    {
        var p = theme.Palette;
        if (theme.ShowDecorations)
        {
            MaidIcon.Draw(FontAwesomeIcon.Moon, MaidColors.WithAlpha(p.AccentPrimary, 0.78f));
            ImGui.SameLine(0, 6f * theme.Style.Scale);
        }
        ImGui.TextColored(goldHighlight ? p.AccentGold : p.TextPrimary, title);

        if (!string.IsNullOrWhiteSpace(rightText))
        {
            var textWidth = ImGui.CalcTextSize(rightText).X;
            var avail = GetContentWidth(theme);
            if (avail > textWidth + 16f)
            {
                ImGui.SameLine(ImGui.GetCursorPosX() + avail - textWidth);
                ImGui.TextColored(p.TextSecondary, rightText);
            }
        }
    }

    /// <summary>
    /// Draws the shared lace divider, with a quiet plain rule when decorations are disabled.
    /// </summary>
    public static void DrawLaceSeparator(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style.Scale;
        var pos = ImGui.GetCursorScreenPos();
        var width = GetContentWidth(theme);
        var height = theme.ShowDecorations ? 10f * s : 4f * s;

        ImGui.Dummy(new Vector2(width, height));
        var drawList = ImGui.GetWindowDrawList();
        var midY = pos.Y + (height * 0.5f);
        var lineCol = MaidColors.ToU32(theme.ShowDecorations ? p.LaceAccent : p.Separator);

        if (!theme.ShowDecorations)
        {
            drawList.AddLine(new Vector2(pos.X, midY), new Vector2(pos.X + width, midY), lineCol, 1f);
            return;
        }

        var centerX = pos.X + (width * 0.5f);

        // Try to use ribbon.svg as the divider decoration when available.
        IDalamudTextureWrap? ribbon = null;
        var hasRibbon = DecorationAssets is not null
            && DecorationAssets.TryGetRibbonDecoration(out ribbon)
            && ribbon is not null;

        float flourishHalfWidth;
        if (hasRibbon)
        {
            // Super small ribbon ornament centered on the divider.
            var ribbonHalfW = 6f * s;
            var ribbonHalfH = 4f * s;
            flourishHalfWidth = ribbonHalfW + (4f * s);
            drawList.AddImage(
                ribbon!.Handle,
                new Vector2(centerX - ribbonHalfW, midY - ribbonHalfH),
                new Vector2(centerX + ribbonHalfW, midY + ribbonHalfH),
                Vector2.Zero,
                Vector2.One,
                MaidColors.ToU32(p.AccentPrimary));
        }
        else
        {
            flourishHalfWidth = MathF.Min(width * 0.18f, 30f * s);
            var dotCol = MaidColors.ToU32(p.AccentPrimary);
            var dotRadius = 1.35f * s;
            // Centered, symmetrical dotwork: a small quatrefoil with dotted tails.
            drawList.AddCircleFilled(new Vector2(centerX, midY), 2f * s, dotCol, 12);
            foreach (var side in new[] { -1f, 1f })
            {
                drawList.AddCircleFilled(new Vector2(centerX + side * 5f * s, midY), dotRadius, dotCol, 8);
                drawList.AddCircleFilled(new Vector2(centerX + side * 10f * s, midY - 2f * s), dotRadius, dotCol, 8);
                drawList.AddCircleFilled(new Vector2(centerX + side * 15f * s, midY), dotRadius, dotCol, 8);
                drawList.AddCircleFilled(new Vector2(centerX + side * 20f * s, midY + 2f * s), dotRadius, dotCol, 8);
            }
        }

        flourishHalfWidth = MathF.Min(flourishHalfWidth, width * 0.45f);
        drawList.AddLine(new Vector2(pos.X, midY), new Vector2(centerX - flourishHalfWidth, midY), lineCol, 1f);
        drawList.AddLine(new Vector2(centerX + flourishHalfWidth, midY), new Vector2(pos.X + width, midY), lineCol, 1f);
    }

    /// <summary>
    /// Renders an optional maid mascot callout banner for welcome, empty-state, or advisor contexts.
    /// Auto-sizes cleanly to wrapped text without scrollbars.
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

        using var card = BeginCard(id, theme, Vector2.Zero, border: true);
        if (theme.ShowMascot)
        {
            if (assets.TryGetMascotSprite(expression, out var wrap) && wrap is not null)
            {
                ImGui.Image(wrap.Handle, new Vector2(s.MascotSize, s.MascotSize));
            }
            else
            {
                MaidIcon.Draw(MaidAssetProvider.GetMascotFallbackIcon(expression), p.AccentPrimary);
            }
            ImGui.SameLine(0, 10f * s.Scale);
        }

        using (ImRaii.Group())
        {
            ImGui.TextColored(headlineColor ?? p.TextPrimary, headline);
            ImGui.TextColored(p.TextSecondary, detail);
        }
    }

    private sealed class AutoSizedCardScope : IDisposable
    {
        [ThreadStatic]
        private static int _channelDepth;

        private readonly MaidTheme _theme;
        private readonly Vector2 _minSize;
        private readonly bool _border;
        private readonly Vector4 _bg;
        private readonly Vector2 _startPos;
        private readonly Vector2 _pad;
        private readonly float _previousRightInset;
        private readonly float _cardWidth;
        private readonly bool _ownsChannels;
        private readonly ImDrawListPtr _drawList;
        private readonly IDisposable _idScope;
        private bool _disposed;

        public AutoSizedCardScope(string id, MaidTheme theme, Vector2 minSize, bool border, Vector4 bg)
        {
            _theme = theme;
            _minSize = minSize;
            _border = border;
            _bg = bg;
            // Keep a small extra inset so text and right aligned controls don't sit
            // directly against the card edge.
            _pad = new Vector2(theme.Style.CardPadding.X + (2f * theme.Style.Scale), theme.Style.CardPadding.Y);
            _previousRightInset = _activeCardRightInset;
            _idScope = ImRaii.PushId(id);

            _startPos = ImGui.GetCursorScreenPos();
            var availW = MathF.Max(40f, GetContentWidth(theme));
            if (_channelDepth == 0 && ImGui.GetScrollMaxY() > 0f)
            {
                availW = MathF.Max(40f, availW - (4f * theme.Style.Scale));
            }
            _cardWidth = minSize.X > 0f ? MathF.Min(minSize.X, availW) : availW;
            _activeCardRightInset += _pad.X;
            _drawList = ImGui.GetWindowDrawList();

            _ownsChannels = _channelDepth == 0;
            if (_ownsChannels)
            {
                _channelDepth++;
                _drawList.ChannelsSplit(2);
                _drawList.ChannelsSetCurrent(1);
            }

            ImGui.BeginGroup();
            ImGui.Dummy(new Vector2(_cardWidth, MathF.Max(1f, _pad.Y - theme.Style.ItemSpacing.Y)));
            ImGui.Indent(_pad.X);
            ImGui.PushTextWrapPos(_startPos.X + _cardWidth - _pad.X);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ImGui.PopTextWrapPos();
            ImGui.Unindent(_pad.X);

            var currentY = ImGui.GetCursorScreenPos().Y;
            var contentHeight = (currentY - _startPos.Y) + _pad.Y;
            var extraMinPad = MathF.Max(0f, _minSize.Y - contentHeight);
            ImGui.Dummy(new Vector2(_cardWidth, MathF.Max(1f, _pad.Y + extraMinPad - _theme.Style.ItemSpacing.Y)));
            ImGui.EndGroup();

            var rectMin = _startPos;
            var rectMax = new Vector2(_startPos.X + _cardWidth, MathF.Max(ImGui.GetItemRectMax().Y, _startPos.Y + _minSize.Y));

            if (_ownsChannels)
            {
                _drawList.ChannelsSetCurrent(0);
                _drawList.AddRectFilled(rectMin, rectMax, MaidColors.ToU32(_bg), _theme.Style.ChildRounding);
                if (_border)
                {
                    _drawList.AddRect(
                        rectMin,
                        rectMax,
                        MaidColors.ToU32(_theme.Palette.Border),
                        _theme.Style.ChildRounding,
                        ImDrawFlags.None,
                        _theme.Style.ChildBorderSize);
                }
                _drawList.ChannelsMerge();
                _channelDepth--;
            }
            else if (_border)
            {
                _drawList.AddRect(
                    rectMin,
                    rectMax,
                    MaidColors.ToU32(_theme.Palette.BorderSubtle),
                    _theme.Style.ChildRounding,
                    ImDrawFlags.None,
                    1f);
            }

            _idScope.Dispose();
            _activeCardRightInset = _previousRightInset;
        }
    }
}
