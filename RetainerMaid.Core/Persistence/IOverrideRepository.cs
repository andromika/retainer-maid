using RetainerMaid.Core.Disposition;

namespace RetainerMaid.Core.Persistence;

public interface IOverrideRepository
{
    void UpsertOverride(ulong characterContentId, UserItemOverride itemOverride);
    void DeleteOverride(ulong characterContentId, uint itemId);
    IReadOnlyDictionary<uint, UserItemOverride> LoadOverrides(ulong characterContentId);
}
