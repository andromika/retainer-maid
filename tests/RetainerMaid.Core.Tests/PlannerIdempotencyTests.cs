using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using Xunit;
using Xunit.Abstractions;

namespace RetainerMaid.Core.Tests;

/// <summary>
/// The planner must be deterministic and idempotent: running it over the result of a previous
/// run (the "applied" layout) must not propose any further cross-container moves.
/// </summary>
public sealed class PlannerIdempotencyTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private static readonly (string Cat, bool Ingredient, int Stack, bool Equip)[] Palette =
    [
        ("Stone", true, 999, false), ("Lumber", true, 999, false), ("Metal", true, 999, false),
        ("Cloth", true, 999, false), ("Leather", true, 999, false), ("Bone", true, 999, false),
        ("Reagent", true, 999, false), ("Ingredient", true, 999, false),
        ("Furnishing", false, 1, false), ("Table", false, 1, false), ("Rug", false, 1, false),
        ("Outdoor Furnishing", false, 1, false), ("Materia", false, 999, false),
        ("Meal", false, 999, false), ("Medicine", false, 999, false), ("Dye", false, 999, false),
        ("Seed", false, 999, false), ("Miscellany", false, 999, false), ("Minion", false, 1, false),
        ("Head", false, 1, true), ("Body", false, 1, true), ("Legs", false, 1, true),
        ("Ring", false, 1, true), ("Catalyst", false, 99, false),
    ];

    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 12).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void SameInput_ProducesSameLayout(int seed)
    {
        var (state, meta, decisions) = Generate(seed);
        var planner = new LayoutOptimizationService();
        var a = planner.GenerateLayout(state, meta, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), Now);
        var b = new LayoutOptimizationService().GenerateLayout(state, meta, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), Now);
        Assert.Equal(Describe(a), Describe(b));
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RepeatedRerunsOnAppliedLayout_StayAtZeroMoves(int seed)
    {
        var (state, meta, decisions) = Generate(seed);
        var planner = new LayoutOptimizationService();
        var first = planner.GenerateLayout(state, meta, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), Now);
        (state, decisions) = Apply(first, state, meta, decisions);

        for (var i = 0; i < 3; i++)
        {
            var rerun = planner.GenerateLayout(state, meta, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), Now);
            var moves = rerun.Placements.Count(p => !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal));
            Assert.Equal(0, moves);
            (state, decisions) = Apply(rerun, state, meta, decisions);
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RerunWithRolesAndDiversityCaps_ProposesNoMoves(int seed)
    {
        var (state, meta, decisions) = Generate(seed);
        var settings = new PlanningSettings
        {
            RetainerRoles = new Dictionary<string, RetainerRoleConfig>(StringComparer.Ordinal)
            {
                ["retainer:1"] = new()
                {
                    ContainerId = "retainer:1",
                    RoleName = "Crafting",
                    PreferredStorageGroups = [StorageGroup.CraftingMetals, StorageGroup.Lumber, StorageGroup.ClothAndLeather, StorageGroup.Reagents, StorageGroup.Ingredients],
                    MaxCategoryShare = 0.65,
                },
                ["retainer:2"] = new()
                {
                    ContainerId = "retainer:2",
                    RoleName = "Housing",
                    PreferredStorageGroups = [StorageGroup.Housing],
                    SecondaryCategories = ["Dye", "Meal"],
                    MinSecondaryShare = 0.10,
                },
                ["retainer:3"] = new()
                {
                    ContainerId = "retainer:3",
                    RoleName = "Market",
                    PreferredStorageGroups = [StorageGroup.MarketStaging, StorageGroup.Materia],
                },
            },
        };

        var planner = new LayoutOptimizationService();
        var firstA = planner.GenerateLayout(state, meta, decisions, new Dictionary<uint, UserItemOverride>(), settings, Now);
        var firstB = new LayoutOptimizationService().GenerateLayout(state, meta, decisions, new Dictionary<uint, UserItemOverride>(), settings, Now);
        Assert.Equal(Describe(firstA), Describe(firstB));

        var (applied, appliedDecisions) = Apply(firstA, state, meta, decisions);
        var second = planner.GenerateLayout(applied, meta, appliedDecisions, new Dictionary<uint, UserItemOverride>(), settings, Now);

        var moved = second.Placements
            .Where(p => !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))
            .ToList();
        foreach (var p in moved)
        {
            var m = meta.GetItemMetadata(p.OriginalStack.ItemId);
            output.WriteLine($"{p.OriginalStack.ItemId} {m?.Name} [{m?.UiCategoryName}] {p.SourceContainerId} -> {p.TargetContainerId}: {p.Reason}");
        }
        Assert.Empty(moved);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RerunOnAppliedLayout_ProposesNoMoves(int seed)
    {
        var (state, meta, decisions) = Generate(seed);
        var planner = new LayoutOptimizationService();
        var first = planner.GenerateLayout(state, meta, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), Now);
        var (applied, appliedDecisions) = Apply(first, state, meta, decisions);
        var second = planner.GenerateLayout(applied, meta, appliedDecisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), Now);

        var moved = second.Placements
            .Where(p => !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))
            .ToList();
        foreach (var p in moved)
        {
            var m = meta.GetItemMetadata(p.OriginalStack.ItemId);
            var prior = first.Placements.Where(f => f.OriginalStack.ItemId == p.OriginalStack.ItemId && f.TargetContainerId == p.SourceContainerId)
                .Select(f => $"{f.SourceContainerId}:{f.Reason}").FirstOrDefault();
            output.WriteLine($"{p.OriginalStack.ItemId} {m?.Name} [{m?.UiCategoryName}] {p.SourceContainerId} -> {p.TargetContainerId}: {p.Reason} || first: {prior}");
        }
        Assert.Empty(moved);
    }

    private static string Describe(ProposedLayout l) => string.Join("\n", l.Placements
        .Select(p => $"{PlannedSlotLayout.KeyOf(p)}>{p.TargetContainerId}|{p.ConsolidateIntoSlotKey}"));

    private static (CharacterInventoryState, FakeMetadataService, Dictionary<string, DispositionDecision>) Generate(int seed)
    {
        var rng = new Random(seed);
        var metaById = new Dictionary<uint, ItemMetadata>();
        for (uint id = 1000; id < 1000 + 160; id++)
        {
            var (cat, ing, stack, equip) = Palette[rng.Next(Palette.Length)];
            metaById[id] = new ItemMetadata
            {
                ItemId = id,
                Name = $"{cat} item {id}",
                UiCategoryName = cat,
                StackSize = stack,
                IsCraftingIngredient = ing,
                IsEquippable = equip,
                ItemLevel = equip ? (uint)rng.Next(1, 700) : 1,
                EquipLevel = equip ? (byte)rng.Next(1, 100) : (byte)0,
                VendorSellPrice = (uint)rng.Next(0, 500),
            };
        }

        var containers = new List<(string Id, string Name, ContainerType Type, int Cap, string Sub, ulong? Ret)>
        {
            ("player:inventory", "Inventory", ContainerType.PlayerInventory, 140, "Inventory1", null),
            ("player:saddlebag", "Saddlebag", ContainerType.Saddlebag, 70, "SaddleBag1", null),
            ("retainer:1", "Retainer 1", ContainerType.Retainer, 175, "RetainerPage1", 1),
            ("retainer:2", "Retainer 2", ContainerType.Retainer, 175, "RetainerPage1", 2),
            ("retainer:3", "Retainer 3", ContainerType.Retainer, 175, "RetainerPage1", 3),
        };
        var ids = metaById.Keys.ToList();
        var entries = new List<ContainerStateEntry>();
        var decisions = new Dictionary<string, DispositionDecision>(StringComparer.Ordinal);
        var actions = new[] { ItemDisposition.Keep, ItemDisposition.Unknown, ItemDisposition.MoveToFreeRetainer, ItemDisposition.Keep };
        var actionById = ids.ToDictionary(id => id, _ => actions[rng.Next(actions.Length)]);
        foreach (var c in containers)
        {
            var count = rng.Next(c.Cap / 4, c.Cap * 3 / 4);
            var items = new List<ItemStack>();
            for (var i = 0; i < count; i++)
            {
                var id = ids[rng.Next(ids.Count)];
                var m = metaById[id];
                var identity = m.StackSize > 1 ? $"stack:{id}:0" : $"inst:{c.Id}:{i}";
                items.Add(Stack(c.Id, c.Sub, i, id, m.StackSize > 1 ? rng.Next(1, m.StackSize) : 1, identity));
                decisions[OwnershipAssessment.MakeSlotKey(c.Id, c.Sub, i)] = Decision(id, identity, actionById[id]);
            }
            entries.Add(Container(c.Id, c.Name, c.Type, c.Cap, items, c.Ret));
        }

        return (new CharacterInventoryState
        {
            CharacterContentId = 1, CharacterName = "WoL", HomeWorld = "Gilgamesh", EvaluatedAtUtc = Now, Containers = entries,
        }, new FakeMetadataService(metaById), decisions);
    }

    /// <summary>Simulate executing the layout: each stack ends up in its target container, merged stacks combine.</summary>
    private static (CharacterInventoryState, Dictionary<string, DispositionDecision>) Apply(
        ProposedLayout layout, CharacterInventoryState state, IMetadataService meta, Dictionary<string, DispositionDecision> decisions)
    {
        var slots = PlannedSlotLayout.Compute(layout, state, meta);
        var byKey = layout.Placements.ToDictionary(PlannedSlotLayout.KeyOf, StringComparer.Ordinal);
        var mergedQty = layout.Placements
            .Where(p => p.ConsolidateIntoSlotKey is not null)
            .GroupBy(p => p.ConsolidateIntoSlotKey!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.PlannedQuantity), StringComparer.Ordinal);
        var newDecisions = new Dictionary<string, DispositionDecision>(StringComparer.Ordinal);
        var entries = new List<ContainerStateEntry>();
        foreach (var entry in state.Containers)
        {
            var c = entry.Snapshot;
            var items = new List<ItemStack>();
            var targeted = byKey.Values
                .Where(p => string.Equals(p.TargetContainerId, c.ContainerId, StringComparison.Ordinal) && p.ConsolidateIntoSlotKey is null)
                .OrderBy(p => slots.TryGetValue(PlannedSlotLayout.KeyOf(p), out var s) ? s : int.MaxValue)
                .ThenBy(PlannedSlotLayout.KeyOf, StringComparer.Ordinal)
                .ToList();
            var next = 0;
            var usedLinear = new HashSet<int>();
            foreach (var p in targeted)
            {
                var key = PlannedSlotLayout.KeyOf(p);
                var linear = slots.TryGetValue(key, out var s) && usedLinear.Add(s) ? s : -1;
                if (linear < 0)
                {
                    while (usedLinear.Contains(next)) next++;
                    linear = next;
                    usedLinear.Add(linear);
                }
                var (sub, idx) = SlotLinearMapper.FromLinear(c.Type, linear, p.OriginalStack.SubContainerKey);
                var qty = p.PlannedQuantity + mergedQty.GetValueOrDefault(key);
                var max = Math.Max(1, meta.GetItemMetadata(p.OriginalStack.ItemId)?.StackSize ?? 1);
                var firstQty = Math.Min(qty, max);
                items.Add(new ItemStack
                {
                    ContainerId = c.ContainerId, SubContainerKey = sub, SlotIndex = idx, ItemId = p.OriginalStack.ItemId,
                    Quantity = firstQty, CapturedAtUtc = Now, IdentityKey = p.OriginalStack.IdentityKey, IsHq = p.OriginalStack.IsHq,
                });
                if (decisions.TryGetValue(key, out var d))
                {
                    newDecisions[OwnershipAssessment.MakeSlotKey(c.ContainerId, sub, idx)] = d;
                }
                qty -= firstQty;
                while (qty > 0)
                {
                    while (usedLinear.Contains(next)) next++;
                    var oLinear = next;
                    usedLinear.Add(oLinear);
                    var (oSub, oIdx) = SlotLinearMapper.FromLinear(c.Type, oLinear, p.OriginalStack.SubContainerKey);
                    var take = Math.Min(qty, max);
                    items.Add(new ItemStack
                    {
                        ContainerId = c.ContainerId, SubContainerKey = oSub, SlotIndex = oIdx, ItemId = p.OriginalStack.ItemId,
                        Quantity = take, CapturedAtUtc = Now, IdentityKey = p.OriginalStack.IdentityKey, IsHq = p.OriginalStack.IsHq,
                    });
                    if (d is not null)
                    {
                        newDecisions[OwnershipAssessment.MakeSlotKey(c.ContainerId, oSub, oIdx)] = d;
                    }
                    qty -= take;
                }
            }
            entries.Add(new ContainerStateEntry
            {
                Freshness = entry.Freshness,
                Snapshot = new ContainerSnapshot
                {
                    ContainerId = c.ContainerId, DisplayName = c.DisplayName, Type = c.Type, Capacity = c.Capacity,
                    IsAvailable = c.IsAvailable, Access = c.Access, Capabilities = c.Capabilities, RetainerId = c.RetainerId,
                    CapturedAtUtc = c.CapturedAtUtc, IsLiveCapture = c.IsLiveCapture, Items = items,
                },
            });
        }
        return (new CharacterInventoryState
        {
            CharacterContentId = state.CharacterContentId, CharacterName = state.CharacterName, HomeWorld = state.HomeWorld,
            EvaluatedAtUtc = state.EvaluatedAtUtc, Containers = entries,
        }, newDecisions);
    }

    private static DispositionDecision Decision(uint itemId, string idKey, ItemDisposition action) => new()
    {
        ItemId = itemId, IdentityKey = idKey, Action = action, Reason = "Test", Confidence = 1.0f,
        Classification = new ClassificationResult { ItemId = itemId, IdentityKey = idKey, Tags = new HashSet<string>(), Evaluations = [] },
    };

    private static ContainerStateEntry Container(string id, string name, ContainerType type, int capacity, List<ItemStack> items, ulong? retainerId) => new()
    {
        Freshness = SnapshotFreshness.Fresh,
        Snapshot = new ContainerSnapshot
        {
            ContainerId = id, DisplayName = name, Type = type, Capacity = capacity, IsAvailable = true,
            Access = ContainerAccess.Live, Capabilities = ContainerCapabilities.ReadCached, RetainerId = retainerId,
            CapturedAtUtc = Now, IsLiveCapture = true, Items = items,
        },
    };

    private static ItemStack Stack(string cId, string subKey, int slot, uint itemId, int qty, string identityKey) => new()
    {
        ContainerId = cId, SubContainerKey = subKey, SlotIndex = slot, ItemId = itemId, Quantity = qty, CapturedAtUtc = Now, IdentityKey = identityKey,
    };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
