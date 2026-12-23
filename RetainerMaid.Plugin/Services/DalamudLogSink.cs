using Dalamud.Plugin.Services;
using RetainerMaid.Core.Logging;

namespace RetainerMaid.Plugin.Services;

public sealed class DalamudLogSink : ILogSink
{
    private readonly IPluginLog _pluginLog;

    public DalamudLogSink(IPluginLog pluginLog)
    {
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
    }

    public void Debug(string message) => _pluginLog.Debug("{Message}", message);
    public void Info(string message) => _pluginLog.Info("{Message}", message);
    public void Warning(string message) => _pluginLog.Warning("{Message}", message);

    public void Error(string message, Exception? exception = null)
    {
        if (exception is null)
        {
            _pluginLog.Error("{Message}", message);
        }
        else
        {
            _pluginLog.Error(exception, "{Message}", message);
        }
    }
}
