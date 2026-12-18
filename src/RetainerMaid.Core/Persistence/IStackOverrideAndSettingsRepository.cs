using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Persistence;

public interface IStackLayoutOverrideRepository
{
    void ReplaceStackLayoutOverrides(ulong characterContentId, IEnumerable<StackLayoutOverride> overrides, DateTimeOffset nowUtc);
    IReadOnlyDictionary<string, StackLayoutOverride> LoadStackLayoutOverrides(ulong characterContentId);
}

public interface IPluginSettingsRepository
{
    void SaveSettingJson(string key, string json, DateTimeOffset nowUtc);
    string? LoadSettingJson(string key);
}
