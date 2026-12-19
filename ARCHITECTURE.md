# System Architecture

Last Updated: 2026-12-19  
Reference Specification: [design-doc.md](design-doc.md)

## 1. Solution Structure

```text
RetainerMaid.sln
├── src/
│   ├── RetainerMaid.Core/              # Pure .NET 10 library (NO Dalamud / FFXIVClientStructs / ImGui deps)
│   │   ├── Configuration/              # Settings & freshness thresholds
│   │   ├── Inventory/                  # Container model, item identity, discovery interfaces, snapshot service
│   │   ├── Logging/                    # ILogSink abstraction
│   │   └── Persistence/                # SQLite repository & schema migrations
│   └── RetainerMaid.Plugin/            # Dalamud API 15 adapter, Lumina/FFXIVClientStructs bridges, ImGui UI
│       ├── Services/                   # Unsafe FFXIVClientStructs & Dalamud service adapters
│       ├── UI/                         # WindowSystem & DashboardWindow
│       ├── Plugin.cs                   # IDalamudPlugin composition root
│       └── RetainerMaid.json           # Dalamud plugin manifest
└── tests/
    └── RetainerMaid.Core.Tests/        # xUnit unit & SQLite persistence tests
```

## 2. Module Status Matrix

| Logical Module (`design-doc.md`) | Location | Current Status |
|---|---|---|
| Inventory (models, identity, discovery, snapshots, freshness) | `RetainerMaid.Core/Inventory` + `Plugin/Services/DalamudInventoryAdapter` | **Implemented & Tested** (Core) / **Implemented, Awaiting In-Game Test** (Adapter) |
| Persistence (per-character SQLite snapshots & metadata) | `RetainerMaid.Core/Persistence` | **Implemented & Tested** |
| Configuration (freshness, rules, retainer templates & JSON bundles) | `RetainerMaid.Core/Configuration` | **Implemented & Tested** (Presets, thresholds, validated bundle import/export) |
| Intelligence (player-facing Advisor, aggregation, destructive safety, usage tracking) | `RetainerMaid.Core/Intelligence` + `SqliteSnapshotRepository` (v9) | **Implemented & Tested** (`AdvisoryService`, `AdvisoryAggregationService`, `DestructiveActionSafetyService`, `UsageTrackingService`) |
| Storage groups & protection catalog | `RetainerMaid.Core/Planning/StorageGroupResolver.cs`, `Ownership/ProtectionCatalog.cs`, `Ownership/ReacquisitionModels.cs` | **Implemented & Tested** |
| Logging (`ILogSink` / `DalamudLogSink`) | `RetainerMaid.Core/Logging` + `Plugin/Services` | **Implemented** |
| UI (Dashboard, Planner, Dry-Run, Guided, Automated, NPC Sale, Settings) | `Plugin/UI/*Window` | **Implemented (M9)** (Full Planner, Execution, NPC Sale & Settings/Templates windows) |
| Metadata (Lumina sheet enrichment) | `RetainerMaid.Core/Metadata` + `Plugin/Services/LuminaMetadataService` | **Implemented** (Compiles cleanly; awaiting in-game Lumina load check) |
| Market Data (Universalis v2 client & SQLite cache) | `RetainerMaid.Core/MarketData` + `Persistence` | **Implemented & Tested** (HTTP unit tests + SQLite cache tests; live Universalis network test pending) |
| Ownership (unlocks, Armoire, Glamour Dresser, gearsets, duplicates) | `RetainerMaid.Core/Ownership` + `Plugin/Services/DalamudOwnershipProbe` | **Implemented & Tested** (Core logic & cache tests) / **Awaiting In-Game Verification** (Probe) |
| Classification (ordered non-exclusive rules P0–P10 + custom rules) | `RetainerMaid.Core/Classification` + `Configuration/RuleSettings` | **Implemented & Tested** |
| Disposition (explainable recommendations + overrides) | `RetainerMaid.Core/Disposition` + `Persistence/item_overrides` | **Implemented & Tested** |
| Planning (layout optimizer, MoveGraph, staging) | `RetainerMaid.Core/Planning` | **Implemented & Tested** |
| Validation (safety & feasibility checks) | `RetainerMaid.Core/Validation` | **Implemented & Tested** |
| Execution (simulation, journal, guided, automated movement, NPC selling) | `RetainerMaid.Core/Execution` + `Plugin/Services/DalamudMovementAdapter` + `DalamudVendorAdapter` | **Implemented & Tested** (Core state machines & simulation; M7 movement verified in-game) / **Awaiting In-Game Vendor Verification** (`DalamudVendorAdapter`) |

## 3. Architectural Boundaries

1. **Zero Dalamud Leakage into Core**: `RetainerMaid.Core.csproj` has no reference to `Dalamud.dll`, `FFXIVClientStructs.dll`, `Lumina*.dll`, or `Dalamud.Bindings.ImGui.dll`. All game interactions cross explicit interfaces (`IInventoryDiscoveryService`, `IItemMetadataLookup`, `ILogSink`).
2. **Unsafe Isolation**: All `unsafe` pointer dereferencing (`InventoryManager*`, `InventoryContainer*`, `InventoryItem*`, `RetainerManager*`) lives exclusively inside `RetainerMaid.Plugin/Services/DalamudInventoryAdapter.cs`.
3. **Read-Only Safety Invariant**: `InventorySnapshotService` only overwrites a container's persisted items when `descriptor.CanReadLive == true` **and** `CaptureLiveSnapshot(...)` returns a non-null live capture. Unopened retainers, unloaded saddlebags, and lapsed paid retainers always retain their last persisted SQLite snapshot and display `Cached` or `Stale` freshness.

## 3.1 Advisor, Storage Groups and Destructive-Action Safety (2026-12-19)

- **Advisor presentation model**: `AdvisoryRecommendation` carries a one-word `SuggestedAction` (`Relocate`, `Consolidate`, `Sell`, `Donate`, `Store`, `Review`), a plain-language `Reason` / `PlayerDescription`, affected stack references (`AdvisoryAffectedStack`), `StorageGroup`, calculated slot impact and an optional `DiagnosticExplanation`. `AdvisoryAggregationService` groups recommendations by category, action, storage group and destination, so unrelated items are never combined merely because they share an action verb. `AdvisorWindow` restores the horizontal `[Item] [Location] → [Destination]` card row, collapsible affected-item lists, the baseline filter/group labels and group-level `Open Organizer Cabinet` action. Single-item cards use `Locate` with the exact `SlotKey`; technical diagnostics are logged only and never rendered in the Advisor UI.
- **Slot impact rules**: Relocation reports slots freed in the source container and slots consumed in the destination (total capacity is unchanged). Consolidation reports real remaining slots after merging compatible stacks (`ceil(totalQuantity / maxStack)`). Unavailable or unknown impact shows `Slot impact unavailable` instead of a fabricated number.
- **Storage group resolution**: `StorageGroupResolver` is the single authority mapping an item to `Battle Totems`, `Materia`, `Crafting Metals`, `Lumber`, `Cloth & Leather`, `Reagents`, `Ingredients`, `Housing & Furniture`, `Gear & Glamour`, `Relic Materials`, `Field Operation Materials`, `Seasonal Items`, `Market Staging`, `Consumables`, or `Miscellaneous`. Resolution order: item-ID override (`PlanningSettings.StorageGroups.ItemOverrides`) → built-in verified catalog/metadata rules → Lumina UI category mapping → Lumina search category mapping → `Miscellaneous`. Classification, layout optimization, retainer role matching, Advisor aggregation and player-inventory policy all call this resolver.
- **Retainer-aware organization**: `RetainerRoleConfig` now includes `PreferredStorageGroups` and `SecondaryStorageGroups` (persisted in SQLite schema v9 and the JSON configuration bundle). `LayoutOptimizationService` scores role group matches, keeps items with the same group together, and `IsInertiaSatisfied()` is category-aware: an item in the right tier but in a role that does not prefer its group is relocated. Advisor relocation and consolidation cards are generated from the optimizer's plan, so destinations always agree. `OrganizationMode.UserDefined` is the default; `OrganizationMode.MaidManaged` lets `MaidManagedOrganizationService` fill only roles with no explicit preferences and never overwrites user assignments.
- **Destructive-action safety**: `DestructiveActionSafetyService` is the single preflight shared by Advisor destructive recommendations and `NpcSaleCandidateService`. Order: protection (P0/user/equipped/gearset/special catalog/Field Operation gear) → eligibility → Armoire and Glamour Dresser ownership (verified stored / verified not stored / unknown or stale) → reacquisition difficulty. Unknown, cached or otherwise unverified ownership and unknown reacquisition block disposal and produce a `Review` recommendation. Only `ReacquisitionSettings.VerifiedEasyItemIds` count as verified easy; unknown methods never default to easy.
- **Protection catalog**: `ProtectionCatalog` preserves by curated name family: Cassie's Earrings, Bozjan Earrings, the promotional pre-order earrings (Menphina/Azeyma/Nophica/Althyk/Nymeia), Neophyte Ring, and Field Operation gear (`Elemental`, `Eureka`, `Bozjan`, `Law's Order`, `Augmented Law's Order`, `Occult Crescent`, `Phantom`). No unverified ItemIds are hard-coded; exact ItemIds can be added through `ProtectedItemSettings`. Field Operation gear is blocked from destructive actions but can still be relocated.
- **Player inventory policy**: `PlayerInventoryPolicy` keeps the normal bag for quick-access consumables, tokens/tickets, and user essentials (`RuleSettings.EssentialItemIds` / `ImmediatelyUsefulItemIds`). Materia, gear, crafting materials, housing, Field Operation and relic materials are excluded; usage-frequency promotion is category-gated so frequency alone never makes gear or materia pocket items. The planner removes the player bag from candidate tiers for unsuitable items.
- **Deferred actions**: Grand Company Expert Delivery and Desynthesis do not generate recommendations until a curated item-value catalog exists. `DestructiveActionSafetyService` returns `UnsupportedAction` for both.
- **Schema v9**: `retainer_role_configs` gains `preferred_groups_json` and `secondary_groups_json`.

## 4. Item Identity Model

Implemented in `InventoryIdentityService`:

- **Stackable items** (`maxStackSize > 1`, `SpiritbondOrCollectability == 0`, `GlamourId == 0`, `CrafterContentId == 0`, no materia, no dyes, not `Relic`, not `Collectable`):
  `stack:{ItemId}:{0|1 (HQ)}`
- **Unique / modified / non-stackable items**:
  `inst:{ItemId}:{0|1}:sb{Spiritbond}:c{Condition}:g{GlamourId}:cr{CrafterContentId}:f{Flags}:m{MateriaPairs}:d{Stains}`

Two equipment pieces with the same `ItemId` never share an identity key if their materia, stains, glamour, spiritbond, condition, flags, or crafter signature differ.

## 5. SQLite Persistence Schema (v1)

Stored per installation in `<PluginConfigDir>/retainer-maid.db` with `WAL` mode and `PRAGMA foreign_keys = ON`, partitioned by character `ContentId` (`ulong`):

- `schema_migrations(version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL)`
- `characters(content_id INTEGER PRIMARY KEY, name TEXT NOT NULL, home_world TEXT NOT NULL, last_seen_utc TEXT NOT NULL)`
- `containers(character_content_id INTEGER, container_id TEXT, display_name TEXT, container_type INTEGER, capacity INTEGER, is_available INTEGER, access_mode INTEGER, capabilities INTEGER, retainer_id INTEGER NULL, is_paid_retainer INTEGER NULL, captured_at_utc TEXT NULL, PRIMARY KEY (character_content_id, container_id))`
- `item_stacks(character_content_id INTEGER, container_id TEXT, sub_container_key TEXT, slot_index INTEGER, item_id INTEGER, quantity INTEGER, is_hq INTEGER, spiritbond INTEGER, condition INTEGER, materia_ids_json TEXT, materia_grades_json TEXT, stain_ids_json TEXT, glamour_id INTEGER, crafter_content_id INTEGER, flags INTEGER, identity_key TEXT, captured_at_utc TEXT, PRIMARY KEY (character_content_id, container_id, sub_container_key, slot_index))`
