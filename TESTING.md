# Testing Strategy & Verification Log

Last Updated: 2026-12-19

## 1. Test Layers

1. **Unit Tests (`RetainerMaid.Core.Tests`)**:
   - Item identity & stack compatibility (`InventoryIdentityServiceTests`)
   - Snapshot freshness state transitions (`SnapshotFreshnessCalculatorTests`)
   - Snapshot coordination & closed/lapsed retainer preservation (`InventorySnapshotServiceTests`)
2. **Persistence Integration Tests (`RetainerMaid.Core.Tests`)**:
   - Real `Microsoft.Data.Sqlite` database against temporary per-test `.db` files (`SqliteSnapshotRepositoryTests`)
   - Character isolation, full metadata/materia/stain round-trip, availability updates preserving cached items
3. **Simulation, Execution, NPC Sale & M9 Intelligence Tests** *(Implemented & Tested)*:
   - `SimulatedInventoryBackend` & `SimulationInvariantChecker` tests (`ExecutionSimulationTests`)
   - `AutomatedExecutionStateMachine` tests (`AutomatedExecutionStateMachineTests`), including retainer open/switch batching and live free-space guards
   - `NpcSaleCandidateService`, `NpcSaleSession`, `NpcSaleExecutionStateMachine`, and SQLite v5 `npc_sale_audit_log` tests (`NpcSaleWorkflowTests`)
   - `AdvisoryService`, `UsageTrackingService`, SQLite v6 `item_usage_stats`, and `RetainerTemplateService` JSON bundle tests (`AdvancedIntelligenceTests`)
   - Advisor presentation data, storage-group labels/precedence, exact SlotKey navigation references, protection catalog, reacquisition, destructive-action safety (including stale ownership), player-inventory policy, category-aware layout inertia/consolidation, managed organization and SQLite v9 retainer-role storage-group persistence tests (`AdvisorIntelligenceTests`)
4. **In-Game Verification** *(Awaiting live FFXIV test session)*

## 2. How to Run Tests

```powershell
dotnet build RetainerMaid.sln -c Debug
dotnet test tests/RetainerMaid.Core.Tests/RetainerMaid.Core.Tests.csproj -c Debug
```

## 3. Latest Test Run Status

- **Command**: `dotnet build RetainerMaid.sln -c Debug --no-restore` -> **Succeeded** (0 warnings, 0 errors).
- **Command**: `dotnet test tests/RetainerMaid.Core.Tests/RetainerMaid.Core.Tests.csproj -c Debug --no-restore` -> **Passed: 79 / 79** (previous suites plus 14 tests in `AdvisorIntelligenceTests`). Build: 0 warnings, 0 errors.
- **Not verified in-game**: the new Advisor cards, retainer role storage-group UI, managed-organization toggle and destructive preflight are covered by Core tests only; they have not been run in a live FFXIV client.
- **In-Game Tests**: **M7 automated movement execution verified in-game**; **M8 NPC vendor selling awaiting live FFXIV vendor test session**.

## 4. In-Game Verification Checklist (M1 — Pending User Run in XIVLauncher/Dalamud)

- [ ] Load `RetainerMaid.dll` as a Dalamud Dev Plugin.
- [ ] Run `/rmaid` while logged in; verify Character Name, Home World, and `ContentId` match active character.
- [ ] Verify `Player Inventory`, `Armoury Chest`, and `Equipped Items` report `Fresh` and accurate slot counts.
- [ ] Verify `Chocobo Saddlebag` reports `Unknown`/`Cached` before opening, and `Fresh` after opening in-game.
- [ ] Open a Summoning Bell, open Retainer 1, click Scan (or wait for refresh), verify Retainer 1 items appear and persist; close Retainer 1 and click Scan again to confirm Retainer 1 items remain visible as `Cached` rather than wiped.
- [ ] Restart game / reload plugin and verify `Reload From DB` restores all previously captured retainer and player snapshots.
