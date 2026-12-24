namespace RetainerMaid.Core.Addons;

/// <summary>
/// Context provided to optional local plugin extensions at initialization.
/// </summary>
public sealed class PluginAddonContext
{
    public required string PluginDirectory { get; init; }
    public required Action<string> LogInfo { get; init; }
    public required Action<string> LogError { get; init; }
}

/// <summary>
/// Optional local extension contract loaded dynamically from the plugin directory.
/// </summary>
public interface IPluginAddon : IDisposable
{
    string Name { get; }
    void Initialize(PluginAddonContext context);
    void Tick(DateTimeOffset now);
}
