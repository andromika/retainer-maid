using Dalamud.Game;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using RetainerMaid.Automation;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Plugin.Services;

namespace RetainerMaid.Plugin.Automation;

/// <summary>
/// Isolated unsafe adapter bridging INpcVendorDriver to FFXIVClientStructs AgentShop,
/// InventoryManager, and AgentInventoryContext.
/// </summary>
public sealed unsafe class DalamudVendorAdapter : INpcVendorDriver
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

    private readonly ICondition _condition;
    private readonly IPlayerState _playerState;
    private readonly IGameGui _gameGui;
    private readonly ExcelSheet<Addon>? _addonSheetEn;
    private readonly DalamudInventoryAdapter _inventoryAdapter;
    private readonly ILogSink _log;

    public DalamudVendorAdapter(
        ICondition condition,
        IPlayerState playerState,
        IGameGui gameGui,
        IDataManager dataManager,
        DalamudInventoryAdapter inventoryAdapter,
        ILogSink? log = null)
    {
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        ArgumentNullException.ThrowIfNull(dataManager);
        _addonSheetEn = dataManager.GetExcelSheet<Addon>(ClientLanguage.English);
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

    public VendorStatusInfo GetVendorStatus()
    {
        var invManager = InventoryManager.Instance();
        var gil = invManager != null ? (ulong)invManager->GetGil() : 0UL;

        var shopAddon = GetReadyVisibleAddon("Shop");
        if (shopAddon == null)
        {
            return new VendorStatusInfo(false, string.Empty, gil);
        }

        var agentShop = AgentShop.Instance();
        var shopName = agentShop != null && agentShop->ShopName.HasValue
            ? agentShop->ShopName.ToString()
            : "NPC Vendor";
        if (string.IsNullOrWhiteSpace(shopName))
        {
            shopName = "NPC Vendor";
        }

        return new VendorStatusInfo(true, shopName, gil);
    }

    public ContainerSnapshot? ReadLivePlayerInventory(DateTimeOffset nowUtc)
        => _inventoryAdapter.CaptureLiveSnapshot(DalamudInventoryAdapter.PlayerInventoryId, nowUtc);

    public bool TrySellSlot(NpcSaleCommand command, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!Enum.TryParse<InventoryType>(command.SourceSubContainerKey, out var invType))
        {
            errorMessage = $"Invalid InventoryType name '{command.SourceSubContainerKey}'.";
            return false;
        }

        if (command.SourceSlotIndex < 0)
        {
            errorMessage = "Invalid negative slot index.";
            return false;
        }

        if (invType is not (InventoryType.Inventory1 or InventoryType.Inventory2 or InventoryType.Inventory3 or InventoryType.Inventory4))
        {
            errorMessage = $"Only Player Inventory slots (Inventory1..4) may be sold directly ({invType} rejected).";
            return false;
        }

        var shopAddon = GetReadyVisibleAddon("Shop");
        if (shopAddon == null)
        {
            errorMessage = "NPC vendor Shop window is not open or ready.";
            return false;
        }

        if (!IsPlayerInventoryWindowOpen())
        {
            errorMessage = "Player Inventory window must be open before selling items.";
            return false;
        }

        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            errorMessage = "InventoryManager unavailable.";
            return false;
        }

        var container = invManager->GetInventoryContainer(invType);
        if (container == null || !container->IsLoaded)
        {
            errorMessage = $"Inventory container {invType} is not loaded.";
            return false;
        }

        var slot = container->GetInventorySlot(command.SourceSlotIndex);
        if (slot == null || slot->IsEmpty() || slot->ItemId != command.ExpectedItemId || slot->Quantity != command.ExpectedQuantity)
        {
            errorMessage = $"Live slot check failed at {invType}:{command.SourceSlotIndex} (expected #{command.ExpectedItemId} x{command.ExpectedQuantity}).";
            return false;
        }

        var slotIsHq = slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
        if (slotIsHq != command.ExpectedIsHq)
        {
            errorMessage = $"Live HQ flag mismatch at {invType}:{command.SourceSlotIndex} (expected HQ={command.ExpectedIsHq}).";
            return false;
        }

        var ctxAgent = AgentInventoryContext.Instance();
        if (ctxAgent == null)
        {
            errorMessage = "AgentInventoryContext unavailable.";
            return false;
        }

        if (_addonSheetEn is null)
        {
            errorMessage = "Cannot verify vendor 'Sell' context action (English Addon sheet unavailable).";
            _log.Warning($"[Vendor] {errorMessage}");
            return false;
        }

        ctxAgent->OpenForItemSlot(invType, command.SourceSlotIndex, 0, shopAddon->Id);

        var count = ctxAgent->ContextItemCount;
        var infos = ctxAgent->ContextCallbackInfos;
        var disabledMask = ctxAgent->ContextItemDisabledMask;
        if (infos == null || count <= 0)
        {
            CloseContextMenuIfVisible();
            errorMessage = "Vendor context menu returned no actions for slot.";
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (i < 32 && (disabledMask & (1u << i)) != 0)
            {
                continue;
            }

            var info = infos[i];
            if (!info.IsCustomItemContextMenu || info.Handler == null)
            {
                continue;
            }

            if (!_addonSheetEn.TryGetRow(info.LabelId, out var labelRow))
            {
                continue;
            }

            var labelText = labelRow.Text.ExtractText().Trim();
            if (!string.Equals(labelText, "Sell", StringComparison.OrdinalIgnoreCase))
            {
                _log.Debug($"[Vendor] Skipping non-Sell custom context action '{labelText}' (label={info.LabelId}) for {invType}:{command.SourceSlotIndex}.");
                continue;
            }

            _log.Info($"[Vendor] Invoking verified vendor '{labelText}' callback for {invType}:{command.SourceSlotIndex} (#{command.ExpectedItemId} x{command.ExpectedQuantity}, label={info.LabelId}).");
            info.Handler->HandleCallback((uint)command.SourceSlotIndex, invType, (InventoryContextFlag)0, info.CallbackParam);
            CloseContextMenuIfVisible();
            errorMessage = null;
            return true;
        }

        CloseContextMenuIfVisible();
        errorMessage = $"Vendor does not accept '{command.ExpectedItemId}' from {invType}:{command.SourceSlotIndex} (no vendor sell context action found).";
        _log.Warning($"[Vendor] {errorMessage}");
        return false;
    }

    private void CloseContextMenuIfVisible()
    {
        var menu = GetReadyVisibleAddon("ContextMenu");
        if (menu != null)
        {
            menu->Close(true);
        }
    }

    private bool IsPlayerInventoryWindowOpen()
        => GetReadyVisibleAddon("Inventory") != null
           || GetReadyVisibleAddon("InventoryExpansion") != null
           || GetReadyVisibleAddon("InventoryLarge") != null;

    private AtkUnitBase* GetReadyVisibleAddon(string name)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        if (addon == null || !addon->IsReady || !addon->IsVisible)
        {
            return null;
        }

        return addon;
    }
}
