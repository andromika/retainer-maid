using System.Collections.Concurrent;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Assets;

/// <summary>
/// Caches real FFXIV item textures via ITextureProvider (GameIconLookup) and provides
/// optional Maid mascot and decorative sprites with guaranteed safe fallbacks.
/// </summary>
public sealed class MaidAssetProvider : IDisposable
{
    private readonly ITextureProvider? _textureProvider;
    private readonly string? _assetsRootPath;
    private const string MascotResourcePrefix = "RetainerMaid.Mascot.";

    private readonly ConcurrentDictionary<(uint IconId, bool IsHq), ISharedImmediateTexture> _itemIconCache = new();
    private readonly Dictionary<MaidMascotExpression, ISharedImmediateTexture?> _fileMascotCache = new();
    private readonly Dictionary<MaidMascotExpression, IDalamudTextureWrap?> _generatedMascotCache = new();
    private ISharedImmediateTexture? _fileFullbody;
    private bool _fileFullbodyChecked;
    private ISharedImmediateTexture? _fileRibbon;
    private bool _fileRibbonChecked;
    private bool _disposed;

    public MaidAssetProvider(ITextureProvider? textureProvider = null, string? assetsRootPath = null)
    {
        _textureProvider = textureProvider;
        _assetsRootPath = assetsRootPath;
    }

    public bool HasTextureProvider => _textureProvider is not null;

    /// <summary>
    /// Attempts to retrieve the FFXIV game icon texture wrap for an item (with HQ sheen variant when isHq is true).
    /// Returns false cleanly when iconId is 0, texture provider is unavailable, or texture is still streaming.
    /// </summary>
    public bool TryGetItemIcon(uint iconId, bool isHq, out IDalamudTextureWrap? wrap)
    {
        wrap = null;
        if (_disposed || _textureProvider is null || iconId == 0)
        {
            return false;
        }

        try
        {
            var shared = _itemIconCache.GetOrAdd((iconId, isHq), key =>
            {
                var lookup = new GameIconLookup(key.IconId, itemHq: key.IsHq, hiRes: true);
                return _textureProvider.GetFromGameIcon(in lookup);
            });

            return shared.TryGetWrap(out wrap, out _) && wrap is not null;
        }
        catch
        {
            wrap = null;
            return false;
        }
    }

    /// <summary>
    /// Attempts to load an optional custom PNG mascot sprite from UI/Assets/Mascot/,
    /// falling back to a lightweight procedural Gothic Maid pixel sprite, or false (text fallback) if headless.
    /// </summary>
    public bool TryGetMascotSprite(MaidMascotExpression expression, out IDalamudTextureWrap? wrap)
    {
        wrap = null;
        if (_disposed || _textureProvider is null)
        {
            return false;
        }

        try
        {
            var fileName = $"maid_{expression.ToString().ToLowerInvariant()}.png";

            // 1. Load the mascot PNG embedded in the plugin assembly. This works for dev
            //    plugins, repo installs, and zip/wrapped plugin loads.
            var embedded = _textureProvider.GetFromManifestResource(
                typeof(MaidAssetProvider).Assembly,
                MascotResourcePrefix + fileName);
            if (embedded.TryGetWrap(out wrap, out _) && wrap is not null)
            {
                return true;
            }

            // 2. Fall back to a loose file in UI/Assets/Mascot/ when present.
            if (!string.IsNullOrWhiteSpace(_assetsRootPath))
            {
                if (!_fileMascotCache.TryGetValue(expression, out var fileShared))
                {
                    var candidatePath = Path.Combine(_assetsRootPath, "Mascot", fileName);
                    fileShared = File.Exists(candidatePath)
                        ? _textureProvider.GetFromFile(candidatePath)
                        : null;
                    _fileMascotCache[expression] = fileShared;
                }

                if (fileShared is not null && fileShared.TryGetWrap(out wrap, out _) && wrap is not null)
                {
                    return true;
                }
            }

            // 3. Fallback to lightweight procedural pixel-art Gothic Maid portrait (cached once per expression)
            if (!_generatedMascotCache.TryGetValue(expression, out var generated))
            {
                var rgba = SynthesizeMascotRgba32(expression, out var width, out var height);
                generated = _textureProvider.CreateFromRaw(
                    RawImageSpecification.Rgba32(width, height),
                    rgba,
                    $"RetainerMaid.Mascot.{expression}");
                _generatedMascotCache[expression] = generated;
            }

            wrap = generated;
            return wrap is not null;
        }
        catch
        {
            wrap = null;
            return false;
        }
    }

    /// <summary>
    /// Attempts to load the optional full-body maid PNG from UI/Assets/Mascot/maid_fullbody.png.
    /// Returns false cleanly when the file or texture provider is unavailable.
    /// </summary>
    public bool TryGetFullbodySprite(out IDalamudTextureWrap? wrap)
    {
        wrap = null;
        if (_disposed || _textureProvider is null || string.IsNullOrWhiteSpace(_assetsRootPath))
        {
            return false;
        }

        try
        {
            // 1. Load the full-body PNG embedded in the plugin assembly.
            var embedded = _textureProvider.GetFromManifestResource(
                typeof(MaidAssetProvider).Assembly,
                MascotResourcePrefix + "maid_fullbody.png");
            if (embedded.TryGetWrap(out wrap, out _) && wrap is not null)
            {
                return true;
            }

            // 2. Fall back to the loose file in UI/Assets/Mascot/ when present.
            if (!_fileFullbodyChecked)
            {
                _fileFullbodyChecked = true;
                var candidatePath = Path.Combine(_assetsRootPath, "Mascot", "maid_fullbody.png");
                _fileFullbody = File.Exists(candidatePath)
                    ? _textureProvider.GetFromFile(candidatePath)
                    : null;
            }

            return _fileFullbody is not null && _fileFullbody.TryGetWrap(out wrap, out _) && wrap is not null;
        }
        catch
        {
            wrap = null;
            return false;
        }
    }

    /// <summary>
    /// Attempts to load the optional ribbon decoration PNG from UI/Assets/Decorations/ribbon.png.
    /// Returns false cleanly when the file or texture provider is unavailable.
    /// </summary>
    public bool TryGetRibbonDecoration(out IDalamudTextureWrap? wrap)
    {
        wrap = null;
        if (_disposed || _textureProvider is null || string.IsNullOrWhiteSpace(_assetsRootPath))
        {
            return false;
        }

        try
        {
            if (!_fileRibbonChecked)
            {
                _fileRibbonChecked = true;
                var candidatePath = Path.Combine(_assetsRootPath, "Decorations", "ribbon.png");
                _fileRibbon = File.Exists(candidatePath)
                    ? _textureProvider.GetFromFile(candidatePath)
                    : null;
            }

            return _fileRibbon is not null && _fileRibbon.TryGetWrap(out wrap, out _) && wrap is not null;
        }
        catch
        {
            wrap = null;
            return false;
        }
    }

    /// <summary>
    /// Guaranteed FontAwesome fallback when mascot sprites are disabled or fail to load.
    /// </summary>
    public static FontAwesomeIcon GetMascotFallbackIcon(MaidMascotExpression expression) => expression switch
    {
        MaidMascotExpression.Happy => FontAwesomeIcon.Smile,
        MaidMascotExpression.Thinking => FontAwesomeIcon.Meh,
        MaidMascotExpression.Concerned => FontAwesomeIcon.Frown,
        MaidMascotExpression.Surprised => FontAwesomeIcon.Surprise,
        _ => FontAwesomeIcon.Heart,
    };

    /// <summary>
    /// Pure byte-buffer generator for a 32x32 Gothic Maid portrait (lace headdress, rose bows, dark bob, expression).
    /// Also testable headlessly without DirectX.
    /// </summary>
    public static byte[] SynthesizeMascotRgba32(MaidMascotExpression expression, out int width, out int height)
    {
        width = 32;
        height = 32;
        var buf = new byte[width * height * 4];

        void SetPx(int x, int y, byte r, byte g, byte b, byte a = 255)
        {
            if ((uint)x >= 32u || (uint)y >= 32u)
            {
                return;
            }
            var idx = ((y * 32) + x) * 4;
            buf[idx] = r;
            buf[idx + 1] = g;
            buf[idx + 2] = b;
            buf[idx + 3] = a;
        }

        void FillRect(int x0, int y0, int x1, int y1, byte r, byte g, byte b, byte a = 255)
        {
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    SetPx(x, y, r, g, b, a);
                }
            }
        }

        // Soft circular dark-plum frame (#262230) with rose keyline (#E8A0BF)
        for (var y = 0; y < 32; y++)
        {
            for (var x = 0; x < 32; x++)
            {
                var dx = x - 15.5f;
                var dy = y - 15.5f;
                var dist = MathF.Sqrt((dx * dx) + (dy * dy));
                if (dist <= 14.2f)
                {
                    SetPx(x, y, 0x26, 0x22, 0x30, 240);
                }
                else if (dist <= 15.3f)
                {
                    SetPx(x, y, 0xE8, 0xA0, 0xBF, 220);
                }
            }
        }

        // Gothic Maid dress collar & white apron ruffle at bottom
        FillRect(9, 25, 22, 29, 0x1B, 0x1B, 0x22);
        FillRect(12, 26, 19, 29, 0xF7, 0xF3, 0xF0);
        // Rose collar bow
        FillRect(14, 25, 17, 26, 0xE8, 0xA0, 0xBF);
        SetPx(13, 25, 0xE8, 0xA0, 0xBF);
        SetPx(18, 25, 0xE8, 0xA0, 0xBF);

        // Dark charcoal-lavender bob hair
        FillRect(7, 8, 24, 23, 0x32, 0x2D, 0x42);
        FillRect(6, 11, 8, 24, 0x32, 0x2D, 0x42);
        FillRect(23, 11, 25, 24, 0x32, 0x2D, 0x42);

        // White Victorian lace headdress + side rose ribbons
        FillRect(8, 4, 23, 7, 0xF7, 0xF3, 0xF0);
        for (var x = 8; x <= 23; x += 2)
        {
            SetPx(x, 3, 0xF7, 0xF3, 0xF0);
        }
        FillRect(6, 6, 8, 8, 0xE8, 0xA0, 0xBF);
        FillRect(23, 6, 25, 8, 0xE8, 0xA0, 0xBF);

        // Porcelain face + bangs
        FillRect(9, 12, 22, 23, 0xFD, 0xEF, 0xEA);
        FillRect(9, 9, 22, 12, 0x3A, 0x34, 0x4C);
        SetPx(12, 12, 0xFD, 0xEF, 0xEA);
        SetPx(19, 12, 0xFD, 0xEF, 0xEA);

        // Soft rose blush
        FillRect(10, 19, 11, 19, 0xF0, 0xA8, 0xC2);
        FillRect(20, 19, 21, 19, 0xF0, 0xA8, 0xC2);

        // Expression eyes & mouth
        switch (expression)
        {
            case MaidMascotExpression.Happy:
                // Curved happy eyes ^ ^
                SetPx(11, 16, 0x2C, 0x22, 0x35);
                SetPx(12, 15, 0x2C, 0x22, 0x35);
                SetPx(13, 16, 0x2C, 0x22, 0x35);
                SetPx(18, 16, 0x2C, 0x22, 0x35);
                SetPx(19, 15, 0x2C, 0x22, 0x35);
                SetPx(20, 16, 0x2C, 0x22, 0x35);
                // Smile
                FillRect(15, 21, 16, 21, 0xD4, 0x72, 0x96);
                SetPx(14, 20, 0xD4, 0x72, 0x96);
                SetPx(17, 20, 0xD4, 0x72, 0x96);
                break;

            case MaidMascotExpression.Thinking:
                // Looking up-right + gold sparkle
                FillRect(11, 15, 12, 17, 0x5C, 0x46, 0x7A);
                SetPx(12, 15, 0xFF, 0xFF, 0xFF);
                FillRect(19, 15, 20, 17, 0x5C, 0x46, 0x7A);
                SetPx(20, 15, 0xFF, 0xFF, 0xFF);
                SetPx(16, 21, 0xBA, 0x6E, 0x8A);
                SetPx(25, 11, 0xD9, 0xB9, 0x6E);
                break;

            case MaidMascotExpression.Concerned:
                // Slanted worried brows + small frown
                SetPx(11, 14, 0x3A, 0x34, 0x4C);
                SetPx(12, 13, 0x3A, 0x34, 0x4C);
                SetPx(19, 13, 0x3A, 0x34, 0x4C);
                SetPx(20, 14, 0x3A, 0x34, 0x4C);
                FillRect(11, 16, 12, 18, 0x5C, 0x46, 0x7A);
                FillRect(19, 16, 20, 18, 0x5C, 0x46, 0x7A);
                FillRect(15, 20, 16, 20, 0xBA, 0x6E, 0x8A);
                SetPx(14, 21, 0xBA, 0x6E, 0x8A);
                SetPx(17, 21, 0xBA, 0x6E, 0x8A);
                break;

            case MaidMascotExpression.Surprised:
                // Wide eyes + 'o' mouth
                FillRect(11, 15, 13, 18, 0x5C, 0x46, 0x7A);
                SetPx(11, 15, 0xFF, 0xFF, 0xFF);
                FillRect(18, 15, 20, 18, 0x5C, 0x46, 0x7A);
                SetPx(18, 15, 0xFF, 0xFF, 0xFF);
                FillRect(15, 20, 16, 21, 0xD4, 0x72, 0x96);
                break;

            default:
                // Calm attentive Gothic Maid eyes
                FillRect(11, 15, 12, 18, 0x6A, 0x4E, 0x88);
                SetPx(11, 15, 0xFF, 0xFF, 0xFF);
                FillRect(19, 15, 20, 18, 0x6A, 0x4E, 0x88);
                SetPx(19, 15, 0xFF, 0xFF, 0xFF);
                FillRect(15, 21, 16, 21, 0xC9, 0x78, 0x98);
                break;
        }

        return buf;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var wrap in _generatedMascotCache.Values)
        {
            wrap?.Dispose();
        }
        _generatedMascotCache.Clear();
        _fileMascotCache.Clear();
        _fileFullbody = null;
        _itemIconCache.Clear();
    }
}
