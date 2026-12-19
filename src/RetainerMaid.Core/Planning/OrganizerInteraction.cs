using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Exact item identity search condition. It matches ItemId and optional HQ identity,
/// never a display name or substring.
/// </summary>
public sealed record ExactItemSearch(uint ItemId, bool? IsHq = null)
{
    public string DisplayText => IsHq == true
        ? $"#{ItemId} HQ"
        : IsHq == false
            ? $"#{ItemId} NQ"
            : $"#{ItemId}";

    public static ExactItemSearch ForStack(ItemStack stack) => new(stack.ItemId, stack.IsHq);

    public bool Matches(ItemStack stack)
        => stack.ItemId == ItemId && (IsHq is null || stack.IsHq == IsHq.Value);
}

public enum OrganizerNavigationView
{
    Original = 0,
    Planned = 1,
    Diff = 2,
}

/// <summary>
/// Pure navigation/focus state for Advisor -> Organizer jumps. Keeps exact target identity,
/// destination container highlight and a temporary navigation highlight with expiry.
/// </summary>
public sealed class OrganizerNavigationState
{
    public TimeSpan HighlightDuration { get; init; } = TimeSpan.FromSeconds(6);

    public string? PendingFocusSlotKey { get; private set; }
    public string? HighlightSlotKey { get; private set; }
    public string? HighlightSourceContainerId { get; private set; }
    public string? HighlightDestinationContainerId { get; private set; }
    public OrganizerNavigationView PreferredView { get; private set; } = OrganizerNavigationView.Original;
    public DateTimeOffset HighlightStartedAtUtc { get; private set; }

    public void FocusSlot(
        SlotKeyReference reference,
        string? destinationContainerId,
        OrganizerNavigationView view,
        DateTimeOffset nowUtc)
    {
        var slotKey = reference.ToSlotKey();
        PendingFocusSlotKey = slotKey;
        HighlightSlotKey = slotKey;
        HighlightSourceContainerId = reference.ContainerId;
        HighlightDestinationContainerId = string.IsNullOrWhiteSpace(destinationContainerId)
            ? null
            : destinationContainerId;
        PreferredView = view;
        HighlightStartedAtUtc = nowUtc;
    }

    public void CompletePendingFocus() => PendingFocusSlotKey = null;

    public bool IsHighlightActive(DateTimeOffset nowUtc)
        => HighlightSlotKey is not null
           && nowUtc - HighlightStartedAtUtc >= TimeSpan.Zero
           && nowUtc - HighlightStartedAtUtc < HighlightDuration;

    public bool IsTargetHighlighted(string? slotKey, DateTimeOffset nowUtc)
        => slotKey is not null
           && string.Equals(HighlightSlotKey, slotKey, StringComparison.Ordinal)
           && IsHighlightActive(nowUtc);

    public bool IsContainerHighlighted(string? containerId, DateTimeOffset nowUtc)
        => containerId is not null
           && IsHighlightActive(nowUtc)
           && (string.Equals(HighlightSourceContainerId, containerId, StringComparison.Ordinal)
               || string.Equals(HighlightDestinationContainerId, containerId, StringComparison.Ordinal));

    public bool IsDestinationHighlighted(string? containerId, DateTimeOffset nowUtc)
        => containerId is not null
           && IsHighlightActive(nowUtc)
           && string.Equals(HighlightDestinationContainerId, containerId, StringComparison.Ordinal);

    public void Tick(DateTimeOffset nowUtc)
    {
        if (HighlightSlotKey is not null && !IsHighlightActive(nowUtc))
        {
            ClearHighlight();
        }
    }

    public void OnSelectionChanged(string? selectedSlotKey)
    {
        if (HighlightSlotKey is null)
        {
            return;
        }

        if (!string.Equals(HighlightSlotKey, selectedSlotKey, StringComparison.Ordinal))
        {
            ClearHighlight();
        }
    }

    public void ClearHighlight()
    {
        HighlightSlotKey = null;
        HighlightSourceContainerId = null;
        HighlightDestinationContainerId = null;
        HighlightStartedAtUtc = default;
    }
}

/// <summary>
/// Calculates the scroll delta needed to bring a target row into a scrollable viewport.
/// Works for one panel at a time, so nested panels can apply the same calculation to the
/// innermost scrollable child without touching unrelated scroll positions.
/// </summary>
public static class NavigationScrollMath
{
    public static float ComputeScrollDelta(
        float targetMinY,
        float targetMaxY,
        float viewportTopY,
        float viewportBottomY,
        float currentScrollY,
        float maxScrollY,
        float margin = 16f)
    {
        var topLimit = viewportTopY + margin;
        var bottomLimit = viewportBottomY - margin;

        if (targetMinY >= topLimit && targetMaxY <= bottomLimit)
        {
            return 0f;
        }

        var viewportHeight = viewportBottomY - viewportTopY;
        var targetCenter = (targetMinY + targetMaxY) * 0.5f;
        var viewportCenter = viewportTopY + (viewportHeight * 0.5f);
        var desiredScroll = currentScrollY + (targetCenter - viewportCenter);
        var clamped = Math.Clamp(desiredScroll, 0f, Math.Max(0f, maxScrollY));
        return clamped - currentScrollY;
    }
}
