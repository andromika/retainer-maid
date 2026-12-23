using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;

namespace RetainerMaid.Core.Ownership;

public interface IOwnershipService
{
    OwnershipAnalysisResult AnalyzeInventory(
        CharacterInventoryState state,
        IMetadataService metadataService,
        DateTimeOffset nowUtc);
}

public sealed class OwnershipService : IOwnershipService
{
    public const string GlamourDresserCacheKey = "glamour_dresser";

    private readonly IGameOwnershipProbe _probe;
    private readonly IOwnershipCacheRepository _cacheRepository;
    private readonly ILogSink _log;

    public OwnershipService(
        IGameOwnershipProbe probe,
        IOwnershipCacheRepository cacheRepository,
        ILogSink? log = null)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _cacheRepository = cacheRepository ?? throw new ArgumentNullException(nameof(cacheRepository));
        _log = log ?? NullLogSink.Instance;
    }

    public OwnershipAnalysisResult AnalyzeInventory(
        CharacterInventoryState state,
        IMetadataService metadataService,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(metadataService);

        if (state.CharacterContentId == 0)
        {
            return new OwnershipAnalysisResult
            {
                AssessmentsBySlotKey = new Dictionary<string, OwnershipAssessment>(),
            };
        }

        var gearsets = _probe.CaptureGearsetMembership();
        var armoireLoaded = _probe.IsCabinetLoaded;

        var (glamourDresserIds, glamourLive, glamourCachedAt) = ResolveGlamourDresserIds(state.CharacterContentId, nowUtc);

        var allStacks = state.Containers
            .SelectMany(c => c.Snapshot.Items.Select(item => (Entry: c, Item: item)))
            .ToList();

        var distinctItemIds = allStacks.Select(x => x.Item.ItemId).Distinct().ToList();
        var metadataById = metadataService.GetItemMetadataBatch(distinctItemIds);

        // Group cross-container inventory locations by ItemId (includes cached/unavailable retainers).
        var locationsByItemId = new Dictionary<uint, List<string>>();
        var totalQtyByItemId = new Dictionary<uint, int>();
        var stackCountByItemId = new Dictionary<uint, int>();

        foreach (var (entry, item) in allStacks)
        {
            if (!locationsByItemId.TryGetValue(item.ItemId, out var locs))
            {
                locs = [];
                locationsByItemId[item.ItemId] = locs;
            }

            if (!locs.Contains(entry.Snapshot.DisplayName, StringComparer.Ordinal))
            {
                locs.Add(entry.Snapshot.DisplayName);
            }

            totalQtyByItemId[item.ItemId] = totalQtyByItemId.GetValueOrDefault(item.ItemId) + item.Quantity;
            stackCountByItemId[item.ItemId] = stackCountByItemId.GetValueOrDefault(item.ItemId) + 1;
        }

        var assessments = new Dictionary<string, OwnershipAssessment>(allStacks.Count, StringComparer.Ordinal);

        foreach (var (entry, item) in allStacks)
        {
            metadataById.TryGetValue(item.ItemId, out var meta);
            var evidences = new List<OwnershipEvidence>();
            var flags = OwnershipFlags.None;

            // 1. Equipped check
            if (entry.Snapshot.Type == ContainerType.Equipped)
            {
                flags |= OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned;
                evidences.Add(new OwnershipEvidence(
                    OwnershipSource.Equipped,
                    OwnershipStatus.Owned,
                    OwnershipConfidence.Verified,
                    "Currently equipped on character."));
            }

            // 2. Gearset membership check
            if (gearsets.IsAvailable && gearsets.ItemIdToGearsets.TryGetValue(item.ItemId, out var setNames) && setNames.Count > 0)
            {
                flags |= OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned;
                evidences.Add(new OwnershipEvidence(
                    OwnershipSource.Gearset,
                    OwnershipStatus.Owned,
                    OwnershipConfidence.Verified,
                    $"Member of gearset(s): {string.Join(", ", setNames)}."));
            }
            else if (!gearsets.IsAvailable)
            {
                evidences.Add(new OwnershipEvidence(
                    OwnershipSource.Gearset,
                    OwnershipStatus.Unknown,
                    OwnershipConfidence.Unverified,
                    "Gearset module unavailable."));
            }

            // 3. Armoire (Cabinet) check
            if (meta is { IsArmoireEligible: true, CabinetRowId: not null })
            {
                if (armoireLoaded)
                {
                    var inArmoire = _probe.IsItemInArmoire(meta.CabinetRowId.Value);
                    if (inArmoire == true)
                    {
                        flags |= OwnershipFlags.AlreadyOwned | OwnershipFlags.Redundant | OwnershipFlags.Reclaimable;
                        evidences.Add(new OwnershipEvidence(
                            OwnershipSource.Armoire,
                            OwnershipStatus.Owned,
                            OwnershipConfidence.Verified,
                            "Already stored in Armoire."));
                    }
                    else if (inArmoire == false)
                    {
                        evidences.Add(new OwnershipEvidence(
                            OwnershipSource.Armoire,
                            OwnershipStatus.NotOwned,
                            OwnershipConfidence.Verified,
                            "Eligible for Armoire storage (not currently stored)."));
                    }
                }
                else
                {
                    evidences.Add(new OwnershipEvidence(
                        OwnershipSource.Armoire,
                        OwnershipStatus.Unknown,
                        OwnershipConfidence.Unverified,
                        "Armoire-eligible; Cabinet state not loaded."));
                }
            }

            // 4. Glamour Dresser check
            if (meta is { IsEquippable: true, EquipLevel: > 1 } && glamourDresserIds is not null)
            {
                if (glamourDresserIds.Contains(item.ItemId))
                {
                    flags |= OwnershipFlags.AlreadyOwned | OwnershipFlags.Redundant;
                    evidences.Add(new OwnershipEvidence(
                        OwnershipSource.GlamourDresser,
                        OwnershipStatus.Owned,
                        glamourLive ? OwnershipConfidence.Verified : OwnershipConfidence.Cached,
                        glamourLive
                            ? "Present in Glamour Dresser (live)."
                            : $"Present in Glamour Dresser (cached {glamourCachedAt:yyyy-MM-dd HH:mm} UTC)."));
                }
            }
            else if (glamourDresserIds is null && (meta is { IsEquippable: true, EquipLevel: > 1 } or { IsUnique: true, EquipLevel: > 1 }))
            {
                evidences.Add(new OwnershipEvidence(
                    OwnershipSource.GlamourDresser,
                    OwnershipStatus.Unknown,
                    OwnershipConfidence.Unverified,
                    "Glamour Dresser not yet scanned."));
            }

            // 5. Collectible unlock check (minion, mount, orchestrion, card, emote, etc.)
            if (meta is not null && meta.ItemActionType != 0)
            {
                var (unlockStatus, unlockConf, unlockDetail) = _probe.CheckCollectibleUnlock(meta);
                if (unlockStatus != OwnershipStatus.NotOwned || unlockConf != OwnershipConfidence.Unverified)
                {
                    if (unlockStatus == OwnershipStatus.Owned)
                    {
                        flags |= OwnershipFlags.AlreadyOwned | OwnershipFlags.Redundant;
                    }

                    evidences.Add(new OwnershipEvidence(
                        OwnershipSource.UnlockState,
                        unlockStatus,
                        unlockConf,
                        unlockDetail));
                }
            }

            // 6. Cross-container duplicate detection (accounting for cached/unavailable retainers)
            var totalQty = totalQtyByItemId.GetValueOrDefault(item.ItemId);
            var stackCount = stackCountByItemId.GetValueOrDefault(item.ItemId);
            var isNonStackableOrUnique = meta is not null && (meta.IsUnique || meta.StackSize <= 1);
            var hasDuplicateInInventories = (isNonStackableOrUnique && totalQty > 1) || (stackCount > 1 && meta is { StackSize: > 1 });

            if (isNonStackableOrUnique && totalQty > 1)
            {
                flags |= OwnershipFlags.AlreadyOwned | OwnershipFlags.Redundant;
                evidences.Add(new OwnershipEvidence(
                    OwnershipSource.InventoryDuplicate,
                    OwnershipStatus.Owned,
                    OwnershipConfidence.Verified,
                    $"{totalQty} copies across {string.Join(", ", locationsByItemId[item.ItemId])}."));
            }
            else if (hasDuplicateInInventories && meta is { StackSize: > 1 })
            {
                evidences.Add(new OwnershipEvidence(
                    OwnershipSource.InventoryDuplicate,
                    OwnershipStatus.Owned,
                    OwnershipConfidence.Verified,
                    $"Split across {stackCount} stacks in {string.Join(", ", locationsByItemId[item.ItemId])}."));
            }

            // 7. Reclaimability / tradability qualifiers for redundant items
            if (flags.HasFlag(OwnershipFlags.Redundant) && meta is not null)
            {
                if (ItemTradeability.CanSellOnMarket(item, meta))
                {
                    flags |= OwnershipFlags.TradableDuplicate;
                }
                else if (meta.IsArmoireEligible)
                {
                    flags |= OwnershipFlags.Reclaimable;
                }
                else if (meta.IsIndisposable)
                {
                    flags |= OwnershipFlags.Irreplaceable;
                }
            }

            var overallStatus = DetermineOverallStatus(evidences);
            var highestConf = evidences.Count > 0 ? evidences.Max(e => e.Confidence) : OwnershipConfidence.Unverified;
            var summary = BuildSummary(overallStatus, flags, evidences);

            var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
            assessments[slotKey] = new OwnershipAssessment
            {
                ItemId = item.ItemId,
                IdentityKey = item.IdentityKey,
                OverallStatus = overallStatus,
                HighestConfidence = highestConf,
                Flags = flags,
                TotalOwnedQuantity = totalQty,
                ContainerLocations = locationsByItemId[item.ItemId],
                Evidences = evidences,
                Summary = summary,
            };
        }

        _log.Debug($"Ownership analysis completed for {assessments.Count} slots (Gearsets={gearsets.IsAvailable}, Armoire={armoireLoaded}, DresserLive={glamourLive}).");

        return new OwnershipAnalysisResult
        {
            AssessmentsBySlotKey = assessments,
            GearsetsLoaded = gearsets.IsAvailable,
            ArmoireLoaded = armoireLoaded,
            GlamourDresserLive = glamourLive,
            GlamourDresserCachedAtUtc = glamourCachedAt,
        };
    }

    private (IReadOnlySet<uint>? Ids, bool IsLive, DateTimeOffset? CachedAtUtc) ResolveGlamourDresserIds(ulong characterContentId, DateTimeOffset nowUtc)
    {
        if (_probe.IsGlamourDresserLoaded)
        {
            var liveIds = _probe.CaptureGlamourDresserItemIds();
            if (liveIds is not null)
            {
                _cacheRepository.SaveOwnedItemSet(characterContentId, GlamourDresserCacheKey, liveIds, nowUtc);
                return (liveIds, true, nowUtc);
            }
        }

        var (cachedIds, cachedAt) = _cacheRepository.LoadOwnedItemSet(characterContentId, GlamourDresserCacheKey);
        return cachedAt.HasValue
            ? (cachedIds, false, cachedAt)
            : (null, false, null);
    }

    private static OwnershipStatus DetermineOverallStatus(List<OwnershipEvidence> evidences)
    {
        if (evidences.Any(e => e.Status == OwnershipStatus.Owned))
        {
            return OwnershipStatus.Owned;
        }

        if (evidences.Any(e => e.Status == OwnershipStatus.Unknown))
        {
            return OwnershipStatus.Unknown;
        }

        if (evidences.Any(e => e.Status == OwnershipStatus.NotOwned))
        {
            return OwnershipStatus.NotOwned;
        }

        return OwnershipStatus.Unknown;
    }

    private static string BuildSummary(OwnershipStatus status, OwnershipFlags flags, List<OwnershipEvidence> evidences)
    {
        if (flags.HasFlag(OwnershipFlags.Protected))
        {
            return "Protected (Equipped/Gearset)";
        }

        if (flags.HasFlag(OwnershipFlags.TradableDuplicate))
        {
            return "Tradable Duplicate";
        }

        if (flags.HasFlag(OwnershipFlags.Redundant))
        {
            return flags.HasFlag(OwnershipFlags.Reclaimable)
                ? "Redundant (Armoire/Reclaimable)"
                : "Redundant";
        }

        if (status == OwnershipStatus.NotOwned)
        {
            return "Not Unlocked";
        }

        if (evidences.Any(e => e.Source == OwnershipSource.InventoryDuplicate))
        {
            return "Split Across Stacks";
        }

        return status == OwnershipStatus.Unknown ? "Unverified" : "Owned";
    }
}
