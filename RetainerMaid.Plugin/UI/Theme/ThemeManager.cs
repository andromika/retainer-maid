using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace RetainerMaid.Plugin.UI.Theme;

/// <summary>
/// Abstraction over ImGui color/style stack mutations so unit tests can deterministically
/// verify exact LIFO push/pop restoration without requiring a live DirectX ImGui context.
/// </summary>
public interface IMaidStyleBackend
{
    void PushColor(ImGuiCol target, Vector4 color);
    void PopColor(int count);
    void PushStyleFloat(ImGuiStyleVar target, float value);
    void PushStyleVec2(ImGuiStyleVar target, Vector2 value);
    void PopStyle(int count);
    void SetWindowFontScale(float scale);
}

public sealed class LiveImGuiStyleBackend : IMaidStyleBackend
{
    public static LiveImGuiStyleBackend Instance { get; } = new();

    public void PushColor(ImGuiCol target, Vector4 color)
    {
        if (ImGuiHelpers.IsImGuiInitialized)
        {
            ImGui.PushStyleColor(target, color);
        }
    }

    public void PopColor(int count)
    {
        if (count > 0 && ImGuiHelpers.IsImGuiInitialized)
        {
            ImGui.PopStyleColor(count);
        }
    }

    public void PushStyleFloat(ImGuiStyleVar target, float value)
    {
        if (ImGuiHelpers.IsImGuiInitialized)
        {
            ImGui.PushStyleVar(target, value);
        }
    }

    public void PushStyleVec2(ImGuiStyleVar target, Vector2 value)
    {
        if (ImGuiHelpers.IsImGuiInitialized)
        {
            ImGui.PushStyleVar(target, value);
        }
    }

    public void PopStyle(int count)
    {
        if (count > 0 && ImGuiHelpers.IsImGuiInitialized)
        {
            ImGui.PopStyleVar(count);
        }
    }

    public void SetWindowFontScale(float scale)
    {
        if (ImGuiHelpers.IsImGuiInitialized)
        {
            ImGui.SetWindowFontScale(scale);
        }
    }
}

/// <summary>
/// Manages active Gothic Maid theme state (Night Maid / Day Maid, UI Scale, Density)
/// and provides deterministic RAII style/color scopes for windows and components.
/// </summary>
public sealed class ThemeManager
{
    private readonly MaidThemeSettings _settings;
    private readonly IMaidStyleBackend _backend;
    private MaidTheme _current;
    private int _activeScopeDepth;

    public ThemeManager(MaidThemeSettings? settings = null, IMaidStyleBackend? backend = null)
    {
        _settings = settings ?? new MaidThemeSettings();
        _backend = backend ?? LiveImGuiStyleBackend.Instance;
        _current = BuildTheme(_settings);
    }

    public event Action? ThemeChanged;

    public MaidThemeSettings Settings => _settings;
    public MaidTheme Current => _current;
    public MaidThemePalette Palette => _current.Palette;
    public MaidStyle Style => _current.Style;
    public int ActiveScopeDepth => _activeScopeDepth;

    public void SetVariant(MaidThemeVariant variant)
    {
        if (_settings.Variant == variant)
        {
            return;
        }

        _settings.Variant = variant;
        Rebuild();
    }

    public void SetUseDalamudTheme(bool useDalamudTheme)
    {
        if (_settings.UseDalamudTheme == useDalamudTheme)
        {
            return;
        }

        _settings.UseDalamudTheme = useDalamudTheme;
        Rebuild();
    }

    public void SetUiScale(float scale)
    {
        var clamped = Math.Clamp(scale, MaidThemeSettings.MinUiScale, MaidThemeSettings.MaxUiScale);
        if (MathF.Abs(_settings.UiScale - clamped) < 0.001f)
        {
            return;
        }

        _settings.UiScale = clamped;
        Rebuild();
    }

    public void SetDensity(MaidUiDensity density)
    {
        if (_settings.Density == density)
        {
            return;
        }

        _settings.Density = density;
        Rebuild();
    }

    public void Rebuild()
    {
        _current = BuildTheme(_settings);
        ThemeChanged?.Invoke();
    }

    /// <summary>
    /// Pushes the complete window-level MaidTheme colors and style vars.
    /// Call in Window.PreDraw() and dispose in Window.PostDraw().
    /// </summary>
    public IDisposable PushWindowThemeScope()
    {
        var scope = new MaidStyleScope(this, _backend);
        if (_settings.UseDalamudTheme)
        {
            if (ImGuiHelpers.IsImGuiInitialized)
            {
                _current = BuildTheme(_settings);
            }

            return scope;
        }

        var p = _current.Palette;
        var s = _current.Style;

        scope.PushColor(ImGuiCol.WindowBg, p.WindowBg);
        scope.PushColor(ImGuiCol.ChildBg, Vector4.Zero);
        scope.PushColor(ImGuiCol.PopupBg, p.PopupBg);
        scope.PushColor(ImGuiCol.Border, p.Border);
        scope.PushColor(ImGuiCol.Text, p.TextPrimary);
        scope.PushColor(ImGuiCol.TextDisabled, p.TextMuted);
        scope.PushColor(ImGuiCol.TitleBg, p.TitleBg);
        scope.PushColor(ImGuiCol.TitleBgActive, p.TitleBgActive);
        scope.PushColor(ImGuiCol.TitleBgCollapsed, p.TitleBg);
        scope.PushColor(ImGuiCol.FrameBg, p.FrameBg);
        scope.PushColor(ImGuiCol.FrameBgHovered, p.FrameBgHovered);
        scope.PushColor(ImGuiCol.FrameBgActive, p.FrameBgActive);
        scope.PushColor(ImGuiCol.Button, p.ButtonBg);
        scope.PushColor(ImGuiCol.ButtonHovered, p.ButtonHovered);
        scope.PushColor(ImGuiCol.ButtonActive, p.ButtonActive);
        scope.PushColor(ImGuiCol.Header, MaidColors.WithAlpha(p.AccentPrimary, 0.22f));
        scope.PushColor(ImGuiCol.HeaderHovered, MaidColors.WithAlpha(p.AccentPrimary, 0.35f));
        scope.PushColor(ImGuiCol.HeaderActive, MaidColors.WithAlpha(p.AccentPrimary, 0.48f));
        scope.PushColor(ImGuiCol.Separator, p.Separator);
        scope.PushColor(ImGuiCol.CheckMark, p.AccentPrimary);
        scope.PushColor(ImGuiCol.SliderGrab, p.AccentPrimary);
        scope.PushColor(ImGuiCol.SliderGrabActive, p.AccentPrimaryActive);
        scope.PushColor(ImGuiCol.Tab, p.ButtonBg);
        scope.PushColor(ImGuiCol.TabHovered, MaidColors.WithAlpha(p.AccentPrimary, 0.42f));
        scope.PushColor(ImGuiCol.TabActive, MaidColors.WithAlpha(p.AccentPrimary, 0.32f));
        scope.PushColor(ImGuiCol.TableHeaderBg, p.TableHeaderBg);
        scope.PushColor(ImGuiCol.TableBorderStrong, p.Border);
        scope.PushColor(ImGuiCol.TableBorderLight, p.BorderSubtle);
        scope.PushColor(ImGuiCol.TableRowBg, p.TableRowBg);
        scope.PushColor(ImGuiCol.TableRowBgAlt, p.TableRowAltBg);
        scope.PushColor(ImGuiCol.ScrollbarBg, p.ScrollbarBg);
        scope.PushColor(ImGuiCol.ScrollbarGrab, p.ScrollbarGrab);
        scope.PushColor(ImGuiCol.ScrollbarGrabHovered, p.AccentSecondary);
        scope.PushColor(ImGuiCol.ScrollbarGrabActive, p.AccentPrimary);

        scope.PushStyleVec2(ImGuiStyleVar.WindowPadding, s.WindowPadding);
        scope.PushStyleVec2(ImGuiStyleVar.FramePadding, s.FramePadding);
        scope.PushStyleVec2(ImGuiStyleVar.ItemSpacing, s.ItemSpacing);
        scope.PushStyleVec2(ImGuiStyleVar.CellPadding, s.CellPadding);
        scope.PushStyleFloat(ImGuiStyleVar.WindowRounding, s.WindowRounding);
        scope.PushStyleFloat(ImGuiStyleVar.ChildRounding, s.ChildRounding);
        scope.PushStyleFloat(ImGuiStyleVar.FrameRounding, s.FrameRounding);
        scope.PushStyleFloat(ImGuiStyleVar.PopupRounding, s.PopupRounding);
        scope.PushStyleFloat(ImGuiStyleVar.GrabRounding, s.GrabRounding);
        scope.PushStyleFloat(ImGuiStyleVar.TabRounding, s.TabRounding);
        scope.PushStyleFloat(ImGuiStyleVar.WindowBorderSize, s.WindowBorderSize);
        scope.PushStyleFloat(ImGuiStyleVar.ChildBorderSize, s.ChildBorderSize);
        scope.PushStyleFloat(ImGuiStyleVar.FrameBorderSize, s.FrameBorderSize);

        return scope;
    }

    public void ApplyCurrentWindowFontScale()
    {
        _backend.SetWindowFontScale(_current.Style.Scale);
    }

    public void ResetWindowFontScale()
    {
        _backend.SetWindowFontScale(1.0f);
    }

    public IDisposable PushColorScope(params (ImGuiCol Target, Vector4 Color)[] colors)
    {
        var scope = new MaidStyleScope(this, _backend);
        foreach (var (target, color) in colors)
        {
            scope.PushColor(target, color);
        }
        return scope;
    }

    public IDisposable PushStyleVec2Scope(ImGuiStyleVar target, Vector2 value)
    {
        var scope = new MaidStyleScope(this, _backend);
        scope.PushStyleVec2(target, value);
        return scope;
    }

    private static MaidTheme BuildTheme(MaidThemeSettings settings)
    {
        var palette = settings.UseDalamudTheme
            ? MaidColors.FromCurrentImGuiStyle(settings.Variant)
            : settings.Variant == MaidThemeVariant.DayMaid
                ? MaidColors.DayMaid
                : MaidColors.NightMaid;
        var style = MaidStyle.Compute(settings.UiScale, settings.Density);
        return new MaidTheme
        {
            Settings = settings,
            Palette = palette,
            Style = style,
        };
    }

    private void IncrementDepth() => _activeScopeDepth++;
    private void DecrementDepth() => _activeScopeDepth = Math.Max(0, _activeScopeDepth - 1);

    private sealed class MaidStyleScope : IDisposable
    {
        private readonly ThemeManager _owner;
        private readonly IMaidStyleBackend _backend;
        private int _pushedColors;
        private int _pushedStyles;
        private bool _disposed;

        public MaidStyleScope(ThemeManager owner, IMaidStyleBackend backend)
        {
            _owner = owner;
            _backend = backend;
            _owner.IncrementDepth();
        }

        public void PushColor(ImGuiCol target, Vector4 color)
        {
            _backend.PushColor(target, color);
            _pushedColors++;
        }

        public void PushStyleFloat(ImGuiStyleVar target, float value)
        {
            _backend.PushStyleFloat(target, value);
            _pushedStyles++;
        }

        public void PushStyleVec2(ImGuiStyleVar target, Vector2 value)
        {
            _backend.PushStyleVec2(target, value);
            _pushedStyles++;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_pushedStyles > 0)
            {
                _backend.PopStyle(_pushedStyles);
                _pushedStyles = 0;
            }

            if (_pushedColors > 0)
            {
                _backend.PopColor(_pushedColors);
                _pushedColors = 0;
            }

            _owner.DecrementDepth();
        }
    }
}
