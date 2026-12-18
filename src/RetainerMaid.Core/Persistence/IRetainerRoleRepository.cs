using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Persistence;

public interface IRetainerRoleRepository
{
    void SaveRetainerRoles(ulong characterContentId, IReadOnlyDictionary<string, RetainerRoleConfig> roles, DateTimeOffset nowUtc);
    Dictionary<string, RetainerRoleConfig> LoadRetainerRoles(ulong characterContentId);
}
