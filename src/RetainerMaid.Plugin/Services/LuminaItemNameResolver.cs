using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace RetainerMaid.Plugin.Services;

public readonly record struct ItemBasicInfo(string Name, int MaxStackSize);

/// <summary>
/// Lightweight M1 Lumina Item sheet resolver. Full metadata enrichment is planned for M2.
/// </summary>
public sealed class LuminaItemNameResolver
{
    private readonly ExcelSheet<Item>? _itemSheet;
    private readonly ConcurrentDictionary<uint, ItemBasicInfo> _cache = new();

    public LuminaItemNameResolver(IDataManager dataManager)
    {
        ArgumentNullException.ThrowIfNull(dataManager);
        _itemSheet = dataManager.GetExcelSheet<Item>();
    }

    public ItemBasicInfo Resolve(uint itemId)
    {
        if (itemId == 0)
        {
            return new ItemBasicInfo("Empty", 1);
        }

        return _cache.GetOrAdd(itemId, id =>
        {
            if (_itemSheet is not null && _itemSheet.TryGetRow(id, out var row))
            {
                var name = row.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = $"Item #{id}";
                }

                var stackSize = row.StackSize > 0 ? (int)row.StackSize : 1;
                return new ItemBasicInfo(name, stackSize);
            }

            return new ItemBasicInfo($"Item #{id}", 1);
        });
    }
}
