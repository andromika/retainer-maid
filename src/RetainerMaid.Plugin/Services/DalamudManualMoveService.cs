using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Strictly 1:1 user-initiated single-slot inventory move service (Dalamud-compliant).
/// Requires all involved inventory windows and retainers to ALREADY be open in-game.
/// Never interacts with world objects, never fires UI callbacks, never navigates retainers,
/// never sorts, and never chains or ticks multiple actions.
/// </summary>
public interface IManualSlotMoveService
{
    bool TryExecuteSingleMove(
        MoveOperation op,
        ulong? requiredRetainerId,
        int maxStackSize,
        DateTimeOffset nowUtc,
        out string? errorMessage);
}

public sealed unsafe class DalamudManualMoveService : IManualSlotMoveService
{
    private static readonly (ConditionFlag Flag, string Reason)[] BlockingConditions =
    [
        (ConditionFlag.InCombat, "Player is in combat."),
        (ConditionFlag.Crafting, "Player is crafting."),
        (ConditionFlag.ExecutingCraftingAction, "Player is executing a crafting action."),
        (ConditionFlag.PreparingToCraft, "Player is preparing to craft."),
        (ConditionFlag.Gathering, "Player is gathering."),
        (ConditionFlag.ExecutingGatheringAction, "Player is executing a gathering action."),
        (ConditionFlag.BoundByDuty, "Player is bound by duty."),
        (ConditionFlag.BoundByDuty56, "Player is in duty instance."),
        (ConditionFlag.BoundByDuty95, "Player is in duty content."),
        (ConditionFlag.WatchingCutscene, "Player is watching a cutscene."),
        (ConditionFlag.WatchingCutscene78, "Player is in a cutscene."),
        (ConditionFlag.OccupiedInCutSceneEvent, "Player is occupied in a cutscene event."),
        (ConditionFlag.TradeOpen, "Trade window is open."),
        (ConditionFlag.BetweenAreas, "Player is transitioning between areas."),
        (ConditionFlag.BetweenAreas51, "Player is loading into an area."),
    ];

    private static readonly InventoryType[] PlayerBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    private static readonly InventoryType[] SaddlebagBags =
    [
        InventoryType.SaddleBag1,
        InventoryType.SaddleBag2,
    ];

    private static readonly InventoryType[] PremiumSaddlebagBags =
    [
        InventoryType.PremiumSaddleBag1,
        InventoryType.PremiumSaddleBag2,
    ];

    private static readonly InventoryType[] RetainerBags =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    private readonly ICondition _condition;
    private readonly IPlayerState _playerState;
    private readonly IGameGui _gameGui;
    private readonly DalamudInventoryAdapter _inventoryAdapter;
    private readonly ILogSink _log;

    public DalamudManualMoveService(
        ICondition condition,
        IPlayerState playerState,
        IGameGui gameGui,
        DalamudInventoryAdapter inventoryAdapter,
        ILogSink? log = null)
    {
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _inventoryAdapter = inventoryAdapter ?? throw new ArgumentNullException(nameof(inventoryAdapter));
        _log = log ?? NullLogSink.Instance;
    }

    public bool TryExecuteSingleMove(
        MoveOperation op,
        ulong? requiredRetainerId,
        int maxStackSize,
        DateTimeOffset nowUtc,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(op);

        if (!_playerState.IsLoaded || !_inventoryAdapter.IsCharacterLoaded)
        {
            errorMessage = "Character is not loaded.";
            return false;
        }

        foreach (var (flag, reason) in BlockingConditions)
        {
            if (_condition[flag])
            {
                errorMessage = reason;
                return false;
            }
        }

        // Verify required retainer is ALREADY open (no automatic bell/retainer navigation).
        if (requiredRetainerId.HasValue)
        {
            var rm = RetainerManager.Instance();
            var activeRetainerId = rm != null && rm->IsReady && rm->LastSelectedRetainerId != 0
                ? rm->LastSelectedRetainerId
                : (ulong?)null;
            if (activeRetainerId != requiredRetainerId.Value || GetOpenRetainerInventoryAddon() == null || GetReadyVisibleAddon("SelectString") != null)
            {
                errorMessage = "Open the target retainer's inventory in-game first.";
                return false;
            }
        }

        var liveSource = ReadLiveContainer(op.SourceContainerId, nowUtc);
        var liveDest = string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal)
            ? liveSource
            : ReadLiveContainer(op.DestinationContainerId, nowUtc);

        if (liveSource is null || liveDest is null)
        {
            errorMessage = "Open the required inventory window in-game first.";
            return false;
        }

        // 1. Locate exact live source stack
        ItemStack? sourceItem = null;
        if (!string.IsNullOrEmpty(op.SourceSubContainerKey) && op.SourceSlotIndex >= 0)
        {
            sourceItem = liveSource.Items.FirstOrDefault(i =>
                string.Equals(i.SubContainerKey, op.SourceSubContainerKey, StringComparison.Ordinal)
                && i.SlotIndex == op.SourceSlotIndex
                && i.ItemId == op.ItemId
                && i.Quantity == op.Quantity
                && string.Equals(NormalizeIdentity(i), op.IdentityKey, StringComparison.Ordinal));
        }

        sourceItem ??= liveSource.Items.FirstOrDefault(i =>
            i.ItemId == op.ItemId
            && i.Quantity == op.Quantity
            && string.Equals(NormalizeIdentity(i), op.IdentityKey, StringComparison.Ordinal));

        if (sourceItem is null)
        {
            errorMessage = $"Source item #{op.ItemId} ×{op.Quantity} was not found in the open container.";
            return false;
        }

        // 2. Resolve destination slot (merge target or first empty slot)
        string destSubKey;
        int destSlotIndex;
        var isMerge = false;

        if (op.Kind == MoveOperationKind.ConsolidateMerge && maxStackSize > 1)
        {
            var sameContainer = string.Equals(liveSource.ContainerId, liveDest.ContainerId, StringComparison.Ordinal);
            var mergeTarget = liveDest.Items.FirstOrDefault(i =>
                (!sameContainer || !string.Equals(i.SubContainerKey, sourceItem.SubContainerKey, StringComparison.Ordinal) || i.SlotIndex != sourceItem.SlotIndex)
                && string.Equals(NormalizeIdentity(i), op.IdentityKey, StringComparison.Ordinal)
                && i.Quantity + op.Quantity <= maxStackSize);

            if (mergeTarget is not null)
            {
                destSubKey = mergeTarget.SubContainerKey;
                destSlotIndex = mergeTarget.SlotIndex;
                isMerge = true;
            }
            else
            {
                var empty = FindFirstEmptySlot(liveDest.ContainerId, op.ItemId);
                if (empty is null)
                {
                    errorMessage = "Destination container has no free slot.";
                    return false;
                }
                (destSubKey, destSlotIndex) = empty.Value;
            }
        }
        else
        {
            if (string.Equals(liveDest.ContainerId, DalamudInventoryAdapter.PlayerInventoryId, StringComparison.Ordinal))
            {
                var invMgr = InventoryManager.Instance();
                if (invMgr != null && invMgr->GetEmptySlotsInBag() == 0)
                {
                    errorMessage = "Player inventory has 0 empty bag slots.";
                    return false;
                }
            }

            var empty = FindFirstEmptySlot(liveDest.ContainerId, op.ItemId);
            if (empty is null)
            {
                errorMessage = "Destination container has no free slot.";
                return false;
            }
            (destSubKey, destSlotIndex) = empty.Value;
        }

        if (!Enum.TryParse<InventoryType>(sourceItem.SubContainerKey, out var srcType)
            || !Enum.TryParse<InventoryType>(destSubKey, out var dstType))
        {
            errorMessage = $"Invalid InventoryType ({sourceItem.SubContainerKey} -> {destSubKey}).";
            return false;
        }

        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            errorMessage = "InventoryManager unavailable.";
            return false;
        }

        var srcContainer = invManager->GetInventoryContainer(srcType);
        var dstContainer = invManager->GetInventoryContainer(dstType);
        if (srcContainer == null || !srcContainer->IsLoaded || dstContainer == null || !dstContainer->IsLoaded)
        {
            errorMessage = "Source or destination inventory container is not loaded.";
            return false;
        }

        var srcSlot = srcContainer->GetInventorySlot(sourceItem.SlotIndex);
        var dstSlot = dstContainer->GetInventorySlot(destSlotIndex);
        if (srcSlot == null || dstSlot == null)
        {
            errorMessage = "Source or destination slot pointer is null.";
            return false;
        }

        if (srcSlot->IsEmpty() || srcSlot->ItemId != op.ItemId || srcSlot->Quantity != op.Quantity)
        {
            errorMessage = $"Live source slot verification failed (expected #{op.ItemId} ×{op.Quantity}).";
            return false;
        }

        if (isMerge)
        {
            if (dstSlot->IsEmpty() || dstSlot->ItemId != op.ItemId)
            {
                errorMessage = "Live merge destination slot no longer contains matching item.";
                return false;
            }
        }
        else if (!dstSlot->IsEmpty() && dstSlot->ItemId != 0)
        {
            errorMessage = "Live destination slot is no longer empty.";
            return false;
        }

        // Verify required UI windows are ALREADY open (strict 1:1 guard)
        var srcIsPlayer = IsInBags(srcType, PlayerBags);
        var dstIsPlayer = IsInBags(dstType, PlayerBags);
        var srcIsSaddlebag = IsInBags(srcType, SaddlebagBags) || IsInBags(srcType, PremiumSaddlebagBags);
        var dstIsSaddlebag = IsInBags(dstType, SaddlebagBags) || IsInBags(dstType, PremiumSaddlebagBags);
        var srcIsRetainer = IsInBags(srcType, RetainerBags);
        var dstIsRetainer = IsInBags(dstType, RetainerBags);

        if ((srcIsPlayer || dstIsPlayer) && GetOpenPlayerInventoryAddon() == null)
        {
            errorMessage = "Open your Player Inventory window first.";
            return false;
        }

        if ((srcIsSaddlebag || dstIsSaddlebag) && (GetOpenSaddlebagAddon() == null || _condition[ConditionFlag.OccupiedSummoningBell]))
        {
            errorMessage = "Open your Chocobo Saddlebag window first (with Retainer Bell closed).";
            return false;
        }

        if (srcIsRetainer || dstIsRetainer)
        {
            var rm = RetainerManager.Instance();
            if (rm == null || !rm->IsReady || GetOpenRetainerInventoryAddon() == null || GetReadyVisibleAddon("SelectString") != null)
            {
                errorMessage = "Open the target Retainer Inventory window first.";
                return false;
            }
        }

        var result = invManager->MoveItemSlot(
            srcType,
            (ushort)sourceItem.SlotIndex,
            dstType,
            (ushort)destSlotIndex,
            true);

        _log.Info($"[ManualMove] MoveItemSlot({srcType}:{sourceItem.SlotIndex} -> {dstType}:{destSlotIndex}, item=#{op.ItemId} x{op.Quantity}, merge={isMerge}) returned {result}.");
        if (result != 0)
        {
            errorMessage = $"MoveItemSlot failed with code {result}.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    private ContainerSnapshot? ReadLiveContainer(string containerId, DateTimeOffset nowUtc)
        => _inventoryAdapter.CaptureLiveSnapshot(containerId, nowUtc);

    private (string SubKey, int SlotIndex)? FindFirstEmptySlot(string containerId, uint itemId)
    {
        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return null;
        }

        InventoryType[]? bags = containerId switch
        {
            DalamudInventoryAdapter.PlayerInventoryId => PlayerBags,
            DalamudInventoryAdapter.PlayerArmouryId => _inventoryAdapter.TryGetArmouryInventoryType(itemId, out var armType)
                ? [armType]
                : null,
            DalamudInventoryAdapter.PlayerSaddlebagId => SaddlebagBags,
            DalamudInventoryAdapter.PlayerPremiumSaddlebagId => PremiumSaddlebagBags,
            _ when containerId.StartsWith("retainer:", StringComparison.Ordinal) => RetainerBags,
            _ => null,
        };

        if (bags is null)
        {
            return null;
        }

        foreach (var invType in bags)
        {
            var container = invManager->GetInventoryContainer(invType);
            if (container == null || !container->IsLoaded)
            {
                return null;
            }

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot != null && (slot->IsEmpty() || slot->ItemId == 0))
                {
                    return (invType.ToString(), i);
                }
            }
        }

        return null;
    }

    private AtkUnitBase* GetReadyVisibleAddon(string name)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        return addon != null && addon->IsReady && addon->IsVisible ? addon : null;
    }

    private AtkUnitBase* GetOpenPlayerInventoryAddon()
    {
        var addon = GetReadyVisibleAddon("Inventory");
        if (addon == null) addon = GetReadyVisibleAddon("InventoryExpansion");
        if (addon == null) addon = GetReadyVisibleAddon("InventoryLarge");
        return addon;
    }

    private AtkUnitBase* GetOpenRetainerInventoryAddon()
    {
        var addon = GetReadyVisibleAddon("InventoryRetainer");
        if (addon == null) addon = GetReadyVisibleAddon("InventoryRetainerLarge");
        if (addon == null) addon = GetReadyVisibleAddon("RetainerGrid");
        return addon;
    }

    private AtkUnitBase* GetOpenSaddlebagAddon()
    {
        var addon = GetReadyVisibleAddon("InventoryBuddy");
        if (addon == null) addon = GetReadyVisibleAddon("InventoryBuddy2");
        return addon;
    }

    private static bool IsInBags(InventoryType type, InventoryType[] bags)
    {
        foreach (var b in bags)
        {
            if (b == type)
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
}
