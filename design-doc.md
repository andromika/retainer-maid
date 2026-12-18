FFXIV Inventory Organizer
Unified Technical Design Document

Document Version: 1.0
Status: Proposed — Ready for Technical Validation
Target Platform: Final Fantasy XIV / Dalamud
Language: C# / .NET
UI Framework: Dalamud ImGui / ImRaii
Persistence: SQLite
Market Data: Universalis API v2
Primary Objective: Intelligent inventory organization, optimization, and safe execution.
1. Executive Summary
1.1 Problem Statement

Long-term Final Fantasy XIV players accumulate thousands of heterogeneous items across numerous storage locations.

These include:

    Player inventory.
    Armoury Chest.
    Chocobo Saddlebag.
    Retainers.
    Glamour Dresser.
    Armoire.
    Free Company Chest.
    Housing storage.
    Market listings.
    Collectibles, currencies, and special storage.

The native game interface offers limited cross-container visibility and no comprehensive inventory organization system.

Players must manually inspect retainers, remember where items are stored, evaluate market prices, identify redundant collectibles, and decide which items should be retained, sold, consolidated, or discarded.

This becomes increasingly difficult as inventories grow.
1.2 Project Goal

Build a comprehensive Dalamud plugin that:

    Discovers and indexes every accessible inventory container.
    Maintains persistent, per-character inventory snapshots.
    Enriches items using Lumina metadata, ownership information, and Universalis market data.
    Classifies items through an extensible, configurable Business Rules Engine.
    Determines the appropriate disposition of every item.
    Generates an optimized storage layout across available containers.
    Provides an interactive drag-and-drop reorganization planner.
    Presents a complete Original vs. Planned comparison.
    Generates a safe, executable sequence of inventory operations.
    Supports guided manual execution and, where permitted, automated execution.
    Provides a separately confirmed NPC-selling workflow.
    Maintains an audit trail and supports recovery after interruptions.

The plugin should function as an intelligent inventory management assistant rather than simply an automatic item sorter.
1.3 Core Design Philosophy

The system must follow five principles:

Safety first: Never sacrifice item safety for organizational convenience.

Explainability: Every classification, recommendation, and proposed operation must have an understandable reason.

User control: The user can override any classification or destination, pin items, and manually edit the proposed layout.

Optimization: Minimize physical item movements, retainer visits, retrieval difficulty, and unnecessary storage fragmentation.

Incremental intelligence: The system should become more useful as it collects inventory history, usage patterns, and user preferences.
2. Scope and Functional Boundaries
2.1 In Scope

    Inventory discovery and indexing.
    Cross-container inventory snapshots.
    Item metadata enrichment.
    Universalis price and market velocity integration.
    Collectible and ownership detection.
    Extensible classification rules.
    Item disposition recommendations.
    Retainer compartment planning.
    Capacity-aware layout optimization.
    Stack consolidation planning.
    Interactive inventory visualization.
    Drag-and-drop reorganization.
    NPC selling recommendations and execution.
    Inventory movement execution.
    Execution verification and recovery.
    Advisory actions for inaccessible or restricted storage.
    Per-character configuration and persistence.

2.2 Non-Goals for Initial Release

The following should not be part of the initial implementation:

    Automatic Market Board listing.
    Automatic Market Board price undercutting.
    Autonomous crafting or gathering.
    Autonomous quest progression.
    Automatic desynthesis.
    Automatic Grand Company Expert Delivery.
    Automatic Glamour Dresser or Armoire manipulation.
    Automatic housing inventory manipulation.
    Automatic actions involving Free Company shared storage.

These may eventually become separate capabilities, but the first release should concentrate on reliable inventory intelligence and organization.
2.3 Operating Modes

The architecture must support three operating modes.
Mode	Capabilities
Analysis Mode	Scanning, classification, prices, ownership, recommendations
Guided Mode	Complete plan generation with step-by-step user-directed operations
Automated Mode	Approved, validated inventory operations through supported game interactions

Automated Mode must be separately configurable and must comply with applicable Dalamud distribution requirements and game rules.

The architecture must not assume that distributing automation separately automatically makes it permissible.
3. Technical Research and Platform Constraints

Before implementing game-specific functionality, the development agent must inspect the current Dalamud SDK, FFXIVClientStructs, Lumina, and relevant existing open-source plugin implementations.

Prior-art projects worth examining include:

    Allagan Tools / InventoryTools: inventory snapshots, storage discovery, filtering, and IPC.
    AutoRetainer: retainer interaction patterns and task sequencing.
    Artisan: inventory-related interaction and automation patterns.
    BladUI: modern Dalamud UI patterns.
    PriceInsight and similar Universalis integrations.

Prior art is reference material, not an API contract. Implementations must be independently validated against the current game version.
3.1 Important Platform Constraints

The architecture must account for the following constraints, verifying their current implementation details during development.
Retainer access

Retainer inventory is not assumed to be remotely readable or mutable while a retainer is unopened.

The plugin must:

    Maintain previously captured snapshots.
    Mark cached information with capture timestamps.
    Refresh snapshots when retainers are accessed.
    Validate the current inventory before executing operations.
    Treat unavailable retainers as read-only.

Cross-retainer transfers

Cross-retainer movement must account for the player's inventory acting as an intermediate staging area.

The planner must calculate:

    Available player inventory slots.
    Required staging capacity.
    Transfer batch sizes.
    Temporary storage requirements.
    Whether the operation sequence is executable.

Paid retainers

The system must distinguish:

    Permanently available free retainers.
    Currently available paid retainers.
    Paid retainers whose availability has lapsed.

Unavailable retainers must never receive planned incoming or outgoing operations.

Their cached contents remain visible for ownership detection and inventory awareness.
Glamour Dresser and Armoire

These systems have different access and mutation constraints.

The plugin should support:

    Ownership awareness.
    Duplicate detection.
    Storage eligibility recommendations.
    Advisory migration workflows.

Direct manipulation must not be assumed possible.
Server validation

Inventory operations must be validated against live game state.

The system must never assume that an issued client action succeeded.

Every operation requires post-action verification.
4. Inventory Storage Architecture
4.1 Container Matrix

The following is the logical storage model. Exact container identifiers, capacities, access methods, and mutability must be verified against the current game version.
Container	Logical capacity	Access model	Planner role
Player inventory	140	Live	Immediate-use and staging
Armoury Chest	Category-dependent	Live	Equipment storage
Free Saddlebag	70	Live/cached	Secondary storage
Premium Saddlebag	Additional 70	Live/cached	Secondary storage
Free Retainers 1–2	175 each	Bell/cached	High-priority compartments
Paid Retainers 3–10	175 each	Bell/cached	Long-term compartments
Retainer market listings	20 per retainer	Read-only	Ownership accounting
Glamour Dresser	800 base slots	Cached/access-dependent	Ownership and advisory
Armoire	Eligibility-dependent	Game-state access	Ownership and migration
Free Company Chest	Permission-dependent	Cached	Awareness only
Housing storage	Estate-dependent	Cached	Awareness and advisory
Crystals	System-managed	Live	Excluded
Currency	System-managed	Live	Excluded
Key items	System-managed	Live	Excluded

Important: The table describes the logical design, not a guarantee that every container can be queried or modified through the same API.
4.2 Container Capabilities

Each container must expose capabilities through a common abstraction.

Example:
csharp

public interface IInventoryContainer
{
    string ContainerId { get; }

    ContainerType Type { get; }

    int Capacity { get; }

    ContainerAccess Access { get; }

    ContainerCapabilities Capabilities { get; }

    ContainerSnapshot? GetSnapshot();

    bool CanReadLive { get; }

    bool CanMoveItems { get; }

    bool IsAvailable { get; }
}

Capabilities should include:

    Read live.
    Read cached.
    Move items into.
    Move items out.
    Stack consolidation.
    NPC selling.
    Shared ownership.
    Permission restrictions.

This prevents the planner from assuming all storage containers behave identically.
5. System Architecture
5.1 High-Level Architecture

The application must be divided into independent layers.
text

┌──────────────────────────────────────────────┐
│                  UI LAYER                    │
│                                              │
│ Dashboard / Reports / Reorg Planner          │
│ Original / Planned / Diff                    │
│ Sell Review / Advisory / Settings            │
└──────────────────────┬───────────────────────┘
                       │
┌──────────────────────▼───────────────────────┐
│             PLANNING LAYER                   │
│                                              │
│ Layout Optimizer                             │
│ Compartment Assignment                       │
│ Stack Consolidation                          │
│ Move Operation Generator                     │
│ Execution Feasibility Validation             │
└──────────────────────┬───────────────────────┘
                       │
┌──────────────────────▼───────────────────────┐
│             DECISION LAYER                   │
│                                              │
│ Classification Engine                        │
│ Disposition Engine                            │
│ Business Rules                                │
│ User Overrides                                │
│ Explanation Traces                            │
└──────────────────────┬───────────────────────┘
                       │
┌──────────────────────▼───────────────────────┐
│               DATA LAYER                     │
│                                              │
│ Inventory Snapshots                           │
│ Lumina Metadata                               │
│ Ownership Service                             │
│ Universalis Price Service                     │
│ SQLite Persistence                            │
└──────────────────────┬───────────────────────┘
                       │
┌──────────────────────▼───────────────────────┐
│             EXECUTION LAYER                  │
│                                              │
│ Task Runner                                   │
│ Inventory Driver                              │
│ Retainer Driver                               │
│ Vendor Driver                                 │
│ Verification / Journal / Recovery             │
└──────────────────────────────────────────────┘

The Execution Layer must never independently decide what an item should be classified as or where it belongs.

It receives an approved, validated execution plan from the Planning Layer.
5.2 Core Services

Recommended services:
Service	Responsibility
InventoryDiscoveryService	Discover accessible containers
InventorySnapshotService	Capture and maintain snapshots
InventoryIdentityService	Identify item instances and stacks
MetadataService	Retrieve Lumina item metadata
OwnershipService	Determine ownership and unlock status
MarketDataService	Universalis integration
ClassificationService	Apply business rules
DispositionService	Recommend actions
LayoutOptimizationService	Generate target layouts
MoveGraphService	Generate executable operation plans
ValidationService	Validate safety and constraints
ExecutionService	Execute approved operations
ExecutionJournalService	Persist operation history
AdvisoryService	Generate manual recommendations
ConfigurationService	Manage settings and overrides

Each service should have a defined interface and independently testable behavior.
6. Data Layer and Snapshot Architecture
6.1 Snapshot Model

Each inventory observation must be persisted per character.

Suggested model:
csharp

public sealed class ItemStack
{
    public string ContainerId { get; set; }

    public int SlotIndex { get; set; }

    public uint ItemId { get; set; }

    public int Quantity { get; set; }

    public bool IsHq { get; set; }

    public int Spiritbond { get; set; }

    public int Condition { get; set; }

    public uint[] MateriaIds { get; set; }

    public uint[] StainIds { get; set; }

    public ItemFlags Flags { get; set; }

    public DateTime CapturedAtUtc { get; set; }
}

The actual implementation should include any additional instance-specific attributes required to distinguish non-stackable items safely.
6.2 Item Identity

Stackable items:
text

(ItemId, IsHQ)

Unique equipment requires a stronger identity model.

Possible attributes:

    Item ID.
    HQ status.
    Materia configuration.
    Dye configuration.
    Spiritbond.
    Condition.
    Unique instance identifier, where available.

Two pieces of equipment with identical item IDs must never be treated as interchangeable if their modifications or other relevant instance attributes differ.
6.3 Snapshot Freshness

Every container must have an independent freshness state.
State	Meaning
Fresh	Recently verified against live inventory
Cached	Previously scanned, not currently verified
Stale	Older than the configured freshness threshold
Unknown	Never scanned or incomplete information

Suggested default:

    Frequently accessed containers: refresh on inventory events.
    Retainers: refresh on access.
    Cached retainers: configurable freshness threshold, initially 24 hours.
    Glamour and housing information: refresh through supported access mechanisms.

Freshness requirements depend on the operation:
Operation	Required state
General inventory report	Cached allowed
Classification	Cached allowed, with uncertainty
Layout recommendation	Cached allowed, warnings required
Final execution	Live verification of all affected containers
NPC selling	Live verification of every item immediately before sale

A stale snapshot must never silently become an execution authority.
6.4 Persistent Storage

Use SQLite for:

    Inventory snapshots.
    Container metadata.
    Universalis cache.
    User rules.
    Item overrides.
    Retainer roles.
    Layout drafts.
    Execution journals.
    Historical inventory statistics.

Persistence must be per-character.

Character identity should use the appropriate stable game identifier rather than character name alone.
7. Item Metadata and Market Intelligence
7.1 Lumina Metadata

Enrich every item using available Lumina data.

Relevant fields include:

    Item name.
    Item category.
    Item search category.
    Stack size.
    Vendor sell price.
    Rarity.
    Unique status.
    Untradable status.
    Equip level.
    Item level.
    Class/job restrictions.
    Item actions.
    Recipe associations.
    Collectible classification.
    Cabinet eligibility.

The plugin should cache metadata locally and avoid repeated unnecessary sheet lookups.
7.2 Universalis Integration

Endpoint:
text

GET https://universalis.app/api/v2/{worldDcRegion}/{itemIds}

Batch item IDs wherever supported.

Suggested configuration:

    Maximum batch size: 100 IDs.
    Client-side request cap: 5 requests per second.
    High-velocity item cache: 6 hours.
    Low-velocity item cache: 24 hours.
    Exponential backoff on failures.

The request limits must remain configurable and respect current service documentation.
Metrics

Capture:

    Minimum NQ price.
    Minimum HQ price.
    Current average price.
    Regular sale velocity.
    NQ sale velocity.
    HQ sale velocity.
    Last upload time.
    World and data-center context.

Market Data Reliability

The system must distinguish:

    Fresh price data.
    Cached price data.
    Missing price data.
    Stale price data.
    Non-tradable items.

Missing market data must never be interpreted as zero value.

Items with insufficient pricing information must remain in an Unknown or Review state rather than being automatically sold.
Pricing Strategy

Use Home World information where available.

If Home World data is insufficient, optionally fall back to Data Center information.

Always identify which market scope produced the displayed value.

Market prices are advisory information, not guaranteed sale prices.
8. Ownership and Duplicate Detection

The Ownership Service determines whether an item is already owned, unlocked, stored, or otherwise redundant.

It should evaluate:

    Armoire ownership.
    Glamour Dresser ownership.
    Outfit Glamour ownership.
    Minion unlocks.
    Mount unlocks.
    Orchestrion Roll unlocks.
    Triple Triad Card ownership.
    Hairstyle unlocks.
    Emote unlocks.
    Barding unlocks.
    Gearset membership.
    Unique item duplication.

Each ownership check must report its confidence and data source.

Example:
text

Item: Example Collectible

Owned: Yes
Source: Unlock State
Confidence: Verified

Recommendation:
Potentially redundant.
Review tradability and reclaimability.

An item being owned does not automatically mean it is safe to discard or sell.

The system must distinguish:

    Already owned.
    Redundant.
    Tradable duplicate.
    Reclaimable.
    Irreplaceable.
    Protected.

9. Business Rules and Classification Engine
9.1 Architecture

The classification engine must use pluggable, ordered, non-exclusive rules.

Each rule evaluates an item context and returns zero or more tags, supporting evidence, and an explanation.
csharp

public interface IRuleEvaluator
{
    string Id { get; }

    int Priority { get; }

    bool Enabled { get; }

    RuleEvaluation Evaluate(
        ItemEvaluationContext context);
}

Example result:
csharp

public sealed class RuleEvaluation
{
    public string RuleId { get; set; }

    public List<string> Tags { get; set; }

    public float Confidence { get; set; }

    public string Explanation { get; set; }
}

Rules must not directly execute operations.
9.2 Separate Decision Stages

The system must distinguish four concepts:

Classification: What is this item?

Disposition: What should happen to it?

Planning: Where should it be placed?

Execution: How should the approved operation be performed?

For example:
text

Item:
Rare Dye

Classification:
Tradable, Rare, High Value

Disposition:
Retain for future sale

Planning:
Paid Retainer 3 / Rare Dye Compartment

Execution:
Move from Player Inventory to Retainer 3

This separation is mandatory.
9.3 Rule Priority

Recommended logical priority:
Priority	Category	Behavior
P0	Protected / Off-Limits	Never automatically touch
P1	Immediately Useful	Keep accessible
P2	Active Goals	Preserve for current objectives
P3	Ownership / Redundancy	Evaluate duplicate status
P4	Misplaced / Consolidation	Recommend correction
P5	Marketable Now	Prepare for listing
P6	Commodities	Preserve or prepare for vendor-related actions
P7	Potential NPC Trash	Submit for review
P8	Short-Term Storage	Free retainer priority
P9	Long-Term Storage	Paid retainer priority
P10	Unknown	Preserve pending clarification

These priorities govern disposition decisions, not merely classification tags.
9.4 Built-In Rule Catalog
P0 — Protected Items

Signals:

    User-marked Off-Limits.
    Equipped items.
    Gearset members.
    Active quest items.
    Relic or Ultimate equipment.
    Items with important modifications.
    User-designated sentimental items.

Behavior:

    Excluded from automatic movement unless the user explicitly authorizes a permitted move.
    Always excluded from NPC selling.
    Protected from automatic consolidation when instance identity matters.

P1 — Immediately Useful

Examples:

    Current-tier raid food.
    Tinctures.
    Crafting and gathering consumables.
    Aetheryte Tickets.
    Venture Tokens.
    Glamour Prisms.
    Relevant consumables.
    Frequently used items.

Target:

    Player inventory.
    Saddlebag, where appropriate.

P2 — Active Goals

Examples:

    Current crafting materials.
    Quest materials.
    Current raid tokens.
    Tomestone upgrade materials.
    Active relic progression materials.
    Wondrous Tails requirements.
    Weekly turn-in items.

Target:

    Player inventory for immediately needed items.
    Free retainers for less frequently accessed materials.

The system should support user-defined active goals.
P3 — Collectibles and Redundancy

Examples:

    Duplicate minions.
    Duplicate mounts.
    Already unlocked Orchestrion Rolls.
    Already owned Triple Triad Cards.
    Redundant unique equipment.

Behavior depends on:

    Ownership.
    Tradability.
    Reclaimability.
    Vendor value.
    User preferences.

Never automatically assume every duplicate is disposable.
P4 — Glamour and Storage Optimization

Detect:

    Armoire-eligible items outside the Armoire.
    Glamour Dresser duplicates.
    Outfit Glamour opportunities.
    Equipment outside the Armoury Chest.
    Split stacks.
    Furniture occupying unsuitable storage.

Generate advisory actions where direct manipulation is unsupported.
P5 — Market Board Sell Now

Initial configurable defaults:
text

Minimum market price: 1,000 gil
Minimum sales velocity: 10/day
Market tax estimate: 5%

Evaluate:

    Tradability.
    Current market price.
    Sale velocity.
    HQ/NQ compatibility.
    Market liquidity.
    NPC vendor price.

Target:

    Dedicated Market Board staging compartment on a free retainer.

The plugin does not automatically list items in the initial release.
P6 — Commodities

Examples:

    Allagan Silver Pieces.
    Allagan Gold Pieces.
    Allagan Platinum Pieces.
    Clear Demimateria.
    High-value stackable commodities.

Evaluate vendor value and alternative uses.

Generate Doman Enclave and other relevant advisory recommendations.
P7 — NPC Trash Candidates

Initial configurable defaults:
text

Maximum market price: 500 gil
Maximum sale velocity: 2/day
Default rarity: Common/White

Potential candidates:

    Low-value tradable items.
    Low-liquidity commodities.
    Unneeded vendor trash.
    Non-protected equipment with no relevant alternative use.

Items without reliable pricing or ownership information must not automatically enter the sale queue.

All NPC selling requires explicit review and confirmation.
P8 — Short-Term Useful

Examples:

    Current expansion raid tokens.
    Current-tier materia.
    Active crafting materials.
    Leveling gear.
    Seasonal event items.
    Weekly progression materials.

Target:

    Free retainers.

P9 — Long-Term Storage

Examples:

    Historical raid tokens.
    Legacy relic materials.
    Rare dyes.
    Housing furnishings.
    Memorabilia.
    Old expansion materials.
    Future-sale inventory.

Target:

    Paid retainers when available.
    Configurable free-retainer fallback when paid retainers are unavailable.

P10 — Unknown / Needs Review

Any item with insufficient information or conflicting rules.

Behavior:

    Preserve.
    Do not automatically sell.
    Do not automatically discard.
    Display the reason for uncertainty.

9.5 Custom Rules

Users must be able to:

    Enable and disable rules.
    Change priorities.
    Adjust numeric thresholds.
    Create custom item lists.
    Pin specific items.
    Add category-based rules.
    Import and export rule configurations.

A JSON-based rule format may be supported.

Custom rule evaluation must be sandboxed and must not permit arbitrary code execution.
10. Disposition Engine

The Disposition Engine converts classification results into actionable recommendations.

Supported dispositions:
text

Keep
Keep Accessible
Move to Free Retainer
Move to Paid Retainer
Move to Saddlebag
Consolidate
Prepare for Market Board
Prepare for NPC Sale
Review Ownership
Review Manually
Advisory Only
Off-Limits
Unknown

Every disposition must contain:

    Selected action.
    Reason.
    Confidence.
    Supporting rules.
    Required permissions.
    Safety restrictions.
    Suggested destination, if applicable.

The engine must be able to explain why a recommendation was made and which evidence influenced it.
11. Retainer and Compartment Planning
11.1 Retainer Tier Model
Tier 0 — Player Inventory

Capacity: 140 slots, subject to game verification.

Purpose:

    Immediate-use items.
    Current progression requirements.
    Frequently accessed consumables.
    Transfer staging.

Default free-slot reserve:

35 slots.

The reserve must be configurable.
Tier 0.5 — Chocobo Saddlebag

Purpose:

    Bulk consumables.
    Secondary materials.
    Dyes.
    Overflow items.
    Conveniently accessible storage.

Tier 1 — Free Retainers

Retainers 1 and 2.

These are permanently available and receive the highest-priority storage assignments.

Suggested organization:

Retainer 1 — Active Storage

    Current crafting materials.
    Current raid tokens.
    Active progression materials.
    Frequently accessed gear.

Retainer 2 — Market and Commodities

    Market Board staging.
    High-rotation materials.
    Commodities.
    Frequently sold items.
    Overflow short-term storage.

Tier 2 — Paid Retainers

Retainers 3 onward.

Suggested compartment roles:

    Crafting and Gathering Archive.
    Legacy Totems and Relic Materials.
    Glamour Overflow.
    Housing Furnishings.
    Seasonal Memorabilia.
    Speculative Market Storage.

The number of retainers is determined by actual availability.

The planner must never require paid retainers to make a valid base plan.
11.2 Configurable Retainer Roles

Users may configure:

    Role name.
    Preferred categories.
    Priority.
    Retainer tier.
    Whether the retainer is excluded from planning.
    Preferred item categories.
    Maximum compartment utilization.

The system should not force a rigid organizational scheme.
11.3 Unavailable Retainers

When a paid retainer becomes unavailable:

    Preserve its cached snapshot.
    Display a locked/unavailable state.
    Exclude it from incoming operations.
    Exclude it from outgoing operations.
    Preserve its contents in ownership checks.
    Notify the user of potentially inaccessible items.

The planner must generate an alternative plan using available containers where feasible.
12. Layout Optimization Engine
12.1 Objectives

The planner must optimize:

    Accessibility.
    Retrieval frequency.
    Storage capacity.
    Compartment consistency.
    Physical move count.
    Retainer visit count.
    Transfer staging requirements.
    Future storage flexibility.

It must not simply sort items alphabetically or group them by category.
12.2 Optimization Model

A proposed objective function:
min⁡Z=αM+βR+γF+δC+ϵS

Where:

    M: Physical item moves.
    R: Retainer visits.
    F: Category fragmentation.
    C: Retrieval cost.
    S: Staging-space consumption.

Weights are configurable internally and may eventually be exposed to users.

Subject to:

    Container capacity.
    Item protection.
    Retainer availability.
    Item compatibility.
    Stack-size limits.
    Equipment restrictions.
    User-defined destinations.
    Staging-space requirements.
    Execution feasibility.

12.3 Planning Algorithm

Initial implementation should use a deterministic, explainable heuristic.

Suggested sequence:

Step 1 — Normalize inventory

    Identify all items.
    Resolve instance identity.
    Merge logical stack groups for capacity calculations.
    Preserve physical instance references.

Step 2 — Apply fixed constraints

    Protected items.
    Equipped items.
    Gearset members.
    Market-listed items.
    Unavailable containers.
    User-pinned destinations.

Step 3 — Consolidation analysis

Calculate potential stack merges.

Account for:

    Item ID.
    HQ status.
    Stack limits.
    Available compatible slots.

Step 4 — Category demand

Calculate the required slot footprint for every category.

Step 5 — Assign storage tiers

Prioritize:

    Player inventory.
    Saddlebag.
    Free retainers.
    Paid retainers.

Step 6 — Inertia-weighted allocation

Prefer existing locations when they already satisfy the desired compartment.

This reduces unnecessary physical movement.

Step 7 — Generate target layout

Produce a complete proposed inventory map.

Step 8 — Generate move operations

Produce an ordered operation plan with temporary staging requirements.

Step 9 — Validate feasibility

Confirm:

    Capacity.
    Buffer availability.
    Retainer availability.
    Operation dependencies.
    No protected-item violations.
    No inaccessible-container operations.

Step 10 — Present results

Display the original inventory, proposed layout, differences, and execution requirements.
12.4 Move Minimization

The solver should favor leaving an item where it already satisfies its target compartment.

A move should occur only when its benefit exceeds its cost.

The planner must distinguish:

    Logical reclassification.
    Physical relocation.
    Stack consolidation.
    Container migration.
    Actual execution operations.

A target layout can be logically correct without requiring every item to be physically moved.
12.5 Move Graph

Represent movement dependencies as a directed graph.

Example:
text

Retainer A
    |
    v
Player Inventory
    |
    v
Retainer B

The MoveGraphService must calculate:

    Available staging slots.
    Required temporary slots.
    Batch sizes.
    Source container dependencies.
    Destination dependencies.
    Transfer order.
    Recovery checkpoints.

If a move sequence cannot be proven feasible, the system must refuse automated execution and offer a revised plan or guided manual workflow.

Do not assume that a minimum number of free slots guarantees a deadlock-free plan.
13. User Interface
13.1 Main Dashboard

The dashboard should provide a high-level inventory overview.

Suggested summary metrics:

    Total indexed items.
    Total occupied slots.
    Available storage slots.
    Items by category.
    Estimated vendor value.
    Estimated market value.
    Duplicate candidates.
    Misplaced items.
    Items requiring review.
    Snapshot freshness.

Display the last inventory scan time.
13.2 Report Window

A filterable inventory table.

Columns:

    Item icon.
    Item name.
    Quantity.
    Current location.
    Classification.
    Disposition.
    Market price.
    Sale velocity.
    NPC vendor value.
    Ownership status.
    Explanation.

Available actions:

    Mark Off-Limits.
    Force Category.
    Force Destination.
    Inspect Item.
    View Rule Trace.
    View Market Data.
    Add to Review List.

13.3 Reorganization Planner

This is the primary user experience.
Tab 1 — Planned Layout

Display:

    Player inventory.
    Saddlebag.
    Each retainer.
    Compartment names.
    Retainer availability.
    Container capacity.
    Planned item locations.

Support:

    Drag-and-drop.
    Multi-selection.
    Category movement.
    Item pinning.
    Destination overrides.
    Search.
    Filtering.

Capacity indicators should update immediately.
Tab 2 — Original Layout

Display the exact initial inventory snapshot.

This view is read-only.

Color-coded states:

    Amber: Moving out.
    Blue: Stack consolidation.
    Red: Proposed NPC sale.
    Grey: Unchanged or protected.
    Green: Newly assigned destination.

Tab 3 — Diff

Display only changes between the original and proposed layouts.

Show:

    Items moved.
    Items consolidated.
    Items retained.
    Items removed through approved sales.
    Capacity changes.
    Expected moves.

Tab 4 — NPC Sale Review

Display:

    Item icon.
    Name.
    Quantity.
    Current location.
    Unit vendor value.
    Total vendor value.
    Market price.
    Sale velocity.
    Rarity.
    Protection status.
    Reason for recommendation.

Allow individual exclusion.

Any change to the sale list must invalidate previous sale confirmation.
Tab 5 — Advisory Actions

Examples:

    Armoire migration.
    Glamour Dresser opportunities.
    Outfit Glamour recommendations.
    Grand Company Expert Delivery.
    Desynthesis candidates.
    Doman Enclave donations.
    Calamity Salvager reclaimable items.
    Housing storage opportunities.

Advisories must remain separate from automated inventory operations.
Tab 6 — Execution Summary

Display:

    Retainers to visit.
    Number of item moves.
    Number of stack consolidations.
    NPC sale count.
    Estimated gil.
    Required staging slots.
    Estimated execution duration.
    Unresolved warnings.
    Final validation status.

Buttons:

    Recalculate Plan.
    Reset to Proposal.
    Start Guided Mode.
    Start Automated Mode, when available and permitted.

13.4 Visual Design

Use native Dalamud/ImGui conventions.

Implement:

    Native item icons.
    HQ overlays.
    Stack quantities.
    Hover tooltips.
    Capacity bars.
    Clear warning indicators.
    Responsive panels.
    Search and filtering.
    Consistent color coding.

Tooltips should include the rule explanation and relevant market information.
14. Execution Engine
14.1 General Architecture

Execution must operate as a controlled task state machine.

It must never execute directly from UI drag-and-drop callbacks.

The UI generates a proposed plan. The user approves the plan. The Validation Service checks it. The Execution Service performs it.
14.2 Execution Preconditions

Before execution:

    Player is in a supported interaction context.
    Required retainer is available.
    Player is not in combat.
    Player is not in a duty or incompatible state.
    Player is not crafting.
    Player is not in a cutscene.
    Required inventory capacity exists.
    Affected container snapshots can be validated.
    Plan hash matches the approved plan.
    No unresolved critical warnings remain.
    NPC sale confirmation exists if selling is enabled.

If any precondition fails, execution must stop before making changes.
14.3 Operation Lifecycle

Every operation must follow:
text

Pending
   |
   v
Precondition Validation
   |
   v
Live Item Verification
   |
   v
Execute One Operation
   |
   v
Wait for Acknowledgement
   |
   v
Verify Result
   |
   v
Persist Journal Entry
   |
   v
Next Operation

A failed verification must never be treated as success.
14.4 Movement Execution

The execution adapter should use supported inventory operations after verifying current signatures and requirements.

For every operation:

    Verify source item identity.
    Verify source quantity.
    Verify destination capacity.
    Verify destination compatibility.
    Execute the operation.
    Confirm the resulting inventory state.
    Persist the result.

Operation pacing must be adaptive and based on observed game acknowledgements and supported interaction constraints.

A fixed delay alone is not a reliability guarantee.
14.5 NPC Selling

NPC selling must be implemented as a separate capability.

It requires:

    Explicit user approval.
    A complete reviewable sale list.
    Live verification of each item.
    Verification of vendor eligibility.
    Verification of quantity and item identity.
    Confirmation of the result.
    Persistent audit logging.

Sale Protection Rules

Never sell:

    Off-Limits items.
    Equipped items.
    Gearset items.
    Market-listed items.
    HQ items by default.
    Rare items without explicit user authorization.
    Items with unresolved ownership.
    Items with missing market data where marketability is relevant.
    Items that have changed since the sale plan was generated.

Double Confirmation

Confirmation 1 — Review

Display:

    Number of items.
    Total quantities.
    Expected vendor gil.
    Item rarity warnings.
    HQ warnings.
    Untradable warnings.
    High-value warnings.

The user selects which items to approve.

Confirmation 2 — Final Commit

Require an explicit second confirmation.

A typed confirmation such as:
text

SELL

is acceptable.

Any modification to the sale list resets both confirmation stages.

Sales are irreversible through the plugin and must be treated accordingly.
14.6 Emergency Stop

Provide:

    Dedicated stop button.
    Configurable emergency hotkey.
    Immediate cancellation of pending operations.

The executor must stop at a safe operation boundary.

It must not start additional actions after cancellation is requested.
14.7 Crash Recovery

Maintain an execution journal.

Each entry should contain:

    Execution ID.
    Operation ID.
    Timestamp.
    Item identity.
    Source.
    Destination.
    Before state.
    After state.
    Result.
    Error information.

On restart:

    Load the interrupted execution.
    Inspect the latest journal entry.
    Refresh affected containers.
    Compare actual state with the expected state.
    Reconcile completed and incomplete operations.
    Ask the user whether to resume or re-plan.

Never blindly replay an operation.
14.8 Undo

Inventory movements may support compensating operations where the original state and current capacity allow.

NPC sales cannot be undone by the plugin.

Undo must always validate current inventory state before attempting reversal.
15. Persistence and Configuration
15.1 Per-Character Settings

Persist:

    Inventory snapshots.
    Container freshness.
    Off-Limits items.
    Classification overrides.
    Disposition overrides.
    Retainer roles.
    Retainer exclusions.
    Layout drafts.
    Execution history.
    User-defined goals.

15.2 Global Settings

Persist:

    Universalis settings.
    Cache durations.
    Classification thresholds.
    Rule configurations.
    UI preferences.
    Default storage policies.
    Execution preferences.

15.3 Import and Export

Support JSON export/import for:

    Custom rules.
    User preferences.
    Retainer organization templates.
    Category definitions.
    Item pin lists.

Do not allow imported configuration to bypass mandatory safety restrictions.
16. Testing Strategy

Testing is mandatory before enabling automated movement or NPC selling.
16.1 Unit Tests

Test:

    Item identity.
    Stack compatibility.
    Classification.
    Rule priorities.
    Disposition resolution.
    Ownership checks.
    Capacity calculations.
    Solver behavior.
    MoveGraph generation.
    Configuration parsing.

16.2 Simulation Tests

Implement a fake inventory backend.

The simulation should allow the planner and executor to operate against synthetic containers without interacting with the game.

Verify invariants:

    No item duplication.
    No item loss.
    No negative quantities.
    No capacity violations.
    No movement of protected items.
    No movement into unavailable containers.
    Correct stack consolidation.
    Correct execution recovery.
    Correct final inventory reconciliation.

Test edge cases:

    Completely full player inventory.
    Multiple full retainers.
    Insufficient staging capacity.
    Unavailable paid retainers.
    Partial stack merges.
    Duplicate unique items.
    Modified equipment.
    Stale snapshots.
    Failed operations.
    Interrupted executions.

16.3 Integration Tests

Validate:

    Dalamud inventory services.
    Lumina metadata.
    Universalis responses.
    Retainer discovery.
    Snapshot updates.
    Ownership checks.
    UI interactions.

16.4 In-Game Tests

Progress incrementally:

    Read-only inventory scan.
    Snapshot persistence.
    Classification validation.
    Layout generation.
    Dry-run.
    Single-item guided movement.
    Single-item execution verification.
    Small batch movement.
    Interrupted execution recovery.
    NPC sale testing with deliberately selected, low-risk items.

Never begin with large-scale automated reorganization.
17. Implementation Roadmap
M1 — Read-Only Inventory Foundation

Deliverables:

    Plugin skeleton.
    Container discovery.
    Inventory scanner.
    Snapshot service.
    SQLite database.
    Snapshot freshness indicators.
    Initial dashboard.

Acceptance criteria:

    Successfully scans all supported accessible containers.
    Preserves item identity.
    Displays unknown or inaccessible containers accurately.
    Persists and reloads snapshots.

M2 — Metadata and Market Intelligence

Deliverables:

    Lumina metadata service.
    Universalis client.
    Ownership service.
    Duplicate detection.
    Price cache.
    Error and stale-data handling.

Acceptance criteria:

    Every indexed item receives available metadata.
    Market requests are batched.
    Missing data is handled safely.
    Ownership uncertainty is visible.

M3 — Business Rules Engine

Deliverables:

    Rule interface.
    Built-in rules.
    Tag-based classification.
    Disposition engine.
    Explanation traces.
    User overrides.
    Rule configuration.

Acceptance criteria:

    Every classified item has an explanation.
    Protected items cannot enter automated sale recommendations.
    Unknown items remain protected.

M4 — Layout Optimization

Deliverables:

    Retainer tier model.
    Compartment assignment.
    Capacity calculations.
    Stack consolidation.
    MoveGraph generation.
    Execution feasibility validation.

Acceptance criteria:

    Generates a valid target layout.
    Respects storage restrictions.
    Minimizes unnecessary movement.
    Identifies infeasible plans.

M5 — Interactive Reorganization Planner

Deliverables:

    Planned view.
    Original view.
    Diff view.
    Drag-and-drop.
    Search and filtering.
    Capacity indicators.
    User overrides.
    Execution summary.

Acceptance criteria:

    User edits remain consistent.
    Recalculating the plan preserves explicit overrides where appropriate.
    Diff accurately reflects all changes.

M6 — Guided Manual Execution

Deliverables:

    Operation checklist.
    Step-by-step instructions.
    Live verification.
    Execution journal.
    Manual recovery.

Acceptance criteria:

    Every operation is individually validated.
    The system accurately tracks progress.
    Interrupted workflows can be reconciled.

M7 — Automated Movement

Deliverables:

    Execution state machine.
    Supported retainer interactions.
    Movement adapter.
    Verification.
    Emergency stop.
    Crash recovery.
    Audit history.

Acceptance criteria:

    No unverified operations.
    No protected-item violations.
    Safe handling of interruptions.
    Successful inventory reconciliation.

M8 — NPC Selling

Deliverables:

    NPC sale candidate generation.
    Review window.
    Double confirmation.
    Live verification.
    Vendor interaction adapter.
    Sale audit log.

Acceptance criteria:

    Every sale requires explicit approval.
    Changes to sale candidates invalidate approval.
    No unverified sale occurs.

M9 — Advanced Intelligence

Deliverables:

    Additional advisory rules.
    Advanced customization.
    Historical usage tracking.
    Retrieval optimization.
    Category templates.
    Import/export.
    Additional reporting.

18. Risk Assessment
Risk	Impact	Mitigation
Accidental item sale	Critical	Protected rules, two-stage confirmation, live identity verification
Incorrect API assumptions	High	SDK research, version validation, adapter abstraction
Game patch breaks offsets	High	Version guards, isolate unsafe access, disable affected features
Stale snapshots	High	Freshness states and live pre-execution validation
Universalis inaccuracies	Medium	TTL cache, data-source labeling, Unknown state
Transfer deadlocks	High	MoveGraph simulation and staging validation
Retainer subscription lapse	Medium	Availability detection and replanning
Unexpected server rejection	High	Post-operation verification and safe stop
Plugin distribution restrictions	High	Separate capability review and distribution compliance
Database corruption	High	Transactional persistence and backup/recovery
Incorrect duplicate detection	High	Strong instance identity and conservative defaults
19. Architectural Acceptance Criteria

The system is not considered ready for general automated use until all the following conditions are met.
Inventory intelligence

    Supported containers are accurately indexed.
    Snapshot freshness is visible.
    Item identities are reliable.
    Ownership information includes confidence.
    Missing information is handled conservatively.

Classification

    Rules are independently configurable.
    Multiple tags can coexist.
    Primary disposition is explainable.
    User overrides are persistent.
    Unknown items remain protected.

Planning

    Container capacities are enforced.
    Unavailable retainers are excluded.
    Protected items are respected.
    Stack consolidation is correct.
    Staging requirements are calculated.
    Execution feasibility is independently validated.

User experience

    Original and Planned layouts are available.
    Diff view is accurate.
    Drag-and-drop changes are validated.
    The user can override recommendations.
    Execution metrics are visible.

Execution

    Every operation is verified.
    Emergency stop works.
    Execution history persists.
    Interrupted workflows can be reconciled.
    NPC selling requires explicit double confirmation.
    Final inventory state is reconciled against the target.

20. Recommended Development Principles

The implementation agent must follow these principles throughout development.

    Do not implement every feature at once.
    Do not invent API methods, offsets, signatures, or container identifiers.
    Inspect the installed/current SDK before relying on game-specific APIs.
    Keep game memory and addon interaction behind dedicated adapters.
    Keep the business rules engine independent of Dalamud.
    Keep the planner independent of the UI.
    Keep execution independent of classification.
    Never use cached snapshots as proof of current inventory state.
    Never execute an operation without validating its preconditions.
    Never automatically sell uncertain items.
    Prefer deterministic, explainable algorithms.
    Write tests alongside each service.
    Build a simulation backend before automated execution.
    Prioritize data integrity over execution speed.
    Make unsupported functionality explicit rather than simulating successful behavior.

21. Final Product Vision

The finished Inventory Organizer should provide a unified understanding of the player's entire inventory ecosystem.

A player should be able to open one interface and immediately understand:

    What they own.
    Where everything is stored.
    What is valuable.
    What is redundant.
    What is immediately useful.
    What is being held for future use.
    What is taking up unnecessary space.
    What should be moved.
    What can be consolidated.
    What can potentially be sold.
    What requires manual attention.

The plugin should then generate an intelligent, understandable, and safe organization plan.

The player remains in control of the final decisions.

The ultimate goal is not simply to free inventory slots. It is to make inventory management across the entire FFXIV storage ecosystem predictable, transparent, efficient, and significantly less tedious.
