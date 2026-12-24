using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace RetainerMaid.Plugin.UI.Theme;

/// <summary>
/// Centralized Gothic Maid color tokens and palette definitions.
/// Never duplicate hex or RGBA values outside this file.
/// </summary>
public static class MaidColors
{
    // Section 3.1 — Exact Primary Base Palette Tokens
    public static readonly Vector4 Dress = FromHex(0x1B1B22);     // #1B1B22 — Main background
    public static readonly Vector4 Apron = FromHex(0xF7F3F0);     // #F7F3F0 — Primary light surfaces and text
    public static readonly Vector4 Rose = FromHex(0xE8A0BF);      // #E8A0BF — Primary accent
    public static readonly Vector4 Lavender = FromHex(0xB9A6E0);  // #B9A6E0 — Secondary accent
    public static readonly Vector4 Gold = FromHex(0xD9B96E);      // #D9B96E — Decorative & rare highlights

    // Section 3.2 — Functional Status Colors (Theme-independent semantic signals)
    public static readonly Vector4 StatusFresh = FromHex(0x75C99A);       // #75C99A
    public static readonly Vector4 StatusCached = FromHex(0xE5BD70);      // #E5BD70
    public static readonly Vector4 StatusStale = FromHex(0xD99B72);       // #D99B72
    public static readonly Vector4 StatusError = FromHex(0xE47C86);       // #E47C86

    public static readonly Vector4 StatusProtected = FromHex(0x8BB2E8);
    public static readonly Vector4 StatusLocked = FromHex(0x7D88A3);
    public static readonly Vector4 StatusUnavailable = FromHex(0x6E6A78);
    public static readonly Vector4 StatusUnknown = FromHex(0x9A95A6);
    public static readonly Vector4 StatusPending = FromHex(0xD2BE88);
    public static readonly Vector4 StatusSuccess = FromHex(0x75C99A);
    public static readonly Vector4 StatusFailed = FromHex(0xE47C86);
    public static readonly Vector4 StatusReview = FromHex(0xE2A46B);

    // Section 7.3 — Diff & Movement State Colors (Distinct from Rarity & Freshness)
    public static readonly Vector4 DiffMovingOut = FromHex(0xE5AB5B);         // Amber
    public static readonly Vector4 DiffConsolidation = FromHex(0x6FA8DC);     // Blue
    public static readonly Vector4 DiffNpcSale = FromHex(0xE06C75);           // Red / Muted Crimson
    public static readonly Vector4 DiffUnchanged = FromHex(0x888492);         // Grey
    public static readonly Vector4 DiffNewlyAssigned = FromHex(0x75C99A);     // Green
    public static readonly Vector4 DiffUserSelected = Rose;                   // Rose (#E8A0BF)

    // Navigation target highlight: bright gold with dark companion outline for both themes.
    public static readonly Vector4 NavigationHighlight = FromHex(0xFFD166);
    public static readonly Vector4 NavigationHighlightSurround = FromHex(0x3B2A6A);
    public static readonly Vector4 NavigationHighlightFill = FromHex(0xFFD166, 0.30f);

    // Section 6.3 — FFXIV Game Item Rarity Colors (Separate visual dimension)
    public static readonly Vector4 RarityCommon = FromHex(0xC8C4CE);          // 1: White/Common
    public static readonly Vector4 RarityUncommon = FromHex(0x6EC787);        // 2: Green/Dungeon
    public static readonly Vector4 RarityRare = FromHex(0x689EE8);            // 3: Blue/Rare
    public static readonly Vector4 RarityRelic = FromHex(0xB382E3);           // 4: Purple/Relic
    public static readonly Vector4 RarityAetherial = FromHex(0xE588B3);       // 7: Pink/Aetherial

    // Selling screen semantic accents (Section 10)
    public static readonly Vector4 SellingMarketCandidate = Lavender;
    public static readonly Vector4 SellingNpcCandidate = FromHex(0xC97D96);   // Muted Rose
    public static readonly Vector4 SellingHighValueWarning = Gold;
    public static readonly Vector4 SellingUncertainPrice = FromHex(0xE5AB5B); // Amber

    public static MaidThemePalette NightMaid { get; } = new()
    {
        Variant = MaidThemeVariant.NightMaid,
        WindowBg = Dress,                                 // #1B1B22
        TitleBg = FromHex(0x15151B),
        TitleBgActive = FromHex(0x231F2B),
        SidebarBg = FromHex(0x17171E),
        PanelBg = FromHex(0x22222B),                      // Slightly lighter charcoal
        CardBg = FromHex(0x262630),                       // Dark charcoal with subtle tonal separation
        CardHeaderBg = FromHex(0x2E2B3A),
        PopupBg = FromHex(0x202029, 0.98f),
        FrameBg = FromHex(0x2A2A35),
        FrameBgHovered = FromHex(0x353244),
        FrameBgActive = FromHex(0x3F3A52),
        CellBg = FromHex(0x202028),
        CellEmptyBg = FromHex(0x181820, 0.80f),
        CellHoverBg = FromHex(0x342D3D),
        CellUnavailableBg = FromHex(0x16161B, 0.65f),
        TextPrimary = Apron,                              // #F7F3F0
        TextSecondary = FromHex(0xBCB5C8),                // Desaturated lavender-grey
        TextMuted = FromHex(0x857F92),
        TextOnAccent = FromHex(0x1B1720),
        Border = FromHex(0x3B3748),
        BorderSubtle = FromHex(0x2E2B38),
        Separator = FromHex(0x363342),                    // Muted charcoal-grey
        LaceAccent = FromHex(0xE8A0BF, 0.32f),
        AccentPrimary = Rose,                             // #E8A0BF
        AccentPrimaryHover = FromHex(0xF0B4CE),
        AccentPrimaryActive = FromHex(0xD486A8),
        AccentSecondary = Lavender,                       // #B9A6E0
        AccentSecondaryHover = FromHex(0xC9B9EA),
        AccentGold = Gold,                                // #D9B96E
        ButtonBg = FromHex(0x2F2D3B),
        ButtonHovered = FromHex(0x3E394E),
        ButtonActive = FromHex(0x4C4460),
        DangerBg = FromHex(0x8E2A3A),
        DangerHovered = FromHex(0xAE3548),
        DangerActive = FromHex(0x72202D),
        TableHeaderBg = FromHex(0x2A2736),
        TableRowBg = FromHex(0x1E1E26, 0.55f),
        TableRowAltBg = FromHex(0x252430, 0.55f),
        ScrollbarBg = FromHex(0x16161C),
        ScrollbarGrab = FromHex(0x3D394B),
    };

    public static MaidThemePalette DayMaid { get; } = new()
    {
        Variant = MaidThemeVariant.DayMaid,
        WindowBg = Apron,                                 // #F7F3F0 — Light cream apron surface
        TitleBg = FromHex(0xEAE2DD),
        TitleBgActive = FromHex(0xE6D5DC),
        SidebarBg = FromHex(0xEFE8E4),
        PanelBg = FromHex(0xEFEAE6),
        CardBg = FromHex(0xFFFFFF),
        CardHeaderBg = FromHex(0xF3E6EC),
        PopupBg = FromHex(0xFCF9F7, 0.99f),
        FrameBg = FromHex(0xEAE3DF),
        FrameBgHovered = FromHex(0xE4D5DF),
        FrameBgActive = FromHex(0xDEC7D6),
        CellBg = FromHex(0xEDE6E2),
        CellEmptyBg = FromHex(0xE5DDD8, 0.78f),
        CellHoverBg = FromHex(0xF2DCE6),
        CellUnavailableBg = FromHex(0xDDD6D2, 0.65f),
        TextPrimary = FromHex(0x2E1F3D),                  // Dark purple for high legibility
        TextSecondary = FromHex(0x5B5268),
        TextMuted = FromHex(0x847B90),
        TextOnAccent = FromHex(0x231B22),
        Border = FromHex(0xD5C7CE),
        BorderSubtle = FromHex(0xE3D8DD),
        Separator = FromHex(0xD8CBD1),
        LaceAccent = FromHex(0xC9769A, 0.36f),
        AccentPrimary = FromHex(0xD4789F),                // Deeper rose for contrast on light cream
        AccentPrimaryHover = Rose,
        AccentPrimaryActive = FromHex(0xBE6289),
        AccentSecondary = FromHex(0x8A72BE),              // Deeper lavender for light surface contrast
        AccentSecondaryHover = Lavender,
        AccentGold = FromHex(0xB38D39),
        ButtonBg = FromHex(0xE8DFE3),
        ButtonHovered = FromHex(0xDFCDD6),
        ButtonActive = FromHex(0xD3BAC7),
        DangerBg = FromHex(0xC24255),
        DangerHovered = FromHex(0xD45265),
        DangerActive = FromHex(0xA33344),
        TableHeaderBg = FromHex(0xEADCE3),
        TableRowBg = FromHex(0xFAF7F5, 0.75f),
        TableRowAltBg = FromHex(0xF1EAE7, 0.75f),
        ScrollbarBg = FromHex(0xEAE3DF),
        ScrollbarGrab = FromHex(0xC8B8C1),
    };

    public static MaidThemePalette FromCurrentImGuiStyle(MaidThemeVariant variant)
    {
        if (!ImGuiHelpers.IsImGuiInitialized)
        {
            return variant == MaidThemeVariant.DayMaid ? DayMaid : NightMaid;
        }

        var style = ImGui.GetStyle();
        Vector4 Col(ImGuiCol target) => style.Colors[(int)target];

        var windowBg = Col(ImGuiCol.WindowBg);
        var childBg = Col(ImGuiCol.ChildBg);
        var frameBg = Col(ImGuiCol.FrameBg);
        var text = Col(ImGuiCol.Text);
        var textDisabled = Col(ImGuiCol.TextDisabled);
        var border = Col(ImGuiCol.Border);
        var separator = Col(ImGuiCol.Separator);
        var buttonBg = Col(ImGuiCol.Button);
        var buttonHovered = Col(ImGuiCol.ButtonHovered);
        var buttonActive = Col(ImGuiCol.ButtonActive);

        return new MaidThemePalette
        {
            Variant = variant,
            WindowBg = windowBg,
            TitleBg = Col(ImGuiCol.TitleBg),
            TitleBgActive = Col(ImGuiCol.TitleBgActive),
            SidebarBg = childBg.W > 0.05f ? childBg : windowBg,
            PanelBg = childBg.W > 0.05f ? childBg : WithAlpha(frameBg, MathF.Max(frameBg.W * 0.65f, 0.25f)),
            CardBg = childBg.W > 0.05f ? childBg : WithAlpha(frameBg, MathF.Max(frameBg.W * 0.80f, 0.35f)),
            CardHeaderBg = Col(ImGuiCol.Header),
            PopupBg = Col(ImGuiCol.PopupBg),
            FrameBg = frameBg,
            FrameBgHovered = Col(ImGuiCol.FrameBgHovered),
            FrameBgActive = Col(ImGuiCol.FrameBgActive),
            CellBg = frameBg,
            CellEmptyBg = WithAlpha(frameBg, frameBg.W * 0.55f),
            CellHoverBg = Col(ImGuiCol.FrameBgHovered),
            CellUnavailableBg = WithAlpha(frameBg, frameBg.W * 0.35f),
            TextPrimary = text,
            TextSecondary = Vector4.Lerp(text, textDisabled, 0.35f),
            TextMuted = textDisabled,
            TextOnAccent = text,
            Border = border,
            BorderSubtle = WithAlpha(border, border.W * 0.60f),
            Separator = separator,
            LaceAccent = WithAlpha(separator, MathF.Max(separator.W, 0.45f)),
            AccentPrimary = buttonActive,
            AccentPrimaryHover = buttonHovered,
            AccentPrimaryActive = buttonActive,
            AccentSecondary = Col(ImGuiCol.HeaderHovered),
            AccentSecondaryHover = Col(ImGuiCol.HeaderActive),
            AccentGold = Gold,
            ButtonBg = buttonBg,
            ButtonHovered = buttonHovered,
            ButtonActive = buttonActive,
            DangerBg = NightMaid.DangerBg,
            DangerHovered = NightMaid.DangerHovered,
            DangerActive = NightMaid.DangerActive,
            TableHeaderBg = Col(ImGuiCol.TableHeaderBg),
            TableRowBg = Col(ImGuiCol.TableRowBg),
            TableRowAltBg = Col(ImGuiCol.TableRowBgAlt),
            ScrollbarBg = Col(ImGuiCol.ScrollbarBg),
            ScrollbarGrab = Col(ImGuiCol.ScrollbarGrab),
        };
    }

    public static Vector4 FromHex(uint rgb, float alpha = 1.0f)
    {
        var r = ((rgb >> 16) & 0xFF) / 255f;
        var g = ((rgb >> 8) & 0xFF) / 255f;
        var b = (rgb & 0xFF) / 255f;
        return new Vector4(r, g, b, alpha);
    }

    public static Vector4 WithAlpha(Vector4 color, float alpha)
        => new(color.X, color.Y, color.Z, Math.Clamp(alpha, 0f, 1f));

    /// <summary>
    /// Converts a float RGBA Vector4 to packed ABGR uint32 matching ImGui ColorConvertFloat4ToU32.
    /// Pure arithmetic so it works identically in headless unit tests and live ImGui drawlists.
    /// </summary>
    public static uint ToU32(Vector4 color)
    {
        var r = (uint)Math.Round(Math.Clamp(color.X, 0f, 1f) * 255f);
        var g = (uint)Math.Round(Math.Clamp(color.Y, 0f, 1f) * 255f);
        var b = (uint)Math.Round(Math.Clamp(color.Z, 0f, 1f) * 255f);
        var a = (uint)Math.Round(Math.Clamp(color.W, 0f, 1f) * 255f);
        return (a << 24) | (b << 16) | (g << 8) | r;
    }

    public static Vector4 GetRarityColor(byte rarity) => rarity switch
    {
        2 => RarityUncommon,
        3 => RarityRare,
        4 => RarityRelic,
        7 => RarityAetherial,
        _ => RarityCommon,
    };
}

public sealed class MaidThemePalette
{
    public required MaidThemeVariant Variant { get; init; }
    public required Vector4 WindowBg { get; init; }
    public required Vector4 TitleBg { get; init; }
    public required Vector4 TitleBgActive { get; init; }
    public required Vector4 SidebarBg { get; init; }
    public required Vector4 PanelBg { get; init; }
    public required Vector4 CardBg { get; init; }
    public required Vector4 CardHeaderBg { get; init; }
    public required Vector4 PopupBg { get; init; }
    public required Vector4 FrameBg { get; init; }
    public required Vector4 FrameBgHovered { get; init; }
    public required Vector4 FrameBgActive { get; init; }
    public required Vector4 CellBg { get; init; }
    public required Vector4 CellEmptyBg { get; init; }
    public required Vector4 CellHoverBg { get; init; }
    public required Vector4 CellUnavailableBg { get; init; }
    public required Vector4 TextPrimary { get; init; }
    public required Vector4 TextSecondary { get; init; }
    public required Vector4 TextMuted { get; init; }
    public required Vector4 TextOnAccent { get; init; }
    public required Vector4 Border { get; init; }
    public required Vector4 BorderSubtle { get; init; }
    public required Vector4 Separator { get; init; }
    public required Vector4 LaceAccent { get; init; }
    public required Vector4 AccentPrimary { get; init; }
    public required Vector4 AccentPrimaryHover { get; init; }
    public required Vector4 AccentPrimaryActive { get; init; }
    public required Vector4 AccentSecondary { get; init; }
    public required Vector4 AccentSecondaryHover { get; init; }
    public required Vector4 AccentGold { get; init; }
    public required Vector4 ButtonBg { get; init; }
    public required Vector4 ButtonHovered { get; init; }
    public required Vector4 ButtonActive { get; init; }
    public required Vector4 DangerBg { get; init; }
    public required Vector4 DangerHovered { get; init; }
    public required Vector4 DangerActive { get; init; }
    public required Vector4 TableHeaderBg { get; init; }
    public required Vector4 TableRowBg { get; init; }
    public required Vector4 TableRowAltBg { get; init; }
    public required Vector4 ScrollbarBg { get; init; }
    public required Vector4 ScrollbarGrab { get; init; }
}
