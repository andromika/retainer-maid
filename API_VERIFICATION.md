# API Verification Log

Last Updated: 2026-12-18  
Verification Method: Direct reflection via `System.Reflection.MetadataLoadContext` against installed assemblies in `C:\Users\Flicky\AppData\Roaming\XIVLauncher\addon\Hooks\dev\` + MSBuild compile verification against `Dalamud.NET.Sdk/15.0.0`.

Status Legend:
- **Verified (SDK + Compile)**: Inspected in installed DLL and compiled cleanly.
- **Verified (SDK Only)**: Inspected in installed DLL; not yet exercised in code.
- **Awaiting In-Game Verification**: Signature exists in SDK, runtime behavior in FFXIV client must be observed in-game.

---

## 1. Dalamud Plugin Services (`Dalamud.dll` 15.0.4.3)

| API | Verified Members | Status |
|---|---|---|
| `Dalamud.Plugin.IDalamudPlugin` | Entry point interface | Verified (SDK + Compile) |
| `Dalamud.Plugin.IDalamudPluginInterface` | `ConfigDirectory`, `UiBuilder`, `InternalName` | Verified (SDK + Compile) |
| `Dalamud.IoC.PluginServiceAttribute` | `[PluginService]` constructor/property injection | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.IPlayerState` | `IsLoaded`, `ContentId` (`ulong`), `CharacterName` (`string`), `HomeWorld` (`RowRef<World>`) | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.IClientState` | `IsLoggedIn`, `Login`, `Logout`, `IsClientIdle()` | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.IGameInventory` | `InventoryChanged`, `ItemAdded`, `ItemRemoved`, `ItemChanged`, `ItemMoved`, `ItemSplit`, `ItemMerged`, `GetInventoryItems(GameInventoryType)` | Verified (SDK Only) |
| `Dalamud.Plugin.Services.IDataManager` | `GetExcelSheet<T>(ClientLanguage? language = null, string? name = null)` | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.IFramework` | `Update`, `IsInFrameworkUpdateThread`, `RunOnFrameworkThread(...)`, `CreateDebouncer(TimeSpan, Action)` | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.ICondition` | Indexer `this[ConditionFlag]` (`InCombat`, `Crafting`, `Gathering`, `BoundByDuty*`, `WatchingCutscene*`, `TradeOpen`, `BetweenAreas*`, `OccupiedSummoningBell`) | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.IGameGui` | `GetAddonByName<AtkUnitBase>(string, int)` | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.IObjectTable` | `LocalPlayer`, `IGameObject.BaseId`, `IsTargetable`, `Position`, `Address` | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.ICommandManager` | `AddHandler(string, CommandInfo)`, `RemoveHandler(string)` | Verified (SDK + Compile) |
| `Dalamud.Plugin.Services.IPluginLog` | `Debug(...)`, `Info(...)`, `Warning(...)`, `Error(...)` | Verified (SDK + Compile) |

## 2. Dalamud UI (`Dalamud.dll` 15.0.4.3 & `Dalamud.Bindings.ImGui.dll` 1.0.0.0)

| API | Verified Members | Status |
|---|---|---|
| `Dalamud.Interface.Windowing.WindowSystem` | `AddWindow(IWindow)`, `RemoveAllWindows()`, `Draw()` | Verified (SDK + Compile) |
| `Dalamud.Interface.Windowing.Window` | `IsOpen`, `Size`, `SizeCondition`, `Flags`, `Toggle()`, `Draw()` | Verified (SDK + Compile) |
| `Dalamud.Interface.Utility.Raii.ImRaii` | `Table(...)`, `Child(...)`, `PushColor(...)`, `Disabled(...)`, `Tooltip()` | Verified (SDK + Compile) |
| `Dalamud.Bindings.ImGui.ImGui` | `TextUnformatted`, `TextColored`, `Button`, `SmallButton`, `InputText`, `Selectable`, `BeginTable`/`EndTable`, `TableSetupColumn`, `TableHeadersRow`, `TableNextRow`, `TableNextColumn`, `SameLine`, `Separator`, `IsItemHovered`, `SetTooltip`, `BeginPopupContextItem`/`EndPopup`, `MenuItem`, `CollapsingHeader`, `ProgressBar`, `BeginDragDropSource`/`EndDragDropSource`, `SetDragDropPayload`, `BeginDragDropTarget`/`EndDragDropTarget`, `AcceptDragDropPayload` | Verified (SDK + Compile) |

## 3. FFXIVClientStructs (`FFXIVClientStructs.dll` 7.58.1.9564)

| Type / Member | Verified Signature | Status |
|---|---|---|
| `InventoryManager.Instance()` | `static InventoryManager* Instance()` | Verified (SDK + Compile) |
| `InventoryManager.GetInventoryContainer` | `InventoryContainer* GetInventoryContainer(InventoryType inventoryType)` | Verified (SDK + Compile) |
| `InventoryContainer` | `InventoryType Type`, `int Size`, `bool IsLoaded`, `InventoryItem* GetInventorySlot(int index)` | Verified (SDK + Compile) |
| `InventoryItem` | `InventoryType Container`, `short Slot`, `bool IsSymbolic`, `uint ItemId`, `int Quantity`, `ushort SpiritbondOrCollectability`, `ushort Condition`, `ItemFlags Flags`, `ulong CrafterContentId`, `uint GlamourId`, `Span<ushort> Materia`, `Span<byte> MateriaGrades`, `Span<byte> Stains`, `bool IsEmpty()`, `uint GetBaseItemId()`, `bool IsHighQuality()`, `bool IsCollectable()` | Verified (SDK + Compile) |
| `InventoryItem.ItemFlags` | `None = 0`, `HighQuality = 1`, `CompanyCrestApplied = 2`, `Relic = 4`, `Collectable = 8` | Verified (SDK + Compile) |
| `InventoryType` | `Inventory1..4 (0..3)`, `EquippedItems (1000)`, `ArmoryOffHand..ArmoryMainHand (3200..3500)`, `SaddleBag1..2 (4000..4001)`, `PremiumSaddleBag1..2 (4100..4101)`, `Cosmopouch1..2 (5000..5001)`, `RetainerPage1..7 (10000..10006)`, `RetainerEquippedItems (11000)`, `RetainerMarket (12002)`, `FreeCompanyPage1..5 (20000..20004)`, `Housing* (25000..27200)` | Verified (SDK + Compile) |
| `RetainerManager.Instance()` | `static RetainerManager* Instance()` | Verified (SDK + Compile) |
| `RetainerManager` | `bool IsReady`, `byte MaxRetainerEntitlement`, `ulong LastSelectedRetainerId`, `byte GetRetainerCount()`, `Retainer* GetRetainerBySortedIndex(uint sortedIndex)`, `Retainer* GetActiveRetainer()` | Verified (SDK + Compile) |
| `RetainerManager.Retainer` | `ulong RetainerId`, `bool Available`, `byte ClassJob`, `byte Level`, `byte ItemCount`, `uint Gil`, `byte MarketItemCount`, `string NameString` | Verified (SDK + Compile) |
| `InventoryManager.MoveItemSlot` | `int MoveItemSlot(InventoryType srcContainer, ushort srcSlot, InventoryType dstContainer, ushort dstSlot, bool a6)` | Verified (In-Game, M7) |
| `AgentShop` & `AgentInventoryContext` | `AgentShop.Instance()->ShopName`, `AgentInventoryContext.Instance()->OpenForItemSlot(InventoryType, int, int, uint)`, `ContextCallbackInfos[i].Handler->HandleCallback(...)` | Verified (SDK + Compile; M8 awaiting live vendor test) |
| `AgentModule` / `AgentInterface` | `AgentModule.Instance()->GetAgentByInternalId(AgentId.Inventory / AgentId.InventoryBuddy)->Show()` | Verified (In-Game, M7) |
| `ItemFinderModule` | `Instance()`, `IsRetainerManagerReady`, `RetainerInventories`, `IsSaddleBagCached`, `SaddleBagItemIds`, `SaddleBagItemCount`, `PremiumSaddleBagItemIds`, `PremiumSaddleBagItemCount`, `IsGlamourDresserCached`, `GlamourDresserItemIds` | Verified (SDK + Compile) |
| `AtkUnitBase`, `AtkValue`, `TargetSystem` | `IsReady`, `IsVisible`, `FireCallbackInt`, `FireCallback`, `Close`, `AtkValue.SetInt`, `TargetSystem.Instance()->InteractWithObject` | Verified (SDK + Compile; Summoning Bell callbacks awaiting live test) |
| `RaptureGearsetModule` | `Instance()`, `Entries` (`Span<GearsetEntry>`), `IsValidGearset(int)`, `GearsetEntry.NameString`, `GearsetEntry.Items` (`GearsetItem.ItemId`) | Verified (SDK + Compile) |
| `Cabinet` | `UIState.Instance()->Cabinet`, `IsCabinetLoaded()`, `IsItemInCabinet(uint cabinetId)` | Verified (SDK + Compile) |
| `MirageManager` | `Instance()`, `PrismBoxLoaded`, `PrismBoxItemIds` (`Span<uint>`) | Verified (SDK + Compile) |
| `UIState` & `PlayerState` | `IsCompanionUnlocked`, `IsTripleTriadCardUnlocked`, `IsUnlockLinkUnlocked`, `IsMountUnlocked`, `IsOrchestrionRollUnlocked`, `IsOrnamentUnlocked`, `IsSecretRecipeBookUnlocked`, `IsFolkloreBookUnlocked`, `IsFramersKitUnlocked`, `IsGlassesStyleUnlocked` | Verified (SDK + Compile) |
| `ItemAction.Action.RowId` mapping | Numeric action type IDs (`853`, `1322`, `25183`, `3357`, `2633`, `1013`, `20086`, `2136`, `4107`, `29459`, `37312`) | Awaiting In-Game Verification |

## 4. Lumina Sheets (`Lumina.Excel.dll` 7.5.1.0)

| Sheet | Verified Properties Used | Status |
|---|---|---|
| `Lumina.Excel.Sheets.Item` | `RowId`, `Name`, `Icon`, `StackSize`, `PriceLow`, `PriceMid`, `Rarity`, `IsUnique`, `IsUntradable`, `IsIndisposable`, `CanBeHq`, `IsCollectable`, `AlwaysCollectable`, `LevelEquip`, `LevelItem`, `ItemUICategory`, `ItemSearchCategory`, `ClassJobCategory`, `ItemAction`, `EquipSlotCategory`, `Desynth`, `AetherialReduce` | Verified (SDK + Compile) |
| `Lumina.Excel.Sheets.ItemUICategory` / `ItemSearchCategory` / `ClassJobCategory` | `RowId`, `Name` | Verified (SDK + Compile) |
| `Lumina.Excel.Sheets.Cabinet` | `RowId`, `Item` | Verified (SDK + Compile) |
| `Lumina.Excel.Sheets.Recipe` | `ItemResult`, `Ingredient` | Verified (SDK + Compile) |
| `Lumina.Excel.Sheets.ItemAction` | `Action`, `Data` | Verified (SDK + Compile) |
| `Lumina.Excel.Sheets.World` & `WorldDCGroupType` | `RowId`, `Name`, `DataCenter` | Verified (SDK + Compile) |
