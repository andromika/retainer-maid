using RetainerMaid.Automation;
using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class NpcSaleWorkflowTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public NpcSaleWorkflowTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-sell-{Guid.NewGuid():N}.db");
        _repository = new SqliteSnapshotRepository(_dbPath);
        _repository.Initialize();
    }

    public void Dispose()
    {
        _repository.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _dbPath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void CandidateFilter_HardBlocksProtectedEquippedGearsetMarketZeroGilAndNonPlayerItems()
    {
        var now = DateTimeOffset.UtcNow;
        var playerContainer = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, now, []);
        var equippedContainer = MakeContainer("player:equipped", "Equipped", ContainerType.Equipped, now, []);
        var marketContainer = MakeContainer("retainer:1:market", "Retainer Market", ContainerType.RetainerMarket, now, []);
        var retainerContainer = MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, now, []);

        var settings = new NpcSaleSettings();
        var freshPrice = new MarketPriceEvaluation
        {
            ItemId = 1,
            Reliability = MarketDataReliability.Fresh,
            Scope = MarketScope.HomeWorld,
            Record = new MarketPriceRecord { ItemId = 1, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh", MinPriceNq = 50, FetchedAtUtc = now },
        };

        var tradableTrashMeta = new ItemMetadata { ItemId = 1, Name = "Trash Drop", VendorSellPrice = 100, Rarity = 1, IsUntradable = false };
        var zeroGilMeta = new ItemMetadata { ItemId = 2, Name = "Worthless", VendorSellPrice = 0, Rarity = 1, IsUntradable = true };
        var untradableMeta = new ItemMetadata { ItemId = 3, Name = "Untradable Gear", VendorSellPrice = 250, Rarity = 1, IsUntradable = true };
        var minionMeta = new ItemMetadata { ItemId = 4, Name = "Minion", VendorSellPrice = 60, Rarity = 1, IsUntradable = false, ItemActionType = 853 };

        var stack1 = MakeStack("player:inventory", "Inventory1", 0, 1, 5, isHq: false, now);

        // Off-Limits override
        var offLimitsRes = NpcSaleCandidateService.EvaluateItem(
            playerContainer, stack1, tradableTrashMeta, freshPrice,
            MakeDecision(1, ItemDisposition.PrepareForNpcSale), ownership: null,
            new UserItemOverride { ItemId = 1, IsOffLimits = true }, settings);
        Assert.True(offLimitsRes.IsBlocked);
        Assert.Contains("Off-Limits", offLimitsRes.BlockReason);

        // Equipped container
        var eqRes = NpcSaleCandidateService.EvaluateItem(
            equippedContainer, MakeStack("player:equipped", "Equipped", 0, 3, 1, false, now), untradableMeta, null,
            MakeDecision(3, ItemDisposition.PrepareForNpcSale), ownership: null, null, settings);
        Assert.True(eqRes.IsBlocked);
        Assert.Contains("Equipped", eqRes.BlockReason);

        // Gearset ownership
        var gsOwn = new OwnershipAssessment
        {
            ItemId = 3,
            IdentityKey = "item:3:0",
            OverallStatus = OwnershipStatus.Owned,
            HighestConfidence = OwnershipConfidence.Verified,
            Flags = OwnershipFlags.AlreadyOwned,
            Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "WHM")],
        };
        var gsRes = NpcSaleCandidateService.EvaluateItem(
            playerContainer, MakeStack("player:inventory", "Inventory1", 1, 3, 1, false, now), untradableMeta, null,
            MakeDecision(3, ItemDisposition.PrepareForNpcSale), gsOwn, null, settings);
        Assert.True(gsRes.IsBlocked);
        Assert.Contains("Gearset", gsRes.BlockReason);

        // Retainer Market
        var mktRes = NpcSaleCandidateService.EvaluateItem(
            marketContainer, MakeStack("retainer:1:market", "RetainerMarket", 0, 1, 1, false, now), tradableTrashMeta, freshPrice,
            MakeDecision(1, ItemDisposition.PrepareForNpcSale), null, null, settings);
        Assert.True(mktRes.IsBlocked);
        Assert.Contains("Retainer Market", mktRes.BlockReason);

        // 0 gil
        var zeroRes = NpcSaleCandidateService.EvaluateItem(
            playerContainer, MakeStack("player:inventory", "Inventory1", 2, 2, 1, false, now), zeroGilMeta, null,
            MakeDecision(2, ItemDisposition.PrepareForNpcSale), null, null, settings);
        Assert.True(zeroRes.IsBlocked);
        Assert.Contains("0 gil", zeroRes.BlockReason);

        // Unknown collectible unlock data is advisory and does not lock a sale review.
        var unresolvedOwn = new OwnershipAssessment
        {
            ItemId = 4,
            IdentityKey = "item:4:0",
            OverallStatus = OwnershipStatus.Unknown,
            HighestConfidence = OwnershipConfidence.Unverified,
            Flags = OwnershipFlags.None,
            Evidences = [new OwnershipEvidence(OwnershipSource.UnlockState, OwnershipStatus.Unknown, OwnershipConfidence.Unverified, "Pending")],
        };
        var unresRes = NpcSaleCandidateService.EvaluateItem(
            playerContainer, MakeStack("player:inventory", "Inventory1", 3, 4, 1, false, now), minionMeta,
            new MarketPriceEvaluation { ItemId = 4, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, Record = new MarketPriceRecord { ItemId = 4, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh", MinPriceNq = 100, FetchedAtUtc = now } },
            MakeDecision(4, ItemDisposition.PrepareForNpcSale), unresolvedOwn, null, settings);
        Assert.False(unresRes.IsBlocked);

        // Missing market data on tradable item
        var missingMktRes = NpcSaleCandidateService.EvaluateItem(
            playerContainer, stack1, tradableTrashMeta,
            new MarketPriceEvaluation { ItemId = 1, Reliability = MarketDataReliability.Missing, Scope = MarketScope.None },
            MakeDecision(1, ItemDisposition.PrepareForNpcSale), null, null, settings);
        Assert.True(missingMktRes.IsBlocked);
        Assert.Contains("market data", missingMktRes.BlockReason);

        // Non-PlayerInventory container -> needs retrieval
        var retainerRes = NpcSaleCandidateService.EvaluateItem(
            retainerContainer, MakeStack("retainer:1", "RetainerPage1", 0, 1, 5, false, now), tradableTrashMeta, freshPrice,
            MakeDecision(1, ItemDisposition.PrepareForNpcSale), null, null, settings);
        Assert.True(retainerRes.IsBlocked);
        Assert.True(retainerRes.Warnings.HasFlag(NpcSaleWarningFlags.NeedsRetrieval));

        // Clean tradable player inventory item with fresh price passes
        var eligible = NpcSaleCandidateService.EvaluateItem(
            playerContainer, stack1, tradableTrashMeta, freshPrice,
            MakeDecision(1, ItemDisposition.PrepareForNpcSale), null, null, settings);
        Assert.False(eligible.IsBlocked);
        Assert.True(eligible.IsEligible);
    }

    [Fact]
    public void CandidateFilter_BlocksHqAndRareByDefault_AndAllowsWithWarningsWhenOptedIn()
    {
        var now = DateTimeOffset.UtcNow;
        var container = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, now, []);
        var hqStack = MakeStack("player:inventory", "Inventory1", 0, 10, 2, isHq: true, now);
        var rareMeta = new ItemMetadata { ItemId = 10, Name = "Dungeon Drop", VendorSellPrice = 600, Rarity = 2, IsUntradable = true };
        var decision = MakeDecision(10, ItemDisposition.PrepareForNpcSale);

        var defaultHq = NpcSaleCandidateService.EvaluateItem(container, hqStack, rareMeta, null, decision, null, null, new NpcSaleSettings { AllowHqItems = false, AllowRareItems = true });
        Assert.True(defaultHq.IsBlocked);
        Assert.True(defaultHq.Warnings.HasFlag(NpcSaleWarningFlags.HighQuality));

        var defaultRare = NpcSaleCandidateService.EvaluateItem(
            container, MakeStack("player:inventory", "Inventory1", 1, 10, 1, isHq: false, now),
            rareMeta, null, decision, null, null, new NpcSaleSettings { AllowHqItems = false, AllowRareItems = false });
        Assert.True(defaultRare.IsBlocked);
        Assert.True(defaultRare.Warnings.HasFlag(NpcSaleWarningFlags.Rare));

        var optedIn = NpcSaleCandidateService.EvaluateItem(
            container, hqStack, rareMeta, null, decision, null, null,
            new NpcSaleSettings { AllowHqItems = true, AllowRareItems = true, HighValueVendorThresholdGil = 1000 });
        Assert.False(optedIn.IsBlocked);
        Assert.True(optedIn.Warnings.HasFlag(NpcSaleWarningFlags.HighQuality));
        Assert.True(optedIn.Warnings.HasFlag(NpcSaleWarningFlags.Rare));
        Assert.True(optedIn.Warnings.HasFlag(NpcSaleWarningFlags.Untradable));
        Assert.True(optedIn.Warnings.HasFlag(NpcSaleWarningFlags.HighValue));
    }

    [Fact]
    public void DoubleConfirmation_ResetsBothStagesOnAnySaleListEdit()
    {
        var session = new NpcSaleSession([
            MakeLineItem(1, "Item A", "Inventory1", 0, 1, 50),
            MakeLineItem(2, "Item B", "Inventory1", 1, 2, 100),
        ]);

        session.SelectAllEligible();
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");
        Assert.True(session.IsDoubleConfirmed);

        // Toggle one item -> resets both stages
        session.SetItemSelected(0, false);
        Assert.False(session.IsReviewConfirmed);
        Assert.Equal(string.Empty, session.TypedConfirmation);
        Assert.False(session.IsDoubleConfirmed);

        // Re-confirm, then SelectAllEligible -> resets
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");
        session.SelectAllEligible();
        Assert.False(session.IsReviewConfirmed);
        Assert.Equal(string.Empty, session.TypedConfirmation);

        // Re-confirm, then RemoveItem -> resets
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");
        Assert.True(session.RemoveItem(1));
        Assert.False(session.IsReviewConfirmed);
        Assert.Equal(string.Empty, session.TypedConfirmation);

        // Re-confirm, then ClearSelection -> resets
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");
        session.ClearSelection();
        Assert.False(session.IsReviewConfirmed);
        Assert.False(session.IsDoubleConfirmed);
    }

    [Fact]
    public void StateMachine_RefusesToStartWithoutDoubleConfirmationOrOpenVendor()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new NpcSaleSession([MakeLineItem(1, "Trash", "Inventory1", 0, 3, 100)]);
        session.SelectAllEligible();
        session.SetReviewConfirmed(true);
        // Typed confirmation NOT "SELL" yet
        session.SetTypedConfirmation("YES");

        var driver = new FakeNpcVendorDriver([], initialGil: 1000) { IsVendorOpen = true };
        var machine = new NpcSaleExecutionStateMachine(driver, _repository, new NpcSaleSettings());

        Assert.False(machine.Start(123, session, new Dictionary<string, DispositionDecision>(), now));
        Assert.Equal(NpcSaleExecutionState.Idle, machine.State);

        // Now confirm with "SELL", but close vendor
        session.SetTypedConfirmation("SELL");
        driver.IsVendorOpen = false;
        Assert.False(machine.Start(123, session, new Dictionary<string, DispositionDecision>(), now));
        Assert.Empty(driver.SoldCommands);
    }

    [Fact]
    public void HappyPath_VerifiesSlotAndGilDelta_AndWritesImmutableAuditRecordToSqlite()
    {
        var now = DateTimeOffset.UtcNow;
        var stack = MakeStack("player:inventory", "Inventory1", 0, 55, 4, false, now);
        var line = MakeLineItem(55, "Allagan Silver Piece", "Inventory1", 0, 4, 500);
        var session = new NpcSaleSession([line]);
        session.SelectAllEligible();
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");

        var driver = new FakeNpcVendorDriver([stack], initialGil: 10_000)
        {
            IsVendorOpen = true,
            VendorName = "Junkmonger",
        };

        var machine = new NpcSaleExecutionStateMachine(
            driver,
            _repository,
            new NpcSaleSettings { OperationCooldown = TimeSpan.FromMilliseconds(50) });

        Assert.True(machine.Start(999, session, new Dictionary<string, DispositionDecision>(), now));
        // Confirmations reset immediately after Start
        Assert.False(session.IsDoubleConfirmed);

        machine.Tick(now);
        Assert.Equal(NpcSaleExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.SoldCommands);

        driver.CommitPendingSale(2000);
        machine.Tick(now.AddMilliseconds(50));
        machine.Tick(now.AddMilliseconds(150));

        Assert.Equal(NpcSaleExecutionState.Completed, machine.State);
        Assert.Equal(1, machine.CompletedCount);
        Assert.Equal(2000, machine.VerifiedGilEarned);

        var audit = _repository.GetSaleAuditHistory(999);
        Assert.Single(audit);
        Assert.Equal(NpcSaleAuditStatus.VerifiedSold, audit[0].Status);
        Assert.Equal("Junkmonger", audit[0].VendorName);
        Assert.Equal(2000, audit[0].ActualGilDelta);
        Assert.Equal(55u, audit[0].ItemId);
    }

    [Fact]
    public void LiveDivergence_HaltsWithoutSelling_AndWritesRejectedPrecheckAudit()
    {
        var now = DateTimeOffset.UtcNow;
        // Live bag has quantity 2 instead of expected 4
        var divergedLive = MakeStack("player:inventory", "Inventory1", 0, 55, 2, false, now);
        var line = MakeLineItem(55, "Allagan Silver Piece", "Inventory1", 0, 4, 500);
        var session = new NpcSaleSession([line]);
        session.SelectAllEligible();
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");

        var driver = new FakeNpcVendorDriver([divergedLive], initialGil: 1000) { IsVendorOpen = true };
        var machine = new NpcSaleExecutionStateMachine(driver, _repository, new NpcSaleSettings());

        Assert.True(machine.Start(888, session, new Dictionary<string, DispositionDecision>(), now));
        machine.Tick(now);

        Assert.Equal(NpcSaleExecutionState.HaltedDiverged, machine.State);
        Assert.Empty(driver.SoldCommands);

        var audit = _repository.GetSaleAuditHistory(888);
        Assert.Single(audit);
        Assert.Equal(NpcSaleAuditStatus.RejectedPrecheck, audit[0].Status);
    }

    [Fact]
    public void WaitingForInterfaceSale_DoesNotTimeout_AndVerifiesWhenCommitted()
    {
        var now = DateTimeOffset.UtcNow;
        var stack = MakeStack("player:inventory", "Inventory1", 0, 55, 1, false, now);
        var line = MakeLineItem(55, "Rusty Sword", "Inventory1", 0, 1, 120);
        var session = new NpcSaleSession([line]);
        session.SelectAllEligible();
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");

        var driver = new FakeNpcVendorDriver([stack], initialGil: 500) { IsVendorOpen = true };
        var machine = new NpcSaleExecutionStateMachine(driver, _repository, new NpcSaleSettings());

        Assert.True(machine.Start(777, session, new Dictionary<string, DispositionDecision>(), now));
        machine.Tick(now);
        Assert.Single(driver.SoldCommands);
        Assert.Equal(NpcSaleExecutionState.WaitingForAck, machine.State);

        // Do not commit pending sale yet -> interface wait never times out or halts.
        machine.Tick(now.AddMinutes(5));
        Assert.Equal(NpcSaleExecutionState.WaitingForAck, machine.State);
        Assert.Single(driver.SoldCommands);
        Assert.Empty(_repository.GetSaleAuditHistory(777));

        // Interface action completes -> verified sale is recorded.
        driver.CommitPendingSale(120);
        machine.Tick(now.AddMinutes(5).AddMilliseconds(100));
        Assert.Equal(NpcSaleExecutionState.Running, machine.State);
        var audit = _repository.GetSaleAuditHistory(777);
        Assert.Single(audit);
        Assert.Equal(NpcSaleAuditStatus.VerifiedSold, audit[0].Status);
    }

    [Fact]
    public void EmergencyStop_CancelsPendingSalesImmediately()
    {
        var now = DateTimeOffset.UtcNow;
        var stack1 = MakeStack("player:inventory", "Inventory1", 0, 55, 1, false, now);
        var stack2 = MakeStack("player:inventory", "Inventory1", 1, 56, 1, false, now);
        var session = new NpcSaleSession([
            MakeLineItem(55, "Item 1", "Inventory1", 0, 1, 50),
            MakeLineItem(56, "Item 2", "Inventory1", 1, 1, 60),
        ]);
        session.SelectAllEligible();
        session.SetReviewConfirmed(true);
        session.SetTypedConfirmation("SELL");

        var driver = new FakeNpcVendorDriver([stack1, stack2], initialGil: 100) { IsVendorOpen = true };
        var machine = new NpcSaleExecutionStateMachine(driver, _repository, new NpcSaleSettings());

        Assert.True(machine.Start(666, session, new Dictionary<string, DispositionDecision>(), now));
        machine.Tick(now);
        driver.CommitPendingSale(50);
        machine.Tick(now.AddMilliseconds(50));

        machine.EmergencyStop(now.AddMilliseconds(60));
        machine.Tick(now.AddSeconds(5));

        Assert.Equal(NpcSaleExecutionState.EmergencyStopped, machine.State);
        Assert.Single(driver.SoldCommands);
    }

    private static ContainerSnapshot MakeContainer(string id, string name, ContainerType type, DateTimeOffset now, List<ItemStack> items) => new()
    {
        ContainerId = id,
        DisplayName = name,
        Type = type,
        Capacity = 35,
        IsAvailable = true,
        Access = ContainerAccess.Live,
        Capabilities = ContainerCapabilities.ReadLive,
        CapturedAtUtc = now,
        IsLiveCapture = true,
        Items = items,
    };

    private static ItemStack MakeStack(string containerId, string subKey, int slot, uint itemId, int qty, bool isHq, DateTimeOffset now) => new()
    {
        ContainerId = containerId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        IsHq = isHq,
        CapturedAtUtc = now,
        IdentityKey = $"item:{itemId}:{(isHq ? 1 : 0)}",
    };

    private static DispositionDecision MakeDecision(uint itemId, ItemDisposition action) => new()
    {
        ItemId = itemId,
        IdentityKey = $"item:{itemId}:0",
        Action = action,
        Reason = "Test",
        Confidence = 1.0f,
        Classification = new ClassificationResult { ItemId = itemId, IdentityKey = $"item:{itemId}:0", Tags = new HashSet<string>(), Evaluations = [] },
    };

    private static NpcSaleLineItem MakeLineItem(uint itemId, string name, string subKey, int slot, int qty, long unitGil) => new()
    {
        SlotKey = $"player:inventory|{subKey}|{slot}",
        ItemId = itemId,
        ItemName = name,
        IdentityKey = $"item:{itemId}:0",
        Quantity = qty,
        IsHq = false,
        Rarity = 1,
        IsUntradable = false,
        SourceContainerId = "player:inventory",
        SourceContainerName = "Player Inventory",
        SourceSubContainerKey = subKey,
        SourceSlotIndex = slot,
        UnitVendorGil = unitGil,
        TotalVendorGil = unitGil * qty,
        MarketUnitGil = (int)unitGil,
        Reason = "Vendor Trash",
    };

    private sealed class FakeNpcVendorDriver(IEnumerable<ItemStack> initialItems, ulong initialGil) : INpcVendorDriver
    {
        private readonly List<ItemStack> _liveItems = initialItems.ToList();
        private NpcSaleCommand? _pendingSale;

        public bool IsVendorOpen { get; set; }
        public string VendorName { get; set; } = "Test Vendor";
        public ulong CurrentGil { get; set; } = initialGil;
        public List<NpcSaleCommand> SoldCommands { get; } = [];

        public ExecutionPreconditionResult CheckPreconditions() => new();

        public VendorStatusInfo GetVendorStatus() => new(IsVendorOpen, VendorName, CurrentGil);

        public ContainerSnapshot? ReadLivePlayerInventory(DateTimeOffset nowUtc) => MakeContainer(
            "player:inventory",
            "Player Inventory",
            ContainerType.PlayerInventory,
            nowUtc,
            [.. _liveItems]);

        public bool TrySellSlot(NpcSaleCommand command, out string? errorMessage)
        {
            SoldCommands.Add(command);
            _pendingSale = command;
            errorMessage = null;
            return true;
        }

        public void CommitPendingSale(ulong gilEarned)
        {
            if (_pendingSale is null)
            {
                return;
            }

            _liveItems.RemoveAll(i =>
                i.SubContainerKey == _pendingSale.SourceSubContainerKey
                && i.SlotIndex == _pendingSale.SourceSlotIndex);
            CurrentGil += gilEarned;
            _pendingSale = null;
        }
    }
}
