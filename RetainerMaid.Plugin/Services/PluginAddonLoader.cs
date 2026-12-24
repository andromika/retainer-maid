using System.Reflection;
using RetainerMaid.Core.Addons;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Discovers and manages optional local <see cref="IPluginAddon"/> assemblies
/// placed alongside the plugin assembly.
/// </summary>
public sealed class PluginAddonLoader : IDisposable
{
    private readonly List<IPluginAddon> _addons = [];

    public IReadOnlyList<IPluginAddon> Addons => _addons;

    public void LoadFromDirectory(string? directory, PluginAddonContext context)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        foreach (var dllPath in Directory.EnumerateFiles(directory, "RetainerMaid.*.Addon.dll", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var assembly = Assembly.LoadFrom(dllPath);
                foreach (var type in assembly.GetTypes())
                {
                    if (type.IsAbstract || type.IsInterface || !typeof(IPluginAddon).IsAssignableFrom(type))
                    {
                        continue;
                    }

                    if (Activator.CreateInstance(type) is IPluginAddon addon)
                    {
                        addon.Initialize(context);
                        _addons.Add(addon);
                        context.LogInfo($"Loaded local addon: {addon.Name}");
                    }
                }
            }
            catch (Exception ex)
            {
                context.LogError($"Failed to load local addon '{Path.GetFileName(dllPath)}': {ex.Message}");
            }
        }
    }

    public void Tick(DateTimeOffset now)
    {
        foreach (var addon in _addons)
        {
            addon.Tick(now);
        }
    }

    public void Dispose()
    {
        foreach (var addon in _addons)
        {
            try
            {
                addon.Dispose();
            }
            catch
            {
                // Best-effort cleanup on plugin unload.
            }
        }

        _addons.Clear();
    }
}
