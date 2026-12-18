using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Isolated unsafe probe for Gearsets, Armoire (Cabinet), Glamour Dresser (MirageManager),
/// and collectible unlock state (UIState / PlayerState).
/// </summary>
public sealed unsafe class DalamudOwnershipProbe : IGameOwnershipProbe
{
    private const uint HqOffset = 1_000_000;

    public GearsetMembershipSnapshot CaptureGearsetMembership()
    {
        var module = RaptureGearsetModule.Instance();
        if (module == null)
        {
            return new GearsetMembershipSnapshot { IsAvailable = false };
        }

        var map = new Dictionary<uint, List<string>>();
        var entries = module->Entries;
        for (var i = 0; i < entries.Length; i++)
        {
            if (!module->IsValidGearset(i))
            {
                continue;
            }

            ref readonly var entry = ref entries[i];
            var setName = string.IsNullOrWhiteSpace(entry.NameString)
                ? $"Gearset {i + 1}"
                : entry.NameString;

            var items = entry.Items;
            for (var slot = 0; slot < items.Length; slot++)
            {
                var rawId = items[slot].ItemId;
                if (rawId == 0)
                {
                    continue;
                }

                var baseId = rawId >= HqOffset ? rawId % HqOffset : rawId;
                if (!map.TryGetValue(baseId, out var names))
                {
                    names = [];
                    map[baseId] = names;
                }

                if (!names.Contains(setName, StringComparer.Ordinal))
                {
                    names.Add(setName);
                }
            }
        }

        var readonlyMap = map.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)kvp.Value);

        return new GearsetMembershipSnapshot
        {
            IsAvailable = true,
            ItemIdToGearsets = readonlyMap,
        };
    }

    public bool IsCabinetLoaded
    {
        get
        {
            var ui = UIState.Instance();
            return ui != null && ui->Cabinet.IsCabinetLoaded();
        }
    }

    public bool? IsItemInArmoire(uint cabinetRowId)
    {
        var ui = UIState.Instance();
        if (ui == null || !ui->Cabinet.IsCabinetLoaded())
        {
            return null;
        }

        return ui->Cabinet.IsItemInCabinet(cabinetRowId);
    }

    public bool IsGlamourDresserLoaded
    {
        get
        {
            var mirage = MirageManager.Instance();
            if (mirage != null && mirage->PrismBoxLoaded)
            {
                return true;
            }

            var finder = ItemFinderModule.Instance();
            return finder != null && finder->IsGlamourDresserCached;
        }
    }

    public IReadOnlySet<uint>? CaptureGlamourDresserItemIds()
    {
        var mirage = MirageManager.Instance();
        if (mirage != null && mirage->PrismBoxLoaded)
        {
            var set = new HashSet<uint>();
            var ids = mirage->PrismBoxItemIds;
            for (var i = 0; i < ids.Length; i++)
            {
                var rawId = ids[i];
                if (rawId == 0)
                {
                    continue;
                }

                var baseId = rawId >= HqOffset ? rawId % HqOffset : rawId;
                set.Add(baseId);
            }
            return set;
        }

        var finder = ItemFinderModule.Instance();
        if (finder != null && finder->IsGlamourDresserCached)
        {
            var set = new HashSet<uint>();
            var ids = finder->GlamourDresserItemIds;
            for (var i = 0; i < ids.Length; i++)
            {
                var rawId = ids[i];
                if (rawId == 0)
                {
                    continue;
                }

                var baseId = rawId >= HqOffset ? rawId % HqOffset : rawId;
                set.Add(baseId);
            }
            return set;
        }

        return null;
    }

    public (OwnershipStatus Status, OwnershipConfidence Confidence, string Detail) CheckCollectibleUnlock(ItemMetadata metadata)
    {
        var ui = UIState.Instance();
        var ps = PlayerState.Instance();
        if (ui == null || ps == null)
        {
            return (OwnershipStatus.Unknown, OwnershipConfidence.Unverified, "UIState/PlayerState unavailable.");
        }

        var data0 = metadata.ItemActionData0;
        switch (metadata.ItemActionType)
        {
            case 853:
                return ui->IsCompanionUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Minion unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Minion not unlocked.");

            case 1322:
                return ps->IsMountUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Mount unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Mount not unlocked.");

            case 25183:
                return ps->IsOrchestrionRollUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Orchestrion Roll unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Orchestrion Roll not unlocked.");

            case 3357:
                return ui->IsTripleTriadCardUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Triple Triad Card unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Triple Triad Card not unlocked.");

            case 2633:
                return ui->IsUnlockLinkUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Unlock link (emote/hairstyle/etc.) unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Unlock link not unlocked.");

            case 1013:
                return ui->IsUnlockLinkUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Chocobo Barding unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Chocobo Barding not unlocked.");

            case 20086:
                return ps->IsOrnamentUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Fashion Accessory unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Fashion Accessory not unlocked.");

            case 2136:
                return ps->IsSecretRecipeBookUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Master Recipe Book unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Master Recipe Book not unlocked.");

            case 4107:
                return ps->IsFolkloreBookUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Folklore Tome unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Folklore Tome not unlocked.");

            case 29459:
                return ps->IsFramersKitUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Framer's Kit unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Framer's Kit not unlocked.");

            case 37312:
                return ps->IsGlassesStyleUnlocked(data0)
                    ? (OwnershipStatus.Owned, OwnershipConfidence.Verified, "Facewear unlocked.")
                    : (OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Facewear not unlocked.");

            default:
                return (OwnershipStatus.Unknown, OwnershipConfidence.Unverified, $"Unmapped ItemAction type {metadata.ItemActionType}.");
        }
    }
}
