using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

public interface IInventoryExecutionBackend
{
    ulong? ActiveRetainerId { get; }
    bool IsContainerAvailable(string containerId);
    ContainerSnapshot? GetLiveContainer(string containerId);
    bool OpenRetainer(ulong retainerId);
    void CloseRetainer();
    ExecutionStepResult ExecuteMove(MoveOperation operation, int maxStackSize, DateTimeOffset nowUtc);
    CharacterInventoryState CaptureCurrentState(DateTimeOffset nowUtc);
}
