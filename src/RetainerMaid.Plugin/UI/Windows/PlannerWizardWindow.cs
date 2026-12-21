using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

public sealed class PlannerWizardWindow : Window
{
    private readonly ThemeManager _theme;
    private readonly DesiredLayoutService _planner;
    private readonly OrganizerState _state;
    private readonly Action _publish;
    private readonly PlannerWizardPanel _panel = new();
    private IDisposable? _scope;

    public PlannerWizardWindow(ThemeManager theme, DesiredLayoutService planner, OrganizerState state, Action publish)
        : base("Planning Wizard###RetainerMaidPlanningWizard")
    {
        _theme = theme;
        _planner = planner;
        _state = state;
        _publish = publish;
        Size = new Vector2(520, 600);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void Open()
    {
        _panel.IsOpen = true;
        IsOpen = true;
    }

    public override void PreDraw() => _scope = _theme.PushWindowThemeScope();
    public override void PostDraw() { _scope?.Dispose(); _scope = null; }
    public override void OnClose()
    {
        _panel.IsOpen = false;
        _state.SetWizardNonMainContainers(null);
    }

    public override void Draw()
    {
        _theme.ApplyCurrentWindowFontScale();
        try
        {
            _panel.Draw(_planner, _state, _theme.Current, _publish);
            if (!_panel.IsOpen) IsOpen = false;
        }
        finally { _theme.ResetWindowFontScale(); }
    }
}
