namespace RetainerMaid.Core.Ownership;

/// <summary>
/// Exact parsed form of a physical inventory slot key. Navigation must use this value
/// rather than an item name, because names can match multiple stacks in different slots.
/// </summary>
public readonly record struct SlotKeyReference(string ContainerId, string SubContainerKey, int SlotIndex)
{
    public static bool TryParse(string? slotKey, out SlotKeyReference reference)
    {
        reference = default;
        if (string.IsNullOrWhiteSpace(slotKey))
        {
            return false;
        }

        var firstSeparator = slotKey.IndexOf('|');
        var lastSeparator = slotKey.LastIndexOf('|');
        if (firstSeparator <= 0 || lastSeparator <= firstSeparator || lastSeparator == slotKey.Length - 1)
        {
            return false;
        }

        var containerId = slotKey[..firstSeparator];
        var subContainerKey = slotKey[(firstSeparator + 1)..lastSeparator];
        var slotText = slotKey[(lastSeparator + 1)..];
        if (!int.TryParse(slotText, out var slotIndex) || slotIndex < 0)
        {
            return false;
        }

        reference = new SlotKeyReference(containerId, subContainerKey, slotIndex);
        return true;
    }

    public string ToSlotKey() => OwnershipAssessment.MakeSlotKey(ContainerId, SubContainerKey, SlotIndex);
}
