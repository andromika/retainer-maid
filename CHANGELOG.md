# Changelog

All notable changes to Retainer Maid are documented in this file.

Status classifications follow: `Implemented`, `Tested`, `Partially implemented`, `Not implemented`, `Unsupported`, `Awaiting technical verification`.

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
