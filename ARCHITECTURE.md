# System Architecture

Last Updated: 2026-12-18  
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
| Intelligence (categorized advisories & usage tracking) | `RetainerMaid.Core/Intelligence` + `SqliteSnapshotRepository` (v6) | **Implemented & Tested** (`AdvisoryService`, `UsageTrackingService`, SQLite `item_usage_stats`) |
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
