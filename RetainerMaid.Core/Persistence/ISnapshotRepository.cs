using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Persistence;

public interface ISnapshotRepository : IDisposable
{
    void Initialize();

    void SaveContainerSnapshot(
        ulong characterContentId,
        string characterName,
        string homeWorld,
        ContainerSnapshot snapshot);

    void UpdateContainerAvailability(
        ulong characterContentId,
        string characterName,
        string homeWorld,
        ContainerDescriptor descriptor);

    IReadOnlyList<ContainerSnapshot> LoadCharacterSnapshots(ulong characterContentId);
}
