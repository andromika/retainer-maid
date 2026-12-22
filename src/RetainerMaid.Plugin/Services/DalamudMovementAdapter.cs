using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Planning;
using FFXIVGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using AddonSheet = Lumina.Excel.Sheets.Addon;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Isolated unsafe adapter bridging ILiveMovementDriver to FFXIVClientStructs InventoryManager,
/// RetainerManager, TargetSystem, and Summoning Bell addons.
/// </summary>
public sealed unsafe class DalamudMovementAdapter : ILiveMovementDriver
{
    private const uint SummoningBellDataId = 2000401;
    private const float MaxBellDistanceYalms = 6.5f;
    private static readonly TimeSpan ActionDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan UiActionThrottle = TimeSpan.FromMilliseconds(450);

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

    private static readonly InventoryType[] ArmouryBags =
    [
        InventoryType.ArmoryMainHand,
        InventoryType.ArmoryOffHand,
        InventoryType.ArmoryHead,
        InventoryType.ArmoryBody,
        InventoryType.ArmoryHands,
        InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets,
        InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings,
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
    private readonly IObjectTable _objectTable;
    private readonly ExcelSheet<AddonSheet>? _addonSheet;
    private readonly DalamudInventoryAdapter _inventoryAdapter;
    private readonly ILogSink _log;

    private DateTimeOffset _nextUiActionUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextActionUtc = DateTimeOffset.MinValue;
    private uint? _inFlightMoveContextId;
    private bool _sawInventoryEventSinceMove;

    public DalamudMovementAdapter(
        ICondition condition,
        IPlayerState playerState,
        IGameGui gameGui,
        IObjectTable objectTable,
        IDataManager dataManager,
        DalamudInventoryAdapter inventoryAdapter,
        ILogSink? log = null)
    {
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        ArgumentNullException.ThrowIfNull(dataManager);
        _addonSheet = dataManager.GetExcelSheet<AddonSheet>();
        _inventoryAdapter = inventoryAdapter ?? throw new ArgumentNullException(nameof(inventoryAdapter));
        _log = log ?? NullLogSink.Instance;
    }

    public ExecutionPreconditionResult CheckPreconditions()
    {
        var reasons = new List<string>();

        if (!_playerState.IsLoaded || !_inventoryAdapter.IsCharacterLoaded)
        {
            reasons.Add("Character is not loaded.");
        }

        foreach (var (flag, reason) in BlockingConditions)
        {
            if (_condition[flag])
            {
                reasons.Add(reason);
            }
        }

        return new ExecutionPreconditionResult
        {
            BlockingReasons = reasons,
        };
    }

    public ulong? GetActiveRetainerId()
    {
        var rm = RetainerManager.Instance();
        if (rm == null || !rm->IsReady)
        {
            return null;
        }

        var active = rm->GetActiveRetainer();
        return active != null && active->RetainerId != 0 ? active->RetainerId : null;
    }

    public RetainerNavigationResult EnsureRetainerOpen(ulong retainerId, DateTimeOffset nowUtc)
    {
        var invManager = InventoryManager.Instance();
        var rm = RetainerManager.Instance();
        if (invManager == null || rm == null || !rm->IsReady)
        {
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for RetainerManager...");
        }

        var activeId = GetActiveRetainerId();
        var talk = GetReadyVisibleAddon("Talk");
        var invRetainer = GetReadyVisibleAddon("InventoryRetainer");
        if (invRetainer == null)
        {
            invRetainer = GetReadyVisibleAddon("InventoryRetainerLarge");
        }

        if (activeId == retainerId && AreRetainerPagesLoaded(invManager) && invRetainer != null && talk == null)
        {
            if (nowUtc < _nextActionUtc)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for action cooldown...");
            }

            return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Retainer inventory is open and loaded.");
        }

        if (nowUtc < _nextUiActionUtc || nowUtc < _nextActionUtc)
        {
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, $"Switching to Retainer {retainerId}...");
        }

        // 1. Dismiss Talk dialog if present
        if (talk != null)
        {
            _log.Info($"[Nav] Retainer {retainerId}: advancing Talk dialog.");
            talk->FireCallbackInt(0);
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Advancing retainer dialogue...");
        }

        // 2. If target retainer is selected in SelectString menu, enter "Entrust or withdraw items" (index 0)
        var selectString = GetReadyVisibleAddon("SelectString");
        if (activeId == retainerId && invRetainer == null && selectString != null)
        {
            _log.Info($"[Nav] Retainer {retainerId}: selecting 'Entrust or withdraw items' from SelectString.");
            selectString->FireCallbackInt(0);
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Opening retainer inventory menu...");
        }

        // 3. Target retainer is active and SelectString already closed; wait for InventoryRetainer UI to become ready
        if (activeId == retainerId && invRetainer == null && selectString == null)
        {
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for retainer inventory window...");
        }

        // 4. If a different retainer's inventory window is open, close it
        if (invRetainer != null && activeId != retainerId)
        {
            _log.Info($"[Nav] Closing previous retainer inventory (active={activeId}, target={retainerId}).");
            invRetainer->Close(true);
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Closing previous retainer inventory...");
        }

        // 5. If a different retainer's SelectString menu is open, exit back to RetainerList
        if (selectString != null && activeId != retainerId)
        {
            _log.Info($"[Nav] Exiting previous retainer SelectString (active={activeId}, target={retainerId}).");
            selectString->FireCallbackInt(-1);
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Returning to Retainer List...");
        }

        // 6. If RetainerList is open, select the target retainer by sorted index
        var retainerList = GetReadyVisibleAddon("RetainerList");
        if (retainerList != null)
        {
            var sortedIndex = FindRetainerSortedIndex(rm, retainerId, out var available, out var retainerName);
            if (sortedIndex < 0)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.Blocked, $"Retainer {retainerId} not found in RetainerManager.");
            }

            if (!available)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.Blocked, $"Retainer '{retainerName}' is unavailable (subscription lapsed).");
            }

            _log.Info($"[Nav] Selecting retainer '{retainerName}' ({retainerId}) at sorted index {sortedIndex} in RetainerList.");
            var vals = stackalloc FFXIVClientStructs.FFXIV.Component.GUI.AtkValue[2];
            vals[0].SetInt(2);
            vals[1].SetInt(sortedIndex);
            retainerList->FireCallback(2, vals, true);
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, $"Opening '{retainerName}'...");
        }

        // 7. Close Chocobo Saddlebag if open before interacting with Summoning Bell
        var openSaddlebag = GetOpenSaddlebagAddon();
        if (openSaddlebag != null)
        {
            _log.Info("[Nav] Closing Chocobo Saddlebag before interacting with Summoning Bell.");
            openSaddlebag->Close(true);
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Closing Chocobo Saddlebag...");
        }

        // 7b. If we are already at the Summoning Bell (between closing one retainer's menu/Talk
        // and RetainerList or SelectString re-opening), wait for the bell UI transition instead of
        // trying to re-interact with the bell (which is untargetable while OccupiedSummoningBell is active).
        if (_condition[ConditionFlag.OccupiedSummoningBell])
        {
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for Summoning Bell menu transition...");
        }

        // 8. No bell UI open yet: interact with nearest Summoning Bell within range
        var localPlayer = _objectTable.LocalPlayer;
        if (localPlayer is null)
        {
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for LocalPlayer...");
        }

        var nearbyBells = _objectTable
            .Where(o => IsSummoningBell(o))
            .Select(o => (Obj: o, Dist: Vector3.Distance(localPlayer.Position, o.Position)))
            .Where(x => x.Dist <= MaxBellDistanceYalms)
            .OrderBy(x => x.Dist)
            .ToList();

        var bell = nearbyBells
            .Where(x => x.Obj.IsTargetable)
            .Select(x => x.Obj)
            .FirstOrDefault();

        if (bell is null)
        {
            if (nearbyBells.Count > 0)
            {
                // A Summoning Bell is right next to the player, just transiently untargetable during UI transition.
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for Summoning Bell to become targetable...");
            }

            return new RetainerNavigationResult(
                RetainerNavigationStatus.Blocked,
                $"No Summoning Bell within {MaxBellDistanceYalms:0.0}y. Move next to a Summoning Bell and click Resume.");
        }

        var targetSystem = TargetSystem.Instance();
        if (targetSystem == null)
        {
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for TargetSystem...");
        }

        _log.Info($"[Nav] Interacting with Summoning Bell (DataId={bell.BaseId}) to open Retainer {retainerId}.");
        targetSystem->InteractWithObject((FFXIVGameObject*)bell.Address, false);
        RecordUiAction(nowUtc);
        return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Interacting with Summoning Bell...");
    }

    private static bool IsSummoningBell(Dalamud.Game.ClientState.Objects.Types.IGameObject obj)
    {
        if (obj.BaseId == SummoningBellDataId)
        {
            return true;
        }

        var name = obj.Name.TextValue;
        return !string.IsNullOrEmpty(name)
            && string.Equals(name, "Summoning Bell", StringComparison.OrdinalIgnoreCase);
    }

    public RetainerNavigationResult EnsureContainerWindowOpen(string containerId, DateTimeOffset nowUtc)
    {
        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for InventoryManager...");
        }

        if (string.Equals(containerId, DalamudInventoryAdapter.PlayerArmouryId, StringComparison.Ordinal))
        {
            return AreBagsLoaded(invManager, ArmouryBags)
                ? new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Armoury Chest is loaded.")
                : new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for Armoury Chest...");
        }

        if (string.Equals(containerId, DalamudInventoryAdapter.PlayerInventoryId, StringComparison.Ordinal))
        {
            if (IsPlayerInventoryWindowOpen())
            {
                if (nowUtc < _nextActionUtc)
                {
                    return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for action cooldown...");
                }

                return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Player Inventory window is open.");
            }

            if (nowUtc < _nextUiActionUtc || nowUtc < _nextActionUtc)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Opening Player Inventory...");
            }

            var agentModule = AgentModule.Instance();
            var invAgent = agentModule != null ? agentModule->GetAgentByInternalId(AgentId.Inventory) : null;
            if (invAgent == null)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.Blocked, "Inventory agent unavailable.");
            }

            _log.Info("[Nav] Opening Player Inventory window.");
            invAgent->Show();
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Opening Player Inventory...");
        }

        if (string.Equals(containerId, DalamudInventoryAdapter.PlayerSaddlebagId, StringComparison.Ordinal)
            || string.Equals(containerId, DalamudInventoryAdapter.PlayerPremiumSaddlebagId, StringComparison.Ordinal))
        {
            var bags = string.Equals(containerId, DalamudInventoryAdapter.PlayerPremiumSaddlebagId, StringComparison.Ordinal)
                ? PremiumSaddlebagBags
                : SaddlebagBags;

            if (GetOpenSaddlebagAddon() != null && AreBagsLoaded(invManager, bags))
            {
                if (nowUtc < _nextActionUtc)
                {
                    return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for action cooldown...");
                }

                return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Chocobo Saddlebag window is open.");
            }

            if (nowUtc < _nextUiActionUtc || nowUtc < _nextActionUtc)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Opening Chocobo Saddlebag...");
            }

            // Close any retainer/bell UI before opening Saddlebag
            var talk = GetReadyVisibleAddon("Talk");
            if (talk != null)
            {
                _log.Info("[Nav] Advancing retainer Talk dialog before opening Chocobo Saddlebag.");
                talk->FireCallbackInt(0);
                RecordUiAction(nowUtc);
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Closing retainer dialogue...");
            }

            var invRetainer = GetReadyVisibleAddon("InventoryRetainer");
            if (invRetainer == null)
            {
                invRetainer = GetReadyVisibleAddon("InventoryRetainerLarge");
            }
            if (invRetainer != null)
            {
                _log.Info("[Nav] Closing Retainer Inventory before opening Chocobo Saddlebag.");
                invRetainer->Close(true);
                RecordUiAction(nowUtc);
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Closing retainer inventory...");
            }

            var selectString = GetReadyVisibleAddon("SelectString");
            if (selectString != null)
            {
                _log.Info("[Nav] Exiting SelectString before opening Chocobo Saddlebag.");
                selectString->FireCallbackInt(-1);
                RecordUiAction(nowUtc);
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Exiting retainer menu...");
            }

            var retainerList = GetReadyVisibleAddon("RetainerList");
            if (retainerList != null)
            {
                _log.Info("[Nav] Closing RetainerList before opening Chocobo Saddlebag.");
                retainerList->Close(true);
                RecordUiAction(nowUtc);
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Closing retainer list...");
            }

            if (_condition[ConditionFlag.OccupiedSummoningBell])
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Waiting for Summoning Bell to close...");
            }

            var agentModule = AgentModule.Instance();
            var buddyAgent = agentModule != null ? agentModule->GetAgentByInternalId(AgentId.InventoryBuddy) : null;
            if (buddyAgent == null)
            {
                return new RetainerNavigationResult(RetainerNavigationStatus.Blocked, "Chocobo Saddlebag agent unavailable.");
            }

            _log.Info("[Nav] Opening Chocobo Saddlebag window.");
            buddyAgent->Show();
            RecordUiAction(nowUtc);
            return new RetainerNavigationResult(RetainerNavigationStatus.InProgress, "Opening Chocobo Saddlebag...");
        }

        return new RetainerNavigationResult(RetainerNavigationStatus.Ready, "Container window ready.");
    }

    public ContainerSnapshot? ReadLiveContainer(string containerId, DateTimeOffset nowUtc)
    {
        return _inventoryAdapter.CaptureLiveSnapshot(containerId, nowUtc);
    }

    public MovementCommand? ResolveLiveSlotMove(
        ExecutionJournalEntry entry,
        ContainerSnapshot liveSource,
        ContainerSnapshot liveDest,
        int maxStackSize)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(liveSource);
        ArgumentNullException.ThrowIfNull(liveDest);

        // 1. Locate exact live source item (prefer exact slot, fall back to ItemId+IdentityKey+Quantity for ItemFinderModule-planned moves)
        ItemStack? sourceItem = null;
        if (entry.SourceSlotIndex >= 0)
        {
            sourceItem = liveSource.Items.FirstOrDefault(i =>
                string.Equals(i.SubContainerKey, entry.SourceSubContainerKey, StringComparison.Ordinal)
                && i.SlotIndex == entry.SourceSlotIndex
                && i.ItemId == entry.ItemId
                && i.Quantity == entry.Quantity
                && string.Equals(NormalizeIdentity(i), entry.IdentityKey, StringComparison.Ordinal));
        }

        sourceItem ??= liveSource.Items.FirstOrDefault(i =>
            i.ItemId == entry.ItemId
            && i.Quantity == entry.Quantity
            && string.Equals(NormalizeIdentity(i), entry.IdentityKey, StringComparison.Ordinal));

        if (sourceItem is null)
        {
            return null;
        }

        // 2. For ConsolidateMerge, try finding an existing compatible partial stack in destination first
        if (entry.Kind == MoveOperationKind.ConsolidateMerge && maxStackSize > 1)
        {
            var sameContainer = string.Equals(liveSource.ContainerId, liveDest.ContainerId, StringComparison.Ordinal);
            var mergeTarget = liveDest.Items.FirstOrDefault(i =>
                (!sameContainer || !string.Equals(i.SubContainerKey, sourceItem.SubContainerKey, StringComparison.Ordinal) || i.SlotIndex != sourceItem.SlotIndex)
                && string.Equals(NormalizeIdentity(i), entry.IdentityKey, StringComparison.Ordinal)
                && i.Quantity + entry.Quantity <= maxStackSize);

            if (mergeTarget is not null)
            {
                return new MovementCommand
                {
                    SourceContainerId = liveSource.ContainerId,
                    SourceSubContainerKey = sourceItem.SubContainerKey,
                    SourceSlotIndex = sourceItem.SlotIndex,
                    DestinationContainerId = liveDest.ContainerId,
                    DestinationSubContainerKey = mergeTarget.SubContainerKey,
                    DestinationSlotIndex = mergeTarget.SlotIndex,
                    ExpectedItemId = entry.ItemId,
                    ExpectedIdentityKey = entry.IdentityKey,
                    ExpectedQuantity = entry.Quantity,
                    IsMerge = true,
                };
            }
        }

        // 3. Verify live player free bag space before withdrawing/staging into player inventory
        if (string.Equals(liveDest.ContainerId, DalamudInventoryAdapter.PlayerInventoryId, StringComparison.Ordinal))
        {
            var invManager = InventoryManager.Instance();
            if (invManager != null && invManager->GetEmptySlotsInBag() == 0)
            {
                _log.Warning($"Player inventory has 0 empty bag slots; cannot move #{entry.ItemId} x{entry.Quantity} from {liveSource.ContainerId}.");
                return null;
            }
        }

        // 4. Otherwise find the first verified empty slot in destination
        var emptySlot = FindFirstEmptySlot(liveDest.ContainerId, entry.ItemId);
        if (emptySlot is null)
        {
            return null;
        }

        return new MovementCommand
        {
            SourceContainerId = liveSource.ContainerId,
            SourceSubContainerKey = sourceItem.SubContainerKey,
            SourceSlotIndex = sourceItem.SlotIndex,
            DestinationContainerId = liveDest.ContainerId,
            DestinationSubContainerKey = emptySlot.Value.SubKey,
            DestinationSlotIndex = emptySlot.Value.SlotIndex,
            ExpectedItemId = entry.ItemId,
            ExpectedIdentityKey = entry.IdentityKey,
            ExpectedQuantity = entry.Quantity,
            IsMerge = false,
        };
    }

    public bool TryIssueMove(MovementCommand command, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!Enum.TryParse<InventoryType>(command.SourceSubContainerKey, out var srcType)
            || !Enum.TryParse<InventoryType>(command.DestinationSubContainerKey, out var dstType))
        {
            errorMessage = $"Invalid InventoryType name ({command.SourceSubContainerKey} -> {command.DestinationSubContainerKey}).";
            return false;
        }

        if (command.SourceSlotIndex < 0 || command.DestinationSlotIndex < 0)
        {
            errorMessage = "Invalid negative slot index.";
            return false;
        }

        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            errorMessage = "InventoryManager unavailable.";
            return false;
        }

        if (HasPendingServerOperations())
        {
            errorMessage = "Game server still has a pending inventory operation awaiting acknowledgement.";
            _log.Debug($"[Ack] Delaying move #{command.ExpectedItemId}: {errorMessage}");
            return false;
        }

        var srcContainer = invManager->GetInventoryContainer(srcType);
        var dstContainer = invManager->GetInventoryContainer(dstType);
        if (srcContainer == null || !srcContainer->IsLoaded || dstContainer == null || !dstContainer->IsLoaded)
        {
            errorMessage = "Source or destination InventoryContainer is not loaded.";
            return false;
        }

        var srcSlot = srcContainer->GetInventorySlot(command.SourceSlotIndex);
        var dstSlot = dstContainer->GetInventorySlot(command.DestinationSlotIndex);
        if (srcSlot == null || dstSlot == null)
        {
            errorMessage = "Source or destination slot pointer is null.";
            return false;
        }

        if (srcSlot->IsEmpty() || srcSlot->ItemId != command.ExpectedItemId || srcSlot->Quantity != command.ExpectedQuantity)
        {
            errorMessage = $"Live source slot verification failed (expected #{command.ExpectedItemId} x{command.ExpectedQuantity}).";
            return false;
        }

        if (command.IsMerge)
        {
            if (dstSlot->IsEmpty() || dstSlot->ItemId != command.ExpectedItemId)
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

        var playerInvAddon = GetOpenPlayerInventoryAddon();
        var saddlebagAddon = GetOpenSaddlebagAddon();
        var retainerInvAddon = GetOpenRetainerInventoryAddon();

        var srcIsPlayer = IsInBags(srcType, PlayerBags);
        var dstIsPlayer = IsInBags(dstType, PlayerBags);
        var srcIsSaddlebag = IsInBags(srcType, SaddlebagBags) || IsInBags(srcType, PremiumSaddlebagBags);
        var dstIsSaddlebag = IsInBags(dstType, SaddlebagBags) || IsInBags(dstType, PremiumSaddlebagBags);
        var srcIsRetainer = IsInBags(srcType, RetainerBags);
        var dstIsRetainer = IsInBags(dstType, RetainerBags);

        if ((srcIsPlayer || dstIsPlayer) && playerInvAddon == null)
        {
            errorMessage = "Player Inventory window must be open to move items.";
            _log.Warning(errorMessage);
            return false;
        }

        if ((srcIsSaddlebag || dstIsSaddlebag) && saddlebagAddon == null)
        {
            errorMessage = "Chocobo Saddlebag window must be open to move items.";
            _log.Warning(errorMessage);
            return false;
        }

        if ((srcIsRetainer || dstIsRetainer) && retainerInvAddon == null)
        {
            errorMessage = "Retainer Inventory window must be open to move items.";
            _log.Warning(errorMessage);
            return false;
        }

        var contextIdBefore = invManager->NextContextId;
        _inFlightMoveContextId = null;
        _sawInventoryEventSinceMove = false;

        // Cross-container transfers (Player <-> Retainer, Player <-> Saddlebag) MUST invoke the native
        // AgentInventoryContext handler ("Entrust to Retainer", "Retrieve", "Add to Saddlebag") so the
        // game client dispatches a real server transaction packet instead of only mutating local slots.
        if (srcIsPlayer && dstIsRetainer)
        {
            return TryInvokeContextTransfer(
                invManager,
                srcType,
                command.SourceSlotIndex,
                playerInvAddon->Id,
                command,
                TransferDirection.EntrustToRetainer,
                contextIdBefore,
                out errorMessage);
        }

        if (srcIsRetainer && dstIsPlayer)
        {
            return TryInvokeContextTransfer(
                invManager,
                srcType,
                command.SourceSlotIndex,
                retainerInvAddon->Id,
                command,
                TransferDirection.RetrieveFromRetainer,
                contextIdBefore,
                out errorMessage);
        }

        if (srcIsPlayer && dstIsSaddlebag)
        {
            return TryInvokeContextTransfer(
                invManager,
                srcType,
                command.SourceSlotIndex,
                playerInvAddon->Id,
                command,
                TransferDirection.AddToSaddlebag,
                contextIdBefore,
                out errorMessage);
        }

        if (srcIsSaddlebag && dstIsPlayer)
        {
            return TryInvokeContextTransfer(
                invManager,
                srcType,
                command.SourceSlotIndex,
                saddlebagAddon->Id,
                command,
                TransferDirection.RetrieveFromSaddlebag,
                contextIdBefore,
                out errorMessage);
        }

        // Same-container move / stack merge
        var result = invManager->MoveItemSlot(
            srcType,
            (ushort)command.SourceSlotIndex,
            dstType,
            (ushort)command.DestinationSlotIndex,
            false);

        RecordAction(DateTimeOffset.UtcNow);
        if (result == 0)
        {
            var contextIdAfter = invManager->NextContextId;
            _inFlightMoveContextId = FindTrackedContextId(
                invManager,
                srcType,
                command.SourceSlotIndex,
                dstType,
                command.DestinationSlotIndex,
                contextIdBefore,
                contextIdAfter);
        }

        _log.Info($"MoveItemSlot({srcType}:{command.SourceSlotIndex} -> {dstType}:{command.DestinationSlotIndex}, item=#{command.ExpectedItemId} x{command.ExpectedQuantity}, merge={command.IsMerge}) returned {result} (ctx={_inFlightMoveContextId?.ToString() ?? "none"}).");
        if (result != 0)
        {
            errorMessage = $"MoveItemSlot({srcType}:{command.SourceSlotIndex} -> {dstType}:{command.DestinationSlotIndex}) failed with code {result}.";
            _log.Warning(errorMessage);
            return false;
        }

        errorMessage = null;
        return true;
    }

    private enum TransferDirection
    {
        EntrustToRetainer,
        RetrieveFromRetainer,
        AddToSaddlebag,
        RetrieveFromSaddlebag,
    }

    private bool TryInvokeContextTransfer(
        InventoryManager* invManager,
        InventoryType srcType,
        int srcSlotIndex,
        uint ownerAddonId,
        MovementCommand command,
        TransferDirection direction,
        uint contextIdBefore,
        out string? errorMessage)
    {
        var ctxAgent = AgentInventoryContext.Instance();
        if (ctxAgent == null)
        {
            errorMessage = "AgentInventoryContext unavailable.";
            return false;
        }

        ctxAgent->OpenForItemSlot(srcType, srcSlotIndex, 0, ownerAddonId);

        var count = ctxAgent->ContextItemCount;
        var infos = ctxAgent->ContextCallbackInfos;
        if (infos == null || count <= 0)
        {
            CloseContextMenuIfVisible();
            errorMessage = $"Inventory context menu returned no actions for {srcType}:{srcSlotIndex} ({direction}).";
            _log.Warning($"[Transfer] {errorMessage}");
            return false;
        }

        var matchedIndex = -1;
        var matchedLabel = string.Empty;
        var availableLabels = new List<string>(count);

        for (var i = 0; i < count; i++)
        {
            var info = infos[i];
            var disabled = ctxAgent->IsContextItemDisabled(i);
            var labelText = ResolveAddonText(info.LabelId);
            availableLabels.Add($"[{i}] id={info.LabelId} '{labelText}' custom={info.IsCustomItemContextMenu} disabled={disabled} param={info.CallbackParam}");

            if (!info.IsCustomItemContextMenu || info.Handler == null || disabled)
            {
                continue;
            }

            if (MatchesTransferLabel(direction, labelText))
            {
                matchedIndex = i;
                matchedLabel = labelText;
                break;
            }
        }

        if (matchedIndex < 0)
        {
            CloseContextMenuIfVisible();
            errorMessage = $"No matching '{direction}' context action found for {srcType}:{srcSlotIndex} (#{command.ExpectedItemId} x{command.ExpectedQuantity}). Entries: {string.Join("; ", availableLabels)}";
            _log.Warning($"[Transfer] {errorMessage}");
            return false;
        }

        var chosen = infos[matchedIndex];
        chosen.Handler->HandleCallback((uint)srcSlotIndex, srcType, (InventoryContextFlag)0, chosen.CallbackParam);
        CloseContextMenuIfVisible();
        RecordAction(DateTimeOffset.UtcNow);

        var contextIdAfter = invManager->NextContextId;
        _inFlightMoveContextId = FindTrackedContextIdBySource(invManager, srcType, srcSlotIndex, contextIdBefore, contextIdAfter);
        _log.Info($"[Transfer] Invoked '{matchedLabel}' (labelId={chosen.LabelId}, param={chosen.CallbackParam}, ctx={_inFlightMoveContextId?.ToString() ?? "none"}) for {srcType}:{srcSlotIndex} (#{command.ExpectedItemId} x{command.ExpectedQuantity} -> {command.DestinationContainerId}).");

        errorMessage = null;
        return true;
    }

    private string ResolveAddonText(uint labelId)
    {
        if (_addonSheet is null || labelId == 0)
        {
            return string.Empty;
        }

        var row = _addonSheet.GetRowOrDefault(labelId);
        return row.HasValue ? row.Value.Text.ExtractText() : string.Empty;
    }

    private static bool MatchesTransferLabel(TransferDirection direction, string labelText)
    {
        if (string.IsNullOrWhiteSpace(labelText))
        {
            return false;
        }

        // Never invoke destructive, market-listing, or partial-quantity split actions.
        if (labelText.Contains("Quantity", StringComparison.OrdinalIgnoreCase)
            || labelText.Contains("Discard", StringComparison.OrdinalIgnoreCase)
            || labelText.Contains("Sell", StringComparison.OrdinalIgnoreCase)
            || labelText.Contains("Put Up", StringComparison.OrdinalIgnoreCase)
            || labelText.Contains("Lower", StringComparison.OrdinalIgnoreCase)
            || labelText.Contains("Desynth", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return direction switch
        {
            TransferDirection.EntrustToRetainer =>
                string.Equals(labelText, "Entrust to Retainer", StringComparison.OrdinalIgnoreCase)
                || labelText.Contains("Entrust", StringComparison.OrdinalIgnoreCase),
            TransferDirection.RetrieveFromRetainer =>
                string.Equals(labelText, "Retrieve", StringComparison.OrdinalIgnoreCase)
                || labelText.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase),
            TransferDirection.AddToSaddlebag =>
                labelText.Contains("Saddlebag", StringComparison.OrdinalIgnoreCase),
            TransferDirection.RetrieveFromSaddlebag =>
                string.Equals(labelText, "Retrieve", StringComparison.OrdinalIgnoreCase)
                || labelText.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static uint? FindTrackedContextIdBySource(
        InventoryManager* invManager,
        InventoryType srcType,
        int srcSlot,
        uint contextIdBefore,
        uint contextIdAfter)
    {
        var ops = invManager->PendingOperations;
        for (var i = 0; i < ops.Length; i++)
        {
            ref readonly var op = ref ops[i];
            if (op.IsEmpty)
            {
                continue;
            }

            if (op.SourceInventoryType == srcType && op.SourceInventorySlot == srcSlot)
            {
                return op.ContextId;
            }
        }

        if (contextIdAfter != contextIdBefore)
        {
            for (var i = 0; i < ops.Length; i++)
            {
                ref readonly var op = ref ops[i];
                if (!op.IsEmpty && (op.ContextId == contextIdBefore || op.ContextId == contextIdAfter))
                {
                    return op.ContextId;
                }
            }
        }

        return null;
    }

    private void CloseContextMenuIfVisible()
    {
        var menu = GetReadyVisibleAddon("ContextMenu");
        if (menu != null)
        {
            menu->Close(true);
        }
    }

    public bool TrySortContainer(string containerId, out string? errorMessage)
    {
        var sortTarget = containerId switch
        {
            DalamudInventoryAdapter.PlayerInventoryId => "inventory",
            DalamudInventoryAdapter.PlayerArmouryId => "armoury",
            DalamudInventoryAdapter.PlayerSaddlebagId => "saddlebag",
            DalamudInventoryAdapter.PlayerPremiumSaddlebagId => "rightsaddlebag",
            _ when containerId.StartsWith("retainer:", StringComparison.Ordinal) => "retainer",
            _ => null,
        };

        if (sortTarget is null)
        {
            errorMessage = $"Container '{containerId}' does not support in-game /isort.";
            return false;
        }

        // Verify the target container window is open when required by FFXIV's /isort command.
        if (string.Equals(sortTarget, "retainer", StringComparison.Ordinal)
            && GetReadyVisibleAddon("InventoryRetainer") == null
            && GetReadyVisibleAddon("InventoryRetainerLarge") == null)
        {
            errorMessage = "Retainer inventory window is not open for /isort.";
            return false;
        }

        if ((string.Equals(sortTarget, "saddlebag", StringComparison.Ordinal)
             || string.Equals(sortTarget, "rightsaddlebag", StringComparison.Ordinal))
            && GetOpenSaddlebagAddon() == null)
        {
            errorMessage = "Chocobo Saddlebag window is not open for /isort.";
            return false;
        }

        var uiModule = UIModule.Instance();
        if (uiModule == null)
        {
            errorMessage = "UIModule unavailable for /isort.";
            return false;
        }

        var shellModule = RaptureShellModule.Instance();

        // Standard FFXIV native sort order (conditions apply in reverse order: last added is primary).
        string[] commands =
        [
            $"/isort clear {sortTarget}",
            $"/isort condition {sortTarget} stack des",
            $"/isort condition {sortTarget} id asc",
            $"/isort condition {sortTarget} ilv des",
            $"/isort condition {sortTarget} category asc",
            $"/isort execute {sortTarget}",
        ];

        try
        {
            foreach (var command in commands)
            {
                var utf8 = Utf8String.FromString(command);
                if (utf8 == null)
                {
                    errorMessage = $"Failed to allocate Utf8String for '{command}'.";
                    return false;
                }

                try
                {
                    if (shellModule != null)
                    {
                        shellModule->ExecuteCommandInner(utf8, uiModule);
                    }
                    else
                    {
                        uiModule->ProcessChatBoxEntry(utf8, nint.Zero, false);
                    }
                }
                finally
                {
                    utf8->Dtor(true);
                }
            }

            RecordAction(DateTimeOffset.UtcNow);
            _log.Info($"[Sort] Executed native /isort sequence for '{sortTarget}' (container '{containerId}').");
            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to execute /isort for '{sortTarget}': {ex.Message}";
            _log.Warning(errorMessage);
            return false;
        }
    }

    public void NotifyInventoryChanged()
    {
        _sawInventoryEventSinceMove = true;
    }

    public bool HasPendingServerOperations()
    {
        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return false;
        }

        var ops = invManager->PendingOperations;
        var anyPending = false;
        var trackedStillPending = false;

        for (var i = 0; i < ops.Length; i++)
        {
            ref readonly var op = ref ops[i];
            if (op.IsEmpty)
            {
                continue;
            }

            anyPending = true;
            if (_inFlightMoveContextId.HasValue && op.ContextId == _inFlightMoveContextId.Value)
            {
                trackedStillPending = true;
            }
        }

        if (_inFlightMoveContextId.HasValue && !trackedStillPending)
        {
            _log.Debug($"[Ack] Server acknowledged inventory operation ctx={_inFlightMoveContextId.Value} (inventoryEvent={_sawInventoryEventSinceMove}).");
            _inFlightMoveContextId = null;
        }

        return anyPending;
    }

    private static uint? FindTrackedContextId(
        InventoryManager* invManager,
        InventoryType srcType,
        int srcSlot,
        InventoryType dstType,
        int dstSlot,
        uint contextIdBefore,
        uint contextIdAfter)
    {
        var ops = invManager->PendingOperations;
        for (var i = 0; i < ops.Length; i++)
        {
            ref readonly var op = ref ops[i];
            if (op.IsEmpty)
            {
                continue;
            }

            if (op.SourceInventoryType == srcType
                && op.SourceInventorySlot == srcSlot
                && op.DestinationInventoryType == dstType
                && op.DestinationInventorySlot == dstSlot)
            {
                return op.ContextId;
            }
        }

        if (contextIdAfter != contextIdBefore)
        {
            for (var i = 0; i < ops.Length; i++)
            {
                ref readonly var op = ref ops[i];
                if (!op.IsEmpty && (op.ContextId == contextIdBefore || op.ContextId == contextIdAfter))
                {
                    return op.ContextId;
                }
            }
        }

        return null;
    }

    private void RecordAction(DateTimeOffset nowUtc)
    {
        var next = nowUtc + ActionDelay;
        if (next > _nextActionUtc)
        {
            _nextActionUtc = next;
        }
    }

    private void RecordUiAction(DateTimeOffset nowUtc)
    {
        _nextUiActionUtc = nowUtc + UiActionThrottle;
        RecordAction(nowUtc);
    }

    private AtkUnitBase* GetReadyVisibleAddon(string name)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        if (addon == null || !addon->IsReady || !addon->IsVisible)
        {
            return null;
        }

        return addon;
    }

    private AtkUnitBase* GetOpenPlayerInventoryAddon()
    {
        var addon = GetReadyVisibleAddon("Inventory");
        if (addon == null)
        {
            addon = GetReadyVisibleAddon("InventoryExpansion");
        }
        if (addon == null)
        {
            addon = GetReadyVisibleAddon("InventoryLarge");
        }
        return addon;
    }

    private bool IsPlayerInventoryWindowOpen()
        => GetOpenPlayerInventoryAddon() != null;

    private AtkUnitBase* GetOpenRetainerInventoryAddon()
    {
        var addon = GetReadyVisibleAddon("InventoryRetainer");
        if (addon == null)
        {
            addon = GetReadyVisibleAddon("InventoryRetainerLarge");
        }
        return addon;
    }

    private AtkUnitBase* GetOpenSaddlebagAddon()
    {
        var addon = GetReadyVisibleAddon("InventoryBuddy");
        if (addon == null)
        {
            addon = GetReadyVisibleAddon("InventoryBuddy2");
        }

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

    private static bool AreBagsLoaded(InventoryManager* invManager, InventoryType[] bags)
    {
        foreach (var page in bags)
        {
            var c = invManager->GetInventoryContainer(page);
            if (c == null || !c->IsLoaded)
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreRetainerPagesLoaded(InventoryManager* invManager)
        => AreBagsLoaded(invManager, RetainerBags);

    private static int FindRetainerSortedIndex(RetainerManager* rm, ulong retainerId, out bool available, out string name)
    {
        var count = rm->GetRetainerCount();
        for (uint i = 0; i < count; i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r != null && r->RetainerId == retainerId)
            {
                available = r->Available;
                name = string.IsNullOrWhiteSpace(r->NameString) ? $"Retainer {i + 1}" : r->NameString;
                return (int)i;
            }
        }

        available = false;
        name = string.Empty;
        return -1;
    }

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

    private static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
}
