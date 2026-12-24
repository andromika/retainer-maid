using System.Numerics;

namespace RetainerMaid.Plugin.UI.Theme;

public enum MaidThemeVariant
{
    NightMaid = 0,
    DayMaid = 1,
}

public enum MaidUiDensity
{
    Comfortable = 0,
    Compact = 1,
}

public enum MaidMascotExpression
{
    Neutral = 0,
    Happy = 1,
    Thinking = 2,
    Concerned = 3,
    Surprised = 4,
}

/// <summary>
/// Persisted user appearance preferences for the Gothic Maid UI.
/// </summary>
public sealed class MaidThemeSettings
{
    public const float MinUiScale = 0.80f;
    public const float MaxUiScale = 1.50f;

    private float _uiScale = 1.00f;

    public MaidThemeVariant Variant { get; set; } = MaidThemeVariant.NightMaid;
    public bool UseDalamudTheme { get; set; }

    public float UiScale
    {
        get => _uiScale;
        set => _uiScale = Math.Clamp(value, MinUiScale, MaxUiScale);
    }

    public MaidUiDensity Density { get; set; } = MaidUiDensity.Comfortable;
    public bool ShowMascot { get; set; } = true;
    public bool ShowSidebarMascot { get; set; } = true;

    private float _sidebarMascotOpacity = 0.10f;
    public float SidebarMascotOpacity
    {
        get => _sidebarMascotOpacity;
        set => _sidebarMascotOpacity = Math.Clamp(value, 0.05f, 1.00f);
    }

    public bool ShowDecorativeElements { get; set; } = true;
    public bool SidebarCollapsed { get; set; }
    public bool ShowReadOnlyContainersInOrganizer { get; set; } = true;
    public bool ShowAdvancedTooltip { get; set; }
    public bool AnonymizeRetainerNames { get; set; }
    public bool ShowRetainerWindowButton { get; set; } = true;
}

/// <summary>
/// Computed spacing, rounding, border, and sizing tokens derived from UI scale and density.
/// Restrained rounding and crisp spacing ensure high density for thousands of items.
/// </summary>
public sealed class MaidStyle
{
    public required float Scale { get; init; }
    public required MaidUiDensity Density { get; init; }

    public required Vector2 WindowPadding { get; init; }
    public required Vector2 FramePadding { get; init; }
    public required Vector2 ItemSpacing { get; init; }
    public required Vector2 CellPadding { get; init; }
    public required Vector2 CardPadding { get; init; }

    public required float WindowRounding { get; init; }
    public required float ChildRounding { get; init; }
    public required float FrameRounding { get; init; }
    public required float PopupRounding { get; init; }
    public required float GrabRounding { get; init; }
    public required float TabRounding { get; init; }
    public required float CellRounding { get; init; }

    public required float WindowBorderSize { get; init; }
    public required float ChildBorderSize { get; init; }
    public required float FrameBorderSize { get; init; }
    public required float SelectedCellBorderThickness { get; init; }

    public required float InventoryCellSize { get; init; }
    public required float InventoryCellGap { get; init; }
    public required float InventoryQuadrantGap { get; init; }
    public required float SmallIconSize { get; init; }
    public required float InlineIconSize { get; init; }
    public required float MascotSize { get; init; }
    public required float SidebarExpandedWidth { get; init; }
    public required float SidebarCollapsedWidth { get; init; }
    public required float CapacityBarHeight { get; init; }

    public static MaidStyle Compute(float uiScale, MaidUiDensity density)
    {
        var s = Math.Clamp(uiScale, MaidThemeSettings.MinUiScale, MaidThemeSettings.MaxUiScale);
        var isCompact = density == MaidUiDensity.Compact;

        return new MaidStyle
        {
            Scale = s,
            Density = density,
            WindowPadding = isCompact ? new Vector2(8f * s, 8f * s) : new Vector2(12f * s, 10f * s),
            FramePadding = isCompact ? new Vector2(6f * s, 3f * s) : new Vector2(8f * s, 5f * s),
            ItemSpacing = isCompact ? new Vector2(6f * s, 4f * s) : new Vector2(8f * s, 6f * s),
            CellPadding = isCompact ? new Vector2(4f * s, 2f * s) : new Vector2(6f * s, 4f * s),
            CardPadding = isCompact ? new Vector2(8f * s, 6f * s) : new Vector2(12f * s, 10f * s),

            // Restrained rounding: elegant stationery / RPG cabinet feel, never bubbly/cartoonish
            WindowRounding = 6f * s,
            ChildRounding = 5f * s,
            FrameRounding = 4f * s,
            PopupRounding = 5f * s,
            GrabRounding = 3f * s,
            TabRounding = 4f * s,
            CellRounding = 3f * s,

            WindowBorderSize = 1f,
            ChildBorderSize = 1f,
            FrameBorderSize = 1f,
            SelectedCellBorderThickness = MathF.Max(1.5f, 2f * s),

            InventoryCellSize = isCompact ? MathF.Round(34f * s) : MathF.Round(42f * s),
            InventoryCellGap = isCompact ? MathF.Max(2f, MathF.Round(2f * s)) : MathF.Max(3f, MathF.Round(4f * s)),
            InventoryQuadrantGap = isCompact ? MathF.Round(8f * s) : MathF.Round(12f * s),
            SmallIconSize = MathF.Round(16f * s),
            InlineIconSize = MathF.Round(22f * s),
            MascotSize = isCompact ? MathF.Round(44f * s) : MathF.Round(56f * s),
            SidebarExpandedWidth = MathF.Round(172f * s),
            SidebarCollapsedWidth = MathF.Round(50f * s),
            CapacityBarHeight = isCompact ? MathF.Round(12f * s) : MathF.Round(16f * s),
        };
    }
}
