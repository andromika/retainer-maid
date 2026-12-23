namespace RetainerMaid.Core.Logging;

/// <summary>
/// Minimal logging abstraction so Core services stay independent of Dalamud's IPluginLog.
/// </summary>
public interface ILogSink
{
    void Debug(string message);
    void Info(string message);
    void Warning(string message);
    void Error(string message, Exception? exception = null);
}

public sealed class NullLogSink : ILogSink
{
    public static NullLogSink Instance { get; } = new();

    private NullLogSink() { }

    public void Debug(string message) { }
    public void Info(string message) { }
    public void Warning(string message) { }
    public void Error(string message, Exception? exception = null) { }
}
