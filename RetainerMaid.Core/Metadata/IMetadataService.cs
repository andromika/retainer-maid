namespace RetainerMaid.Core.Metadata;

public interface IMetadataService
{
    ItemMetadata? GetItemMetadata(uint itemId);
    IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds);
    IReadOnlyList<string> GetAllUiCategoryNames() => [];
}
