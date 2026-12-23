using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Persistence;

public interface IStackLayoutOverrideRepository
{
    void ReplaceStackLayoutOverrides(ulong characterContentId, IEnumerable<StackLayoutOverride> overrides, DateTimeOffset nowUtc);
    IReadOnlyDictionary<string, StackLayoutOverride> LoadStackLayoutOverrides(ulong characterContentId);

    void SaveLayoutOrder(ulong characterContentId, IReadOnlyDictionary<string, List<string>> order, DateTimeOffset nowUtc) { }
    IReadOnlyDictionary<string, List<string>> LoadLayoutOrder(ulong characterContentId)
        => new Dictionary<string, List<string>>(StringComparer.Ordinal);
}

public interface IPluginSettingsRepository
{
    void SaveSettingJson(string key, string json, DateTimeOffset nowUtc);
    string? LoadSettingJson(string key);
}
