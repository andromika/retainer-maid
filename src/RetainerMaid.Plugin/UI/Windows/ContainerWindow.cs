using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// Detachable pop-out window for an individual storage container grid (Section 6.5).
/// Shares the single OrganizerState and callbacks so drag-and-drop, search highlights,
/// multi-selection, and UI scaling remain 100% synchronized with OrganizerWindow.
/// </summary>
public sealed class ContainerWindow : Window
{
    private readonly string _containerId;
    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly OrganizerState _organizerState;
    private readonly InventoryGridCallbacks _callbacks;
    private IDisposable? _activeThemeScope;

    public ContainerWindow(
        string containerId,
        string initialDisplayName,
        ThemeManager themeManager,
        MaidAssetProvider assets,
        OrganizerState organizerState,
        InventoryGridCallbacks callbacks)
        : base($"{initialDisplayName} — Cabinet Drawer###RetainerMaidContainer_{containerId}")
    {
        _containerId = containerId;
        _themeManager = themeManager;
        _assets = assets;
        _organizerState = organizerState;
        _callbacks = callbacks;

        Size = new Vector2(540, 460);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(260, 220),
            MaximumSize = new Vector2(2400, 2000),
        };
    }

    public string ContainerId => _containerId;

    public override void PreDraw()
    {
        _activeThemeScope = _themeManager.PushWindowThemeScope();
    }

    public override void PostDraw()
    {
        _activeThemeScope?.Dispose();
        _activeThemeScope = null;
    }

    public override void OnClose()
    {
        _organizerState.SetPoppedOut(_containerId, false);
    }

    public override void Draw()
    {
        _themeManager.ApplyCurrentWindowFontScale();
        try
        {
            var theme = _themeManager.Current;
            var container = _organizerState.GetContainer(_containerId);
            if (container is null)
            {
                ImGui.TextColored(theme.Palette.TextMuted, "Container is not present in the current filter or view mode.");
                if (MaidButton.Small("Re-dock to Organizer", theme))
                {
                    IsOpen = false;
                    _organizerState.SetPoppedOut(_containerId, false);
                }
                return;
            }

            var editableTargets = _organizerState.GetContainers()
                .Where(c => c.IsEditable)
                .ToList();

            _organizerState.BeginBoxSelectFrame();
            InventoryGrid.DrawContainerCompartment(
                container,
                _organizerState,
                editableTargets,
                theme,
                _assets,
                _callbacks,
                isInsidePopOutWindow: true);
            var winPos = ImGui.GetWindowPos();
            var winSize = ImGui.GetWindowSize();
            InventoryGrid.HandleBoxSelection(_organizerState, winPos, winPos + winSize, theme);
        }
        finally
        {
            _themeManager.ResetWindowFontScale();
        }
    }
}
