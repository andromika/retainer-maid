namespace RetainerMaid.Core.Inventory;

public interface IInventoryIdentityService
{
    string ComputeIdentityKey(ItemStack stack, int maxStackSize);
    bool CanStackTogether(ItemStack first, ItemStack second, int maxStackSize);
}

public sealed class InventoryIdentityService : IInventoryIdentityService
{
    public string ComputeIdentityKey(ItemStack stack, int maxStackSize)
    {
        ArgumentNullException.ThrowIfNull(stack);

        if (IsStackablePlainItem(stack, maxStackSize))
        {
            return $"stack:{stack.ItemId}:{(stack.IsHq ? 1 : 0)}";
        }

        var materiaPart = FormatMateria(stack.MateriaIds, stack.MateriaGrades);
        var stainPart = FormatStains(stack.StainIds);

        return $"inst:{stack.ItemId}:{(stack.IsHq ? 1 : 0)}:sb{stack.SpiritbondOrCollectability}:c{stack.Condition}:g{stack.GlamourId}:cr{stack.CrafterContentId}:f{(int)stack.Flags}:m[{materiaPart}]:d[{stainPart}]";
    }

    public bool CanStackTogether(ItemStack first, ItemStack second, int maxStackSize)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        if (maxStackSize <= 1)
        {
            return false;
        }

        if (!IsStackablePlainItem(first, maxStackSize) || !IsStackablePlainItem(second, maxStackSize))
        {
            return false;
        }

        return first.ItemId == second.ItemId && first.IsHq == second.IsHq;
    }

    private static bool IsStackablePlainItem(ItemStack stack, int maxStackSize)
    {
        if (maxStackSize <= 1)
        {
            return false;
        }

        if ((stack.Flags & (ItemFlags.Collectable | ItemFlags.Relic | ItemFlags.CompanyCrestApplied)) != 0)
        {
            return false;
        }

        if (stack.SpiritbondOrCollectability != 0 || stack.GlamourId != 0 || stack.CrafterContentId != 0)
        {
            return false;
        }

        if (HasAnyNonZero(stack.MateriaIds) || HasAnyNonZero(stack.StainIds))
        {
            return false;
        }

        return true;
    }

    private static bool HasAnyNonZero(ushort[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasAnyNonZero(byte[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static string FormatMateria(ushort[] ids, byte[] grades)
    {
        var count = Math.Max(ids.Length, grades.Length);
        if (count == 0)
        {
            return string.Empty;
        }

        var parts = new string[count];
        for (var i = 0; i < count; i++)
        {
            var id = i < ids.Length ? ids[i] : (ushort)0;
            var grade = i < grades.Length ? grades[i] : (byte)0;
            parts[i] = $"{id}@{grade}";
        }
        return string.Join(',', parts);
    }

    private static string FormatStains(byte[] stains)
    {
        if (stains.Length == 0)
        {
            return string.Empty;
        }

        var parts = new string[stains.Length];
        for (var i = 0; i < stains.Length; i++)
        {
            parts[i] = stains[i].ToString();
        }
        return string.Join(',', parts);
    }
}
