using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Describes a reusable in-game UI highlight target (retainer selection, menu option,
/// target inventory grabs in purple, and player inventory deposits in green).
/// </summary>
public sealed class StepHighlightRequest
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required ContainerType TargetContainerType { get; init; }
    public ulong? TargetRetainerId { get; init; }
    public string? TargetRetainerName { get; init; }
    public IReadOnlySet<uint> GrabItemIds { get; init; } = new HashSet<uint>();
    public IReadOnlySet<uint> DepositItemIds { get; init; } = new HashSet<uint>();
    public IReadOnlySet<uint> MergeItemIds { get; init; } = new HashSet<uint>();

    public static StepHighlightRequest FromMacroStep(
        CharacterInventoryState state,
        ExecutionMacroStep step,
        IReadOnlyList<MoveOperation>? operationsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(step);

        var playerId = state.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(s => s.Type == ContainerType.PlayerInventory)
            ?.ContainerId ?? DalamudInventoryAdapter.PlayerInventoryId;

        var targetSnapshot = state.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(s => string.Equals(s.ContainerId, step.ContainerId, StringComparison.Ordinal));

        var grabIds = new HashSet<uint>();
        var depositIds = new HashSet<uint>();
        var mergeIds = new HashSet<uint>();
        var ops = operationsOverride ?? step.Operations;

        foreach (var op in ops)
        {
            if (string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal))
            {
                mergeIds.Add(op.ItemId);
            }
            else if (string.Equals(op.SourceContainerId, playerId, StringComparison.Ordinal))
            {
                depositIds.Add(op.ItemId);
            }
            else if (string.Equals(op.DestinationContainerId, playerId, StringComparison.Ordinal))
            {
                grabIds.Add(op.ItemId);
            }
            else
            {
                grabIds.Add(op.ItemId);
            }
        }

        return new StepHighlightRequest
        {
            Key = $"macro-step:{step.StepNumber}:{step.ContainerId}",
            Label = $"Step {step.StepNumber} — {step.ContainerName}",
            TargetContainerType = step.ContainerType,
            TargetRetainerId = targetSnapshot?.RetainerId ?? step.Operations.Select(o => o.RequiredRetainerId).FirstOrDefault(id => id.HasValue),
            TargetRetainerName = step.ContainerType == ContainerType.Retainer
                ? (targetSnapshot?.DisplayName ?? step.ContainerName)
                : null,
            GrabItemIds = grabIds,
            DepositItemIds = depositIds,
            MergeItemIds = mergeIds,
        };
    }
}

/// <summary>
/// Reusable service that natively dims/highlights FFXIV UI nodes (RetainerList, SelectString,
/// Retainer/Saddlebag/Armoury item icons, and Player Inventory item icons) by mutating
/// AtkResNode / AtkComponentIcon / AtkTextNode colors directly (matching Allagan Tools' approach).
/// </summary>
public interface IGameUiStepHighlightService
{
    StepHighlightRequest? ActiveHighlight { get; }
    bool IsHighlighted(string key);
    void Highlight(StepHighlightRequest request);
    void Toggle(StepHighlightRequest request);
    void Clear();
    void DrawOverlay();
    LiveInventoryUiState CaptureLiveInventoryUiState();
}

public sealed unsafe class GameUiStepHighlightService : IGameUiStepHighlightService
{
    private readonly record struct NodeTint(
        byte ColorR, byte ColorG, byte ColorB, byte ColorA,
        byte MulR, byte MulG, byte MulB,
        short AddR, short AddG, short AddB);

    private readonly record struct SavedTextStyle(ByteColor TextColor, ByteColor EdgeColor);

    private static readonly NodeTint NeutralTint = new(255, 255, 255, 255, 100, 100, 100, 0, 0, 0);
    private static readonly NodeTint DimmedSlotTint = new(255, 255, 255, 115, 35, 35, 35, 0, 0, 0);
    private static readonly NodeTint GrabFrameTint = new(220, 125, 255, 255, 100, 65, 100, 150, 25, 230); // Purple outline
    private static readonly NodeTint DepositFrameTint = new(105, 255, 145, 255, 65, 100, 75, 15, 195, 55); // Green outline
    private static readonly NodeTint MenuRowHighlightTint = new(255, 235, 150, 255, 100, 100, 100, 75, 55, 0);

    private static readonly ByteColor MenuHighlightTextColor = new() { R = 255, G = 225, B = 110, A = 255 };
    private static readonly ByteColor MenuHighlightEdgeColor = new() { R = 140, G = 85, B = 0, A = 255 };

    private static readonly InventoryType[] PlayerBagTypes =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    private static readonly InventoryType[] RetainerPageTypes =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    private static readonly InventoryType[] SaddlebagBagTypes =
    [
        InventoryType.SaddleBag1,
        InventoryType.SaddleBag2,
    ];

    private static readonly InventoryType[] PremiumSaddlebagBagTypes =
    [
        InventoryType.PremiumSaddleBag1,
        InventoryType.PremiumSaddleBag2,
    ];

    private static readonly InventoryType[] ArmouryTabTypes =
    [
        InventoryType.ArmoryMainHand,
        InventoryType.ArmoryHead,
        InventoryType.ArmoryBody,
        InventoryType.ArmoryHands,
        InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets,
        InventoryType.ArmoryOffHand,
        InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings,
        InventoryType.ArmorySoulCrystal,
    ];

    private static readonly string[] AllInventoryGridAddonNames =
    [
        "InventoryGrid",
        "InventoryGrid0",
        "InventoryGrid1",
        "InventoryGrid0E",
        "InventoryGrid1E",
        "InventoryGrid2E",
        "InventoryGrid3E",
        "RetainerGrid",
        "RetainerGrid0",
        "RetainerGrid1",
        "RetainerGrid2",
        "RetainerGrid3",
        "RetainerGrid4",
        "InventoryBuddy",
        "InventoryBuddy2",
        "ArmouryBoard",
    ];

    private readonly IGameGui _gameGui;
    private readonly IMetadataService _metadataService;
    private readonly IPluginLog _log;
    private readonly string? _entrustOrWithdrawText;
    private readonly HashSet<string> _modifiedGridAddons = new(StringComparer.Ordinal);
    private readonly Dictionary<(string AddonName, int RowIndex, uint NodeId), SavedTextStyle> _savedTextStyles = new();
    private bool _needsRestore;

    public StepHighlightRequest? ActiveHighlight { get; private set; }

    public GameUiStepHighlightService(IGameGui gameGui, IDataManager dataManager, IMetadataService metadataService, IPluginLog log)
    {
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        ArgumentNullException.ThrowIfNull(dataManager);
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _entrustOrWithdrawText = ResolveLocalizedAddonText(dataManager, "Entrust or withdraw items");
    }

    private static string? ResolveLocalizedAddonText(IDataManager dataManager, string englishFragment)
    {
        var enSheet = dataManager.GetExcelSheet<Addon>(ClientLanguage.English);
        var localSheet = dataManager.GetExcelSheet<Addon>();
        if (enSheet is null || localSheet is null)
        {
            return null;
        }

        foreach (var row in enSheet)
        {
            var enText = row.Text.ExtractText();
            if (!string.IsNullOrEmpty(enText) && enText.Contains(englishFragment, StringComparison.OrdinalIgnoreCase))
            {
                if (localSheet.TryGetRow(row.RowId, out var localRow))
                {
                    var localText = localRow.Text.ExtractText().Trim();
                    if (!string.IsNullOrEmpty(localText))
                    {
                        return localText;
                    }
                }
            }
        }

        return null;
    }

    public bool IsHighlighted(string key)
        => ActiveHighlight is not null && string.Equals(ActiveHighlight.Key, key, StringComparison.Ordinal);

    public void Highlight(StepHighlightRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ActiveHighlight is not null && !string.Equals(ActiveHighlight.Key, request.Key, StringComparison.Ordinal))
        {
            RestoreAllModifiedAddons();
        }
        ActiveHighlight = request;
    }

    public void Toggle(StepHighlightRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IsHighlighted(request.Key))
        {
            Clear();
        }
        else
        {
            Highlight(request);
        }
    }

    public void Clear()
    {
        ActiveHighlight = null;
        _needsRestore = true;
        RestoreAllModifiedAddons();
    }

    public LiveInventoryUiState CaptureLiveInventoryUiState()
    {
        try
        {
            var isPlayerOpen = GetVisibleAddon("Inventory") != null
                || GetVisibleAddon("InventoryLarge") != null
                || GetVisibleAddon("InventoryExpansion") != null;

            var isRetainerOpen = GetVisibleAddon("InventoryRetainer") != null
                || GetVisibleAddon("InventoryRetainerLarge") != null;

            ulong? activeRetainerId = null;
            var rm = RetainerManager.Instance();
            if (rm != null && rm->IsReady)
            {
                var active = rm->GetActiveRetainer();
                if (active != null && active->RetainerId != 0)
                {
                    activeRetainerId = active->RetainerId;
                }
            }

            var isSaddlebagOpen = GetVisibleAddon("InventoryBuddy") != null
                || GetVisibleAddon("InventoryBuddy2") != null;

            var isArmouryOpen = GetVisibleAddon("ArmouryBoard") != null;

            return new LiveInventoryUiState(
                IsPlayerInventoryOpen: isPlayerOpen,
                IsRetainerInventoryOpen: isRetainerOpen,
                ActiveRetainerId: activeRetainerId,
                IsSaddlebagOpen: isSaddlebagOpen,
                IsArmouryOpen: isArmouryOpen);
        }
        catch (Exception ex)
        {
            _log.Debug($"[StepHighlight] Live UI state capture skipped: {ex.Message}");
            return new LiveInventoryUiState(false, false, null, false, false);
        }
    }

    public void DrawOverlay()
    {
        var req = ActiveHighlight;
        if (req is null)
        {
            if (_needsRestore)
            {
                RestoreAllModifiedAddons();
            }
            return;
        }

        try
        {
            var hasTargetGridItems = req.GrabItemIds.Count > 0 || req.MergeItemIds.Count > 0;

            if (req.TargetContainerType == ContainerType.Retainer)
            {
                HighlightRetainerList(req);
                HighlightSelectString(req);
                if (hasTargetGridItems)
                {
                    HighlightRetainerInventory(req);
                }
                else
                {
                    RestoreRetainerGrids();
                }
            }
            else
            {
                RestoreListAddon("RetainerList");
                RestoreListAddon("SelectString");
                RestoreRetainerGrids();
            }

            if (req.TargetContainerType is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag && hasTargetGridItems)
            {
                HighlightSaddlebagInventory(req);
            }
            else
            {
                RestoreGridAddonByName("InventoryBuddy");
                RestoreGridAddonByName("InventoryBuddy2");
            }

            if (req.TargetContainerType == ContainerType.ArmouryChest && hasTargetGridItems)
            {
                HighlightArmouryInventory(req);
            }
            else
            {
                RestoreGridAddonByName("ArmouryBoard");
            }

            if (req.DepositItemIds.Count > 0 || (req.TargetContainerType == ContainerType.PlayerInventory && req.MergeItemIds.Count > 0))
            {
                HighlightPlayerInventory(req);
            }
            else
            {
                RestorePlayerGrids();
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"[StepHighlight] Native node highlight skipped: {ex.Message}");
        }
    }

    private void HighlightRetainerList(StepHighlightRequest req)
    {
        var addon = GetVisibleAddon("RetainerList");
        if (addon == null)
        {
            return;
        }

        var list = FindFirstComponentList(addon);
        if (list == null || list->ItemRendererList == null || list->ListLength <= 0)
        {
            return;
        }

        var targetSortedIndex = FindRetainerSortedIndex(req.TargetRetainerId, req.TargetRetainerName);
        var count = Math.Min(list->ListLength, list->AllocatedItemRendererListLength);
        for (var i = 0; i < count; i++)
        {
            var renderer = list->ItemRendererList[i].AtkComponentListItemRenderer;
            if (renderer == null) continue;

            var rowIndex = renderer->ListItemIndex;
            var matches = (targetSortedIndex >= 0 && rowIndex == targetSortedIndex)
                || (!string.IsNullOrWhiteSpace(req.TargetRetainerName) && RendererContainsText(renderer, req.TargetRetainerName));

            ApplyListRowHighlight("RetainerList", renderer, rowIndex, matches);
        }
        _needsRestore = true;
    }

    private void HighlightSelectString(StepHighlightRequest req)
    {
        var addon = GetVisibleAddon("SelectString");
        if (addon == null)
        {
            return;
        }

        var isTargetRetainerActive = true;
        if (req.TargetRetainerId.HasValue)
        {
            var rm = RetainerManager.Instance();
            var active = rm != null && rm->IsReady ? rm->GetActiveRetainer() : null;
            isTargetRetainerActive = active != null && active->RetainerId == req.TargetRetainerId.Value;
        }

        var selectString = (AddonSelectString*)addon;
        var list = selectString->PopupMenu.PopupMenu.List != null
            ? selectString->PopupMenu.PopupMenu.List
            : FindFirstComponentList(addon);
        if (list == null || list->ItemRendererList == null || list->ListLength <= 0)
        {
            return;
        }

        var count = Math.Min(list->ListLength, list->AllocatedItemRendererListLength);
        var matchedAnyByText = false;
        if (isTargetRetainerActive && !string.IsNullOrEmpty(_entrustOrWithdrawText))
        {
            for (var i = 0; i < count; i++)
            {
                var r = list->ItemRendererList[i].AtkComponentListItemRenderer;
                if (r != null && RendererContainsText(r, _entrustOrWithdrawText))
                {
                    matchedAnyByText = true;
                    break;
                }
            }
        }

        for (var i = 0; i < count; i++)
        {
            var renderer = list->ItemRendererList[i].AtkComponentListItemRenderer;
            if (renderer == null) continue;

            var rowIndex = renderer->ListItemIndex;
            var matches = isTargetRetainerActive && (matchedAnyByText && !string.IsNullOrEmpty(_entrustOrWithdrawText)
                ? RendererContainsText(renderer, _entrustOrWithdrawText)
                : rowIndex == 0);

            ApplyListRowHighlight("SelectString", renderer, rowIndex, matches);
        }
        _needsRestore = true;
    }

    private void HighlightRetainerInventory(StepHighlightRequest req)
    {
        var isTargetRetainerActive = true;
        if (req.TargetRetainerId.HasValue)
        {
            var rm = RetainerManager.Instance();
            var active = rm != null && rm->IsReady ? rm->GetActiveRetainer() : null;
            isTargetRetainerActive = active != null && active->RetainerId == req.TargetRetainerId.Value;
        }

        if (!isTargetRetainerActive)
        {
            RestoreRetainerGrids();
            return;
        }

        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return;
        }

        // Normal retainer inventory (1 UI tab of 35 slots visible at a time; backed by 7x25 RetainerPage1..7)
        var invRetainer = GetVisibleAddon("InventoryRetainer");
        if (invRetainer != null)
        {
            var tab = ((AddonInventoryRetainer*)invRetainer)->TabIndex;
            if (tab is >= 0 and < 5)
            {
                var grid = GetVisibleAddon("RetainerGrid");
                if (grid != null)
                {
                    ApplyRetainerGridHighlight(
                        "RetainerGrid",
                        grid,
                        invManager,
                        tab * 35,
                        req.GrabItemIds,
                        req.MergeItemIds,
                        GrabFrameTint);
                }
            }
        }

        // Expanded retainer inventory (up to 5 UI tabs of 35 slots visible at once: RetainerGrid0..4)
        var invRetainerLarge = GetVisibleAddon("InventoryRetainerLarge");
        if (invRetainerLarge != null)
        {
            for (var uiTab = 0; uiTab < 5; uiTab++)
            {
                var gridName = $"RetainerGrid{uiTab}";
                var grid = GetVisibleAddon(gridName);
                if (grid != null)
                {
                    ApplyRetainerGridHighlight(
                        gridName,
                        grid,
                        invManager,
                        uiTab * 35,
                        req.GrabItemIds,
                        req.MergeItemIds,
                        GrabFrameTint);
                }
            }
        }
    }

    private void HighlightSaddlebagInventory(StepHighlightRequest req)
    {
        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return;
        }

        var itemOrder = ItemOrderModule.Instance();
        foreach (var addonName in new[] { "InventoryBuddy", "InventoryBuddy2" })
        {
            var addon = GetVisibleAddon(addonName);
            if (addon == null) continue;

            var tab = ((AddonInventoryBuddy*)addon)->TabIndex;
            var allNodes = CollectPositionedDragDropNodes(addon);
            if (allNodes.Count == 0) continue;

            _modifiedGridAddons.Add(addonName);
            _needsRestore = true;

            if (allNodes.Count >= 70)
            {
                // Expanded 70-slot view (2x35 side-by-side): Tab 0 = Regular, Tab 1 = Premium
                var isPremium = tab == 1;
                var bags = isPremium ? PremiumSaddlebagBagTypes : SaddlebagBagTypes;
                var sorter = itemOrder != null
                    ? (isPremium ? itemOrder->PremiumSaddleBagSorter : itemOrder->SaddleBagSorter)
                    : null;

                var (leftNodes, rightNodes) = SplitSaddlebagNodes(allNodes);
                if (leftNodes.Count > 0)
                {
                    ApplySortedSlotRangeHighlight(leftNodes, 0, Math.Min(35, leftNodes.Count), invManager, sorter, bags, 35, req.GrabItemIds, req.MergeItemIds, GrabFrameTint);
                }
                if (rightNodes.Count > 0)
                {
                    ApplySortedSlotRangeHighlight(rightNodes, 35, Math.Min(35, rightNodes.Count), invManager, sorter, bags, 35, req.GrabItemIds, req.MergeItemIds, GrabFrameTint);
                }
            }
            else
            {
                // Standard 35-slot view (1x35 per tab): Tabs 0..1 = Regular, Tabs 2..3 = Premium
                var isPremium = tab >= 2;
                var bags = isPremium ? PremiumSaddlebagBagTypes : SaddlebagBagTypes;
                var sorter = itemOrder != null
                    ? (isPremium ? itemOrder->PremiumSaddleBagSorter : itemOrder->SaddleBagSorter)
                    : null;
                var visualOffset = (tab % 2) * 35;

                var ordered = SortNodesRowMajor(allNodes);
                ApplySortedSlotRangeHighlight(ordered, visualOffset, Math.Min(35, ordered.Count), invManager, sorter, bags, 35, req.GrabItemIds, req.MergeItemIds, GrabFrameTint);
            }
        }
    }

    private void HighlightArmouryInventory(StepHighlightRequest req)
    {
        var addon = GetVisibleAddon("ArmouryBoard");
        if (addon == null)
        {
            return;
        }

        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return;
        }

        var tab = ((AddonArmouryBoard*)addon)->TabIndex;
        if (tab < 0 || tab >= ArmouryTabTypes.Length)
        {
            return;
        }

        var nodes = CollectDragDropComponentNodes(addon);
        if (nodes.Count == 0)
        {
            return;
        }

        var itemOrder = ItemOrderModule.Instance();
        var sorter = GetArmourySorterForTab(itemOrder, tab);

        _modifiedGridAddons.Add("ArmouryBoard");
        _needsRestore = true;
        ApplySortedSlotRangeHighlight(nodes, 0, Math.Min(50, nodes.Count), invManager, sorter, [ArmouryTabTypes[tab]], 50, req.GrabItemIds, req.MergeItemIds, GrabFrameTint);
    }

    private void HighlightPlayerInventory(StepHighlightRequest req)
    {
        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return;
        }

        var itemOrder = ItemOrderModule.Instance();
        var sorter = itemOrder != null ? itemOrder->InventorySorter : null;

        var matchIds = req.DepositItemIds;
        var mergeIds = req.TargetContainerType == ContainerType.PlayerInventory
            ? req.MergeItemIds
            : (IReadOnlySet<uint>)Array.Empty<uint>().ToHashSet();

        // 1. Open-All Player Inventory ("InventoryExpansion" -> InventoryGrid0E..3E)
        var invExp = GetVisibleAddon("InventoryExpansion");
        if (invExp != null)
        {
            for (var bag = 0; bag < 4; bag++)
            {
                var gridName = $"InventoryGrid{bag}E";
                var grid = GetVisibleAddon(gridName);
                if (grid != null)
                {
                    ApplySortedGridHighlight(gridName, grid, invManager, sorter, PlayerBagTypes, 35, bag * 35, matchIds, mergeIds, DepositFrameTint);
                }
            }
            return;
        }

        // 2. Expanded Player Inventory ("InventoryLarge" -> InventoryGrid0, InventoryGrid1)
        var invLarge = GetVisibleAddon("InventoryLarge");
        if (invLarge != null)
        {
            var tab = ((AddonInventoryLarge*)invLarge)->TabIndex;
            if (tab is 0 or 1)
            {
                var baseBag = tab * 2;
                var grid0 = GetVisibleAddon("InventoryGrid0");
                if (grid0 != null)
                {
                    ApplySortedGridHighlight("InventoryGrid0", grid0, invManager, sorter, PlayerBagTypes, 35, baseBag * 35, matchIds, mergeIds, DepositFrameTint);
                }
                var grid1 = GetVisibleAddon("InventoryGrid1");
                if (grid1 != null)
                {
                    ApplySortedGridHighlight("InventoryGrid1", grid1, invManager, sorter, PlayerBagTypes, 35, (baseBag + 1) * 35, matchIds, mergeIds, DepositFrameTint);
                }
            }
            return;
        }

        // 3. Normal Player Inventory ("Inventory" -> InventoryGrid)
        var invNormal = GetVisibleAddon("Inventory");
        if (invNormal != null)
        {
            var tab = ((AddonInventory*)invNormal)->TabIndex;
            if (tab is >= 0 and < 4)
            {
                var grid = GetVisibleAddon("InventoryGrid");
                if (grid != null)
                {
                    ApplySortedGridHighlight("InventoryGrid", grid, invManager, sorter, PlayerBagTypes, 35, tab * 35, matchIds, mergeIds, DepositFrameTint);
                }
            }
        }
    }

    private void ApplyRetainerGridHighlight(
        string addonName,
        AtkUnitBase* gridAddon,
        InventoryManager* invManager,
        int visualStartOffset,
        IReadOnlySet<uint> primaryItemIds,
        IReadOnlySet<uint> secondaryItemIds,
        NodeTint matchFrameTint)
    {
        var itemOrder = ItemOrderModule.Instance();
        var sorter = itemOrder != null ? itemOrder->GetActiveRetainerSorter() : null;
        ApplySortedGridHighlight(
            addonName,
            gridAddon,
            invManager,
            sorter,
            RetainerPageTypes,
            25,
            visualStartOffset,
            primaryItemIds,
            secondaryItemIds,
            matchFrameTint);
    }

    private void ApplySortedGridHighlight(
        string addonName,
        AtkUnitBase* gridAddon,
        InventoryManager* invManager,
        ItemOrderModuleSorter* sorter,
        InventoryType[] pageTypes,
        int fallbackSlotsPerPage,
        int visualStartOffset,
        IReadOnlySet<uint> primaryItemIds,
        IReadOnlySet<uint> secondaryItemIds,
        NodeTint matchFrameTint)
    {
        var nodes = CollectDragDropComponentNodes(gridAddon);
        if (nodes.Count == 0)
        {
            return;
        }

        _modifiedGridAddons.Add(addonName);
        _needsRestore = true;
        ApplySortedSlotRangeHighlight(
            nodes,
            visualStartOffset,
            Math.Min(35, nodes.Count),
            invManager,
            sorter,
            pageTypes,
            fallbackSlotsPerPage,
            primaryItemIds,
            secondaryItemIds,
            matchFrameTint);
    }

    private void ApplySortedSlotRangeHighlight(
        List<nint> dragDropCompNodes,
        int visualStartOffset,
        int slotCount,
        InventoryManager* invManager,
        ItemOrderModuleSorter* sorter,
        InventoryType[] pageTypes,
        int fallbackSlotsPerPage,
        IReadOnlySet<uint> primaryItemIds,
        IReadOnlySet<uint> secondaryItemIds,
        NodeTint matchFrameTint)
    {
        var count = Math.Min(slotCount, dragDropCompNodes.Count);
        for (var uiSlot = 0; uiSlot < count; uiSlot++)
        {
            var visualIndex = visualStartOffset + uiSlot;
            var item = ResolveVisualSlotItem(invManager, sorter, pageTypes, fallbackSlotsPerPage, visualIndex);
            var compNode = (AtkComponentNode*)dragDropCompNodes[uiSlot];
            ApplySingleSlotHighlight(compNode, item, primaryItemIds, secondaryItemIds, matchFrameTint);
        }
    }

    private static InventoryItem* ResolveVisualSlotItem(
        InventoryManager* invManager,
        ItemOrderModuleSorter* sorter,
        InventoryType[] pageTypes,
        int fallbackSlotsPerPage,
        int visualIndex)
    {
        if (sorter != null && visualIndex >= 0 && visualIndex < sorter->Items.Count)
        {
            var entry = sorter->Items[visualIndex].Value;
            if (entry != null)
            {
                var pageIdx = (int)entry->Page;
                var slotIdx = (int)entry->Slot;
                if (pageIdx >= 0 && pageIdx < pageTypes.Length)
                {
                    var container = invManager->GetInventoryContainer(pageTypes[pageIdx]);
                    if (container != null && container->IsLoaded && slotIdx >= 0 && slotIdx < (int)container->Size)
                    {
                        return container->GetInventorySlot(slotIdx);
                    }
                }
            }
        }

        // Fallback to direct linear mapping if ItemOrderModuleSorter is unavailable
        if (fallbackSlotsPerPage <= 0 || visualIndex < 0)
        {
            return null;
        }

        var fbPage = visualIndex / fallbackSlotsPerPage;
        var fbSlot = visualIndex % fallbackSlotsPerPage;
        if (fbPage < 0 || fbPage >= pageTypes.Length)
        {
            return null;
        }

        var fbContainer = invManager->GetInventoryContainer(pageTypes[fbPage]);
        if (fbContainer == null || !fbContainer->IsLoaded || fbSlot < 0 || fbSlot >= (int)fbContainer->Size)
        {
            return null;
        }

        return fbContainer->GetInventorySlot(fbSlot);
    }

    private static ItemOrderModuleSorter* GetArmourySorterForTab(ItemOrderModule* itemOrder, int tab)
    {
        if (itemOrder == null)
        {
            return null;
        }

        return tab switch
        {
            0 => itemOrder->ArmouryMainHandSorter,
            1 => itemOrder->ArmouryHeadSorter,
            2 => itemOrder->ArmouryBodySorter,
            3 => itemOrder->ArmouryHandsSorter,
            4 => itemOrder->ArmouryLegsSorter,
            5 => itemOrder->ArmouryFeetSorter,
            6 => itemOrder->ArmouryOffHandSorter,
            7 => itemOrder->ArmouryEarsSorter,
            8 => itemOrder->ArmouryNeckSorter,
            9 => itemOrder->ArmouryWristsSorter,
            10 => itemOrder->ArmouryRingsSorter,
            11 => itemOrder->ArmourySoulCrystalSorter,
            _ => null,
        };
    }

    private void ApplySingleSlotHighlight(
        AtkComponentNode* compNode,
        InventoryItem* item,
        IReadOnlySet<uint> primaryItemIds,
        IReadOnlySet<uint> secondaryItemIds,
        NodeTint matchFrameTint)
    {
        if (compNode == null || compNode->Component == null)
        {
            return;
        }

        var dragDrop = (AtkComponentDragDrop*)compNode->Component;
        var icon = dragDrop->AtkComponentIcon;

        if (item == null || item->IsEmpty() || item->ItemId == 0 || item->Quantity <= 0)
        {
            ApplyTint(&compNode->AtkResNode, NeutralTint);
            ResetIconSubNodes(icon);
            return;
        }

        var itemId = item->ItemId >= 1_000_000 ? item->ItemId % 1_000_000 : item->ItemId;
        var isMatch = primaryItemIds.Contains(itemId) || secondaryItemIds.Contains(itemId);

        // Cross-check the live rendered icon ID against item metadata so a slot mapping
        // discrepancy can never highlight the wrong item.
        if (isMatch && icon != null && icon->IconId != 0)
        {
            var meta = _metadataService.GetItemMetadata(itemId);
            if (meta is not null && meta.IconId != 0 && icon->IconId != meta.IconId)
            {
                isMatch = false;
            }
        }

        if (isMatch)
        {
            ApplyTint(&compNode->AtkResNode, NeutralTint);
            ApplyIconMatchHighlight(icon, matchFrameTint);
        }
        else
        {
            ApplyTint(&compNode->AtkResNode, DimmedSlotTint);
            ResetIconSubNodes(icon);
        }
    }

    private static void ApplyIconMatchHighlight(AtkComponentIcon* icon, NodeTint frameTint)
    {
        if (icon == null)
        {
            return;
        }

        if (icon->IconImage != null)
        {
            ApplyTint(&icon->IconImage->AtkResNode, NeutralTint);
        }

        if (icon->Frame != null)
        {
            ApplyTint(icon->Frame, frameTint);
        }

        if (icon->FrameIcon != null)
        {
            ApplyTint(&icon->FrameIcon->AtkResNode, frameTint);
        }

        if (icon->OuterResNode != null)
        {
            ApplyTint(icon->OuterResNode, frameTint);
        }
    }

    private static void ResetIconSubNodes(AtkComponentIcon* icon)
    {
        if (icon == null)
        {
            return;
        }

        if (icon->IconImage != null)
        {
            ApplyTint(&icon->IconImage->AtkResNode, NeutralTint);
        }

        if (icon->Frame != null)
        {
            ApplyTint(icon->Frame, NeutralTint);
        }

        if (icon->FrameIcon != null)
        {
            ApplyTint(&icon->FrameIcon->AtkResNode, NeutralTint);
        }

        if (icon->OuterResNode != null)
        {
            ApplyTint(icon->OuterResNode, NeutralTint);
        }
    }

    private static void ApplyTint(AtkResNode* node, NodeTint tint)
    {
        if (node == null)
        {
            return;
        }

        node->Color.R = tint.ColorR;
        node->Color.G = tint.ColorG;
        node->Color.B = tint.ColorB;
        node->Color.A = tint.ColorA;
        node->MultiplyRed = tint.MulR;
        node->MultiplyGreen = tint.MulG;
        node->MultiplyBlue = tint.MulB;
        node->AddRed = tint.AddR;
        node->AddGreen = tint.AddG;
        node->AddBlue = tint.AddB;
    }

    private void ApplyListRowHighlight(
        string addonName,
        AtkComponentListItemRenderer* renderer,
        int rowIndex,
        bool highlight)
    {
        if (renderer == null)
        {
            return;
        }

        if (renderer->OwnerNode != null)
        {
            ApplyTint(&renderer->OwnerNode->AtkResNode, highlight ? MenuRowHighlightTint : NeutralTint);
        }

        var nodeList = renderer->UldManager.NodeList;
        var count = renderer->UldManager.NodeListCount;
        if (nodeList == null || count <= 0)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var n = nodeList[i];
            if (n == null || n->Type != NodeType.Text) continue;

            var textNode = (AtkTextNode*)n;
            var key = (addonName, rowIndex, n->NodeId);
            if (highlight)
            {
                if (!_savedTextStyles.ContainsKey(key))
                {
                    _savedTextStyles[key] = new SavedTextStyle(textNode->TextColor, textNode->EdgeColor);
                }

                textNode->TextColor = MenuHighlightTextColor;
                textNode->EdgeColor = MenuHighlightEdgeColor;
            }
            else if (_savedTextStyles.TryGetValue(key, out var orig))
            {
                textNode->TextColor = orig.TextColor;
                textNode->EdgeColor = orig.EdgeColor;
            }
        }
    }

    private void RestoreAllModifiedAddons()
    {
        try
        {
            foreach (var addonName in AllInventoryGridAddonNames)
            {
                if (_modifiedGridAddons.Contains(addonName))
                {
                    RestoreGridAddonByName(addonName);
                }
            }

            RestoreListAddon("RetainerList");
            RestoreListAddon("SelectString");
        }
        catch (Exception ex)
        {
            _log.Debug($"[StepHighlight] Restore skipped: {ex.Message}");
        }
        finally
        {
            _modifiedGridAddons.Clear();
            _savedTextStyles.Clear();
            _needsRestore = false;
        }
    }

    private void RestorePlayerGrids()
    {
        RestoreGridAddonByName("InventoryGrid");
        RestoreGridAddonByName("InventoryGrid0");
        RestoreGridAddonByName("InventoryGrid1");
        RestoreGridAddonByName("InventoryGrid0E");
        RestoreGridAddonByName("InventoryGrid1E");
        RestoreGridAddonByName("InventoryGrid2E");
        RestoreGridAddonByName("InventoryGrid3E");
    }

    private void RestoreRetainerGrids()
    {
        RestoreGridAddonByName("RetainerGrid");
        RestoreGridAddonByName("RetainerGrid0");
        RestoreGridAddonByName("RetainerGrid1");
        RestoreGridAddonByName("RetainerGrid2");
        RestoreGridAddonByName("RetainerGrid3");
        RestoreGridAddonByName("RetainerGrid4");
    }

    private void RestoreGridAddonByName(string addonName)
    {
        if (!_modifiedGridAddons.Remove(addonName))
        {
            return;
        }

        var addon = GetVisibleAddon(addonName);
        if (addon == null)
        {
            return;
        }

        var nodes = CollectDragDropComponentNodes(addon);
        foreach (var ptr in nodes)
        {
            var compNode = (AtkComponentNode*)ptr;
            if (compNode == null) continue;

            ApplyTint(&compNode->AtkResNode, NeutralTint);
            if (compNode->Component != null)
            {
                var dragDrop = (AtkComponentDragDrop*)compNode->Component;
                ResetIconSubNodes(dragDrop->AtkComponentIcon);
            }
        }
    }

    private void RestoreListAddon(string addonName)
    {
        var addon = GetVisibleAddon(addonName);
        if (addon == null)
        {
            return;
        }

        AtkComponentList* list = string.Equals(addonName, "SelectString", StringComparison.Ordinal)
            && ((AddonSelectString*)addon)->PopupMenu.PopupMenu.List != null
            ? ((AddonSelectString*)addon)->PopupMenu.PopupMenu.List
            : FindFirstComponentList(addon);

        if (list == null || list->ItemRendererList == null || list->ListLength <= 0)
        {
            return;
        }

        var count = Math.Min(list->ListLength, list->AllocatedItemRendererListLength);
        for (var i = 0; i < count; i++)
        {
            var renderer = list->ItemRendererList[i].AtkComponentListItemRenderer;
            if (renderer == null) continue;

            ApplyListRowHighlight(addonName, renderer, renderer->ListItemIndex, highlight: false);
        }
    }

    private AtkUnitBase* GetVisibleAddon(string name)
    {
        var ptr = _gameGui.GetAddonByName(name, 1);
        if (ptr.IsNull)
        {
            return null;
        }

        var addon = (AtkUnitBase*)ptr.Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private static List<nint> CollectDragDropComponentNodes(AtkUnitBase* addon)
        => SortNodesRowMajor(CollectPositionedDragDropNodes(addon));

    private static (List<nint> Left, List<nint> Right) SplitSaddlebagNodes(List<(float X, float Y, nint Ptr)> raw)
    {
        if (raw.Count == 0)
        {
            return ([], []);
        }

        var minX = raw.Min(n => n.X);
        var maxX = raw.Max(n => n.X);
        var midX = (minX + maxX) * 0.5f;

        var left = raw.Where(n => n.X < midX).ToList();
        var right = raw.Where(n => n.X >= midX).ToList();
        return (SortNodesRowMajor(left), SortNodesRowMajor(right));
    }

    private static List<nint> SortNodesRowMajor(List<(float X, float Y, nint Ptr)> list)
    {
        list.Sort((a, b) =>
        {
            var rowCmp = ((int)MathF.Round(a.Y / 8f)).CompareTo((int)MathF.Round(b.Y / 8f));
            return rowCmp != 0 ? rowCmp : a.X.CompareTo(b.X);
        });
        var ordered = new List<nint>(list.Count);
        foreach (var entry in list)
        {
            ordered.Add(entry.Ptr);
        }
        return ordered;
    }

    private static List<(float X, float Y, nint Ptr)> CollectPositionedDragDropNodes(AtkUnitBase* addon)
    {
        var result = new List<(float X, float Y, nint Ptr)>(70);
        if (addon == null || addon->UldManager.NodeList == null)
        {
            return result;
        }

        var count = addon->UldManager.NodeListCount;
        for (var i = 0; i < count; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || !node->IsVisible()) continue;

            if ((int)node->Type < 1000) continue; // Component nodes have Type >= 1000
            var compNode = (AtkComponentNode*)node;
            if (compNode->Component == null) continue;

            if (compNode->Component->GetComponentType() == ComponentType.DragDrop)
            {
                var (x, y) = GetAddonRelativePosition(node);
                result.Add((x, y, (nint)compNode));
            }
        }

        return result;
    }

    private static (float X, float Y) GetAddonRelativePosition(AtkResNode* node)
    {
        float x = node->X;
        float y = node->Y;
        var parent = node->ParentNode;
        while (parent != null)
        {
            x = x * parent->ScaleX + parent->X;
            y = y * parent->ScaleY + parent->Y;
            parent = parent->ParentNode;
        }
        return (x, y);
    }

    private static AtkComponentList* FindFirstComponentList(AtkUnitBase* addon)
    {
        if (addon == null || addon->UldManager.NodeList == null)
        {
            return null;
        }

        var count = addon->UldManager.NodeListCount;
        for (var i = 0; i < count; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || (int)node->Type < 1000) continue;

            var compNode = (AtkComponentNode*)node;
            if (compNode->Component == null) continue;

            if (compNode->Component->GetComponentType() == ComponentType.List)
            {
                return (AtkComponentList*)compNode->Component;
            }
        }

        return null;
    }

    private static bool RendererContainsText(AtkComponentListItemRenderer* renderer, string needle)
    {
        if (renderer == null || string.IsNullOrWhiteSpace(needle))
        {
            return false;
        }

        var nodeList = renderer->UldManager.NodeList;
        var count = renderer->UldManager.NodeListCount;
        if (nodeList == null || count <= 0)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            var n = nodeList[i];
            if (n == null || n->Type != NodeType.Text) continue;

            var textNode = (AtkTextNode*)n;
            var text = textNode->NodeText.ToString();
            if (!string.IsNullOrWhiteSpace(text)
                && text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int FindRetainerSortedIndex(ulong? retainerId, string? retainerName)
    {
        var rm = RetainerManager.Instance();
        if (rm == null || !rm->IsReady)
        {
            return -1;
        }

        for (uint i = 0; i < 10; i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r == null || r->RetainerId == 0) continue;

            if (retainerId.HasValue && r->RetainerId == retainerId.Value)
            {
                return (int)i;
            }

            if (!string.IsNullOrWhiteSpace(retainerName)
                && string.Equals(r->NameString, retainerName, StringComparison.OrdinalIgnoreCase))
            {
                return (int)i;
            }
        }

        return -1;
    }
}
