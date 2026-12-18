# Testing Strategy & Verification Log

Last Updated: 2026-12-18

## 1. Test Layers

1. **Unit Tests (`RetainerMaid.Core.Tests`)**:
   - Item identity & stack compatibility (`InventoryIdentityServiceTests`)
   - Snapshot freshness state transitions (`SnapshotFreshnessCalculatorTests`)
   - Snapshot coordination & closed/lapsed retainer preservation (`InventorySnapshotServiceTests`)
2. **Persistence Integration Tests (`RetainerMaid.Core.Tests`)**:
   - Real `Microsoft.Data.Sqlite` database against temporary per-test `.db` files (`SqliteSnapshotRepositoryTests`)
   - Character isolation, full metadata/materia/stain round-trip, availability updates preserving cached items
3. **Simulation & Automated State Machine Tests** *(Implemented & Tested)*:
   - `SimulatedInventoryBackend` & `SimulationInvariantChecker` tests (`ExecutionSimulationTests`)
   - `AutomatedExecutionStateMachine` tests (`AutomatedExecutionStateMachineTests`), including retainer open/switch batching and live free-space guards
4. **In-Game Verification** *(Awaiting live FFXIV test session)*

## 2. How to Run Tests

```powershell
dotnet build RetainerMaid.sln -c Debug
dotnet test tests/RetainerMaid.Core.Tests/RetainerMaid.Core.Tests.csproj -c Debug
```

## 3. Latest Test Run Status

- **Command**: `dotnet build RetainerMaid.sln -c Debug --no-restore` -> **Succeeded** (0 warnings, 0 errors).
- **Command**: `dotnet test tests/RetainerMaid.Core.Tests/RetainerMaid.Core.Tests.csproj -c Debug --no-restore` -> **Passed: 49 / 49** (`InventoryIdentityServiceTests`: 4, `SnapshotFreshnessCalculatorTests`: 3, `SqliteSnapshotRepositoryTests`: 3, `InventorySnapshotServiceTests`: 2, `UniversalisClientTests`: 3, `MarketDataServiceTests`: 2, `OwnershipServiceTests`: 2, `ClassificationEngineTests`: 3, `DispositionServiceTests`: 3, `LayoutOptimizationServiceTests`: 5, `MoveGraphAndValidationTests`: 4, `ExecutionSimulationTests`: 6, `AutomatedExecutionStateMachineTests`: 9).
- **In-Game Tests**: **Awaiting live FFXIV / Dalamud test session** (not yet run inside the game client).

## 4. In-Game Verification Checklist (M1 — Pending User Run in XIVLauncher/Dalamud)

- [ ] Load `RetainerMaid.dll` as a Dalamud Dev Plugin.
- [ ] Run `/rmaid` while logged in; verify Character Name, Home World, and `ContentId` match active character.
- [ ] Verify `Player Inventory`, `Armoury Chest`, and `Equipped Items` report `Fresh` and accurate slot counts.
- [ ] Verify `Chocobo Saddlebag` reports `Unknown`/`Cached` before opening, and `Fresh` after opening in-game.
- [ ] Open a Summoning Bell, open Retainer 1, click Scan (or wait for refresh), verify Retainer 1 items appear and persist; close Retainer 1 and click Scan again to confirm Retainer 1 items remain visible as `Cached` rather than wiped.
- [ ] Restart game / reload plugin and verify `Reload From DB` restores all previously captured retainer and player snapshots.
