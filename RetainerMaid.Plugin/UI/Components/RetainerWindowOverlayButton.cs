using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Renders a small floating mascot button attached above the top-right corner
/// of the active in-game retainer window to quickly open or toggle Retainer Maid.
/// </summary>
public sealed unsafe class RetainerWindowOverlayButton
{
    private const string OverlayWindowId = "##RetainerMaidRetainerCornerButton";

    private static readonly string[] TargetRetainerAddons =
    [
        "InventoryRetainerLarge",
        "InventoryRetainer",
        "RetainerList",
    ];

    private const ImGuiWindowFlags OverlayWindowFlags =
        ImGuiWindowFlags.NoTitleBar
        | ImGuiWindowFlags.NoResize
        | ImGuiWindowFlags.NoMove
        | ImGuiWindowFlags.NoScrollbar
        | ImGuiWindowFlags.NoScrollWithMouse
        | ImGuiWindowFlags.NoCollapse
        | ImGuiWindowFlags.AlwaysAutoResize
        | ImGuiWindowFlags.NoSavedSettings
        | ImGuiWindowFlags.NoFocusOnAppearing
        | ImGuiWindowFlags.NoNav
        | ImGuiWindowFlags.NoBringToFrontOnFocus;

    private readonly IGameGui _gameGui;
    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly Action _onOpenRetainerMaid;

    public RetainerWindowOverlayButton(
        IGameGui gameGui,
        ThemeManager themeManager,
        MaidAssetProvider assets,
        Action onOpenRetainerMaid)
    {
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onOpenRetainerMaid = onOpenRetainerMaid ?? throw new ArgumentNullException(nameof(onOpenRetainerMaid));
    }

    public void Draw()
    {
        if (!_themeManager.Settings.ShowRetainerWindowButton)
        {
            return;
        }

        if (!TryGetRetainerWindowTopRight(out var anchorTopRight))
        {
            return;
        }

        var theme = _themeManager.Current;
        var scale = theme.Style.Scale;
        var iconSize = MathF.Round(64f * scale);
        var pad = 0; //MathF.Round(3f * scale);
        var buttonOuterSize = iconSize + (pad * 2f);
        var windowOuterSize = buttonOuterSize + (pad * 2f);
        var verticalGap = MathF.Round(2f * scale);

        var viewport = ImGui.GetMainViewport();
        var minX = viewport.Pos.X + 4f;
        var minY = viewport.Pos.Y + 4f;
        var maxX = MathF.Max(minX, viewport.Pos.X + viewport.Size.X - windowOuterSize - 4f);
        var maxY = MathF.Max(minY, viewport.Pos.Y + viewport.Size.Y - windowOuterSize - 4f);

        var pos = new Vector2(
            Math.Clamp(anchorTopRight.X - windowOuterSize, minX, maxX),
            Math.Clamp(anchorTopRight.Y - windowOuterSize - verticalGap, minY, maxY));

        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);

        using var windowPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(pad, pad));
        using var framePadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(pad, pad));
        using var windowRounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 6f * scale);
        using var frameRounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 4f * scale);
        using var windowMinSize = ImRaii.PushStyle(ImGuiStyleVar.WindowMinSize, Vector2.One);

        var useCustomTheme = !_themeManager.Settings.UseDalamudTheme;
        var p = theme.Palette;
        var transparent = new Vector4(0f, 0f, 0f, 0f);
        using var windowBg = ImRaii.PushColor(ImGuiCol.WindowBg, /*p.WindowBg*/ transparent, useCustomTheme);
        using var border = ImRaii.PushColor(ImGuiCol.Border, p.Border, useCustomTheme);
        using var btnBg = ImRaii.PushColor(ImGuiCol.Button, /*p.ButtonBg*/ transparent, useCustomTheme);
        using var btnHover = ImRaii.PushColor(ImGuiCol.ButtonHovered, p.ButtonHovered, useCustomTheme);
        using var btnActive = ImRaii.PushColor(ImGuiCol.ButtonActive, p.ButtonActive, useCustomTheme);

        if (!ImGui.Begin(OverlayWindowId, OverlayWindowFlags))
        {
            ImGui.End();
            return;
        }

        try
        {
            bool clicked;
            if (_assets.TryGetMascotSprite(MaidMascotExpression.Neutral, out var wrap) && wrap is not null)
            {
                clicked = ImGui.ImageButton(
                    wrap.Handle,
                    new Vector2(iconSize, iconSize));
            }
            else
            {
                clicked = ImGui.Button("RM##RetainerMaidCornerOpenBtn", new Vector2(buttonOuterSize, buttonOuterSize));
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("Open Retainer Maid (/rmaid)");
            }

            if (clicked)
            {
                _onOpenRetainerMaid();
            }
        }
        finally
        {
            ImGui.End();
        }
    }

    private bool TryGetRetainerWindowTopRight(out Vector2 topRight)
    {
        topRight = Vector2.Zero;

        foreach (var addonName in TargetRetainerAddons)
        {
            var addon = GetVisibleAddon(addonName);
            if (addon == null)
            {
                continue;
            }

            var width = addon->GetScaledWidth(true);
            if (width <= 0f)
            {
                continue;
            }

            var viewportPos = ImGui.GetMainViewport().Pos;
            topRight = new Vector2(viewportPos.X + addon->X + width, viewportPos.Y + addon->Y);
            return true;
        }

        return false;
    }

    private AtkUnitBase* GetVisibleAddon(string name)
    {
        var ptr = _gameGui.GetAddonByName(name, 1);
        if (ptr.IsNull)
        {
            return null;
        }

        var addon = (AtkUnitBase*)ptr.Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }
}
