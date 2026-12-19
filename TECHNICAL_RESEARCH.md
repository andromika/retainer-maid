# Technical Research Document

Last Updated: 2026-12-18  
Target Design: [design-doc.md](design-doc.md)

## 1. Environment & SDK Findings

Inspected directly on the local workstation (`C:\Users\Flicky\AppData\Roaming\XIVLauncher\addon\Hooks\dev\` and `%USERPROFILE%\.nuget\packages\`):

| Component | Version | Target Framework | Verification Method |
|---|---|---|---|
| .NET SDK | `10.0.405` (also `8.0.400` installed) | `net10.0` / `net10.0-windows` | `dotnet --info` |
| `Dalamud.NET.Sdk` | `15.0.0` | `net10.0-windows`, `LangVersion=14.0`, `x64`, `AllowUnsafeBlocks=true` | `Sdk.props` / `SdkPackageVersions.props` |
| `Dalamud.dll` | `15.0.4.3` | `.NETCoreApp,Version=v10.0` | `MetadataLoadContext` inspection |
| `FFXIVClientStructs.dll` | `7.58.1.9564` | `.NETCoreApp,Version=v10.0` | `MetadataLoadContext` inspection |
| `Lumina.dll` / `Lumina.Excel.dll` | `7.7.0.0` / `7.5.1.0` (Assembly `7.0.0.0`) | `.NETCoreApp,Version=v10.0` | `MetadataLoadContext` inspection |
| `Dalamud.Bindings.ImGui.dll` | `1.0.0.0` | `.NETCoreApp,Version=v10.0` | `MetadataLoadContext` inspection |
| `Microsoft.Data.Sqlite` | `11.0.1` | `net10.0` | Local NuGet cache inspection |

### Critical Breaking / Modern API Notes for Dalamud API 15

1. **ImGui Bindings Namespace**: Dalamud API 15 uses `Dalamud.Bindings.ImGui` (`ImU8String` parameters, `Dalamud.Bindings.ImGui.ImGui`), **not** legacy `ImGuiNET`. `Dalamud.Interface.Utility.Raii.ImRaii` and `Dalamud.Interface.Windowing.Window` / `WindowSystem` are present and target `Dalamud.Bindings.ImGui`.
2. **Character Identity Service**: `IClientState` no longer exposes `LocalContentId` or `LocalPlayer`. Character identity (`ContentId`, `CharacterName`, `HomeWorld`, `IsLoaded`) is provided by `Dalamud.Plugin.Services.IPlayerState`.
3. **Target Framework**: `Dalamud.NET.Sdk/15.0.0` enforces `net10.0-windows`, `x64`, `Nullable=enable`, and `AllowUnsafeBlocks=true`. Core business logic (`RetainerMaid.Core`) can target portable `net10.0` with zero Dalamud dependencies.

---

## 2. Prior-Art Technical Reference Notes

Per `design-doc.md` §3, prior-art projects (Allagan Tools, AutoRetainer, BladUI, PriceInsight) are treated as **architectural reference material**, never as an API contract:

- **Allagan Tools / InventoryTools pattern**: Distinguishes live containers (`Inventory1..4`, `Armory*`, `EquippedItems`) from session-loaded/cached containers (`SaddleBag1..2`, `PremiumSaddleBag1..2`, `RetainerPage1..7`, `RetainerMarket`), persisting per-character snapshots keyed by `ContentId` and retainer ID (`ulong`) because retainer display order and names can change.
- **AutoRetainer pattern**: Tracks `RetainerManager.Instance()` readiness (`IsReady`), `Retainer.RetainerId`, `Retainer.Available` (entitlement/lapsed status), and `GetActiveRetainer()` to detect when a specific retainer's inventory pages (`10000..10006`) are genuinely loaded at a Summoning Bell.
- **BladUI / Modern Dalamud UI pattern**: Uses `WindowSystem` + `Window` + `ImRaii` RAII scopes with `Dalamud.Bindings.ImGui` tables (`ImGuiTableFlags`).
- **PriceInsight / Universalis pattern**: Batches item IDs against Universalis API v2 (`/api/v2/{worldDcRegion}/{itemIds}`), caches by home world/DC with TTLs, and respects client-side rate limits.

---

## 3. Capability Matrix

### 3.1 Confirmed Capabilities (Verified in Installed SDK)

- **Player Identity & State**: `IPlayerState` (`IsLoaded`, `ContentId`, `CharacterName`, `HomeWorld`), `IClientState` (`IsLoggedIn`, `Login`, `Logout`, `IsClientIdle`).
- **Inventory Events & Live Reading**:
  - `IGameInventory` provides `InventoryChanged`, `ItemAdded`, `ItemRemoved`, `ItemChanged`, `ItemMoved`, `ItemSplit`, `ItemMerged`, and `GetInventoryItems(GameInventoryType)`.
  - `FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance()` provides `GetInventoryContainer(InventoryType)` returning `InventoryContainer*` with `Size`, `IsLoaded`, and `GetInventorySlot(int)`.
  - `InventoryItem` exposes `ItemId`, `Quantity`, `Flags` (`HighQuality=1`, `CompanyCrestApplied=2`, `Relic=4`, `Collectable=8`), `SpiritbondOrCollectability`, `Condition`, `GlamourId`, `CrafterContentId`, `Materia` (`Span<ushort>`), `MateriaGrades` (`Span<byte>`), `Stains` (`Span<byte>`), `IsEmpty()`, `GetBaseItemId()`.
- **Player, Armoury, Saddlebag, Retainer Container Identifiers**:
  - `Inventory1..4` (`0..3`), `EquippedItems` (`1000`)
  - `ArmoryOffHand` (`3200`), `ArmoryHead` (`3201`), `ArmoryBody` (`3202`), `ArmoryHands` (`3203`), `ArmoryLegs` (`3205`), `ArmoryFeets` (`3206`), `ArmoryEar` (`3207`), `ArmoryNeck` (`3208`), `ArmoryWrist` (`3209`), `ArmoryRings` (`3300`), `ArmorySoulCrystal` (`3400`), `ArmoryMainHand` (`3500`) (`ArmoryWaist` = `3204` exists in enum for historical layout compatibility and should not be assumed active).
  - `SaddleBag1..2` (`4000..4001`), `PremiumSaddleBag1..2` (`4100..4101`), `Cosmopouch1..2` (`5000..5001`).
  - `RetainerPage1..7` (`10000..10006`), `RetainerEquippedItems` (`11000`), `RetainerMarket` (`12002`).
- **Retainer Discovery**:
  - `RetainerManager.Instance()` exposes `IsReady`, `MaxRetainerEntitlement`, `LastSelectedRetainerId`, `GetRetainerCount()`, `GetRetainerBySortedIndex(uint)`, `GetActiveRetainer()`.
  - `RetainerManager.Retainer` exposes `RetainerId`, `Available`, `NameString`, `ClassJob`, `Level`, `ItemCount`, `Gil`, `MarketItemCount`.
- **Lumina Item Metadata**:
  - `IDataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>()` confirmed with `Name`, `StackSize`, `PriceMid`, `PriceLow`, `Rarity`, `IsUnique`, `IsUntradable`, `IsIndisposable`, `CanBeHq`, `IsCollectable`, `ItemUICategory`, `ItemSearchCategory`, `LevelItem`, `LevelEquip`.
- **Future Ownership & Movement Types Confirmed Present in `FFXIVClientStructs`** *(not yet implemented)*:
  - `Cabinet`, `MirageManager`, `RaptureGearsetModule`, `UIState`, `PlayerState`, `AgentMiragePrismPrismBox`, `InventoryManager.MoveItemSlot`, `InventoryManager.SplitItem`.

### 3.2 Unconfirmed Assumptions (Require In-Game Verification)

1. **`SaddleBag` / `PremiumSaddleBag` `IsLoaded` timing**: Exact point in the game session when `InventoryContainer.IsLoaded` becomes `true` (on login vs. only after opening the Saddlebag UI) must be verified in-game. Implementation guards on `container->IsLoaded` so unloaded bags never overwrite cached DB rows.
2. **`RetainerManager.GetActiveRetainer()` & `RetainerPage1..7` lifecycle**: Whether `GetActiveRetainer()` remains non-null only while the Summoning Bell retainer menu is open, and whether `RetainerPage1..7` remain marked `IsLoaded == true` after closing a retainer (which could cause stale memory reads if not gated on `GetActiveRetainer()`). Implementation requires **both** `activeRetainer->RetainerId == retainer->RetainerId` **and** `container->IsLoaded`.
3. **`RetainerMarket` price fields**: `InventoryManager.GetRetainerMarketPrice(short slot)` exists in FFXIVClientStructs, but exact slot-index correlation to `RetainerMarket` (`12002`) has not been verified in-game.
4. **Glamour Dresser & Armoire availability outside Inns**: Whether `MirageManager` and `Cabinet` state are populated at login or only when interacting with the Dresser/Armoire/Inns must be verified before Milestone 2/4.
5. **Movement & Vendor Execution Signatures**: `InventoryManager.MoveItemSlot(..., bool a6)` parameter semantics, server throttling, and vendor sell addon interactions are **Awaiting technical verification** and are strictly out of scope until M6–M8.

### 3.3 Unsupported / Excluded Operations (Current Phase)

- Automated item movement (`MoveItemSlot` / `SplitItem`) — **Not implemented** (deferred to M7 after M6 simulation).
- Automated NPC selling — **Not implemented** (deferred to M8 after M7).
- Glamour Dresser / Armoire / Free Company Chest / Housing storage scanning — **Not implemented** in M1 (explicitly surfaced as `Unknown` / not scanned in M1 UI).
- Market Board auto-listing / undercutting — **Unsupported / Non-Goal** per `design-doc.md` §2.2.

### 3.4 Version-Sensitive Functionality

- `FFXIVClientStructs` struct layouts (`InventoryManager`, `InventoryContainer`, `InventoryItem`, `RetainerManager`) depend on FFXIV client patch alignment with Dalamud API 15 (`FFXIVClientStructs 7.58.1.9564`). All `unsafe` memory access must remain isolated inside `RetainerMaid.Plugin` adapters behind pure C# interfaces in `RetainerMaid.Core`.

---

## 4. Recommended Implementation Approach

### Appraisal gear bands

The default ruleset stores current gear, endgame, and endgame raid item-level bands in
`src/RetainerMaid.Core/InventoryHeuristicEngine/retainer_maid_rules.default.json` under
`appraisalThresholds` (currently 770, 780, and 790). Update these values when a new gear
cycle changes the thresholds. `LevelEquip > 1` is gear; `LevelEquip == 1` is true glamour.
Glamour Dresser duplicate handling is informational advisory only and must remain gear-only.

1. **Strict Assembly Separation**: Keep `RetainerMaid.Core` (`net10.0`) completely independent of Dalamud, `FFXIVClientStructs`, and ImGui so rules, disposition, planning, SQLite persistence, and simulation tests run fast via `dotnet test` without launching the game.
2. **Conservative Live-Read Guarding**: Never overwrite persisted SQLite snapshots unless a container is verified live-loaded in memory (`IsLoaded` + active retainer check for retainers).
3. **Explicit Unknowns**: Represent unscanned/unavailable containers and missing metadata explicitly (`SnapshotFreshness.Unknown`, `ContainerAccess.Unknown`) rather than inferring emptiness.
