namespace RetainerMaid.Core.Inventory;

/// <summary>
/// Game-side inventory discovery and live read-only snapshot capture abstraction.
/// Implemented by DalamudInventoryAdapter in the Plugin assembly.
/// </summary>
public interface IInventoryDiscoveryService
{
    bool IsCharacterLoaded { get; }
    ulong CurrentCharacterContentId { get; }
    string CurrentCharacterName { get; }
    string CurrentHomeWorld { get; }
    string CurrentDataCenter { get; }

    IReadOnlyList<ContainerDescriptor> DiscoverContainers();
    ContainerSnapshot? CaptureLiveSnapshot(string containerId, DateTimeOffset nowUtc);
    ContainerSnapshot? CaptureGameCachedSnapshot(string containerId, DateTimeOffset nowUtc) => null;
}
