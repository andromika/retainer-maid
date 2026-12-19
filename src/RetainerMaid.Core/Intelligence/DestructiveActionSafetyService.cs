using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Intelligence;

public enum DestructiveActionKind
{
    NpcSale = 0,
    DomanEnclave = 1,
    GrandCompanyExpertDelivery = 2,
    Desynthesis = 3,
}

public enum DestructiveSafetyStatus
{
    SafeCandidateForReview = 0,
    StoredCopyConfirmed = 1,
    ReacquisitionVerified = 2,
    Protected = 3,
    UnknownOwnership = 4,
    UnknownReacquisitionDifficulty = 5,
    UnsupportedAction = 6,
    RequiresManualReview = 7,
}

public sealed class DestructiveActionAssessment
{
    public required DestructiveActionKind Action { get; init; }
    public required DestructiveSafetyStatus Status { get; init; }
    public required bool IsAllowed { get; init; }
    public required string PlayerExplanation { get; init; }
    public required string DiagnosticDetails { get; init; }
    public ReacquisitionDifficulty ReacquisitionDifficulty { get; init; } = ReacquisitionDifficulty.Unknown;
}

/// <summary>
/// Single shared preflight used by every destructive recommendation and candidate path.
/// Evaluation order: protection, action eligibility, Armoire/Glamour Dresser ownership,
/// reacquisition difficulty. Any unresolved mandatory condition blocks the action.
/// </summary>
public sealed class DestructiveActionSafetyService
{
    public DestructiveActionAssessment Evaluate(
        DestructiveActionKind action,
        ItemStack item,
        ContainerSnapshot container,
        ItemMetadata? meta,
        OwnershipAssessment? ownership,
        DispositionDecision? disposition,
        UserItemOverride? userOverride,
        RuleSettings ruleSettings,
        ReacquisitionSettings? reacquisitionSettings = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(ruleSettings);

        var protectedSettings = ruleSettings.ProtectedItems;
        reacquisitionSettings ??= ruleSettings.Reacquisition;

        // 1. Protection / equipped / gearset / special catalog / field operation gear.
        if (userOverride?.IsOffLimits == true
            || disposition?.Action == ItemDisposition.OffLimits
            || disposition?.Classification.HasTag(ClassificationTags.Protected) == true
            || disposition?.Classification.HasTag(ClassificationTags.OffLimits) == true)
        {
            return Blocked(action, DestructiveSafetyStatus.Protected,
                "This item is protected, so it will not be recommended for disposal.",
                "Protected by user override, P0 rule, or gearset/equipped ownership.");
        }

        var isGearsetOrEquipped = container.Type is ContainerType.Equipped or ContainerType.RetainerEquipped
            || ownership?.Flags.HasFlag(OwnershipFlags.Protected) == true
            || ownership?.Evidences.Any(e => e.Source is OwnershipSource.Equipped or OwnershipSource.Gearset && e.Status == OwnershipStatus.Owned) == true;
        if (isGearsetOrEquipped)
        {
            return Blocked(action, DestructiveSafetyStatus.Protected,
                "This item is equipped or in a gearset, so it is kept safe.",
                "Equipped or active gearset member.");
        }

        if (container.Type == ContainerType.RetainerMarket)
        {
            return Blocked(action, DestructiveSafetyStatus.Protected,
                "This item is listed on the Market Board, so it is not treated as disposable.",
                "RetainerMarket container is read-only.");
        }

        var protection = ProtectionCatalog.Evaluate(item.ItemId, meta, protectedSettings);
        if (protection is ProtectionKind.SpecialAccessory or ProtectionKind.UserProtected)
        {
            return Blocked(action, DestructiveSafetyStatus.Protected,
                protection == ProtectionKind.SpecialAccessory
                    ? "This is a special accessory and is kept safe."
                    : "You marked this item as protected, so it is kept safe.",
                ProtectionCatalog.Describe(protection));
        }

        if (protection == ProtectionKind.FieldOperationEquipment)
        {
            return Blocked(action, DestructiveSafetyStatus.Protected,
                "Field Operation equipment is kept safe from disposal.",
                "Field Operation catalog match.");
        }

        // 2. Action eligibility / deferred actions.
        if (action is DestructiveActionKind.GrandCompanyExpertDelivery or DestructiveActionKind.Desynthesis)
        {
            return Blocked(action, DestructiveSafetyStatus.UnsupportedAction,
                "This recommendation is not active yet. It waits for a verified item list.",
                $"{action} is deferred until a curated item-value catalog exists.");
        }

        if (meta is null)
        {
            return Blocked(action, DestructiveSafetyStatus.RequiresManualReview,
                "Item details are missing, so it needs a manual check before disposal.",
                "Missing Lumina metadata.");
        }

        if (meta.IsIndisposable)
        {
            return Blocked(action, DestructiveSafetyStatus.Protected,
                "The game marks this item as indisposable, so it is kept safe.",
                "Lumina IsIndisposable = true.");
        }

        if (action == DestructiveActionKind.NpcSale && meta.VendorSellPrice == 0)
        {
            return Blocked(action, DestructiveSafetyStatus.UnsupportedAction,
                "This item has no NPC sale value.",
                "VendorSellPrice == 0.");
        }

        // 3. Confirm whether a stored copy exists in Armoire or Glamour Dresser.
        var needsArmoireCheck = meta.IsArmoireEligible;
        var needsDresserCheck = meta.IsEquippable || meta.EquipLevel > 0;

        if (ownership is null)
        {
            if (needsArmoireCheck || needsDresserCheck)
            {
                return Blocked(action, DestructiveSafetyStatus.UnknownOwnership,
                    "Storage ownership could not be checked, so this item needs a manual review.",
                    "Ownership analysis unavailable; Armoire/Dresser state unknown.");
            }
        }
        else
        {
            if ((needsArmoireCheck || needsDresserCheck)
                && ownership.HighestConfidence != OwnershipConfidence.Verified)
            {
                return Blocked(action, DestructiveSafetyStatus.UnknownOwnership,
                    "Ownership is stale or unverified, so this item needs a manual check before disposal.",
                    $"Ownership confidence = {ownership.HighestConfidence}; only Verified ownership is trusted.");
            }

            var armoire = ownership.Evidences.FirstOrDefault(e => e.Source == OwnershipSource.Armoire);
            var dresser = ownership.Evidences.FirstOrDefault(e => e.Source == OwnershipSource.GlamourDresser);

            var stored = (armoire?.Status == OwnershipStatus.Owned) || (dresser?.Status == OwnershipStatus.Owned);
            if (stored)
            {
                var storedEvidence = new[] { armoire, dresser }
                    .FirstOrDefault(e => e?.Status == OwnershipStatus.Owned && e.Confidence == OwnershipConfidence.Verified);
                if (storedEvidence is null)
                {
                    return Blocked(action, DestructiveSafetyStatus.UnknownOwnership,
                        "The stored copy is not verified, so this item needs a manual check before disposal.",
                        $"Stored evidence is not Verified (Armoire={armoire?.Confidence}, Dresser={dresser?.Confidence}).");
                }

                return new DestructiveActionAssessment
                {
                    Action = action,
                    Status = DestructiveSafetyStatus.StoredCopyConfirmed,
                    IsAllowed = true,
                    PlayerExplanation = "A copy of this item is already stored safely, so a spare copy can be reviewed.",
                    DiagnosticDetails = $"Stored copy confirmed (Armoire={armoire?.Status}, Dresser={dresser?.Status}).",
                    ReacquisitionDifficulty = ReacquisitionDifficulty.Unknown,
                };
            }

            if (needsArmoireCheck && armoire is null)
            {
                return Blocked(action, DestructiveSafetyStatus.UnknownOwnership,
                    "The Armoire check is unavailable, so this item needs a manual review.",
                    "No Armoire evidence present for an Armoire-eligible item.");
            }

            if (needsDresserCheck && dresser is null)
            {
                return Blocked(action, DestructiveSafetyStatus.UnknownOwnership,
                    "The Glamour Dresser check is unavailable, so this item needs a manual review.",
                    "No Glamour Dresser evidence present for equippable item.");
            }

            if ((needsArmoireCheck && armoire?.Status == OwnershipStatus.Unknown)
                || (needsDresserCheck && dresser?.Status == OwnershipStatus.Unknown))
            {
                return Blocked(action, DestructiveSafetyStatus.UnknownOwnership,
                    "Storage ownership is unknown, so this item needs a manual review.",
                    $"Unknown ownership evidence (Armoire={armoire?.Status}, Dresser={dresser?.Status}).");
            }

            if ((needsArmoireCheck && armoire?.Confidence != OwnershipConfidence.Verified)
                || (needsDresserCheck && dresser?.Confidence != OwnershipConfidence.Verified))
            {
                return Blocked(action, DestructiveSafetyStatus.UnknownOwnership,
                    "Storage ownership is stale or unverified, so this item needs a manual check.",
                    $"Unverified ownership evidence (Armoire={armoire?.Confidence}, Dresser={dresser?.Confidence}).");
            }
        }

        // 4. Reacquisition difficulty when no stored copy is confirmed.
        var reacq = ReacquisitionAssessor.Assess(item.ItemId, meta, reacquisitionSettings);
        if (reacq.Difficulty == ReacquisitionDifficulty.Easy && reacq.IsVerified)
        {
            return new DestructiveActionAssessment
            {
                Action = action,
                Status = DestructiveSafetyStatus.ReacquisitionVerified,
                IsAllowed = true,
                PlayerExplanation = "This item is easy to obtain again, so it can be reviewed for disposal.",
                DiagnosticDetails = reacq.Explanation,
                ReacquisitionDifficulty = reacq.Difficulty,
            };
        }

        if (reacq.Difficulty == ReacquisitionDifficulty.NotEasy)
        {
            return new DestructiveActionAssessment
            {
                Action = action,
                Status = DestructiveSafetyStatus.RequiresManualReview,
                IsAllowed = false,
                PlayerExplanation = "This item is hard to obtain again, so it is kept safe.",
                DiagnosticDetails = reacq.Explanation,
                ReacquisitionDifficulty = reacq.Difficulty,
            };
        }

        return new DestructiveActionAssessment
        {
            Action = action,
            Status = DestructiveSafetyStatus.UnknownReacquisitionDifficulty,
            IsAllowed = false,
            PlayerExplanation = "Ownership could not be confirmed, so this item needs a manual check.",
            DiagnosticDetails = reacq.Explanation,
            ReacquisitionDifficulty = reacq.Difficulty,
        };
    }

    private static DestructiveActionAssessment Blocked(
        DestructiveActionKind action,
        DestructiveSafetyStatus status,
        string playerExplanation,
        string diagnostic) => new()
        {
            Action = action,
            Status = status,
            IsAllowed = false,
            PlayerExplanation = playerExplanation,
            DiagnosticDetails = diagnostic,
            ReacquisitionDifficulty = ReacquisitionDifficulty.Unknown,
        };
}
