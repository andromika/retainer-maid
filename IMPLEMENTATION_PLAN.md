# Implementation Plan

Last Updated: 2026-12-18  
Source Specification: [design-doc.md](design-doc.md) §17

## Smallest Useful First Deliverable (M1)

A compilable, loadable Dalamud API 15 **read-only inventory scanner and dashboard** (`/rmaid`) that:
1. Discovers player inventory (`Inventory1..4`), Armoury Chest (`Armory*`), Equipped (`EquippedItems`), Saddlebags (`SaddleBag1..2`, `PremiumSaddleBag1..2` when loaded), and Retainers (`RetainerManager` + `RetainerPage1..7` / `RetainerMarket` when active at a Summoning Bell).
2. Explicitly marks Glamour Dresser, Armoire, FC Chest, and Housing storage as `Unknown` / not yet supported rather than hiding them or faking data.
3. Persists snapshots per character `ContentId` in SQLite without ever overwriting closed/unavailable retainers' cached snapshots.
4. Displays container freshness (`Fresh`, `Cached`, `Stale`, `Unknown`), capacity, and searchable item listings with Lumina item names in ImGui.

---

## Milestone Roadmap

### Implementation Heads-Up — ID-Free Inventory Heuristics
- `Core/InventoryHeuristicEngine/` currently contains the standalone heuristic engine and its default/schema JSON ruleset. Wire this into the plugin as soon as the needed integration points are available: add safe default/user ruleset loading and export/reload; hydrate its metadata from Lumina and live game state without hardcoded static Item IDs; request Universalis metrics asynchronously; build its storage profile from the scanner; then connect its assignments and hard-lock safety checks to organizer planning and the double-confirmed NPC sale flow.
- Preserve `HardLocked` items from all auto-sell/discard paths, and keep Lumina pre-indexing lightweight on the framework thread. The ruleset is an additive classification/appraisal layer alongside existing services until integrated; do not silently replace existing disposition or planning behavior before parity and safety checks are established.
- Track integration and tests against the original request: 113 native UI category mappings, 26 split rules, cascade `2 > 3 > 4 > 8 > 9 > 10`, premium saddlebag routing, occupancy spillover, and pre-expiry pullbacks for paid retainers.

### M1 — Read-Only Inventory Foundation *(Current Milestone)*
- **Deliverables**: Solution structure (`Core`, `Plugin`, `Core.Tests`), container/snapshot/identity domain models, SQLite persistence (`SqliteSnapshotRepository`), `InventorySnapshotService`, `DalamudInventoryAdapter`, `LuminaItemNameResolver`, read-only `DashboardWindow`, unit & SQLite tests.
- **Acceptance Criteria**:
  - Solution builds cleanly for `net10.0` / `net10.0-windows` (`Dalamud.NET.Sdk/15.0.0`).
  - All Core & SQLite tests pass.
  - Closed or lapsed retainers preserve cached items across scans.
  - In-game verification passes on live client (logged-in scan, retainer bell open/close cycle, plugin reload from SQLite).

### M2 — Metadata, Ownership & Market Intelligence
- **Deliverables**: Full `MetadataService` (Lumina `Item`, `ItemUICategory`, `ItemSearchCategory`, `Cabinet`, `Recipe`, `ItemAction`), batched Universalis v2 HTTP client with rate limiting & SQLite price cache, `OwnershipService` (gearsets via `RaptureGearsetModule`, Armoire via `Cabinet`, Glamour Dresser via `MirageManager` / `AgentMiragePrismPrismBox`, unlocks via `UIState`/`PlayerState`), duplicate detection, Inventory Report window.
- **Acceptance Criteria**:
  - Every indexed item receives metadata; missing prices stay `Missing` (never `0` gil).
  - Ownership checks report source and confidence.
  - Batched Universalis client respects rate limits and handles offline/HTTP errors via backoff.

### M3 — Business Rules & Disposition Engine
- **Deliverables**: `IRuleEvaluator`, ordered non-exclusive rules (`P0`–`P10`), tag-based classification, `DispositionService`, explanation traces, user overrides & pin lists persisted in SQLite, JSON rule config import/export.
- **Acceptance Criteria**:
  - Every classified item carries an explanation trace.
  - `P0` protected items and `P10` unknown items cannot enter NPC sale or automatic move recommendations.

### M4 — Layout Optimization & MoveGraph
- **Deliverables**: Retainer tier model (`Tier 0`..`Tier 2`), configurable compartment roles, capacity & stack consolidation solver, inertia-weighted assignment, `MoveGraphService` with staging-space calculation and feasibility validator.
- **Acceptance Criteria**:
  - Generates valid layouts respecting capacities and unavailable retainers.
  - Detects and rejects infeasible / deadlocked transfer plans.
  - Tested against synthetic full-inventory and lapsed-retainer fixtures.

### M5 — Interactive Reorganization Planner UI
- **Deliverables**: Planned Layout, Original Layout, Diff View, Drag-and-Drop overrides, Search/Filter, Execution Summary tab.
- **Acceptance Criteria**:
  - Drag-and-drop edits update capacity live and survive recalculation where pinned.
  - Diff view accurately reflects all logical/physical changes.

### M6 — Simulation Backend & Guided Manual Execution
- **Deliverables**: Fake in-memory inventory backend simulating complete MoveGraphs, invariant verification suite (no duplication, no loss, no protected moves, crash recovery), step-by-step Guided Mode UI, persistent execution journal.
- **Acceptance Criteria**:
  - 100% of simulation invariant & crash-recovery tests pass before any automated execution code is written.

### M7 — Automated Movement Execution *(Only after M6 simulation passes)*
- **Deliverables**: Verified `InventoryManager.MoveItemSlot` / `SplitItem` adapter, execution task state machine, live pre/post verification, emergency stop, crash reconciliation.
- **Acceptance Criteria**:
  - Zero unverified operations; emergency stop halts at safe boundary; interrupted runs reconcile cleanly.

### M8 — NPC Selling Workflow *(Separate feature after M7)*
- **Deliverables**: NPC sale candidate filter, review window, double confirmation (`SELL`), live item verification, vendor adapter, immutable audit log.
- **Acceptance Criteria**:
  - Any edit to sale list resets both confirmation stages; protected/HQ/uncertain items blocked by default.

### M9 — Advanced Intelligence
- **Deliverables**: Advisory actions (Armoire, Glamour Dresser, GC Expert Delivery, Doman Enclave, Calamity Salvager), usage tracking, templates.
