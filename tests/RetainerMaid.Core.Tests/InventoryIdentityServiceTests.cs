using RetainerMaid.Core.Inventory;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class InventoryIdentityServiceTests
{
    private readonly InventoryIdentityService _service = new();

    [Fact]
    public void StackableItems_WithSameItemIdAndHq_ShareIdentityAndCanStack()
    {
        var first = CreateStack(itemId: 5333, quantity: 12, isHq: true);
        var second = CreateStack(itemId: 5333, quantity: 40, isHq: true);

        var key1 = _service.ComputeIdentityKey(first, maxStackSize: 999);
        var key2 = _service.ComputeIdentityKey(second, maxStackSize: 999);

        Assert.Equal("stack:5333:1", key1);
        Assert.Equal(key1, key2);
        Assert.True(_service.CanStackTogether(first, second, maxStackSize: 999));
    }

    [Fact]
    public void StackableItems_WithDifferentHq_HaveDifferentIdentityAndCannotStack()
    {
        var nq = CreateStack(itemId: 5333, quantity: 10, isHq: false);
        var hq = CreateStack(itemId: 5333, quantity: 10, isHq: true);

        Assert.NotEqual(
            _service.ComputeIdentityKey(nq, maxStackSize: 999),
            _service.ComputeIdentityKey(hq, maxStackSize: 999));
        Assert.False(_service.CanStackTogether(nq, hq, maxStackSize: 999));
    }

    [Fact]
    public void NonStackableEquipment_WithDifferentMateriaOrDye_HasDistinctIdentity()
    {
        var plain = CreateStack(itemId: 41000, quantity: 1, isHq: false);
        var melded = CreateStack(itemId: 41000, quantity: 1, isHq: false, materiaIds: [41771, 0], materiaGrades: [11, 0]);
        var dyed = CreateStack(itemId: 41000, quantity: 1, isHq: false, stainIds: [5]);
        var glamoured = CreateStack(itemId: 41000, quantity: 1, isHq: false, glamourId: 39000);

        var keys = new[]
        {
            _service.ComputeIdentityKey(plain, maxStackSize: 1),
            _service.ComputeIdentityKey(melded, maxStackSize: 1),
            _service.ComputeIdentityKey(dyed, maxStackSize: 1),
            _service.ComputeIdentityKey(glamoured, maxStackSize: 1),
        };

        Assert.Equal(4, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.False(_service.CanStackTogether(plain, plain, maxStackSize: 1));
    }

    [Fact]
    public void CollectableItem_WithMaxStackGreaterThanOne_StillUsesInstanceIdentity()
    {
        var first = CreateStack(itemId: 36000, quantity: 1, spiritbond: 500, flags: ItemFlags.Collectable);
        var second = CreateStack(itemId: 36000, quantity: 1, spiritbond: 900, flags: ItemFlags.Collectable);

        Assert.NotEqual(
            _service.ComputeIdentityKey(first, maxStackSize: 999),
            _service.ComputeIdentityKey(second, maxStackSize: 999));
        Assert.False(_service.CanStackTogether(first, second, maxStackSize: 999));
    }

    private static ItemStack CreateStack(
        uint itemId,
        int quantity,
        bool isHq = false,
        ushort spiritbond = 0,
        ushort[]? materiaIds = null,
        byte[]? materiaGrades = null,
        byte[]? stainIds = null,
        uint glamourId = 0,
        ItemFlags flags = ItemFlags.None)
    {
        return new ItemStack
        {
            ContainerId = "player:inventory",
            SubContainerKey = "Inventory1",
            SlotIndex = 0,
            ItemId = itemId,
            Quantity = quantity,
            IsHq = isHq,
            SpiritbondOrCollectability = spiritbond,
            Condition = 30000,
            MateriaIds = materiaIds ?? [],
            MateriaGrades = materiaGrades ?? [],
            StainIds = stainIds ?? [],
            GlamourId = glamourId,
            Flags = flags,
            CapturedAtUtc = DateTimeOffset.UtcNow,
        };
    }
}
