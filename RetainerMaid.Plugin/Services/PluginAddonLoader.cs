using System.Reflection;
using System.Runtime.Loader;
using RetainerMaid.Core.Addons;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Discovers and manages optional local <see cref="IPluginAddon"/> assemblies
/// placed alongside the plugin assembly.
/// </summary>
public sealed class PluginAddonLoader : IDisposable
{
    private readonly List<IPluginAddon> _addons = [];
    private readonly List<IExecutionModeAddon> _executionAddons = [];
    private readonly List<ISettingsAddon> _settingsAddons = [];

    public IReadOnlyList<IPluginAddon> Addons => _addons;
    public IReadOnlyList<IExecutionModeAddon> ExecutionAddons => _executionAddons;
    public IReadOnlyList<ISettingsAddon> SettingsAddons => _settingsAddons;

    public void LoadFromDirectory(string? directory, PluginAddonContext context)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        var loadContext = AssemblyLoadContext.GetLoadContext(typeof(PluginAddonLoader).Assembly);
        Assembly? ResolveLocalDependency(AssemblyLoadContext alc, AssemblyName name)
        {
            if (string.IsNullOrWhiteSpace(name.Name))
            {
                return null;
            }

            var candidate = Path.Combine(directory, $"{name.Name}.dll");
            if (!File.Exists(candidate))
            {
                return null;
            }

            using var depStream = new MemoryStream(File.ReadAllBytes(candidate));
            return alc.LoadFromStream(depStream);
        }

        if (loadContext is not null)
        {
            loadContext.Resolving += ResolveLocalDependency;
        }

        try
        {
            foreach (var dllPath in Directory.EnumerateFiles(directory, "RetainerMaid.*.Addon.dll", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    Assembly assembly;
                    using (var stream = new MemoryStream(File.ReadAllBytes(dllPath)))
                    {
                        assembly = loadContext is not null
                            ? loadContext.LoadFromStream(stream)
                            : Assembly.Load(stream.ToArray());
                    }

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
                            if (addon is IExecutionModeAddon execAddon)
                            {
                                _executionAddons.Add(execAddon);
                            }
                            if (addon is ISettingsAddon settingsAddon)
                            {
                                _settingsAddons.Add(settingsAddon);
                            }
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
        finally
        {
            if (loadContext is not null)
            {
                loadContext.Resolving -= ResolveLocalDependency;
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

    public void UpdateExecutionPlanContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        CalculatedExecutionPlan? freshPlan,
        IReadOnlyDictionary<string, DispositionDecision> dispositions)
    {
        foreach (var addon in _executionAddons)
        {
            addon.UpdatePlanContext(state, plan, freshPlan, dispositions);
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
        _executionAddons.Clear();
        _settingsAddons.Clear();
    }
}
