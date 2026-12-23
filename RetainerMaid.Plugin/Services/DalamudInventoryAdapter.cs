using Dalamud.Game.Inventory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using CoreItemFlags = RetainerMaid.Core.Inventory.ItemFlags;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Read-only Dalamud / FFXIVClientStructs inventory adapter.
/// Isolates all unsafe game memory reads behind IInventoryDiscoveryService.
/// </summary>
public sealed unsafe class DalamudInventoryAdapter : IInventoryDiscoveryService
{
    public const string PlayerInventoryId = "player:inventory";
    public const string PlayerArmouryId = "player:armoury";
    public const string PlayerEquippedId = "player:equipped";
    public const string PlayerSaddlebagId = "player:saddlebag";
    public const string PlayerPremiumSaddlebagId = "player:premium_saddlebag";

    private static readonly InventoryType[] PlayerBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    private static readonly InventoryType[] ArmouryBags =
    [
        InventoryType.ArmoryMainHand,
        InventoryType.ArmoryOffHand,
        InventoryType.ArmoryHead,
        InventoryType.ArmoryBody,
        InventoryType.ArmoryHands,
        InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets,
        InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings,
        InventoryType.ArmorySoulCrystal,
    ];

    private static readonly InventoryType[] SaddlebagBags =
    [
        InventoryType.SaddleBag1,
        InventoryType.SaddleBag2,
    ];

    private static readonly InventoryType[] PremiumSaddlebagBags =
    [
        InventoryType.PremiumSaddleBag1,
        InventoryType.PremiumSaddleBag2,
    ];

    private static readonly InventoryType[] RetainerBags =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly IGameInventory _gameInventory;
    private readonly IInventoryIdentityService _identityService;
    private readonly IMetadataService _metadataService;

    public DalamudInventoryAdapter(
        IClientState clientState,
        IPlayerState playerState,
        IGameInventory gameInventory,
        IInventoryIdentityService identityService,
        IMetadataService metadataService)
    {
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
        _gameInventory = gameInventory ?? throw new ArgumentNullException(nameof(gameInventory));
        _identityService = identityService ?? throw new ArgumentNullException(nameof(identityService));
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
    }

    public bool IsCharacterLoaded => _clientState.IsLoggedIn && _playerState.IsLoaded && _playerState.ContentId != 0;

    /// <summary>When true, retainers are named "Retainer 1", "Retainer 2", ... instead of their real names.</summary>
    public bool AnonymizeRetainerNames { get; set; }

    /// <summary>Returns the currently open retainer's ID if its inventory pages are live-loaded.</summary>
    public ulong? GetLiveLoadedRetainerId()
    {
        if (!IsCharacterLoaded)
        {
            return null;
        }

        var invManager = InventoryManager.Instance();
        var rm = RetainerManager.Instance();
        if (invManager == null || rm == null || !rm->IsReady)
        {
            return null;
        }

        var active = rm->GetActiveRetainer();
        if (active == null || active->RetainerId == 0 || !active->Available)
        {
            return null;
        }

        return AreAllLoaded(invManager, RetainerBags) ? active->RetainerId : null;
    }

    /// <summary>Returns true when Chocobo Saddlebag bags are live-loaded in memory.</summary>
    public bool IsSaddlebagLiveLoaded()
    {
        if (!IsCharacterLoaded)
        {
            return false;
        }

        var invManager = InventoryManager.Instance();
        return invManager != null && AreAllLoaded(invManager, SaddlebagBags);
    }

    /// <summary>Returns the armory InventoryType for an equippable item, if it has a section.</summary>
    public bool TryGetArmouryInventoryType(uint itemId, out InventoryType inventoryType)
    {
        var subKey = SlotLinearMapper.ArmourySubKeyForItem(_metadataService.GetItemMetadata(itemId));
        if (subKey is not null && Enum.TryParse(subKey, out inventoryType))
        {
            return true;
        }

        inventoryType = default;
        return false;
    }

    public ulong CurrentCharacterContentId => _playerState.IsLoaded ? _playerState.ContentId : 0;

    public string CurrentCharacterName => _playerState.IsLoaded ? _playerState.CharacterName : string.Empty;

    public string CurrentHomeWorld =>
        _playerState.IsLoaded && _playerState.HomeWorld.IsValid
            ? _playerState.HomeWorld.Value.Name.ExtractText()
            : string.Empty;

    public string CurrentDataCenter =>
        _playerState.IsLoaded
        && _playerState.HomeWorld.IsValid
        && _playerState.HomeWorld.Value.DataCenter.IsValid
            ? _playerState.HomeWorld.Value.DataCenter.Value.Name.ExtractText()
            : string.Empty;

    public IReadOnlyList<ContainerDescriptor> DiscoverContainers()
    {
        if (!IsCharacterLoaded)
        {
            return [];
        }

        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return [];
        }

        var result = new List<ContainerDescriptor>();

        var playerLoaded = AreAllLoaded(invManager, PlayerBags);
        result.Add(new ContainerDescriptor
        {
            ContainerId = PlayerInventoryId,
            DisplayName = "Player Inventory",
            Type = ContainerType.PlayerInventory,
            Capacity = MeasureCapacity(invManager, PlayerBags, fallback: 140),
            Access = playerLoaded ? ContainerAccess.Live : ContainerAccess.Unknown,
            Capabilities = playerLoaded ? ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached : ContainerCapabilities.ReadCached,
            IsAvailable = true,
            CanReadLive = playerLoaded,
        });

        var armouryLoaded = AreAllLoaded(invManager, ArmouryBags);
        result.Add(new ContainerDescriptor
        {
            ContainerId = PlayerArmouryId,
            DisplayName = "Armoury Chest",
            Type = ContainerType.ArmouryChest,
            Capacity = MeasureCapacity(invManager, ArmouryBags, fallback: 420),
            Access = armouryLoaded ? ContainerAccess.Live : ContainerAccess.Unknown,
            Capabilities = armouryLoaded ? ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached : ContainerCapabilities.ReadCached,
            IsAvailable = true,
            CanReadLive = armouryLoaded,
        });

        var equippedLoaded = IsContainerLoaded(invManager, InventoryType.EquippedItems);
        result.Add(new ContainerDescriptor
        {
            ContainerId = PlayerEquippedId,
            DisplayName = "Equipped Gear",
            Type = ContainerType.Equipped,
            Capacity = MeasureCapacity(invManager, [InventoryType.EquippedItems], fallback: 14),
            Access = equippedLoaded ? ContainerAccess.Live : ContainerAccess.Unknown,
            Capabilities = equippedLoaded ? ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached : ContainerCapabilities.ReadCached,
            IsAvailable = true,
            CanReadLive = equippedLoaded,
        });

        var saddlebagLoaded = AreAllLoaded(invManager, SaddlebagBags);
        result.Add(new ContainerDescriptor
        {
            ContainerId = PlayerSaddlebagId,
            DisplayName = "Chocobo Saddlebag",
            Type = ContainerType.Saddlebag,
            Capacity = MeasureCapacity(invManager, SaddlebagBags, fallback: 70),
            Access = saddlebagLoaded ? ContainerAccess.Live : ContainerAccess.Cached,
            Capabilities = saddlebagLoaded ? ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached : ContainerCapabilities.ReadCached,
            IsAvailable = true,
            CanReadLive = saddlebagLoaded,
        });

        var premiumLoaded = AreAllLoaded(invManager, PremiumSaddlebagBags);
        result.Add(new ContainerDescriptor
        {
            ContainerId = PlayerPremiumSaddlebagId,
            DisplayName = "Premium Saddlebag",
            Type = ContainerType.PremiumSaddlebag,
            Capacity = MeasureCapacity(invManager, PremiumSaddlebagBags, fallback: 70),
            Access = premiumLoaded ? ContainerAccess.Live : ContainerAccess.Cached,
            Capabilities = premiumLoaded ? ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached : ContainerCapabilities.ReadCached,
            IsAvailable = true,
            CanReadLive = premiumLoaded,
        });

        DiscoverRetainers(invManager, result);

        // Explicitly surface unsupported storage systems so unknowns stay transparent.
        result.Add(CreateUnsupportedDescriptor("unsupported:glamour_dresser", "Glamour Dresser (Not Supported Yet)", ContainerType.GlamourDresser, 800));
        result.Add(CreateUnsupportedDescriptor("unsupported:armoire", "Armoire (Not Supported Yet)", ContainerType.Armoire, 0));
        result.Add(CreateUnsupportedDescriptor("unsupported:fc_chest", "Free Company Chest (Not Supported Yet)", ContainerType.FreeCompanyChest, 0, ContainerCapabilities.SharedOwnership | ContainerCapabilities.PermissionRestricted));
        result.Add(CreateUnsupportedDescriptor("unsupported:housing", "Housing Storage (Not Supported Yet)", ContainerType.HousingStorage, 0));

        return result;
    }

    public ContainerSnapshot? CaptureLiveSnapshot(string containerId, DateTimeOffset nowUtc)
    {
        if (!IsCharacterLoaded)
        {
            return null;
        }

        var invManager = InventoryManager.Instance();
        if (invManager == null)
        {
            return null;
        }

        var descriptor = DiscoverContainers().FirstOrDefault(c => string.Equals(c.ContainerId, containerId, StringComparison.Ordinal));
        if (descriptor is null || !descriptor.CanReadLive)
        {
            return null;
        }

        InventoryType[]? subContainers = containerId switch
        {
            PlayerInventoryId => PlayerBags,
            PlayerArmouryId => ArmouryBags,
            PlayerEquippedId => [InventoryType.EquippedItems],
            PlayerSaddlebagId => SaddlebagBags,
            PlayerPremiumSaddlebagId => PremiumSaddlebagBags,
            _ when containerId.StartsWith("retainer:", StringComparison.Ordinal) => RetainerBags,
            _ when containerId.StartsWith("retainer_market:", StringComparison.Ordinal) => [InventoryType.RetainerMarket],
            _ => null,
        };

        if (subContainers is null || !AreAllLoaded(invManager, subContainers))
        {
            return null;
        }

        var items = new List<ItemStack>();
        foreach (var invType in subContainers)
        {
            var container = invManager->GetInventoryContainer(invType);
            if (container == null || !container->IsLoaded)
            {
                return null;
            }

            // Read directly from Dalamud's IGameInventory (validated game inventory view)
            var dalamudItems = _gameInventory.GetInventoryItems((GameInventoryType)(int)invType);
            for (var i = 0; i < dalamudItems.Length; i++)
            {
                var gItem = dalamudItems[i];
                var baseItemId = gItem.BaseItemId != 0 ? gItem.BaseItemId : gItem.ItemId;
                if (gItem.IsEmpty || baseItemId == 0 || gItem.Quantity <= 0)
                {
                    continue;
                }

                var slotIndex = (int)gItem.InventorySlot;
                // Skip symbolic/phantom slots if present in raw InventoryManager
                var rawSlot = slotIndex >= 0 && slotIndex < container->Size
                    ? container->GetInventorySlot(slotIndex)
                    : null;
                if (rawSlot != null && rawSlot->IsSymbolic)
                {
                    continue;
                }

                var itemMeta = _metadataService.GetItemMetadata(baseItemId);
                var maxStackSize = itemMeta?.StackSize ?? 1;
                var flags = CoreItemFlags.None;
                if (gItem.IsHq)
                {
                    flags |= CoreItemFlags.HighQuality;
                }
                if (gItem.IsCompanyCrestApplied)
                {
                    flags |= CoreItemFlags.CompanyCrestApplied;
                }
                if (gItem.IsRelic)
                {
                    flags |= CoreItemFlags.Relic;
                }
                if (gItem.IsCollectable)
                {
                    flags |= CoreItemFlags.Collectable;
                }

                var stack = new ItemStack
                {
                    ContainerId = containerId,
                    SubContainerKey = invType.ToString(),
                    SlotIndex = slotIndex,
                    ItemId = baseItemId,
                    Quantity = gItem.Quantity,
                    IsHq = gItem.IsHq,
                    SpiritbondOrCollectability = rawSlot != null
                        ? rawSlot->SpiritbondOrCollectability
                        : (ushort)Math.Clamp(gItem.SpiritbondOrCollectability, 0u, ushort.MaxValue),
                    Condition = rawSlot != null
                        ? rawSlot->Condition
                        : (ushort)Math.Clamp(gItem.Condition, 0u, ushort.MaxValue),
                    // Read raw InventoryItem.Materia/MateriaGrades directly so non-gear items that
                    // pack metadata into materia slots (such as Ceremony Invitation #8699 dates)
                    // are never stripped by Dalamud's GameInventoryItem.Materia property.
                    MateriaIds = rawSlot != null ? rawSlot->Materia.ToArray() : gItem.Materia.ToArray(),
                    MateriaGrades = rawSlot != null ? rawSlot->MateriaGrades.ToArray() : gItem.MateriaGrade.ToArray(),
                    StainIds = rawSlot != null ? rawSlot->Stains.ToArray() : gItem.Stains.ToArray(),
                    GlamourId = rawSlot != null ? rawSlot->GlamourId : gItem.GlamourId,
                    CrafterContentId = rawSlot != null ? rawSlot->CrafterContentId : 0UL,
                    Flags = flags,
                    CapturedAtUtc = nowUtc,
                };

                var identityKey = _identityService.ComputeIdentityKey(stack, maxStackSize);
                items.Add(new ItemStack
                {
                    ContainerId = stack.ContainerId,
                    SubContainerKey = stack.SubContainerKey,
                    SlotIndex = stack.SlotIndex,
                    ItemId = stack.ItemId,
                    Quantity = stack.Quantity,
                    IsHq = stack.IsHq,
                    SpiritbondOrCollectability = stack.SpiritbondOrCollectability,
                    Condition = stack.Condition,
                    MateriaIds = stack.MateriaIds,
                    MateriaGrades = stack.MateriaGrades,
                    StainIds = stack.StainIds,
                    GlamourId = stack.GlamourId,
                    CrafterContentId = stack.CrafterContentId,
                    Flags = stack.Flags,
                    CapturedAtUtc = stack.CapturedAtUtc,
                    IdentityKey = identityKey,
                });
            }
        }

        return new ContainerSnapshot
        {
            ContainerId = descriptor.ContainerId,
            DisplayName = descriptor.DisplayName,
            Type = descriptor.Type,
            Capacity = descriptor.Capacity,
            IsAvailable = descriptor.IsAvailable,
            Access = ContainerAccess.Live,
            Capabilities = descriptor.Capabilities,
            RetainerId = descriptor.RetainerId,
            RetainerOrder = descriptor.RetainerOrder,
            IsPaidRetainer = descriptor.IsPaidRetainer,
            CapturedAtUtc = nowUtc,
            IsLiveCapture = true,
            Items = items,
        };
    }

    public ContainerSnapshot? CaptureGameCachedSnapshot(string containerId, DateTimeOffset nowUtc)
    {
        if (!IsCharacterLoaded)
        {
            return null;
        }

        var finder = ItemFinderModule.Instance();
        if (finder == null)
        {
            return null;
        }

        var descriptor = DiscoverContainers().FirstOrDefault(c => string.Equals(c.ContainerId, containerId, StringComparison.Ordinal));
        if (descriptor is null)
        {
            return null;
        }

        if (containerId == PlayerSaddlebagId && finder->IsSaddleBagCached)
        {
            var items = ReadItemFinderSlots(containerId, finder->SaddleBagItemIds, finder->SaddleBagItemCount, "SaddleBag", 35, nowUtc);
            return BuildGameCachedSnapshot(descriptor, nowUtc, items);
        }

        if (containerId == PlayerPremiumSaddlebagId && finder->IsSaddleBagCached)
        {
            var items = ReadItemFinderSlots(containerId, finder->PremiumSaddleBagItemIds, finder->PremiumSaddleBagItemCount, "PremiumSaddleBag", 35, nowUtc);
            return BuildGameCachedSnapshot(descriptor, nowUtc, items);
        }

        if (descriptor.Type == ContainerType.Retainer && descriptor.RetainerId.HasValue && finder->IsRetainerManagerReady)
        {
            if (finder->RetainerInventories.TryGetValue(descriptor.RetainerId.Value, out var ptr, false) && ptr.Value != null)
            {
                var items = ReadItemFinderSlots(containerId, ptr.Value->ItemIds, ptr.Value->ItemCount, "RetainerPage", 25, nowUtc);
                return BuildGameCachedSnapshot(descriptor, nowUtc, items);
            }
        }

        return null;
    }

    private List<ItemStack> ReadItemFinderSlots(
        string containerId,
        Span<uint> rawIds,
        Span<ushort> counts,
        string subKeyPrefix,
        int pageSize,
        DateTimeOffset nowUtc)
    {
        var len = Math.Min(rawIds.Length, counts.Length);
        var items = new List<ItemStack>();

        for (var i = 0; i < len; i++)
        {
            var rawId = rawIds[i];
            var qty = counts[i];
            if (rawId == 0 || qty == 0)
            {
                continue;
            }

            var isHq = rawId >= 1_000_000;
            var isCollectable = !isHq && rawId >= 500_000;
            var baseId = isHq
                ? rawId % 1_000_000
                : (isCollectable ? rawId % 500_000 : rawId);

            if (baseId == 0)
            {
                continue;
            }

            var flags = CoreItemFlags.None;
            if (isHq)
            {
                flags |= CoreItemFlags.HighQuality;
            }
            if (isCollectable)
            {
                flags |= CoreItemFlags.Collectable;
            }

            var page = 1 + (i / pageSize);
            var slot = i % pageSize;
            var meta = _metadataService.GetItemMetadata(baseId);
            var maxStack = meta?.StackSize ?? 1;

            var draft = new ItemStack
            {
                ContainerId = containerId,
                SubContainerKey = $"{subKeyPrefix}{page}",
                SlotIndex = slot,
                ItemId = baseId,
                Quantity = qty,
                IsHq = isHq,
                Flags = flags,
                CapturedAtUtc = nowUtc,
            };

            var idKey = _identityService.ComputeIdentityKey(draft, maxStack);
            items.Add(new ItemStack
            {
                ContainerId = draft.ContainerId,
                SubContainerKey = draft.SubContainerKey,
                SlotIndex = draft.SlotIndex,
                ItemId = draft.ItemId,
                Quantity = draft.Quantity,
                IsHq = draft.IsHq,
                Flags = draft.Flags,
                CapturedAtUtc = draft.CapturedAtUtc,
                IdentityKey = idKey,
            });
        }

        return items;
    }

    private static ContainerSnapshot BuildGameCachedSnapshot(ContainerDescriptor descriptor, DateTimeOffset nowUtc, List<ItemStack> items) => new()
    {
        ContainerId = descriptor.ContainerId,
        DisplayName = descriptor.DisplayName,
        Type = descriptor.Type,
        Capacity = descriptor.Capacity,
        IsAvailable = descriptor.IsAvailable,
        Access = ContainerAccess.Cached,
        Capabilities = descriptor.Capabilities,
        RetainerId = descriptor.RetainerId,
        RetainerOrder = descriptor.RetainerOrder,
        IsPaidRetainer = descriptor.IsPaidRetainer,
        CapturedAtUtc = nowUtc,
        IsLiveCapture = false,
        Items = items,
    };

    private void DiscoverRetainers(InventoryManager* invManager, List<ContainerDescriptor> result)
    {
        var retainerManager = RetainerManager.Instance();
        if (retainerManager == null || !retainerManager->IsReady)
        {
            return;
        }

        var activeRetainer = retainerManager->GetActiveRetainer();
        var activeRetainerId = activeRetainer != null ? activeRetainer->RetainerId : 0UL;
        var retainers = retainerManager->Retainers;
        var registrationIndex = 0;

        // Iterate the raw RetainerManager.Retainers array rather than GetRetainerBySortedIndex:
        // Retainers[i] preserves the server's oldest-to-newest registration order (slots 0-1 are
        // the 2 free retainers, slots 2+ are paid extra retainers), whereas GetRetainerBySortedIndex
        // follows the player's custom Summoning Bell DisplayOrder.
        for (var i = 0; i < retainers.Length; i++)
        {
            ref var retainer = ref retainers[i];
            if (retainer.RetainerId == 0)
            {
                continue;
            }

            var retainerOrder = registrationIndex++;
            var retainerId = retainer.RetainerId;
            var isPaidRetainer = retainerOrder >= 2;
            var name = AnonymizeRetainerNames || string.IsNullOrWhiteSpace(retainer.NameString)
                ? $"Retainer {retainerOrder + 1}"
                : retainer.NameString;

            var isCurrentActive = activeRetainerId == retainerId;
            var pagesLoaded = isCurrentActive && AreAllLoaded(invManager, RetainerBags);
            var canReadInv = retainer.Available && pagesLoaded;

            result.Add(new ContainerDescriptor
            {
                ContainerId = $"retainer:{retainerId}",
                DisplayName = name,
                Type = ContainerType.Retainer,
                Capacity = pagesLoaded ? MeasureCapacity(invManager, RetainerBags, fallback: 175) : 175,
                Access = !retainer.Available
                    ? ContainerAccess.Inaccessible
                    : (canReadInv ? ContainerAccess.Live : ContainerAccess.BellRequired),
                Capabilities = canReadInv
                    ? ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached
                    : ContainerCapabilities.ReadCached,
                IsAvailable = retainer.Available,
                CanReadLive = canReadInv,
                RetainerId = retainerId,
                RetainerOrder = retainerOrder,
                IsPaidRetainer = isPaidRetainer,
            });

            var marketLoaded = isCurrentActive && IsContainerLoaded(invManager, InventoryType.RetainerMarket);
            var canReadMarket = retainer.Available && marketLoaded;

            result.Add(new ContainerDescriptor
            {
                ContainerId = $"retainer_market:{retainerId}",
                DisplayName = $"{name} (Market Listings)",
                Type = ContainerType.RetainerMarket,
                Capacity = 20,
                Access = !retainer.Available
                    ? ContainerAccess.Inaccessible
                    : (canReadMarket ? ContainerAccess.Live : ContainerAccess.BellRequired),
                Capabilities = canReadMarket
                    ? ContainerCapabilities.ReadLive | ContainerCapabilities.ReadCached
                    : ContainerCapabilities.ReadCached,
                IsAvailable = retainer.Available,
                CanReadLive = canReadMarket,
                RetainerId = retainerId,
                RetainerOrder = retainerOrder,
                IsPaidRetainer = isPaidRetainer,
            });
        }
    }

    private static ContainerDescriptor CreateUnsupportedDescriptor(
        string id,
        string name,
        ContainerType type,
        int capacity,
        ContainerCapabilities extraCaps = ContainerCapabilities.None)
    {
        return new ContainerDescriptor
        {
            ContainerId = id,
            DisplayName = name,
            Type = type,
            Capacity = capacity,
            Access = ContainerAccess.Unknown,
            Capabilities = extraCaps,
            IsAvailable = false,
            CanReadLive = false,
        };
    }

    private static bool AreAllLoaded(InventoryManager* invManager, InventoryType[] types)
    {
        foreach (var type in types)
        {
            if (!IsContainerLoaded(invManager, type))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsContainerLoaded(InventoryManager* invManager, InventoryType type)
    {
        var container = invManager->GetInventoryContainer(type);
        return container != null && container->IsLoaded;
    }

    private static int MeasureCapacity(InventoryManager* invManager, InventoryType[] types, int fallback)
    {
        var total = 0;
        foreach (var type in types)
        {
            var container = invManager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
            {
                return fallback;
            }
            total += container->Size;
        }
        return total > 0 ? total : fallback;
    }
}
