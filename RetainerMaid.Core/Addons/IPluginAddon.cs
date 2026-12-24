using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Addons;

/// <summary>
/// Context provided to optional local plugin extensions at initialization.
/// </summary>
public sealed class PluginAddonContext
{
    public required string PluginDirectory { get; init; }
    public required Action<string> LogInfo { get; init; }
    public required Action<string> LogError { get; init; }
    public Func<Type, object?>? ResolveService { get; init; }
    public Action<bool>? SetPlanLocked { get; init; }
    public Action? RequestPlanUnlockAndRecalculate { get; init; }
    public Func<CalculatedExecutionPlan?>? CalculateExecutionPlan { get; init; }

    public T? GetService<T>() where T : class
        => ResolveService?.Invoke(typeof(T)) as T;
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

/// <summary>
/// Optional extension that contributes a mode tab to the Execution window.
/// </summary>
public interface IExecutionModeAddon : IPluginAddon
{
    string ExecutionModeLabel { get; }
    bool IsExecutionActive { get; }
    void UpdatePlanContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        CalculatedExecutionPlan? freshPlan,
        IReadOnlyDictionary<string, DispositionDecision> dispositions);
    void DrawExecutionMode();
    void StopExecution();
}

/// <summary>
/// Optional extension that contributes controls to the Settings window.
/// </summary>
public interface ISettingsAddon : IPluginAddon
{
    void DrawSafetySettings();
}
