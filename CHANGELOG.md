# Changelog

All notable changes to Retainer Maid are documented in this file.

Status classifications follow: `Implemented`, `Tested`, `Partially implemented`, `Not implemented`, `Unsupported`, `Awaiting technical verification`.

## [0.10.0-dev] - 2026-12-19

### Changed — Advisor Intelligence, Storage Groups & Safety Policy
- **Player-facing Advisor cards** *(Implemented & Tested in Core; UI not verified in-game)*: `AdvisoryRecommendation` exposes one-word actions, plain-language descriptions, affected item/stack counts, calculated slot impact and affected stack lists. `AdvisorWindow` restores the `[Item] [Location] → [Destination]` horizontal row, baseline filter/group labels, collapsible affected items and group-level `Open Organizer Cabinet`. Single-item cards use `Locate` to select the exact `SlotKey`; technical diagnostics are written to the plugin log and never shown in normal UI.
- **Aggregation** *(Implemented & Tested)*: Added `AdvisoryAggregationService` and `AdvisoryGroup`. Grouping uses category + action + storage group + destination so unrelated items are not merged. Relocation reports source slots freed and destination slots consumed; consolidation reports the real slot count after compatible stacks merge.
- **Semantic storage groups** *(Implemented & Tested)*: Added `StorageGroup`, `StorageGroupSettings`, and `StorageGroupResolver` with the exact 15 display names (`Battle Totems` … `Miscellaneous`). Resolution order is ItemId override → built-in catalog → Lumina UI category → Lumina search category → `Miscellaneous`. Used by classification, planning, role matching and Advisor aggregation.
- **Retainer-aware organization** *(Implemented & Tested; UI toggle added, not verified in-game)*: `RetainerRoleConfig` adds `PreferredStorageGroups` / `SecondaryStorageGroups` (SQLite schema v9 + JSON bundle). `LayoutOptimizationService` scores group role matches and `IsInertiaSatisfied()` is category-aware, so same-tier items in an unrelated role compartment relocate. `OrganizationMode` defaults to `UserDefined`; optional `MaidManaged` fills only empty roles via `MaidManagedOrganizationService` without overwriting explicit assignments. Advisor destinations come from the optimizer plan.
- **Destructive-action safety** *(Implemented & Tested)*: Added shared `DestructiveActionSafetyService`, `ReacquisitionSettings`/`ReacquisitionAssessor`, `ProtectedItemSettings`, and `ProtectionCatalog`. Preflight checks protection, Armoire/Glamour Dresser ownership (verified/unknown/stale), and reacquisition difficulty; unresolved states block disposal and produce a `Review` card. `NpcSaleCandidateService` reuses the same preflight. Special accessories (Cassie, Bozjan, pre-order earrings, Neophyte Ring) and Field Operation gear are preserved by curated name family plus configurable ItemIds. **Grand Company Expert Delivery and Desynthesis are deferred** and generate no recommendations.
- **Player inventory policy** *(Implemented & Tested)*: Added `PlayerInventoryPolicy`. Quick-access consumables, tokens/tickets and configured essentials stay in the bag; materia, unused gear, crafting materials, housing, relic and Field Operation items move to storage. Usage-frequency promotion is category-gated. Player inventory is removed from planner candidate tiers for unsuitable items.
- **Tests & docs**: Added 14 `AdvisorIntelligenceTests`; updated `ARCHITECTURE.md`, `TESTING.md` and `CHANGELOG.md`.
- **Deferred**: curated GC Expert Delivery and Desynthesis catalogs; in-game verification of the new UI.

## [0.9.0-dev] - 2026-12-18

### Added (M9 — Advanced Intelligence: Advisories, Usage Tracking & Templates)
- **Extended Lumina Item Metadata** *(Implemented & Compiled)*: Added `IsEquippable` (`EquipSlotCategory.RowId > 0`), `DesynthLevel` (`Desynth`), and `AetherialReduce` to `ItemMetadata` and `LuminaMetadataService`.
- **Advisory Recommendation Engine** *(Implemented & Tested)*: Added `AdvisoryCategory`, `AdvisoryRecommendation`, and `AdvisoryService` generating manual-only suggestions for `Armoire`, `GlamourDresser`, `GrandCompanyExpertDelivery`, `DomanEnclave`, `CalamitySalvager`, `Desynthesis`, and `OwnershipReview` (excluding Equipped/Gearset/Off-Limits items from disposal turn-ins), surfaced with category filtering in `ReorganizationPlannerWindow` Tab 5.
- **Historical Usage & Retrieval Tracking** *(Implemented & Tested)*: Added `UsageTrackingService` and SQLite schema v6 (`item_usage_stats` via `IUsageStatsRepository`) tracking per-character scan counts, quantity deltas, and storage-to-player retrieval events (`Frequent`, `Occasional`, `Dormant`).
- **Event-Driven Usage Tracking & Balanced Retainer Assignment (SQLite v7)** *(Implemented & Tested)*:
  - Added SQLite schema v7 tables `item_usage_events`, `item_usage_daily_rollup`, and `retainer_role_configs` (per-character).
  - Captured `IGameInventory` (`ItemRemovedExplicit`, `ItemMovedExplicit`, `ItemChangedExplicit`) events in `Plugin.cs`, classifying `Consumed`, `CraftedWith`, `Sold`, `Withdrawn`, and `Deposited` while ignoring plugin-automated moves/sales.
  - Extended `UsageTrackingService` with `GetUsageScore`, `GetUsageProfile` (`LastUsedUtc`, `UsesPerWeek`, confidence-weighted scoring), retention pruning, enable/disable toggle, and clear-data support, feeding usage profiles into P1/P2/P8/P9 rules, `DispositionDecision` traces, and `LayoutOptimizationService` retrieval costs.
  - Extended `RetainerRoleConfig` with `SecondaryCategories`, `MaxCategoryShare` (default `0.60`), and `MinSecondaryShare`; enforced diversity caps and secondary slot reservations with soft-cap fallback warnings and pin overrides in `LayoutOptimizationService`, plus Lumina `ItemUICategory` picker and live planned-fill preview in `SettingsAndTemplatesWindow`.
- **Retainer Templates, Settings & JSON Import/Export** *(Implemented & Tested)*: Added `RetainerTemplateService` presets (`Balanced`, `CrafterGatherer`, `RaiderCombat`, `MarketSeller`) and validated `ConfigurationExportBundle` JSON export/import preserving `P0`/`P10` safeguards, exposed in `SettingsAndTemplatesWindow` (`/rmaid settings`).

## [0.8.0-dev] - 2026-12-18

### Added (M8 — NPC Selling Workflow)
- **NPC Sale Filtering & Double Confirmation** *(Implemented & Tested)*: `NpcSaleSettings`, `NpcSaleLineItem`, `NpcSaleCandidateService` (hard-blocking Off-Limits/`P0`, Equipped, Gearset, RetainerMarket, 0-gil/indisposable, unresolved ownership, missing-market tradable items, and non-PlayerInventory items; HQ and Rare items blocked by default with opt-in flags and explicit warnings), and `NpcSaleSession` resetting both Stage 1 (`IsReviewConfirmed`) and Stage 2 (`TypedConfirmation == "SELL"`) on any selection or list edit.
- **NPC Sale Execution State Machine & Immutable Audit Log** *(Implemented & Tested)*: `NpcSaleExecutionStateMachine` enforcing live slot/identity/quantity verification, gil delta accounting, timeout halting to `HaltedUncertain` without blind retries, and Emergency Stop, backed by SQLite schema v5 (`npc_sale_audit_log` via `INpcSaleAuditRepository`).
- **Dalamud Vendor Adapter & UI** *(Implemented, Awaiting In-Game Vendor Test)*: `DalamudVendorAdapter` (checking `Shop` + Player Inventory open windows and invoking `AgentInventoryContext.OpenForItemSlot` / custom vendor callback), `NpcSaleWindow` (`/rmaid sell` and `"Open NPC Sale Workflow"` in Planner Tab 4), and M7 status updated to verified in-game movement execution.

## [0.7.0-dev] - 2026-12-18

### Added (M7 — Automated Movement Execution State Machine)
- **Execution State Machine** *(Implemented & Tested)*: `ILiveMovementDriver`, `AutomatedExecutionSettings`, and `AutomatedExecutionStateMachine` enforcing explicit opt-in, per-operation preconditions, protected-item guards, Summoning Bell retainer wait states, pre/post live inventory verification, acknowledgement timeouts halting to `HaltedUncertain` without blind retries, SQLite journaling, and emergency stop.
- **Dalamud Movement Adapter** *(Implemented, Awaiting In-Game Verification)*: `DalamudMovementAdapter` isolating `ICondition` safety checks and `InventoryManager.MoveItemSlot` calls behind `ILiveMovementDriver`.
- **Automated Execution UI** *(Implemented, Awaiting In-Game Verification)*: `AutomatedExecutionWindow` (`/rmaid auto` and `Open Automated Mode` in `ReorganizationPlannerWindow`) with opt-in checkbox, red Emergency Stop button, reconciliation trigger, and live journal table.

- **Automated Retainer Opening & Game-Native Cache** *(Implemented & Tested in Core; Adapter Updated — Awaiting Live Retest)*:
  - Added `ItemFinderModule` cached inventory reading (`RetainerInventories`, `SaddleBagItemIds`, `PremiumSaddleBagItemIds`, `GlamourDresserItemIds`) to `DalamudInventoryAdapter`, `InventorySnapshotService`, and `DalamudOwnershipProbe` so unopened retainers, saddlebags, and glamour dresser items populate immediately while preserving richer SQLite attributes when unchanged.
  - Added `ILiveMovementDriver.EnsureRetainerOpen` and automated Summoning Bell navigation (`TargetSystem.InteractWithObject` -> `RetainerList` -> `Talk` -> `SelectString` -> `InventoryRetainer` / `InventoryRetainerLarge` -> close/switch) in `DalamudMovementAdapter` and `AutomatedExecutionStateMachine` so automated execution opens and switches retainers on its own.
  - Fixed `DalamudMovementAdapter.EnsureRetainerOpen` to wait for `InventoryRetainer` or `InventoryRetainerLarge` to be ready/visible (and click `"Entrust or withdraw items"` via `SelectString.FireCallbackInt(0)`) before returning `Ready`, added `ILiveMovementDriver.EnsureContainerWindowOpen` so Player Inventory (`Inventory`/`InventoryExpansion`/`InventoryLarge` via `AgentId.Inventory`) and Chocobo Saddlebag (`InventoryBuddy`/`InventoryBuddy2` via `AgentId.InventoryBuddy`) are opened automatically (and conflicting retainer/saddlebag windows closed) before interacting with them, enforced open-window guards in `TryIssueMove`, added live player bag free-space verification before retrieving from retainers, logged `MoveItemSlot` return codes, and increased default `RetainerSwitchTimeout` to 20s.

## [0.6.0-dev] - 2026-12-18

### Added (M6 — Simulation Backend, Execution Journal & Guided Manual Execution)
- **Simulation Backend & Invariant Verifier** *(Implemented & Tested)*: `SimulatedInventoryBackend` (enforcing Summoning Bell retainer access, capacity ceilings, stack consolidation merges, and fault injection) and `SimulationInvariantChecker` (quantity conservation, zero negative/zero quantities, protected-item immutability, unavailable-container immutability).
- **Persistent Execution Journal & Recovery** *(Implemented & Tested)*: SQLite schema v4 (`execution_runs`, `execution_journal_entries`), `PlanHasher`, and `ExecutionCoordinator` supporting simulation runs, interruption resumption, emergency stop cancellation, and post-crash state reconciliation (`ReadyToResume`, `Completed`, `StateDiverged_ReplanRequired`).
- **Guided Manual Execution UI** *(Implemented, Awaiting In-Game Verification)*: `GuidedExecutionWindow` (`/rmaid guided` and `Start Guided Mode` button in `ReorganizationPlannerWindow`) with live verification, step-by-step instructions, skip/cancel controls, and automatic active-run reload from SQLite.

- **Dry-Run Execution Simulator** *(Implemented & Tested)*: Added `DryRunSimulationSession` and `DryRunSimulatorWindow` (`/rmaid dryrun`, `/rmaid sim`, and `Dry-Run Simulate Plan` button in `ReorganizationPlannerWindow`) for step-by-step and full in-memory simulation with per-step `SimulationInvariantChecker` verification and before/after container comparison.

## [0.5.0-dev] - 2026-12-18

### Added (M5 — Interactive Reorganization Planner UI & Unified Build Output)
- **Unified Plugin Output**: Updated `RetainerMaid.Plugin.csproj` (`<OutputPath>bin\$(Configuration)\</OutputPath>`, version `0.5.0`) so both solution and project builds update `src\RetainerMaid.Plugin\bin\Debug\RetainerMaid.dll`.
- **Reorganization Planner UI (`ReorganizationPlannerWindow`)** *(Implemented, Awaiting In-Game Verification)*:
  - Tab 1 — **Planned Layout**: container capacity progress bars, search filter, `[LOCKED]`/`[PIN]` indicators, drag-and-drop pinning onto container headers, and right-click pin/clear-pin menu.
  - Tab 2 — **Original Layout**: read-only color-coded initial snapshot.
  - Tab 3 — **Diff**: container capacity deltas and item movement/consolidation diffs.
  - Tab 4 — **NPC Sale Review**: read-only sale candidate review with `Exclude` action (execution disabled pending M8).
  - Tab 5 — **Advisory Actions**: Armoire, Glamour Dresser, Commodities, and Ownership review items separated from automated operations.
  - Tab 6 — **Execution Summary**: inline validation errors/warnings, MoveGraph wave operations preview, and Recalculate/Reset Pins controls.
- **Commands & Navigation**: Added `"Open Reorganization Planner"` button to `DashboardWindow` and `/rmaid plan` command shortcut.

## [0.4.0-dev] - 2026-12-18

### Added (M4 — Layout Optimization, MoveGraph & Feasibility Validation)
- **Planning** *(Implemented & Tested)*: `PlanningSettings`, `RetainerRoleConfig`, storage tiers (`Tier0`..`Tier2`), `LayoutOptimizationService` (inertia-weighted assignment, stack consolidation, paid-to-free retainer fallback, unavailable retainer exclusion, capacity enforcement).
- **MoveGraph** *(Implemented & Tested)*: `MoveGraphService` with wave-ordered scheduling, `PlayerInventory` staging-space decomposition (`StageToPlayer` -> `DepositFromPlayer`), retainer visit tracking, peak staging calculation, and deadlock/insufficient-staging detection.
- **Validation** *(Implemented & Tested)*: `PlanValidationService` independently verifying protected items, container availability/mutability, DAG acyclicity, intermediate and final capacities, quantity conservation, and freshness warnings.
- **Synthetic Fixtures & Tests**: 8 new tests covering inertia, consolidation, lapsed retainers, full containers, cross-retainer staging, wave-0 staging relief, infeasible full-inventory plans, and validator rejection of malformed/cyclic graphs.

## [0.3.0-dev] - 2026-12-18

### Added (M3 — Business Rules & Disposition Engine)
- **Rules Configuration & Overrides** *(Implemented & Tested)*: `RuleSettings`, sandboxed `CustomRuleDefinition`, `RuleConfigurationSerializer` (JSON export/import refusing to disable `p0.protected` or `p10.unknown`), `UserItemOverride`, and SQLite schema v3 `item_overrides` table.
- **Classification Engine** *(Implemented & Tested)*: `IRuleEvaluator`, ordered non-exclusive rules `P0`–`P10` (`ProtectedRuleEvaluator` through `UnknownItemRuleEvaluator`), `CustomRuleEvaluator`, and `ClassificationService` producing tags, confidence, and explanation traces.
- **Disposition Engine** *(Implemented & Tested)*: `DispositionService` separating classification from disposition, enforcing `P0` protection and `P10` unknown safeguards against NPC sale recommendations.
- **Dashboard UI** *(Updated)*: Added Disposition summary counts, Disposition column, right-click Off-Limits/Clear Override context menu, and full Rule Trace hover tooltips.

## [0.2.0-dev] - 2026-12-18

### Added (M2 — Metadata, Ownership & Market Intelligence)
- **Metadata** *(Implemented, Compiles cleanly)*: `ItemMetadata`, `IMetadataService`, and `LuminaMetadataService` enriching items with categories, vendor prices, rarity, tradability, recipe flags, and Armoire (`Cabinet`) eligibility.
- **Market Data** *(Implemented & Tested)*: `UniversalisClient` (batched up to 100 IDs, client-side rate limiting, exponential backoff retries, zero-price treated as `Missing`), `MarketDataService` (Home World + optional Data Center fallback, velocity-aware 6h/24h TTLs), and SQLite `market_prices` table (schema migration v2).
- **Ownership & Duplicate Detection** *(Core Implemented & Tested; Probe Awaiting In-Game Verification)*: `OwnershipService` + `DalamudOwnershipProbe` covering equipped items, gearsets (`RaptureGearsetModule`), Armoire (`Cabinet`), Glamour Dresser (`MirageManager` + SQLite `ownership_cache`), collectible unlocks (`UIState` / `PlayerState`), and cross-container duplicate detection including cached/unavailable retainers.
- **Dashboard UI** *(Updated)*: Added async "Fetch Market Prices" button, probe status indicators, category/vendor/market/velocity/ownership columns, and detailed hover tooltips.

## [0.1.0-dev] - 2026-12-18

### Added (M1 — Read-Only Inventory Foundation)
- **Research & Architecture Docs**: `TECHNICAL_RESEARCH.md`, `API_VERIFICATION.md`, `ARCHITECTURE.md`, `IMPLEMENTATION_PLAN.md`, `TESTING.md`, `CHANGELOG.md`.
- **Solution Layout**: `RetainerMaid.sln`, `RetainerMaid.Core` (`net10.0`), `RetainerMaid.Plugin` (`Dalamud.NET.Sdk/15.0.0`, `net10.0-windows`), `RetainerMaid.Core.Tests` (`net10.0`).
- **Core Domain & Services** *(Implemented & Tested — 11/11 xUnit tests passing)*:
  - Container & item stack models (`ContainerDescriptor`, `ContainerSnapshot`, `ItemStack`, `ContainerType`, `ContainerAccess`, `ContainerCapabilities`, `SnapshotFreshness`).
  - Deterministic item identity & stack compatibility (`InventoryIdentityService`).
  - Freshness calculation (`SnapshotFreshnessCalculator`).
  - Per-character SQLite persistence (`SqliteSnapshotRepository`).
  - Live-vs-cached snapshot coordinator (`InventorySnapshotService`).
- **Dalamud Plugin & UI** *(Implemented, Compiles cleanly against Dalamud SDK 15.0.0, Awaiting In-Game Verification)*:
  - `DalamudInventoryAdapter` reading `InventoryManager` and `RetainerManager`.
  - `LuminaItemNameResolver` reading `Lumina.Excel.Sheets.Item`.
  - Read-only `DashboardWindow` (`/rmaid`, `/retainermaid`).
