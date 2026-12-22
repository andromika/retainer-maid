using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

public sealed class OriginalInventoryWindow : Window
{
    private readonly ThemeManager _theme;
    private readonly OrganizerState _state;
    private readonly MaidAssetProvider _assets;
    private readonly InventoryGridCallbacks _callbacks;
    private readonly Action _onKeepRemainingInPlace;
    private readonly Action _onDockToPane;
    private IDisposable? _scope;

    public OriginalInventoryWindow(
        ThemeManager theme,
        OrganizerState state,
        MaidAssetProvider assets,
        InventoryGridCallbacks callbacks,
        Action onKeepRemainingInPlace,
        Action onDockToPane)
        : base("Original Inventories###RetainerMaidPlannerSources")
    {
        _theme = theme;
        _state = state;
        _assets = assets;
        _callbacks = callbacks;
        _onKeepRemainingInPlace = onKeepRemainingInPlace;
        _onDockToPane = onDockToPane;
        Size = new Vector2(650, 650);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void PreDraw() => _scope = _theme.PushWindowThemeScope();
    public override void PostDraw() { _scope?.Dispose(); _scope = null; }

    public override void Draw()
    {
        _theme.ApplyCurrentWindowFontScale();
        try
        {
            DrawSources(
                _state,
                _theme.Current,
                _assets,
                _callbacks,
                _onKeepRemainingInPlace,
                onDock: () =>
                {
                    IsOpen = false;
                    _onDockToPane();
                });
        }
        finally
        {
            _theme.ResetWindowFontScale();
        }
    }

    public static void DrawSources(
        OrganizerState state,
        MaidTheme theme,
        MaidAssetProvider assets,
        InventoryGridCallbacks callbacks,
        Action onKeepRemainingInPlace,
        Action? onDock = null)
    {
        using var id = ImRaii.PushId("plannerSources");
        var s = theme.Style.Scale;
        var rightEdge = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;

        if (MaidButton.Small("Keep remaining in place", theme))
        {
            onKeepRemainingInPlace();
        }

        if (onDock is not null)
        {
            var iconSize = MaidIcon.CalcSize(FontAwesomeIcon.SignInAlt);
            var dockSide = MathF.Max(
                MaidButton.MinButtonHeight * s,
                MathF.Max(iconSize.X + (16f * s), iconSize.Y + (8f * s)));
            ImGui.SameLine();
            var targetX = rightEdge - dockSide;
            if (targetX > ImGui.GetCursorPosX())
            {
                ImGui.SetCursorPosX(targetX);
            }

            if (MaidButton.Icon(FontAwesomeIcon.SignInAlt, theme, "dockOriginals", "Dock"))
            {
                onDock();
            }
        }

        ImGui.TextWrapped("Drag remaining stacks into an empty slot in the planner.");
        var containers = state.GetUnassignedContainers();
        if (containers.Count == 0)
        {
            ImGui.TextColored(theme.Palette.TextMuted, "All available stacks have been assigned.");
        }

        foreach (var container in containers)
        {
            ImGui.Spacing();
            ImGui.TextColored(theme.Palette.TextPrimary, container.DisplayName);
            ImGui.SameLine(0, 6f * theme.Style.Scale);
            ImGui.TextColored(theme.Palette.TextMuted, "•");
            ImGui.SameLine(0, 6f * theme.Style.Scale);
            ImGui.TextColored(theme.Palette.TextMuted, $"{container.DisplayedOccupiedSlots} remaining");
            InventoryGrid.DrawSourceGrid(container, state, theme, assets, callbacks);
        }
    }
}
