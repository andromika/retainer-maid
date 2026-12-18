namespace RetainerMaid.Core.Execution;

public sealed class NpcSaleSession
{
    public const string RequiredConfirmationPhrase = "SELL";

    private readonly List<NpcSaleLineItem> _items;

    public IReadOnlyList<NpcSaleLineItem> Items => _items;
    public IReadOnlyList<NpcSaleLineItem> SelectedItems => _items.Where(i => i.IsSelected && !i.IsBlocked).ToList();

    public bool IsReviewConfirmed { get; private set; }
    public string TypedConfirmation { get; private set; } = string.Empty;

    public bool IsDoubleConfirmed =>
        SelectedItems.Count > 0
        && IsReviewConfirmed
        && string.Equals(TypedConfirmation.Trim(), RequiredConfirmationPhrase, StringComparison.Ordinal);

    public NpcSaleSession(IEnumerable<NpcSaleLineItem>? items = null)
    {
        _items = items?.ToList() ?? [];
        ResetConfirmations();
    }

    public int EligibleCount => _items.Count(i => i.IsEligible);
    public int SelectedQuantity => SelectedItems.Sum(i => i.Quantity);
    public long ExpectedTotalVendorGil => SelectedItems.Sum(i => i.TotalVendorGil);
    public int SelectedHqCount => SelectedItems.Count(i => i.Warnings.HasFlag(NpcSaleWarningFlags.HighQuality));
    public int SelectedRareCount => SelectedItems.Count(i => i.Warnings.HasFlag(NpcSaleWarningFlags.Rare));
    public int SelectedUntradableCount => SelectedItems.Count(i => i.Warnings.HasFlag(NpcSaleWarningFlags.Untradable));
    public int SelectedHighValueCount => SelectedItems.Count(i => i.Warnings.HasFlag(NpcSaleWarningFlags.HighValue));

    public void SetItemSelected(int index, bool selected)
    {
        if (index < 0 || index >= _items.Count)
        {
            return;
        }

        var item = _items[index];
        var next = !item.IsBlocked && selected;
        if (item.IsSelected != next)
        {
            item.IsSelected = next;
            ResetConfirmations();
        }
    }

    public void SelectAllEligible()
    {
        foreach (var item in _items)
        {
            item.IsSelected = !item.IsBlocked;
        }

        ResetConfirmations();
    }

    public void ClearSelection()
    {
        foreach (var item in _items)
        {
            item.IsSelected = false;
        }

        ResetConfirmations();
    }

    public bool RemoveItem(uint itemId)
    {
        var removed = _items.RemoveAll(i => i.ItemId == itemId);
        if (removed > 0)
        {
            ResetConfirmations();
            return true;
        }

        return false;
    }

    public void SetReviewConfirmed(bool confirmed)
    {
        if (SelectedItems.Count == 0)
        {
            IsReviewConfirmed = false;
            TypedConfirmation = string.Empty;
            return;
        }

        IsReviewConfirmed = confirmed;
        if (!confirmed)
        {
            TypedConfirmation = string.Empty;
        }
    }

    public void SetTypedConfirmation(string text)
    {
        if (!IsReviewConfirmed || SelectedItems.Count == 0)
        {
            TypedConfirmation = string.Empty;
            return;
        }

        TypedConfirmation = text ?? string.Empty;
    }

    public void ResetConfirmations()
    {
        IsReviewConfirmed = false;
        TypedConfirmation = string.Empty;
    }
}
