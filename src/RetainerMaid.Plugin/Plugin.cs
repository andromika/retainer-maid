using System.Net.Http.Headers;
using Dalamud.Game.Command;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using RetainerMaid.Plugin.Services;
using RetainerMaid.Plugin.UI;

namespace RetainerMaid.Plugin;

public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/rmaid";
    private const string AliasCommand = "/retainermaid";

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly IGameInventory _gameInventory;
    private readonly IFramework _framework;
    private readonly IPluginLog _pluginLog;

    private readonly SqliteSnapshotRepository _repository;
    private readonly IMetadataService _metadataService;
    private readonly DalamudInventoryAdapter _discoveryAdapter;
    private readonly InventorySnapshotService _snapshotService;
    private readonly OwnershipService _ownershipService;
    private readonly MarketDataService _marketDataService;
    private readonly DispositionService _dispositionService;
    private readonly LayoutOptimizationService _layoutOptimizer = new();
    private readonly MoveGraphService _moveGraphService = new();
    private readonly PlanValidationService _planValidator = new();
    private readonly ExecutionCoordinator _executionCoordinator;
    private readonly AutomatedExecutionSettings _automatedSettings = new();
    private readonly AutomatedExecutionStateMachine _automatedStateMachine;
    private readonly RuleSettings _ruleSettings = new();
    private readonly PlanningSettings _planningSettings = new();
    private readonly HttpClient _httpClient;

    private readonly WindowSystem _windowSystem = new("RetainerMaid");
    private readonly DashboardWindow _dashboardWindow;
    private readonly ReorganizationPlannerWindow _plannerWindow;
    private readonly GuidedExecutionWindow _guidedWindow;
    private readonly DryRunSimulatorWindow _dryRunWindow;
    private readonly AutomatedExecutionWindow _automatedWindow;
    private readonly IDebouncer _scanDebouncer;
    private readonly CancellationTokenSource _disposeCts = new();

    private CharacterInventoryState? _latestState;
    private OwnershipAnalysisResult? _latestOwnership;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _latestPrices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _latestDispositions = new Dictionary<string, DispositionDecision>();
    private ReorganizationPlan? _latestPlan;
    private ExecutionRunRecord? _activeGuidedRun;
    private int _priceFetchRunning;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IPlayerState playerState,
        ICondition condition,
        IDataManager dataManager,
        IGameInventory gameInventory,
        IGameGui gameGui,
        IObjectTable objectTable,
        IFramework framework,
        IPluginLog pluginLog)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _clientState = clientState;
        _playerState = playerState;
        _gameInventory = gameInventory;
        _framework = framework;
        _pluginLog = pluginLog;

        var dbPath = Path.Combine(_pluginInterface.ConfigDirectory.FullName, "retainer-maid.db");
        var logSink = new DalamudLogSink(_pluginLog);
        var freshnessSettings = new FreshnessSettings();
        var marketSettings = new MarketDataSettings();

        _repository = new SqliteSnapshotRepository(dbPath);
        _repository.Initialize();

        _metadataService = new LuminaMetadataService(dataManager);
        var identityService = new InventoryIdentityService();
        _discoveryAdapter = new DalamudInventoryAdapter(_clientState, _playerState, identityService, _metadataService);
        _snapshotService = new InventorySnapshotService(_discoveryAdapter, _repository, freshnessSettings, logSink);

        var ownershipProbe = new DalamudOwnershipProbe();
        _ownershipService = new OwnershipService(ownershipProbe, _repository, logSink);

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RetainerMaid", "0.7.0"));
        var universalisClient = new UniversalisClient(_httpClient, marketSettings, logSink);
        _marketDataService = new MarketDataService(universalisClient, _repository, marketSettings, logSink);

        var classificationService = new ClassificationService();
        _dispositionService = new DispositionService(classificationService);
        _executionCoordinator = new ExecutionCoordinator(_repository, logSink);

        var movementAdapter = new DalamudMovementAdapter(condition, _playerState, gameGui, objectTable, _discoveryAdapter, logSink);
        _automatedStateMachine = new AutomatedExecutionStateMachine(
            movementAdapter,
            _repository,
            _metadataService,
            _automatedSettings,
            logSink);

        _dashboardWindow = new DashboardWindow(
            _metadataService,
            TriggerScanOnFrameworkThread,
            TriggerReloadFromDb,
            TriggerPriceFetchAsync,
            OpenPlannerWindow,
            OpenGuidedWindow,
            ToggleOffLimits,
            ClearOverride);

        _plannerWindow = new ReorganizationPlannerWindow(
            _metadataService,
            RecomputePlanFromCurrentState,
            PinItemToContainer,
            ClearPin,
            ResetAllPins,
            ExcludeFromNpcSale,
            StartDryRunSimulation,
            StartGuidedMode,
            OpenAutomatedWindow);

        _guidedWindow = new GuidedExecutionWindow(
            _metadataService,
            TriggerScanOnFrameworkThread,
            VerifyGuidedStep,
            SkipGuidedStep,
            ReconcileGuidedRun,
            CancelGuidedRun);

        _dryRunWindow = new DryRunSimulatorWindow(
            _metadataService,
            StartDryRunSimulation);

        _automatedWindow = new AutomatedExecutionWindow(
            _metadataService,
            _automatedSettings,
            StartAutomatedExecution,
            ResumeAutomatedExecution,
            EmergencyStopAutomatedExecution,
            ReconcileAutomatedExecution);

        _windowSystem.AddWindow(_dashboardWindow);
        _windowSystem.AddWindow(_plannerWindow);
        _windowSystem.AddWindow(_guidedWindow);
        _windowSystem.AddWindow(_dryRunWindow);
        _windowSystem.AddWindow(_automatedWindow);

        _scanDebouncer = _framework.CreateDebouncer(TimeSpan.FromMilliseconds(350), PerformScan);

        _commandManager.AddHandler(PrimaryCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggle dashboard ('/rmaid plan', '/rmaid dryrun', '/rmaid guided', '/rmaid auto').",
        });
        _commandManager.AddHandler(AliasCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /rmaid.",
        });

        _pluginInterface.UiBuilder.Draw += DrawUi;
        _pluginInterface.UiBuilder.OpenMainUi += ToggleDashboard;
        _gameInventory.InventoryChanged += OnInventoryChanged;
        _clientState.Login += OnLogin;
        _framework.Update += OnFrameworkUpdate;

        if (_discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _automatedStateMachine.EmergencyStop(DateTimeOffset.UtcNow);

        _framework.Update -= OnFrameworkUpdate;
        _clientState.Login -= OnLogin;
        _gameInventory.InventoryChanged -= OnInventoryChanged;
        _pluginInterface.UiBuilder.OpenMainUi -= ToggleDashboard;
        _pluginInterface.UiBuilder.Draw -= DrawUi;

        _commandManager.RemoveHandler(PrimaryCommand);
        _commandManager.RemoveHandler(AliasCommand);

        _scanDebouncer.Dispose();
        _windowSystem.RemoveAllWindows();
        _httpClient.Dispose();
        _repository.Dispose();
        _disposeCts.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim();
        if (string.Equals(arg, "plan", StringComparison.OrdinalIgnoreCase))
        {
            OpenPlannerWindow();
            return;
        }

        if (string.Equals(arg, "guided", StringComparison.OrdinalIgnoreCase))
        {
            OpenGuidedWindow();
            return;
        }

        if (string.Equals(arg, "dryrun", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arg, "sim", StringComparison.OrdinalIgnoreCase))
        {
            StartDryRunSimulation();
            return;
        }

        if (string.Equals(arg, "auto", StringComparison.OrdinalIgnoreCase))
        {
            OpenAutomatedWindow();
            return;
        }

        ToggleDashboard();
    }

    private void ToggleDashboard()
    {
        _dashboardWindow.Toggle();
        if (_dashboardWindow.IsOpen && _discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
    }

    private void OpenPlannerWindow()
    {
        _plannerWindow.IsOpen = true;
        if (_latestState is null && _discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
    }

    private void OpenGuidedWindow()
    {
        _guidedWindow.IsOpen = true;
        if (_latestState is null && _discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
    }

    private void OpenAutomatedWindow()
    {
        _automatedWindow.IsOpen = true;
        if (_latestState is null && _discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
        RefreshAutomatedWindowView();
    }

    private void DrawUi()
    {
        _windowSystem.Draw();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!_automatedStateMachine.IsActive)
        {
            return;
        }

        var prevState = _automatedStateMachine.State;
        _automatedStateMachine.Tick(DateTimeOffset.UtcNow);
        RefreshAutomatedWindowView();

        if (prevState != _automatedStateMachine.State
            && _automatedStateMachine.State is AutomatedExecutionState.Completed or AutomatedExecutionState.EmergencyStopped or AutomatedExecutionState.HaltedUncertain or AutomatedExecutionState.HaltedError)
        {
            _scanDebouncer.Debounce();
        }
    }

    private void OnLogin()
    {
        _scanDebouncer.Debounce();
    }

    private void OnInventoryChanged(IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (events.Count > 0)
        {
            _scanDebouncer.Debounce();
        }
    }

    private void TriggerScanOnFrameworkThread()
    {
        if (_framework.IsInFrameworkUpdateThread)
        {
            PerformScan();
            return;
        }

        _framework.RunOnFrameworkThread(PerformScan);
    }

    private void PerformScan()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var state = _snapshotService.ScanAndPersist(now);
            PublishStateAndIntelligence(state, now);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to scan inventory snapshots.");
        }
    }

    private void TriggerReloadFromDb()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var state = _snapshotService.LoadFromCache(
                _discoveryAdapter.CurrentCharacterContentId,
                _discoveryAdapter.CurrentCharacterName,
                _discoveryAdapter.CurrentHomeWorld,
                _discoveryAdapter.CurrentDataCenter,
                now);
            PublishStateAndIntelligence(state, now);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to load cached snapshots from SQLite.");
        }
    }

    private void PublishStateAndIntelligence(CharacterInventoryState state, DateTimeOffset nowUtc)
    {
        _latestState = state;
        _latestOwnership = _ownershipService.AnalyzeInventory(state, _metadataService, nowUtc);
        var distinctIds = state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .Select(i => i.ItemId)
            .Distinct()
            .ToList();
        _latestPrices = _marketDataService.EvaluatePricesBatch(
            distinctIds,
            _metadataService,
            state.HomeWorld,
            state.DataCenter,
            nowUtc);

        if (_activeGuidedRun is null && state.CharacterContentId != 0)
        {
            _activeGuidedRun = _repository.LoadLatestActiveRun(state.CharacterContentId);
        }

        RecomputeDispositionsAndPlan(nowUtc);
        _guidedWindow.UpdateSession(_latestState, _activeGuidedRun);
        RefreshAutomatedWindowView();
    }

    private void RecomputePlanFromCurrentState()
    {
        RecomputeDispositionsAndPlan(DateTimeOffset.UtcNow);
    }

    private void RecomputeDispositionsAndPlan(DateTimeOffset nowUtc)
    {
        if (_latestState is null)
        {
            return;
        }

        var overrides = _repository.LoadOverrides(_latestState.CharacterContentId);
        var dispositions = _dispositionService.EvaluateInventory(
            _latestState,
            _metadataService,
            _latestPrices,
            _latestOwnership,
            overrides,
            _ruleSettings);

        var layout = _layoutOptimizer.GenerateLayout(
            _latestState,
            _metadataService,
            dispositions,
            overrides,
            _planningSettings,
            nowUtc);
        var moveGraph = _moveGraphService.BuildMoveGraph(_latestState, layout);
        var validation = _planValidator.Validate(_latestState, layout, moveGraph, dispositions);
        var plan = new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = moveGraph,
            Validation = validation,
        };

        _latestPlan = plan;
        _latestDispositions = dispositions;
        _dashboardWindow.UpdateIntelligence(_latestState, _latestOwnership, _latestPrices, dispositions, overrides);
        _plannerWindow.UpdatePlan(_latestState, _latestPrices, dispositions, overrides, plan);
        RefreshAutomatedWindowView();
    }

    private void StartAutomatedExecution()
    {
        if (_latestState is null || _latestPlan is null)
        {
            return;
        }

        _automatedStateMachine.Start(_latestState, _latestPlan, _latestDispositions, DateTimeOffset.UtcNow);
        RefreshAutomatedWindowView();
    }

    private void ResumeAutomatedExecution()
    {
        _automatedStateMachine.ResumePaused(DateTimeOffset.UtcNow);
        RefreshAutomatedWindowView();
    }

    private void EmergencyStopAutomatedExecution()
    {
        _automatedStateMachine.EmergencyStop(DateTimeOffset.UtcNow);
        RefreshAutomatedWindowView();
    }

    private void ReconcileAutomatedExecution()
    {
        if (_automatedStateMachine.ActiveRun is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var currentState = _snapshotService.ScanAndPersist(now);
        PublishStateAndIntelligence(currentState, now);

        var report = _executionCoordinator.ReconcileRun(_automatedStateMachine.ActiveRun, currentState, now);
        _automatedWindow.UpdateView(
            currentState,
            _latestPlan,
            _automatedStateMachine.State,
            report.UpdatedRun,
            _automatedStateMachine.StatusMessage,
            _automatedStateMachine.WaitingForRetainerId,
            report);
    }

    private void RefreshAutomatedWindowView()
    {
        _automatedWindow.UpdateView(
            _latestState,
            _latestPlan,
            _automatedStateMachine.State,
            _automatedStateMachine.ActiveRun,
            _automatedStateMachine.StatusMessage,
            _automatedStateMachine.WaitingForRetainerId);
    }

    private void StartDryRunSimulation()
    {
        if (_latestState is null && _discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }

        if (_latestState is not null && _latestPlan is not null && _latestPlan.Validation.IsValid && _latestPlan.MoveGraph.IsFeasible)
        {
            var session = new DryRunSimulationSession(
                _latestState,
                _latestPlan,
                _metadataService,
                _latestDispositions,
                DateTimeOffset.UtcNow);
            _dryRunWindow.SetSession(session);
        }
        else
        {
            _dryRunWindow.SetSession(null);
        }

        _dryRunWindow.IsOpen = true;
    }

    private void StartGuidedMode()
    {
        if (_latestState is null || _latestPlan is null)
        {
            return;
        }

        if (!_latestPlan.Validation.IsValid || !_latestPlan.MoveGraph.IsFeasible || _latestPlan.MoveGraph.Operations.Count == 0)
        {
            _guidedWindow.SetFeedback("Cannot start Guided Mode: current plan is invalid or has 0 operations.", isError: true);
            return;
        }

        _activeGuidedRun = _executionCoordinator.StartGuidedRun(_latestState, _latestPlan, DateTimeOffset.UtcNow);
        _guidedWindow.SetFeedback($"Started Guided Execution run ({_activeGuidedRun.Entries.Count} steps).", isError: false);
        _guidedWindow.UpdateSession(_latestState, _activeGuidedRun);
        _guidedWindow.IsOpen = true;
    }

    private void VerifyGuidedStep(string operationId)
    {
        if (_activeGuidedRun is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var currentState = _snapshotService.ScanAndPersist(now);
        PublishStateAndIntelligence(currentState, now);

        var ok = _executionCoordinator.TryVerifyGuidedStep(_activeGuidedRun, operationId, currentState, now, out var feedback);
        _guidedWindow.SetFeedback(feedback, isError: !ok);
        _guidedWindow.UpdateSession(currentState, _activeGuidedRun);
    }

    private void SkipGuidedStep(string operationId)
    {
        if (_activeGuidedRun is null)
        {
            return;
        }

        _executionCoordinator.SkipGuidedStep(_activeGuidedRun, operationId, "Skipped by user.", DateTimeOffset.UtcNow);
        _guidedWindow.SetFeedback($"Skipped {operationId}.", isError: false);
        _guidedWindow.UpdateSession(_latestState, _activeGuidedRun);
    }

    private void ReconcileGuidedRun()
    {
        if (_activeGuidedRun is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var currentState = _snapshotService.ScanAndPersist(now);
        PublishStateAndIntelligence(currentState, now);

        var report = _executionCoordinator.ReconcileRun(_activeGuidedRun, currentState, now);
        _activeGuidedRun = report.UpdatedRun;
        _guidedWindow.UpdateSession(currentState, _activeGuidedRun, report);
    }

    private void CancelGuidedRun()
    {
        if (_activeGuidedRun is null)
        {
            return;
        }

        _executionCoordinator.CancelRun(_activeGuidedRun, DateTimeOffset.UtcNow);
        _guidedWindow.SetFeedback("Guided Execution run cancelled.", isError: true);
        _guidedWindow.UpdateSession(_latestState, _activeGuidedRun);
    }

    private void ToggleOffLimits(uint itemId, bool isOffLimits)
    {
        if (_latestState is null || _latestState.CharacterContentId == 0)
        {
            return;
        }

        var existing = _repository.LoadOverrides(_latestState.CharacterContentId);
        existing.TryGetValue(itemId, out var prev);

        _repository.UpsertOverride(_latestState.CharacterContentId, new UserItemOverride
        {
            ItemId = itemId,
            IsOffLimits = isOffLimits,
            ForcedDisposition = prev?.ForcedDisposition,
            PinnedContainerId = prev?.PinnedContainerId,
            CustomTag = prev?.CustomTag,
            Note = prev?.Note,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });

        RecomputePlanFromCurrentState();
    }

    private void ExcludeFromNpcSale(uint itemId)
    {
        ToggleOffLimits(itemId, true);
    }

    private void PinItemToContainer(uint itemId, string containerId)
    {
        if (_latestState is null || _latestState.CharacterContentId == 0 || string.IsNullOrWhiteSpace(containerId))
        {
            return;
        }

        var existing = _repository.LoadOverrides(_latestState.CharacterContentId);
        existing.TryGetValue(itemId, out var prev);

        _repository.UpsertOverride(_latestState.CharacterContentId, new UserItemOverride
        {
            ItemId = itemId,
            IsOffLimits = prev?.IsOffLimits ?? false,
            ForcedDisposition = prev?.ForcedDisposition,
            PinnedContainerId = containerId,
            CustomTag = prev?.CustomTag,
            Note = prev?.Note,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });

        RecomputePlanFromCurrentState();
    }

    private void ClearPin(uint itemId)
    {
        if (_latestState is null || _latestState.CharacterContentId == 0)
        {
            return;
        }

        var existing = _repository.LoadOverrides(_latestState.CharacterContentId);
        if (!existing.TryGetValue(itemId, out var prev))
        {
            return;
        }

        if (!prev.IsOffLimits && prev.ForcedDisposition is null && string.IsNullOrWhiteSpace(prev.CustomTag) && string.IsNullOrWhiteSpace(prev.Note))
        {
            _repository.DeleteOverride(_latestState.CharacterContentId, itemId);
        }
        else
        {
            _repository.UpsertOverride(_latestState.CharacterContentId, new UserItemOverride
            {
                ItemId = itemId,
                IsOffLimits = prev.IsOffLimits,
                ForcedDisposition = prev.ForcedDisposition,
                PinnedContainerId = null,
                CustomTag = prev.CustomTag,
                Note = prev.Note,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });
        }

        RecomputePlanFromCurrentState();
    }

    private void ResetAllPins()
    {
        if (_latestState is null || _latestState.CharacterContentId == 0)
        {
            return;
        }

        var existing = _repository.LoadOverrides(_latestState.CharacterContentId);
        foreach (var prev in existing.Values.Where(v => !string.IsNullOrWhiteSpace(v.PinnedContainerId)))
        {
            if (!prev.IsOffLimits && prev.ForcedDisposition is null && string.IsNullOrWhiteSpace(prev.CustomTag) && string.IsNullOrWhiteSpace(prev.Note))
            {
                _repository.DeleteOverride(_latestState.CharacterContentId, prev.ItemId);
            }
            else
            {
                _repository.UpsertOverride(_latestState.CharacterContentId, new UserItemOverride
                {
                    ItemId = prev.ItemId,
                    IsOffLimits = prev.IsOffLimits,
                    ForcedDisposition = prev.ForcedDisposition,
                    PinnedContainerId = null,
                    CustomTag = prev.CustomTag,
                    Note = prev.Note,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                });
            }
        }

        RecomputePlanFromCurrentState();
    }

    private void ClearOverride(uint itemId)
    {
        if (_latestState is null || _latestState.CharacterContentId == 0)
        {
            return;
        }

        _repository.DeleteOverride(_latestState.CharacterContentId, itemId);
        RecomputePlanFromCurrentState();
    }

    private void TriggerPriceFetchAsync()
    {
        var state = _latestState;
        if (state is null || state.CharacterContentId == 0 || string.IsNullOrWhiteSpace(state.HomeWorld))
        {
            _dashboardWindow.SetFetchingStatus(false, "Unavailable (no character/world)");
            return;
        }

        if (Interlocked.CompareExchange(ref _priceFetchRunning, 1, 0) != 0)
        {
            return;
        }

        var distinctIds = state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .Select(i => i.ItemId)
            .Distinct()
            .ToList();

        _dashboardWindow.SetFetchingStatus(true, $"Fetching {distinctIds.Count} items...");

        _ = Task.Run(async () =>
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var prices = await _marketDataService.RefreshPricesAsync(
                    distinctIds,
                    _metadataService,
                    state.HomeWorld,
                    state.DataCenter,
                    now,
                    forceRefresh: false,
                    _disposeCts.Token).ConfigureAwait(false);

                await _framework.RunOnFrameworkThread(() =>
                {
                    _latestPrices = prices;
                    RecomputeDispositionsAndPlan(now);
                    _dashboardWindow.SetFetchingStatus(false, $"Updated {now:HH:mm:ss} UTC");
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Plugin disposing.
            }
            catch (Exception ex)
            {
                _pluginLog.Error(ex, "Failed to refresh Universalis market prices.");
                if (!_disposeCts.IsCancellationRequested)
                {
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        _dashboardWindow.SetFetchingStatus(false, "Fetch failed (see Dalamud log)");
                    }).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _priceFetchRunning, 0);
            }
        });
    }
}
