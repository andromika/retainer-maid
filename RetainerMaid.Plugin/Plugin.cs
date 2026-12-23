using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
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
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Heuristics;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using RetainerMaid.Plugin.Automation;
using RetainerMaid.Plugin.Services;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;
using RetainerMaid.Plugin.UI.Windows;

namespace RetainerMaid.Plugin;

public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/rmaid";
    private const string AliasCommand = "/retainermaid";
    private const string ThemeSettingsKey = "ui.maid_theme.v1";
    private const string GlobalPrefsKey = "global.preferences.v1";

    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly ICondition _condition;
    private readonly IGameInventory _gameInventory;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objectTable;
    private readonly IFramework _framework;
    private readonly IChatGui _chatGui;
    private readonly IPluginLog _pluginLog;

    private readonly SqliteSnapshotRepository _repository;
    private readonly IMetadataService _metadataService;
    private readonly DalamudInventoryAdapter _discoveryAdapter;
    private readonly InventorySnapshotService _snapshotService;
    private readonly OwnershipService _ownershipService;
    private readonly MarketDataService _marketDataService;
    private readonly DispositionService _dispositionService;
    private readonly LayoutOptimizationService _layoutOptimizer = new();
    private readonly PlanValidationService _planValidator = new();
    private readonly DesiredLayoutService _desiredLayout;
    private readonly ExecutionCoordinator _executionCoordinator;
    private readonly ExecutionPlanManager _executionPlanManager;
    private readonly FreshnessSettings _freshnessSettings = new();
    private readonly MarketDataSettings _marketSettings = new();
    private readonly AutomationFeatureSettings _automationSettings = new();
    private readonly NpcSaleSettings _npcSaleSettings = new();
    private readonly NpcSaleCandidateService _npcSaleCandidateService = new();
    private readonly DealAppraisalService _dealAppraisalService = new();
    private readonly IAutomationService _automation;
    private readonly IManualSlotMoveService _manualMoveService;
    private readonly IGameItemActionService _itemActionService;
    private readonly InventoryHeuristicEngine _inventoryHeuristics;
    private readonly AdvisoryService _advisoryService = new();
    private readonly UsageTrackingSettings _usageSettings = new();
    private readonly UsageTrackingService _usageTrackingService;
    private readonly RetainerTemplateService _templateService = new();
    private readonly MaidManagedOrganizationService _managedOrganizationService = new();
    private readonly RuleSettings _ruleSettings = new();
    private readonly PlanningSettings _planningSettings = new();
    private readonly HttpClient _httpClient;

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assetProvider;
    private readonly OrganizerState _organizerState = new();
    private readonly IGameUiStepHighlightService _stepHighlightService;

    private readonly WindowSystem _windowSystem = new("RetainerMaid");
    private readonly DashboardWindow _dashboardView;
    private readonly OrganizerWindow _organizerView;
    private readonly AssignmentsWindow _assignmentsView;
    private readonly AdvisorWindow _advisorView;
    private readonly ExecutionWindow _executionView;
    private readonly SellingWindow _sellingView;
    private readonly SettingsWindow _settingsView;
    private readonly MainWindow _mainWindow;
    private readonly Dictionary<string, ContainerWindow> _popOutWindows = new(StringComparer.Ordinal);
    private readonly OriginalInventoryWindow _originalInventoryWindow;
    private readonly ExecutionPlanStepsWindow _executionPlanStepsWindow;
    private readonly InventoryGridCallbacks _gridCallbacks;

    private readonly IDebouncer _scanDebouncer;
    private readonly CancellationTokenSource _disposeCts = new();

    private CharacterInventoryState? _latestState;
    private CharacterInventoryState? _latestExecutionLiveState;
    private OwnershipAnalysisResult? _latestOwnership;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _latestPrices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _latestDispositions = new Dictionary<string, DispositionDecision>();
    private IReadOnlyDictionary<uint, UserItemOverride> _latestOverrides = new Dictionary<uint, UserItemOverride>();
    private IReadOnlyList<AdvisoryRecommendation> _latestAdvisories = [];
    private IReadOnlyDictionary<uint, ItemUsageRecord> _latestUsageStats = new Dictionary<uint, ItemUsageRecord>();
    private IReadOnlyDictionary<uint, ItemUsageProfile> _latestUsageProfiles = new Dictionary<uint, ItemUsageProfile>();
    private ulong _loadedCharacterId;
    private ReorganizationPlan? _latestPlan;
    private bool _isPlanLockedForExecution;
    private ExecutionRunRecord? _activeGuidedRun;
    private GuidedExecutionSession? _guidedSession;
    private RetainerMaid.Core.ExecutionPlanner.ExecutionPlan? _activeAtomicExecutionPlan;
    private readonly HashSet<string> _sessionLiveSyncedContainerIds = new(StringComparer.Ordinal);
    private ulong? _lastObservedLiveRetainerId;
    private bool _lastObservedSaddlebagLive;
    private bool _guidedHighlightEnabled = true;
    private bool _guidedInventoryDirty;
    private DateTimeOffset _lastGuidedTickUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastGuidedScanUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan GuidedPollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan GuidedScanMinInterval = TimeSpan.FromMilliseconds(250);
    private NpcSaleSession? _npcSaleSession;
    private int _priceFetchRunning;
    private static readonly TimeSpan AutoPriceCheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AutoPriceFailureBackoff = TimeSpan.FromMinutes(2);
    private DateTimeOffset _lastAutoPriceCheckUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextAutoPriceAllowedUtc = DateTimeOffset.MinValue;
    private string _priceAttemptScopeKey = string.Empty;
    private readonly Dictionary<uint, DateTimeOffset> _lastPriceFetchAttemptUtc = new();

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
        ITextureProvider textureProvider,
        IChatGui chatGui,
        IFramework framework,
        IPluginLog pluginLog)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _clientState = clientState;
        _playerState = playerState;
        _condition = condition;
        _gameInventory = gameInventory;
        _gameGui = gameGui;
        _objectTable = objectTable;
        _framework = framework;
        _chatGui = chatGui;
        _pluginLog = pluginLog;

        var dbPath = Path.Combine(_pluginInterface.ConfigDirectory.FullName, "retainer-maid.db");
        var logSink = new DalamudLogSink(_pluginLog);

        _repository = new SqliteSnapshotRepository(dbPath);
        _repository.Initialize();

        var themeSettings = LoadThemeSettings();
        LoadGlobalPreferences();
        _themeManager = new ThemeManager(themeSettings);

        var assetsRoot = Path.Combine(_pluginInterface.AssemblyLocation.DirectoryName ?? string.Empty, "UI", "Assets");
        _assetProvider = new MaidAssetProvider(textureProvider, assetsRoot);
        RetainerMaid.Plugin.UI.Components.MaidPanel.DecorationAssets = _assetProvider;

        _metadataService = new LuminaMetadataService(dataManager);
        var identityService = new InventoryIdentityService();
        _discoveryAdapter = new DalamudInventoryAdapter(_clientState, _playerState, _gameInventory, identityService, _metadataService)
        {
            AnonymizeRetainerNames = themeSettings.AnonymizeRetainerNames,
        };
        _snapshotService = new InventorySnapshotService(_discoveryAdapter, _repository, _freshnessSettings, logSink)
        {
            AnonymizeRetainerNames = themeSettings.AnonymizeRetainerNames,
        };

        var ownershipProbe = new DalamudOwnershipProbe();
        _ownershipService = new OwnershipService(ownershipProbe, _repository, logSink);

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var assembly = typeof(Plugin).Assembly;
        var version = assembly.GetName().Version?.ToString() ?? "0.0.0.0";
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RetainerMaid", version));
        var universalisClient = new UniversalisClient(_httpClient, _marketSettings, logSink);
        _marketDataService = new MarketDataService(universalisClient, _repository, _marketSettings, logSink);

        var classificationService = new ClassificationService();
        _dispositionService = new DispositionService(classificationService);
        _desiredLayout = new DesiredLayoutService(_layoutOptimizer, _repository);
        _executionCoordinator = new ExecutionCoordinator(_repository, logSink);
        _executionPlanManager = new ExecutionPlanManager(planValidator: _planValidator);

        _usageTrackingService = new UsageTrackingService(_repository, _usageSettings);
        _manualMoveService = new DalamudManualMoveService(condition, _playerState, gameGui, _discoveryAdapter, logSink);
        _itemActionService = new DalamudItemActionService(chatGui, pluginLog);
        _inventoryHeuristics = LoadInventoryHeuristics();

        _gridCallbacks = new InventoryGridCallbacks
        {
            OnDropStacks = HandleOrganizerDropStacks,
            OnSetStacksProtected = HandleSetStacksProtected,
            OnRevertStacks = HandleRevertStacks,
            OnToggleItemTypeOffLimits = ToggleOffLimits,
            OnSortContainer = HandleOrganizerSortContainer,
            OnResolveAmbiguousOverride = HandleResolveAmbiguousOverride,
            OnSearchItem = HandleSearchItem,
            OnConfirmInvitationExpiry = HandleInvitationExpiry,
            ResolveCharacterName = ResolveCharacterName,
            OnSetStacksMarked = HandleSetStacksMarked,
            OnLinkItem = HandleLinkItem,
            OnTryOnItem = HandleTryOnItem,
        };

        _organizerState.PopOutRequested += OnContainerPopOutRequested;
        _originalInventoryWindow = new OriginalInventoryWindow(
            _themeManager,
            _organizerState,
            _assetProvider,
            _gridCallbacks,
            HandleOrganizerKeepRemainingInPlace,
            HandleDockOriginalInventories);
        _stepHighlightService = new GameUiStepHighlightService(gameGui, dataManager, _metadataService, _pluginLog);
        _executionPlanStepsWindow = new ExecutionPlanStepsWindow(_themeManager, _organizerState, _metadataService, _assetProvider, _stepHighlightService);

        _automation = AutomationFactory.Create(
            _automationSettings,
            _npcSaleSettings,
            condition,
            _playerState,
            gameGui,
            objectTable,
            dataManager,
            _discoveryAdapter,
            _repository,
            _repository,
            _metadataService,
            _stepHighlightService,
            logSink,
            OnAutomatedRunFinished,
            RefreshAutomatedWindowView,
            OnNpcSaleRunFinished,
            RefreshNpcSaleWindowView,
            HandleGuidedAutomationFeedback,
            () => _guidedInventoryDirty = true);

        _dashboardView = new DashboardWindow(
            _themeManager,
            _assetProvider,
            _metadataService,
            TriggerScanOnFrameworkThread,
            TriggerReloadFromDb,
            TriggerPriceFetchAsync,
            NavigateToSection);

        _organizerView = new OrganizerWindow(
            _themeManager,
            _assetProvider,
            _metadataService,
            _organizerState,
            _desiredLayout,
            _gridCallbacks,
            HandleOrganizerUndo,
            HandleOrganizerRedo,
            HandleOrganizerResetToProposal,
            HandleOrganizerRecalculateProposal,
            () => NavigateToSection(MaidNavSection.Execution),
            TriggerScanOnFrameworkThread,
            _originalInventoryWindow,
            OpenOrganizationPreferences,
            PublishPlannerDraft,
            () => _isPlanLockedForExecution,
            GetSavedPlanNames,
            SaveOrganizerPlan,
            LoadOrganizerPlan,
            ExportOrganizerPlan);

        _assignmentsView = new AssignmentsWindow(
            _themeManager,
            _assetProvider,
            _metadataService,
            _organizerState,
            _inventoryHeuristics,
            _planningSettings,
            PersistAllSettings,
            SaveRetainerRolesAndRecompute,
            ApplyRetainerTemplatePreset);

        _advisorView = new AdvisorWindow(
            _themeManager,
            _assetProvider,
            _metadataService,
            _organizerState,
            NavigateToSection);

        _executionView = new ExecutionWindow(
            _themeManager,
            _assetProvider,
            _metadataService,
            _automation,
            CalculateExecutionPlan,
            LoadDryRunSession,
            StartGuidedMode,
            ExecuteGuidedOperation,
            TriggerScanOnFrameworkThread,
            CompleteCurrentGuidedStepManually,
            SkipCurrentGuidedStep,
            ToggleGuidedHighlight,
            CancelGuidedRun,
            StartAutomatedExecution,
            ResumeAutomatedExecution,
            ToggleAutomatedHighlight,
            EmergencyStopAutomatedExecution,
            ReconcileAutomatedExecution,
            _executionPlanStepsWindow);

        _sellingView = new SellingWindow(
            _themeManager,
            _assetProvider,
            _metadataService,
            _npcSaleSettings,
            _automation,
            RebuildNpcSaleCandidates,
            ExcludeFromNpcSale,
            StartNpcSales,
            ResumeNpcSales,
            EmergencyStopNpcSales);

        _settingsView = new SettingsWindow(
            _themeManager,
            _assetProvider,
            _metadataService,
            _ruleSettings,
            _planningSettings,
            _marketSettings,
            _freshnessSettings,
            _automationSettings,
            _automation.IsCompiledIn,
            _npcSaleSettings,
            _usageSettings,
            dbPath,
            PersistAllSettings,
            HandleAutomationFlagChanged,
            ApplyRetainerTemplatePreset,
            RecomputePlanFromCurrentState,
            SaveRetainerRolesAndRecompute,
            ToggleOffLimits,
            TriggerScanOnFrameworkThread,
            TriggerReloadFromDb,
            ClearUsageTrackingData,
            ExportConfigurationBundle,
            ImportConfigurationBundle);

        _mainWindow = new MainWindow(
            _themeManager,
            _assetProvider,
            _organizerState,
            _dashboardView,
            _organizerView,
            _assignmentsView,
            _advisorView,
            _executionView,
            _sellingView,
            _settingsView,
            PersistAllSettings,
            EmergencyStopAllActiveTasks);

        _windowSystem.AddWindow(_mainWindow);
        _windowSystem.AddWindow(_originalInventoryWindow);
        _windowSystem.AddWindow(_executionPlanStepsWindow);

        _scanDebouncer = _framework.CreateDebouncer(TimeSpan.FromMilliseconds(350), PerformScan);

        _commandManager.AddHandler(PrimaryCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = _automation.IsCompiledIn
                ? "Toggle Maid's Inventory ('/rmaid plan', '/rmaid advisor', '/rmaid dryrun', '/rmaid guided', '/rmaid auto', '/rmaid sell', '/rmaid settings')."
                : "Toggle Maid's Inventory ('/rmaid plan', '/rmaid advisor', '/rmaid dryrun', '/rmaid guided', '/rmaid sell', '/rmaid settings').",
        });
        _commandManager.AddHandler(AliasCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /rmaid.",
        });

        _pluginInterface.UiBuilder.Draw += DrawUi;
        _pluginInterface.UiBuilder.OpenMainUi += ToggleMainWindow;
        _pluginInterface.UiBuilder.OpenConfigUi += OpenSettingsSection;
        _gameInventory.InventoryChanged += OnInventoryChanged;
        _gameInventory.ItemRemovedExplicit += OnItemRemovedExplicit;
        _gameInventory.ItemMovedExplicit += OnItemMovedExplicit;
        _gameInventory.ItemChangedExplicit += OnItemChangedExplicit;
        _clientState.Login += OnLogin;
        _clientState.Logout += OnLogout;
        _framework.Update += OnFrameworkUpdate;

        if (_discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
    }

    private static InventoryHeuristicEngine LoadInventoryHeuristics()
    {
        const string resourceName = "RetainerMaid.Core.InventoryHeuristicEngine.retainer_maid_rules.default.json";
        using var stream = typeof(InventoryHeuristicEngine).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded heuristic rules '{resourceName}' were not found.");
        using var reader = new StreamReader(stream);
        return InventoryHeuristicEngine.FromJson(reader.ReadToEnd());
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _automation.EmergencyStopAll(DateTimeOffset.UtcNow);

        _framework.Update -= OnFrameworkUpdate;
        _clientState.Login -= OnLogin;
        _clientState.Logout -= OnLogout;
        _gameInventory.ItemChangedExplicit -= OnItemChangedExplicit;
        _gameInventory.ItemMovedExplicit -= OnItemMovedExplicit;
        _gameInventory.ItemRemovedExplicit -= OnItemRemovedExplicit;
        _gameInventory.InventoryChanged -= OnInventoryChanged;
        _pluginInterface.UiBuilder.OpenConfigUi -= OpenSettingsSection;
        _pluginInterface.UiBuilder.OpenMainUi -= ToggleMainWindow;
        _pluginInterface.UiBuilder.Draw -= DrawUi;
        _organizerState.PopOutRequested -= OnContainerPopOutRequested;

        _commandManager.RemoveHandler(PrimaryCommand);
        _commandManager.RemoveHandler(AliasCommand);

        _scanDebouncer.Dispose();
        _stepHighlightService.Clear();
        _windowSystem.RemoveAllWindows();
        _popOutWindows.Clear();
        _assetProvider.Dispose();
        _httpClient.Dispose();
        _repository.Dispose();
        _disposeCts.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim();
        if (string.Equals(arg, "plan", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arg, "organizer", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToSection(MaidNavSection.Organizer);
            return;
        }

        if (string.Equals(arg, "advisor", StringComparison.OrdinalIgnoreCase))
        {
            NavigateToSection(MaidNavSection.Advisor);
            return;
        }

        if (string.Equals(arg, "guided", StringComparison.OrdinalIgnoreCase))
        {
            _executionView.SelectedMode = ExecutionWorkOrderMode.Guided;
            NavigateToSection(MaidNavSection.Execution);
            return;
        }

        if (string.Equals(arg, "dryrun", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arg, "sim", StringComparison.OrdinalIgnoreCase))
        {
            LoadDryRunSession();
            _executionView.SelectedMode = ExecutionWorkOrderMode.DryRun;
            NavigateToSection(MaidNavSection.Execution);
            return;
        }

        if (string.Equals(arg, "auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!_automation.IsEnabled)
            {
                _chatGui.Print(_automation.IsCompiledIn
                    ? "[RetainerMaid] Automated Mode is disabled. Enable Automated Actions in Settings -> Safety first."
                    : "[RetainerMaid] Automated Mode is not included in this build.");
                _executionView.SelectedMode = ExecutionWorkOrderMode.Guided;
                NavigateToSection(MaidNavSection.Execution);
                return;
            }

            _executionView.SelectedMode = ExecutionWorkOrderMode.Automated;
            RefreshAutomatedWindowView();
            NavigateToSection(MaidNavSection.Execution);
            return;
        }

        if (string.Equals(arg, "sell", StringComparison.OrdinalIgnoreCase))
        {
            if (!_automation.IsNpcSaleActive && _latestState is not null)
            {
                RebuildNpcSaleCandidates();
            }
            RefreshNpcSaleWindowView();
            NavigateToSection(MaidNavSection.Selling);
            return;
        }

        if (string.Equals(arg, "settings", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arg, "templates", StringComparison.OrdinalIgnoreCase))
        {
            OpenSettingsSection();
            return;
        }

        ToggleMainWindow();
    }

    private void ToggleMainWindow()
    {
        _mainWindow.Toggle();
        if (_mainWindow.IsOpen && _discoveryAdapter.IsCharacterLoaded && _latestState is null)
        {
            TriggerScanOnFrameworkThread();
        }
    }

    private void OpenSettingsSection()
    {
        NavigateToSection(MaidNavSection.Settings);
    }

    private void OpenOrganizationPreferences()
    {
        _settingsView.OpenOrganizationDrawer();
        NavigateToSection(MaidNavSection.Settings);
    }

    private void HandleOrganizerKeepRemainingInPlace()
    {
        _organizerView.KeepRemainingInPlace();
    }

    private void HandleDockOriginalInventories()
    {
        _organizerView.DockOriginalsToPane();
        NavigateToSection(MaidNavSection.Organizer);
        _mainWindow.BringToFront();
    }

    private void NavigateToSection(MaidNavSection section)
    {
        _mainWindow.NavigateTo(section);
        if (_latestState is null && _discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
        else if (section == MaidNavSection.Selling && !_automation.IsNpcSaleActive)
        {
            RebuildNpcSaleCandidates();
        }
    }

    private void OnContainerPopOutRequested(string containerId, bool poppedOut)
    {
        if (poppedOut)
        {
            if (!_popOutWindows.TryGetValue(containerId, out var win))
            {
                var displayName = _organizerState.GetContainer(containerId)?.DisplayName ?? containerId;
                win = new ContainerWindow(
                    containerId,
                    displayName,
                    _themeManager,
                    _assetProvider,
                    _organizerState,
                    _gridCallbacks);
                _popOutWindows[containerId] = win;
                _windowSystem.AddWindow(win);
            }
            win.IsOpen = true;
        }
        else if (_popOutWindows.TryGetValue(containerId, out var existing))
        {
            existing.IsOpen = false;
        }
    }

    private void DrawUi()
    {
        _stepHighlightService.DrawOverlay();
        _windowSystem.Draw();
        MaidDragPreview.Draw(_themeManager.Current, _assetProvider, _organizerState);
        ProcessPendingDrop();
    }

    /// <summary>
    /// Consumes the pending Organizer drop when the left mouse button is released after a drag.
    /// The drag state (DraggingSlotKeys / HoverDropContainerId) is populated during the drag
    /// by InventoryItemCell and InventoryGrid; this method fires the actual drop callback.
    /// </summary>
    private void ProcessPendingDrop()
    {
        // Hover targets are re-discovered every frame by InventoryItemCell / InventoryGrid /
        // MaidContainerHeader while the drag is live, then consumed here at end of frame.
        // Clearing them unconditionally prevents a stale target from surviving into the
        // release frame when the cursor sits on non-droppable UI (toolbars, other windows...).
        var targetContainerId = _organizerState.HoverDropContainerId;
        var targetSlot = _organizerState.HoverDropLinearSlot;
        _organizerState.HoverDropContainerId = null;
        _organizerState.HoverDropLinearSlot = null;

        if (!_organizerState.IsDragActive)
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _organizerState.DragCandidateSlotKey = null;
            }
            return;
        }

        if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            return;
        }

        _organizerState.DragCandidateSlotKey = null;

        // Mouse released — fire the pending drop and clear the drag batch.
        var draggingKeys = _organizerState.DraggingSlotKeys.ToList();
        _organizerState.DraggingSlotKeys = [];

        if (targetContainerId is not null && draggingKeys.Count > 0)
        {
            HandleOrganizerDropStacks(draggingKeys, targetContainerId, targetSlot);
        }
    }

    private void EmergencyStopAllActiveTasks()
    {
        var now = DateTimeOffset.UtcNow;
        _automation.EmergencyStopAll(now);

        if (_guidedSession is not null && !_guidedSession.IsFinished)
        {
            CancelGuidedRun();
        }
    }

    private void HandleAutomationFlagChanged(bool enabled)
    {
        var now = DateTimeOffset.UtcNow;
        var wasAutoActive = _automation.IsAutomatedMovementActive;
        _automation.OnAutomationFlagChanged(enabled, now);
        PersistAllSettings();

        if (!enabled && wasAutoActive)
        {
            _stepHighlightService.Clear();
            UnlockPlanAndRecalculateExecution(now);
        }

        RefreshAutomatedWindowView();
        RefreshNpcSaleWindowView();
    }

    private void OnAutomatedRunFinished(AutomatedRunFinishedEvent finished, DateTimeOffset now)
    {
        if (finished.FinalState == AutomatedViewState.Completed)
        {
            PublishCompletionReport(
                ExecutionMode.Automated,
                finished.ActiveRun,
                finished.DeferredCount,
                finished.CurrentPass,
                finished.RecalculationCount,
                now);
        }

        _stepHighlightService.Clear();
        UnlockPlanAndRecalculateExecution(now);
    }

    private void OnNpcSaleRunFinished()
    {
        RebuildNpcSaleCandidates();
        _scanDebouncer.Debounce();
    }

    private void HandleGuidedAutomationFeedback(string message, bool isError)
    {
        _executionView.SetGuidedFeedback(message, isError);
        _executionView.UpdateGuidedSession(_latestExecutionLiveState ?? _latestState, _guidedSession, _guidedHighlightEnabled);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = DateTimeOffset.UtcNow;

        _automation.Tick(now, _guidedSession, _latestExecutionLiveState ?? _latestState);
        TickGuidedExecution(now);

        // Keep inventories continuously fresh: immediately trigger a live scan whenever the user
        // opens a Retainer at the Summoning Bell or opens the Chocobo Saddlebag.
        if (!_isPlanLockedForExecution && _discoveryAdapter.IsCharacterLoaded)
        {
            var liveRetainerId = _discoveryAdapter.GetLiveLoadedRetainerId();
            var saddlebagLive = _discoveryAdapter.IsSaddlebagLiveLoaded();
            if (liveRetainerId != _lastObservedLiveRetainerId || (saddlebagLive && !_lastObservedSaddlebagLive))
            {
                _lastObservedLiveRetainerId = liveRetainerId;
                _lastObservedSaddlebagLive = saddlebagLive;
                _scanDebouncer.Debounce();
            }
            else if (!saddlebagLive && _lastObservedSaddlebagLive)
            {
                _lastObservedSaddlebagLive = false;
            }
        }

        if ((now - _lastAutoPriceCheckUtc) >= AutoPriceCheckInterval)
        {
            _lastAutoPriceCheckUtc = now;
            MaybeTriggerAutoPriceFetch(now);
        }
    }

    private void OnLogin() => _scanDebouncer.Debounce();

    private void OnLogout(int logoutType, int logoutCode)
    {
        _ = logoutType;
        _ = logoutCode;
        EmergencyStopAllActiveTasks();

        // Clear session state when the player logs out; persisted settings and overrides remain intact.
        _isPlanLockedForExecution = false;
        _executionPlanManager.Clear();
        _sessionLiveSyncedContainerIds.Clear();
        _lastObservedLiveRetainerId = null;
        _lastObservedSaddlebagLive = false;
        _automation.ResetOnLogout(DateTimeOffset.UtcNow);
        _executionView.SetPlanLocked(false);
        PublishExecutionPlanToViews();
        _latestState = null;
        _latestExecutionLiveState = null;
        _latestPlan = null;
        _latestOwnership = null;
        _latestDispositions = new Dictionary<string, DispositionDecision>();
        _latestPrices = new Dictionary<uint, MarketPriceEvaluation>();
        _lastPriceFetchAttemptUtc.Clear();
        _priceAttemptScopeKey = string.Empty;
        _nextAutoPriceAllowedUtc = DateTimeOffset.MinValue;
        _latestAdvisories = [];
        _latestUsageProfiles = new Dictionary<uint, ItemUsageProfile>();
        _latestOverrides = new Dictionary<uint, UserItemOverride>();
        _activeGuidedRun = null;
        _guidedSession = null;
        _guidedInventoryDirty = false;
        _lastGuidedTickUtc = DateTimeOffset.MinValue;
        _lastGuidedScanUtc = DateTimeOffset.MinValue;
        _stepHighlightService.Clear();
        _npcSaleSession = null;
        _executionView.SetGuidedFeedback(string.Empty, isError: false);
        _executionView.UpdateGuidedSession(null, null, _guidedHighlightEnabled);
        _executionView.SetDryRunSession(null);

        PublishPlanToAllViews();
        RefreshNpcSaleWindowView();
    }

    private void OnInventoryChanged(IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (events.Count > 0)
        {
            if (_guidedSession is not null && !_guidedSession.IsFinished)
            {
                _guidedInventoryDirty = true;
            }

            // While execution is active, the destination plan is locked and immutable:
            // never trigger background plan scans/recomputations from intermediate item movements.
            if (!_isPlanLockedForExecution)
            {
                _scanDebouncer.Debounce();
            }
        }
    }

    private void OnItemRemovedExplicit(InventoryItemRemovedArgs args)
    {
        if (!_usageSettings.Enabled || !_discoveryAdapter.IsCharacterLoaded)
        {
            return;
        }

        var isPluginMove = _automation.IsAnyAutomationActive;
        var item = args.Item;
        var itemId = item.BaseItemId != 0 ? item.BaseItemId : item.ItemId;
        if (itemId == 0 || item.Quantity <= 0 || !IsPlayerBag(args.Inventory))
        {
            return;
        }

        _usageTrackingService.RecordEvents(
            [new ItemUsageEvent
            {
                CharacterContentId = _discoveryAdapter.CurrentCharacterContentId,
                ItemId = itemId,
                IsHq = item.IsHq,
                EventType = ClassifyRemovalEvent(),
                Quantity = item.Quantity,
                ContainerId = DalamudInventoryAdapter.PlayerInventoryId,
                TimestampUtc = DateTimeOffset.UtcNow,
            }],
            isPluginAutomatedMove: isPluginMove);
    }

    private void OnItemChangedExplicit(InventoryItemChangedArgs args)
    {
        if (!_usageSettings.Enabled || !_discoveryAdapter.IsCharacterLoaded)
        {
            return;
        }

        var isPluginMove = _automation.IsAnyAutomationActive;
        var delta = args.OldItemState.Quantity - args.Item.Quantity;
        if (delta <= 0 || !IsPlayerBag(args.Inventory))
        {
            return;
        }

        var itemId = args.Item.BaseItemId != 0 ? args.Item.BaseItemId : args.Item.ItemId;
        if (itemId == 0)
        {
            return;
        }

        _usageTrackingService.RecordEvents(
            [new ItemUsageEvent
            {
                CharacterContentId = _discoveryAdapter.CurrentCharacterContentId,
                ItemId = itemId,
                IsHq = args.Item.IsHq,
                EventType = ClassifyRemovalEvent(),
                Quantity = delta,
                ContainerId = DalamudInventoryAdapter.PlayerInventoryId,
                TimestampUtc = DateTimeOffset.UtcNow,
            }],
            isPluginAutomatedMove: isPluginMove);
    }

    private void OnItemMovedExplicit(InventoryItemMovedArgs args)
    {
        if (!_usageSettings.Enabled || !_discoveryAdapter.IsCharacterLoaded)
        {
            return;
        }

        var isPluginMove = _automation.IsAnyAutomationActive;
        var srcPlayer = IsPlayerBag(args.SourceInventory);
        var dstPlayer = IsPlayerBag(args.TargetInventory);
        if (srcPlayer == dstPlayer)
        {
            return;
        }

        var item = args.Item;
        var itemId = item.BaseItemId != 0 ? item.BaseItemId : item.ItemId;
        if (itemId == 0 || item.Quantity <= 0)
        {
            return;
        }

        var evType = dstPlayer ? UsageEventType.Withdrawn : UsageEventType.Deposited;
        _usageTrackingService.RecordEvents(
            [new ItemUsageEvent
            {
                CharacterContentId = _discoveryAdapter.CurrentCharacterContentId,
                ItemId = itemId,
                IsHq = item.IsHq,
                EventType = evType,
                Quantity = item.Quantity,
                ContainerId = dstPlayer ? args.SourceInventory.ToString() : args.TargetInventory.ToString(),
                TimestampUtc = DateTimeOffset.UtcNow,
            }],
            isPluginAutomatedMove: isPluginMove);
    }

    private UsageEventType ClassifyRemovalEvent()
    {
        if (_condition[ConditionFlag.Crafting] || _condition[ConditionFlag.ExecutingCraftingAction])
        {
            return UsageEventType.CraftedWith;
        }

        if (_gameGui.GetAddonByName("Shop", 1) != nint.Zero)
        {
            return UsageEventType.Sold;
        }

        return UsageEventType.Consumed;
    }

    private static bool IsPlayerBag(GameInventoryType inv)
        => inv is GameInventoryType.Inventory1 or GameInventoryType.Inventory2 or GameInventoryType.Inventory3 or GameInventoryType.Inventory4;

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
        // Once execution starts, the plan is LOCKED and IMMUTABLE.
        // Live scans only feed execution tracking and never touch the planner or recompute the plan.
        if (_isPlanLockedForExecution)
        {
            _latestExecutionLiveState = state;
            _executionView.UpdateGuidedSession(_latestExecutionLiveState, _guidedSession, _guidedHighlightEnabled);
            RefreshAutomatedWindowView();
            return;
        }

        _planningSettings.Curated.ConfirmedExpiredInvitations.Clear();
        var previousState = _latestState;
        _latestState = state;
        IReadOnlyDictionary<string, StackLayoutOverride>? initialStackOverrides = null;
        IReadOnlyDictionary<string, List<string>>? initialLayoutOrder = null;

        if (state.CharacterContentId != 0)
        {
            if (_loadedCharacterId != state.CharacterContentId)
            {
                _loadedCharacterId = state.CharacterContentId;
                var savedRoles = _repository.LoadRetainerRoles(state.CharacterContentId);
                _planningSettings.RetainerRoles.Clear();
                foreach (var kvp in savedRoles)
                {
                    _planningSettings.RetainerRoles[kvp.Key] = kvp.Value;
                }

                initialStackOverrides = _repository.LoadStackLayoutOverrides(state.CharacterContentId);
                initialLayoutOrder = _repository.LoadLayoutOrder(state.CharacterContentId);
                _usageTrackingService.PruneOldData(state.CharacterContentId, nowUtc);
            }

            _latestUsageStats = _usageTrackingService.RecordScanDelta(previousState, state, nowUtc);
            _latestUsageProfiles = _usageTrackingService.GetUsageProfiles(
                state.CharacterContentId,
                TimeSpan.FromDays(_usageSettings.DefaultWindowDays),
                nowUtc);
        }

        _latestOwnership = _ownershipService.AnalyzeInventory(state, _metadataService, nowUtc);
        var distinctIds = state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .Where(i => ItemTradeability.CanSellOnMarket(i, _metadataService.GetItemMetadata(i.ItemId)))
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

        RecomputeDispositionsAndPlan(nowUtc, initialStackOverrides, initialLayoutOrder);
        _executionView.UpdateGuidedSession(_latestState, _guidedSession, _guidedHighlightEnabled);
        RefreshAutomatedWindowView();
        MaybeTriggerAutoPriceFetch(nowUtc);
    }

    private void RecomputePlanFromCurrentState()
    {
        RecomputeDispositionsAndPlan(DateTimeOffset.UtcNow);
    }

    private void RecomputeDispositionsAndPlan(
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<string, StackLayoutOverride>? loadedStackOverrides = null,
        IReadOnlyDictionary<string, List<string>>? loadedLayoutOrder = null)
    {
        if (_latestState is null || _isPlanLockedForExecution)
        {
            return;
        }

        var overrides = _repository.LoadOverrides(_latestState.CharacterContentId);

        // Keep player-inventory quick-access essentials in sync with the rule settings.
        _planningSettings.EssentialItemIds.Clear();
        foreach (var id in _ruleSettings.EssentialItemIds)
        {
            _planningSettings.EssentialItemIds.Add(id);
        }
        foreach (var id in _ruleSettings.ImmediatelyUsefulItemIds)
        {
            _planningSettings.EssentialItemIds.Add(id);
        }

        _managedOrganizationService.ApplyManagedDefaults(_latestState, _planningSettings);

        var dispositions = _dispositionService.EvaluateInventory(
            _latestState,
            _metadataService,
            _latestPrices,
            _latestOwnership,
            overrides,
            _ruleSettings,
            _latestUsageProfiles,
            _planningSettings.StorageGroups);

        var plan = _desiredLayout.SynchronizeState(
            _latestState,
            _metadataService,
            dispositions,
            overrides,
            _planningSettings,
            nowUtc,
            _latestUsageProfiles,
            loadedStackOverrides,
            loadedLayoutOrder,
            _latestOwnership);

        _latestPlan = plan;
        _latestDispositions = dispositions;
        _latestOverrides = overrides;
        _latestAdvisories = _advisoryService.GenerateAdvisories(
            _latestState,
            _metadataService,
            _latestPrices,
            dispositions,
            _latestOwnership,
            new AdvisoryContext
            {
                Plan = _latestPlan,
                PlanningSettings = _planningSettings,
                StorageGroups = _planningSettings.StorageGroups,
                Reacquisition = _ruleSettings.Reacquisition,
                Rules = _ruleSettings,
                StackOverrides = _desiredLayout.Overrides,
            });

        // Technical evidence stays out of the Advisor UI and is available in the plugin log.
        foreach (var advisory in _latestAdvisories)
        {
            if (!string.IsNullOrWhiteSpace(advisory.DiagnosticExplanation))
            {
                _pluginLog.Debug(
                    "Advisor diagnostic [{Category}] {SlotKey}: {Diagnostic}",
                    advisory.Category,
                    advisory.SlotKey,
                    advisory.DiagnosticExplanation);
            }
        }

        PublishPlanToAllViews();
    }

    private void PublishPlannerDraft()
    {
        _latestPlan = _desiredLayout.CurrentPlan;
        PublishPlanToAllViews();
    }

    private void PublishPlanToAllViews()
    {
        _assignmentsView.UpdateHeuristicContext(_latestPrices, _latestOwnership);
        _organizerState.UpdateData(
            _latestState,
            _latestPlan,
            _metadataService,
            _latestPrices,
            _latestDispositions,
            _latestOwnership,
            _latestOverrides,
            _desiredLayout.Overrides,
            _planningSettings,
            _latestAdvisories);

        _dashboardView.UpdateContext(
            _latestState,
            _latestPlan,
            _latestOwnership,
            _latestPrices,
            _latestDispositions,
            _latestAdvisories,
            _planningSettings,
            _desiredLayout.AmbiguousOverrideCount);

        _advisorView.UpdateContext(
            _latestState,
            _latestPlan,
            _latestDispositions,
            _latestAdvisories);

        if (!_isPlanLockedForExecution)
        {
            // Creating or updating the planner erases, invalidates and resets all execution state.
            // Execution is never calculated here; it is calculated when the user opens the plan.
            if (_executionPlanManager.NotifyPlannerState(_latestState, _latestPlan))
            {
                ResetExecutionOnPlannerChange();
            }
        }

        _executionView.UpdatePlanContext(_latestState, _latestPlan);
        UpdateLiveRefreshPrompt();
        PublishExecutionPlanToViews();
        _sellingView.UpdateMarketContext(_latestState, _latestPlan, _latestPrices, _latestDispositions);
        _sellingView.UpdateDealAppraisal(_latestState is null
            ? DealAppraisalResult.Empty
            : _dealAppraisalService.BuildAppraisal(
                _latestState,
                _metadataService,
                _latestPrices,
                _latestDispositions,
                _latestOwnership,
                _latestOverrides,
                _ruleSettings));
        _settingsView.UpdateContext(_latestState, _latestPlan, _latestOverrides, _desiredLayout.Overrides, _latestUsageProfiles, _latestDispositions);
        RefreshAutomatedWindowView();

        if (!_automation.IsNpcSaleActive)
        {
            RebuildNpcSaleCandidates();
        }

        _mainWindow.UpdateSummary(
            _latestState,
            _latestPlan,
            _latestAdvisories.Count,
            _npcSaleSession?.Items.Count ?? 0);
    }

    private void HandleOrganizerDropStacks(IReadOnlyList<string> sourceSlotKeys, string targetContainerId, int? preferredTargetSlot)
    {
        // Manual moves apply immediately. No confirmation prompt and no sorting pass.
        var res = _desiredLayout.TryMoveStacks(sourceSlotKeys, targetContainerId, preferredTargetSlot, DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private sealed class SavedOrganizerPlan
    {
        public string Name { get; set; } = "";
        public Dictionary<string, StackLayoutOverride> Overrides { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> Order { get; set; } = new(StringComparer.Ordinal);
        public DateTimeOffset SavedAt { get; set; }
    }

    private IReadOnlyList<string> GetSavedPlanNames()
    {
        return LoadSavedOrganizerPlans().Select(p => p.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<SavedOrganizerPlan> LoadSavedOrganizerPlans()
    {
        try
        {
            var json = _repository.LoadSettingJson("organizer.savedPlans");
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }
            return JsonSerializer.Deserialize<List<SavedOrganizerPlan>>(json, SettingsJsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveOrganizerPlan(string name)
    {
        if (_latestState is null)
        {
            _organizerState.SetFeedback("No inventory snapshot loaded.", isError: true);
            return;
        }

        var plans = LoadSavedOrganizerPlans();
        plans.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        plans.Add(new SavedOrganizerPlan
        {
            Name = name,
            Overrides = new Dictionary<string, StackLayoutOverride>(_desiredLayout.Overrides, StringComparer.Ordinal),
            Order = _desiredLayout.ManualOrder.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToList(), StringComparer.Ordinal),
            SavedAt = DateTimeOffset.UtcNow,
        });
        _repository.SaveSettingJson("organizer.savedPlans", JsonSerializer.Serialize(plans, SettingsJsonOptions), DateTimeOffset.UtcNow);
        _organizerState.SetFeedback($"Saved plan '{name}'.", isError: false);
    }

    private void LoadOrganizerPlan(string name)
    {
        if (_latestState is null)
        {
            _organizerState.SetFeedback("No inventory snapshot loaded.", isError: true);
            return;
        }

        var plan = LoadSavedOrganizerPlans().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            _organizerState.SetFeedback($"Plan '{name}' not found.", isError: true);
            return;
        }

        try
        {
            var loadedOverrides = plan.Overrides;
            var loadedOrder = plan.Order;
            var updatedPlan = _desiredLayout.SynchronizeState(
                _latestState,
                _metadataService,
                _latestDispositions,
                _latestOverrides,
                _planningSettings,
                DateTimeOffset.UtcNow,
                _latestUsageProfiles,
                loadedOverrides,
                loadedOrder,
                _latestOwnership);
            _latestPlan = updatedPlan;
            _organizerState.ViewMode = OrganizerViewMode.Planned;
            _organizerState.MarkDirty();
            PublishPlanToAllViews();
            _organizerState.SetFeedback($"Loaded plan '{name}'.", isError: false);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to load organizer plan.");
            _organizerState.SetFeedback("Failed to load plan.", isError: true);
        }
    }

    private void ExportOrganizerPlan(string name)
    {
        var plan = LoadSavedOrganizerPlans().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            _organizerState.SetFeedback($"Plan '{name}' not found.", isError: true);
            return;
        }

        try
        {
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Title = "Export Organizer Plan",
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                FileName = $"{name}.json",
                InitialDirectory = _pluginInterface.ConfigDirectory.FullName,
            };
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
            {
                return;
            }
            var path = dialog.FileName;
            File.WriteAllText(path, JsonSerializer.Serialize(plan, SettingsJsonOptions));
            _organizerState.SetFeedback($"Exported plan to {path}", isError: false);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to export organizer plan.");
            _organizerState.SetFeedback("Failed to export plan.", isError: true);
        }
    }

    private void HandleSearchItem(uint itemId, bool isHq)
    {
        if (!_itemActionService.SearchItem(itemId, isHq))
        {
            _organizerState.SetFeedback("Unable to open the in-game item search.", isError: true);
        }
    }

    private void HandleLinkItem(uint itemId, bool isHq)
    {
        var itemName = _metadataService.GetItemMetadata(itemId)?.Name;
        if (!_itemActionService.EchoItemLink(itemId, isHq, itemName))
        {
            _organizerState.SetFeedback("Unable to echo the item link.", isError: true);
        }
    }

    private void HandleTryOnItem(uint itemId, bool isHq)
    {
        if (!_itemActionService.TryOn(itemId, isHq))
        {
            _organizerState.SetFeedback("This item cannot be tried on.", isError: true);
        }
    }

    private void HandleSetStacksMarked(IReadOnlyList<string> slotKeys, ItemMarkKind kind, bool marked)
    {
        var res = _desiredLayout.SetStacksMarked(slotKeys, kind, marked, DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted)
        {
            PublishPlanToAllViews();
        }
    }

    private unsafe string? ResolveCharacterName(ulong contentId)
    {
        if (contentId == 0) return null;
        if (_playerState.IsLoaded && _playerState.ContentId == contentId)
            return _playerState.CharacterName;

        foreach (var obj in _objectTable.PlayerObjects)
        {
            var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)obj.Address;
            if (character != null && character->ContentId == contentId)
                return obj.Name.ToString();
        }
        return null;
    }

    private void HandleInvitationExpiry(string slotKey, bool expired)
    {
        if (_latestState is null) return;
        var stack = _latestState.Containers.SelectMany(c => c.Snapshot.Items)
            .FirstOrDefault(s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex) == slotKey);
        var meta = stack is null ? null : _metadataService.GetItemMetadata(stack.ItemId);
        if (stack is null || meta is null || !CuratedArrangementRules.IsCeremonyInvitation(meta)) return;
        var key = CuratedArrangementSettings.InvitationKey(_latestState.CharacterContentId, slotKey);
        if (expired) _planningSettings.Curated.ConfirmedExpiredInvitations.Add(key);
        else _planningSettings.Curated.ConfirmedExpiredInvitations.Remove(key);
        RecomputeDispositionsAndPlan(DateTimeOffset.UtcNow);
    }

    private void HandleSetStacksProtected(IReadOnlyList<string> slotKeys, bool isProtected)
    {
        var res = _desiredLayout.SetStacksProtected(slotKeys, isProtected, DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private void HandleRevertStacks(IReadOnlyList<string> slotKeys)
    {
        var res = _desiredLayout.RevertStacks(slotKeys, DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private void HandleResolveAmbiguousOverride(string ambiguousKey, string? newSlotKey)
    {
        var res = _desiredLayout.ResolveAmbiguousOverride(ambiguousKey, newSlotKey, DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private void HandleOrganizerUndo()
    {
        var res = _desiredLayout.Undo(DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private void HandleOrganizerRedo()
    {
        var res = _desiredLayout.Redo(DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private void HandleOrganizerResetToProposal()
    {
        var res = _desiredLayout.ResetToCurrentInventory(DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private void HandleOrganizerRecalculateProposal()
    {
        if (_organizerState.IsOrganizing)
        {
            return;
        }

        var request = _desiredLayout.PrepareProposalRecalculation(DateTimeOffset.UtcNow);
        if (request is null)
        {
            _organizerState.SetFeedback("No active inventory snapshot loaded.", isError: true);
            return;
        }

        _organizerState.BeginIntelligentOrganization();
        _ = Task.Run(async () =>
        {
            try
            {
                var computedLayout = _desiredLayout.ComputeProposalLayout(request, pass =>
                {
                    _organizerState.ReportOrganizationPass(pass);
                    if (pass.Status == OrganizationPassStatus.Completed)
                    {
                        Thread.Sleep(75);
                    }
                });

                await _framework.RunOnFrameworkThread(() =>
                {
                    var res = _desiredLayout.CommitRecalculatedProposal(request, computedLayout, DateTimeOffset.UtcNow);
                    _organizerState.CompleteIntelligentOrganization(res.UpdatedPlan?.Layout.Passes);
                    _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
                    if (res.Accepted && res.UpdatedPlan is not null)
                    {
                        _latestPlan = res.UpdatedPlan;
                        PublishPlanToAllViews();
                    }
                });
            }
            catch (Exception ex)
            {
                _pluginLog.Error(ex, "Intelligent organization pass runner failed.");
                await _framework.RunOnFrameworkThread(() =>
                {
                    _organizerState.CompleteIntelligentOrganization();
                    _organizerState.SetFeedback($"Intelligent organization failed: {ex.Message}", isError: true);
                });
            }
        });
    }

    private void HandleOrganizerSortContainer(string containerId)
    {
        var res = _desiredLayout.SortContainerByGameOrder(containerId, DateTimeOffset.UtcNow);
        _organizerState.SetFeedback(res.Message, isError: !res.Accepted);
        if (res.Accepted && res.UpdatedPlan is not null)
        {
            _latestPlan = res.UpdatedPlan;
            PublishPlanToAllViews();
        }
    }

    private void ApplyRetainerTemplatePreset(RetainerTemplatePreset preset)
    {
        if (_latestState is null || _latestState.CharacterContentId == 0)
        {
            return;
        }

        _templateService.ApplyPreset(preset, _latestState, _planningSettings);
        _repository.SaveRetainerRoles(_latestState.CharacterContentId, _planningSettings.RetainerRoles, DateTimeOffset.UtcNow);
        PersistAllSettings();
        RecomputePlanFromCurrentState();
    }

    private void SaveRetainerRolesAndRecompute()
    {
        if (_latestState is not null && _latestState.CharacterContentId != 0)
        {
            _repository.SaveRetainerRoles(_latestState.CharacterContentId, _planningSettings.RetainerRoles, DateTimeOffset.UtcNow);
        }

        PersistAllSettings();
        RecomputePlanFromCurrentState();
    }

    private void ClearUsageTrackingData()
    {
        var charId = _latestState?.CharacterContentId ?? _discoveryAdapter.CurrentCharacterContentId;
        if (charId != 0)
        {
            _usageTrackingService.ClearAllData(charId);
        }

        _latestUsageStats = new Dictionary<uint, ItemUsageRecord>();
        _latestUsageProfiles = new Dictionary<uint, ItemUsageProfile>();
        RecomputePlanFromCurrentState();
    }

    private string ExportConfigurationBundle()
        => _templateService.ExportBundleJson(_ruleSettings, _planningSettings, _latestOverrides);

    private (bool Ok, string Message) ImportConfigurationBundle(string json)
    {
        try
        {
            var imported = _templateService.ImportBundleJson(json);
            CopyRuleSettings(imported.Rules, _ruleSettings);

            _planningSettings.PlayerInventoryFreeSlotReserve = imported.Planning.PlayerInventoryFreeSlotReserve;
            _planningSettings.DefaultMaxUtilization = imported.Planning.DefaultMaxUtilization;
            _planningSettings.AllowPaidRetainerFallbackToFree = imported.Planning.AllowPaidRetainerFallbackToFree;
            _planningSettings.RetainerRoles.Clear();
            foreach (var kvp in imported.Planning.RetainerRoles)
            {
                _planningSettings.RetainerRoles[kvp.Key] = kvp.Value;
            }
            _planningSettings.HeuristicCategoryPrioritiesByReceiver.Clear();
            foreach (var kvp in imported.Planning.HeuristicCategoryPrioritiesByReceiver)
            {
                _planningSettings.HeuristicCategoryPrioritiesByReceiver[kvp.Key] = kvp.Value;
            }

            if (_latestState is not null && _latestState.CharacterContentId != 0)
            {
                _repository.SaveRetainerRoles(_latestState.CharacterContentId, _planningSettings.RetainerRoles, DateTimeOffset.UtcNow);
                foreach (var ov in imported.Overrides)
                {
                    _repository.UpsertOverride(_latestState.CharacterContentId, ov);
                }
            }

            PersistAllSettings();
            RecomputePlanFromCurrentState();
            return (true, $"Imported configuration bundle ({imported.Planning.RetainerRoles.Count} retainer role(s), {imported.Overrides.Count} override(s)).");
        }
        catch (Exception ex)
        {
            return (false, $"Import failed: {ex.Message}");
        }
    }

    private void RebuildNpcSaleCandidates()
    {
        if (_latestState is null)
        {
            _npcSaleSession = null;
            RefreshNpcSaleWindowView();
            return;
        }

        _npcSaleSession = _npcSaleCandidateService.BuildSession(
            _latestState,
            _metadataService,
            _latestPrices,
            _latestDispositions,
            _latestOwnership,
            _latestOverrides,
            _npcSaleSettings,
            _ruleSettings);
        RefreshNpcSaleWindowView();
    }

    private void StartNpcSales()
    {
        if (_latestState is null || _npcSaleSession is null)
        {
            return;
        }

        _automation.StartNpcSales(_latestState.CharacterContentId, _npcSaleSession, _latestDispositions, DateTimeOffset.UtcNow);
        RefreshNpcSaleWindowView();
    }

    private void ResumeNpcSales()
    {
        _automation.ResumeNpcSales(DateTimeOffset.UtcNow);
        RefreshNpcSaleWindowView();
    }

    private void EmergencyStopNpcSales()
    {
        _automation.EmergencyStopNpcSales(DateTimeOffset.UtcNow);
        RefreshNpcSaleWindowView();
    }

    private void RefreshNpcSaleWindowView()
    {
        var charId = _latestState?.CharacterContentId ?? _discoveryAdapter.CurrentCharacterContentId;
        var audit = charId != 0 ? _repository.GetSaleAuditHistory(charId) : [];
        _sellingView.UpdateNpcSaleView(
            _npcSaleSession,
            _automation.GetNpcSaleViewSnapshot(),
            audit);
    }

    private void CalculateExecutionPlan()
    {
        if (_isPlanLockedForExecution
            || _automation.IsAutomatedMovementActive
            || (_guidedSession is not null && !_guidedSession.IsFinished))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        _executionPlanManager.CalculateFromScratch(
            _latestState,
            _latestPlan,
            _latestDispositions,
            _metadataService,
            now);

        _executionView.SetDryRunSession(null);
        PublishExecutionPlanToViews();
    }

    private void PublishExecutionPlanToViews()
    {
        _organizerState.UpdateExecutionPlan(
            _executionPlanManager.Status,
            _executionPlanManager.FreshPlan,
            _executionPlanManager.InvalidationReason);
        _executionView.UpdateExecutionPlanState(
            _executionPlanManager.Status,
            _executionPlanManager.FreshPlan,
            _executionPlanManager.InvalidationReason);
        RefreshAutomatedWindowView();
    }

    /// <summary>
    /// Erases all execution state after the planner is created or updated: clears calculators,
    /// sessions, queue, journal runs, highlighters and returns the automated machine to Idle.
    /// </summary>
    private void ResetExecutionOnPlannerChange()
    {
        _stepHighlightService.Clear();
        _guidedSession = null;
        _activeGuidedRun = null;
        _guidedInventoryDirty = false;
        _executionView.SetGuidedFeedback(string.Empty, isError: false);
        _executionView.UpdateGuidedSession(null, null, _guidedHighlightEnabled);
        _executionView.SetDryRunSession(null);
        _automation.ResetMovementOnPlannerChange();

        var charId = _latestState?.CharacterContentId ?? _discoveryAdapter.CurrentCharacterContentId;
        if (charId != 0)
        {
            _repository.ClearExecutionRuns(charId);
        }
    }

    private void StartAutomatedExecution()
    {
        var calc = _executionPlanManager.FreshPlan;
        if (calc is null || calc.Plan is not { IsComplete: true })
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_automation.StartAutomatedExecution(calc, _latestDispositions, now))
        {
            _activeAtomicExecutionPlan = calc.AtomicExecutionPlan;
            _executionView.SetCompletionReport(null);
            _latestExecutionLiveState = calc.InventoryState;
            _isPlanLockedForExecution = true;
            _executionView.SetPlanLocked(true);
            _automation.SyncAutomatedHighlight(_latestExecutionLiveState ?? _latestState, _guidedSession is not null && !_guidedSession.IsFinished);
        }
        RefreshAutomatedWindowView();
    }

    private void ToggleAutomatedHighlight()
    {
        _automation.ToggleAutomatedHighlight(_latestExecutionLiveState ?? _latestState, _guidedSession is not null && !_guidedSession.IsFinished);
        RefreshAutomatedWindowView();
    }

    private void ResumeAutomatedExecution()
    {
        _automation.ResumeAutomatedExecution(DateTimeOffset.UtcNow);
        _automation.SyncAutomatedHighlight(_latestExecutionLiveState ?? _latestState, _guidedSession is not null && !_guidedSession.IsFinished);
        RefreshAutomatedWindowView();
    }

    private void EmergencyStopAutomatedExecution()
    {
        var now = DateTimeOffset.UtcNow;
        _automation.EmergencyStopAutomatedExecution(now);
        _stepHighlightService.Clear();
        UnlockPlanAndRecalculateExecution(now);
        RefreshAutomatedWindowView();
    }

    private void ReconcileAutomatedExecution()
    {
        var now = DateTimeOffset.UtcNow;
        var currentState = _snapshotService.ScanAndPersist(now);
        PublishStateAndIntelligence(currentState, now);

        var reconciledSnapshot = _automation.ReconcileAutomatedExecution(_executionCoordinator, currentState, now);
        if (reconciledSnapshot is not null)
        {
            _executionView.UpdateAutomatedView(currentState, _latestPlan, reconciledSnapshot);
        }
    }

    private void RefreshAutomatedWindowView()
    {
        _executionView.UpdateAutomatedView(
            _latestState,
            _latestPlan,
            _automation.GetAutomatedViewSnapshot());
    }

    private void LoadDryRunSession()
    {
        var calc = _executionPlanManager.FreshPlan;
        if (calc is not null && calc.Plan is { IsComplete: true } && calc.Plan.Validation.IsValid && calc.Plan.MoveGraph.IsFeasible)
        {
            var session = new DryRunSimulationSession(
                calc.InventoryState,
                calc.Plan,
                _metadataService,
                _latestDispositions,
                DateTimeOffset.UtcNow);
            _executionView.SetDryRunSession(session);
        }
        else
        {
            _executionView.SetDryRunSession(null);
        }
    }

    private void StartGuidedMode()
    {
        var calc = _executionPlanManager.FreshPlan;
        if (calc is null || calc.Plan is not { IsComplete: true })
        {
            _executionView.SetGuidedFeedback("Cannot start Guided Mode: calculate a fresh execution plan first.", isError: true);
            return;
        }

        if (!calc.Plan.Validation.IsValid || !calc.Plan.MoveGraph.IsFeasible || calc.Plan.MoveGraph.Operations.Count == 0)
        {
            _executionView.SetGuidedFeedback("Cannot start Guided Mode: calculated execution plan is invalid or has 0 operations.", isError: true);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var initialExecState = calc.InventoryState;
        if (_discoveryAdapter.IsCharacterLoaded)
        {
            try
            {
                initialExecState = _snapshotService.ScanAndPersist(now);
            }
            catch (Exception ex)
            {
                _pluginLog.Debug($"[Guided] Pre-start scan skipped: {ex.Message}");
            }
        }

        _activeAtomicExecutionPlan = calc.AtomicExecutionPlan;
        _executionView.SetCompletionReport(null);
        _latestExecutionLiveState = initialExecState;
        _isPlanLockedForExecution = true;
        _executionView.SetPlanLocked(true);

        _activeGuidedRun = _executionCoordinator.StartGuidedRun(initialExecState, calc.Plan, now);
        _guidedSession = new GuidedExecutionSession(initialExecState, calc.Plan, _activeGuidedRun, _repository, _metadataService);
        _guidedHighlightEnabled = true;
        _guidedInventoryDirty = false;
        _automation.CancelPendingGuidedOperation();
        _lastGuidedTickUtc = now;

        var uiState = _stepHighlightService.CaptureLiveInventoryUiState();
        _guidedSession.Evaluate(initialExecState, uiState, now);
        SyncGuidedHighlight();

        _executionView.SetGuidedFeedback(_guidedSession.StatusMessage, isError: false);
        _executionView.UpdateGuidedSession(initialExecState, _guidedSession, _guidedHighlightEnabled);
    }

    private void ExecuteGuidedOperation(string operationId)
    {
        if (_guidedSession is null || _guidedSession.IsFinished || string.IsNullOrWhiteSpace(operationId))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        // When automation is enabled, allow multi-step auto-navigation (opening retainers/windows) before moving.
        if (_automation.IsEnabled)
        {
            _automation.RequestGuidedOperation(
                operationId,
                _guidedSession,
                _latestExecutionLiveState ?? _latestState,
                now);
            return;
        }

        // Strict 1:1 user-initiated single-slot move (requires containers/retainers to already be open).
        var current = _guidedSession.CurrentStep;
        if (current is null || current.CompletedOperationIds.Contains(operationId))
        {
            return;
        }

        var op = current.Step.Operations.FirstOrDefault(o =>
            string.Equals(o.OperationId, operationId, StringComparison.Ordinal));
        if (op is null)
        {
            return;
        }

        ulong? retainerId = op.RequiredRetainerId;
        if (!retainerId.HasValue)
        {
            var state = _latestExecutionLiveState ?? _latestState;
            foreach (var cid in new[] { op.SourceContainerId, op.DestinationContainerId })
            {
                var snap = state?.Containers.Select(c => c.Snapshot)
                    .FirstOrDefault(s => string.Equals(s.ContainerId, cid, StringComparison.Ordinal));
                if (snap?.RetainerId is ulong rid)
                {
                    retainerId = rid;
                    break;
                }
            }
        }

        var maxStack = _metadataService.GetItemMetadata(op.ItemId)?.StackSize ?? 1;
        if (!_manualMoveService.TryExecuteSingleMove(op, retainerId, maxStack, now, out var err))
        {
            _executionView.SetGuidedFeedback(err ?? $"Cannot move item #{op.ItemId} ×{op.Quantity}.", isError: true);
            _executionView.UpdateGuidedSession(_latestExecutionLiveState ?? _latestState, _guidedSession, _guidedHighlightEnabled);
            return;
        }

        var itemName = _metadataService.GetItemMetadata(op.ItemId)?.Name ?? $"Item #{op.ItemId}";
        _automation.AwaitingGuidedVerificationOpId = op.OperationId;
        _guidedInventoryDirty = true;
        _executionView.SetGuidedFeedback($"Moved {itemName} ×{op.Quantity}. Waiting for interface verification.", isError: false);
        _executionView.UpdateGuidedSession(_latestExecutionLiveState ?? _latestState, _guidedSession, _guidedHighlightEnabled);
    }

    private void TickGuidedExecution(DateTimeOffset now)
    {
        var execState = _latestExecutionLiveState ?? _latestState;
        if (_guidedSession is null || _guidedSession.IsFinished || execState is null)
        {
            return;
        }

        var pollDue = (now - _lastGuidedTickUtc) >= GuidedPollInterval;
        var scanDue = (now - _lastGuidedScanUtc) >= GuidedScanMinInterval;
        var needsPoll = (_guidedInventoryDirty && scanDue) || pollDue;
        if (!needsPoll)
        {
            return;
        }

        _lastGuidedTickUtc = now;
        var uiState = _stepHighlightService.CaptureLiveInventoryUiState();
        var wasWaitingForInventory = _guidedSession.Phase == GuidedSessionPhase.WaitingForInventory;
        var wantsRescan = _guidedInventoryDirty
            || (_automation.AwaitingGuidedVerificationOpId is not null && pollDue)
            || (wasWaitingForInventory && IsGuidedTargetInventoryOpen(_guidedSession, uiState) && pollDue);

        if (wantsRescan && scanDue && _discoveryAdapter.IsCharacterLoaded)
        {
            _guidedInventoryDirty = false;
            _lastGuidedScanUtc = now;
            try
            {
                execState = _snapshotService.ScanAndPersist(now);
                _latestExecutionLiveState = execState;
            }
            catch (Exception ex)
            {
                _pluginLog.Debug($"[Guided] Live scan skipped: {ex.Message}");
            }
        }

        var prevStepContainerId = _guidedSession.CurrentStep?.Step.ContainerId;
        var result = _guidedSession.Evaluate(execState, uiState, now);
        if (result.StepAdvanced && !string.IsNullOrEmpty(prevStepContainerId))
        {
            _automation.EnqueueSortContainerOnExit(prevStepContainerId);
            if (_guidedSession.Phase == GuidedSessionPhase.Completed
                && !string.Equals(prevStepContainerId, DalamudInventoryAdapter.PlayerInventoryId, StringComparison.Ordinal))
            {
                _automation.EnqueuePendingSort(DalamudInventoryAdapter.PlayerInventoryId);
            }
        }

        if (_automation.AwaitingGuidedVerificationOpId is not null
            && (result.StepAdvanced
                || _guidedSession.CurrentStep is null
                || _guidedSession.CurrentStep.CompletedOperationIds.Contains(_automation.AwaitingGuidedVerificationOpId)
                || _guidedSession.CurrentStep.Step.Operations.All(o => !string.Equals(o.OperationId, _automation.AwaitingGuidedVerificationOpId, StringComparison.Ordinal))))
        {
            _automation.AwaitingGuidedVerificationOpId = null;
        }

        if (result.HighlightNeedsUpdate || _guidedSession.IsFinished)
        {
            SyncGuidedHighlight();
        }

        if (result.Changed)
        {
            _executionView.UpdateGuidedSession(execState, _guidedSession, _guidedHighlightEnabled);
            if (result.StepAdvanced)
            {
                _executionView.SetGuidedFeedback(result.StatusMessage, isError: false);
            }

            if (_guidedSession.Phase == GuidedSessionPhase.Completed)
            {
                PublishCompletionReport(
                    ExecutionMode.Guided,
                    _activeGuidedRun,
                    deferredCount: 0,
                    passesRun: 1,
                    recalculationCount: 0,
                    now);
                UnlockPlanAndRecalculateExecution(now);
            }
        }
    }

    private static bool IsGuidedTargetInventoryOpen(GuidedExecutionSession session, LiveInventoryUiState uiState)
    {
        var current = session.CurrentStep;
        if (current is null)
        {
            return false;
        }

        return current.Step.ContainerType switch
        {
            ContainerType.Retainer => uiState.IsRetainerInventoryOpen
                && (!current.TargetRetainerId.HasValue || uiState.ActiveRetainerId == current.TargetRetainerId.Value),
            ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => uiState.IsSaddlebagOpen,
            ContainerType.ArmouryChest => uiState.IsArmouryOpen,
            ContainerType.PlayerInventory => uiState.IsPlayerInventoryOpen,
            _ => true,
        };
    }

    private void SyncGuidedHighlight()
    {
        var execState = _latestExecutionLiveState ?? _latestState;
        if (_guidedSession is null
            || _guidedSession.IsFinished
            || _guidedSession.CurrentStep is null
            || !_guidedHighlightEnabled
            || execState is null)
        {
            _stepHighlightService.Clear();
            return;
        }

        var current = _guidedSession.CurrentStep;
        var req = StepHighlightRequest.FromMacroStep(execState, current.Step, current.RemainingOperations);
        _stepHighlightService.Highlight(req);
    }

    private void CompleteCurrentGuidedStepManually()
    {
        if (_guidedSession is null || _guidedSession.IsFinished)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var result = _guidedSession.CompleteCurrentStepManually(now);
        SyncGuidedHighlight();
        _executionView.SetGuidedFeedback(result.StatusMessage, isError: false);
        _executionView.UpdateGuidedSession(_latestExecutionLiveState ?? _latestState, _guidedSession, _guidedHighlightEnabled);

        if (_guidedSession.Phase == GuidedSessionPhase.Completed)
        {
            UnlockPlanAndRecalculateExecution(now);
        }
    }

    private void SkipCurrentGuidedStep()
    {
        if (_guidedSession is null || _guidedSession.IsFinished)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var stepNum = _guidedSession.CurrentStep?.Step.StepNumber ?? 0;
        var result = _guidedSession.SkipCurrentStep("Skipped by user.", now);
        SyncGuidedHighlight();
        _executionView.SetGuidedFeedback($"Skipped Step {stepNum}. {result.StatusMessage}", isError: false);
        _executionView.UpdateGuidedSession(_latestExecutionLiveState ?? _latestState, _guidedSession, _guidedHighlightEnabled);

        if (_guidedSession.Phase == GuidedSessionPhase.Completed)
        {
            UnlockPlanAndRecalculateExecution(now);
        }
    }

    private void ToggleGuidedHighlight()
    {
        _guidedHighlightEnabled = !_guidedHighlightEnabled;
        SyncGuidedHighlight();
        _executionView.UpdateGuidedSession(_latestExecutionLiveState ?? _latestState, _guidedSession, _guidedHighlightEnabled);
    }

    private void CancelGuidedRun()
    {
        if (_guidedSession is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        _guidedSession.Cancel(now);
        _guidedInventoryDirty = false;
        _automation.CancelPendingGuidedOperation();
        _stepHighlightService.Clear();
        UnlockPlanAndRecalculateExecution(now);
        _executionView.SetGuidedFeedback("Guided Mode aborted. Plan unlocked and execution steps recalculated.", isError: true);
        _executionView.UpdateGuidedSession(_latestState, _guidedSession, _guidedHighlightEnabled);
    }

    private void UpdateLiveRefreshPrompt()
    {
        if (_latestState is null || _latestState.CharacterContentId == 0)
        {
            _executionView.UpdateRefreshPrompt([]);
            return;
        }

        foreach (var entry in _latestState.Containers)
        {
            if (entry.Snapshot.IsLiveCapture)
            {
                _sessionLiveSyncedContainerIds.Add(entry.Snapshot.ContainerId);
            }
        }

        var needsRefresh = new List<string>();
        foreach (var entry in _latestState.Containers)
        {
            var snap = entry.Snapshot;
            if (!snap.IsAvailable)
            {
                continue;
            }

            if (snap.Type is not (
                ContainerType.PlayerInventory or
                ContainerType.Saddlebag or
                ContainerType.PremiumSaddlebag or
                ContainerType.Retainer))
            {
                continue;
            }

            if (!_sessionLiveSyncedContainerIds.Contains(snap.ContainerId))
            {
                needsRefresh.Add(snap.DisplayName);
            }
        }

        _executionView.UpdateRefreshPrompt(needsRefresh);
    }

    private void PublishCompletionReport(
        ExecutionMode mode,
        ExecutionRunRecord? run,
        int deferredCount,
        int passesRun,
        int recalculationCount,
        DateTimeOffset completedAtUtc)
    {
        var report = ExecutionCompletionReportBuilder.Build(
            mode,
            run,
            _latestExecutionLiveState ?? _latestState,
            _metadataService,
            _activeAtomicExecutionPlan,
            deferredCount,
            passesRun,
            recalculationCount,
            completedAtUtc);

        _activeAtomicExecutionPlan = null;
        _executionView.SetCompletionReport(report);

        _chatGui.Print($"[RetainerMaid] {report.SummaryLine}");
        if (report.ItemsNotMoved.Count > 0)
        {
            var preview = string.Join(", ", report.ItemsNotMoved.Take(5).Select(i => $"{i.ItemName} ({i.Category})"));
            var more = report.ItemsNotMoved.Count > 5 ? $" +{report.ItemsNotMoved.Count - 5} more" : string.Empty;
            _chatGui.Print($"[RetainerMaid] Items not moved: {preview}{more}. See Execution window for full report.");
        }
    }

    private void UnlockPlanAndRecalculateExecution(DateTimeOffset nowUtc)
    {
        if (!_isPlanLockedForExecution)
        {
            return;
        }

        _isPlanLockedForExecution = false;
        var postState = _latestExecutionLiveState ?? _latestState;
        if (_discoveryAdapter.IsCharacterLoaded)
        {
            try
            {
                postState = _snapshotService.ScanAndPersist(nowUtc);
            }
            catch (Exception ex)
            {
                _pluginLog.Warning(ex, "[Unlock] Live scan failed on execution unlock; using latest observed snapshot.");
            }
        }

        _latestExecutionLiveState = null;
        _executionView.SetPlanLocked(false);
        _executionPlanManager.Invalidate("Inventory changed after execution. Recalculate the execution plan before running again.");
        _executionView.SetDryRunSession(null);

        if (postState is null)
        {
            return;
        }

        _latestState = postState;
        _latestOwnership = _ownershipService.AnalyzeInventory(postState, _metadataService, nowUtc);
        var overrides = _repository.LoadOverrides(postState.CharacterContentId);
        var dispositions = _dispositionService.EvaluateInventory(
            postState,
            _metadataService,
            _latestPrices,
            _latestOwnership,
            overrides,
            _ruleSettings,
            _latestUsageProfiles,
            _planningSettings.StorageGroups);

        var recalculatedPlan = _desiredLayout.SynchronizePreservingDestinations(
            postState,
            _metadataService,
            dispositions,
            overrides,
            _planningSettings,
            nowUtc,
            _latestUsageProfiles,
            _latestOwnership);

        _latestPlan = recalculatedPlan;
        _latestDispositions = dispositions;
        _latestOverrides = overrides;
        _latestAdvisories = _advisoryService.GenerateAdvisories(
            _latestState,
            _metadataService,
            _latestPrices,
            dispositions,
            _latestOwnership,
            new AdvisoryContext
            {
                Plan = _latestPlan,
                PlanningSettings = _planningSettings,
                StorageGroups = _planningSettings.StorageGroups,
                Reacquisition = _ruleSettings.Reacquisition,
                Rules = _ruleSettings,
                StackOverrides = _desiredLayout.Overrides,
            });

        PublishPlanToAllViews();
    }

    private void ToggleOffLimits(uint itemId, bool isOffLimits)
    {
        if (_latestState is null || _latestState.CharacterContentId == 0)
        {
            return;
        }

        var existing = _repository.LoadOverrides(_latestState.CharacterContentId);
        existing.TryGetValue(itemId, out var prev);

        if (!isOffLimits && prev is not null && prev.ForcedDisposition is null && string.IsNullOrWhiteSpace(prev.PinnedContainerId) && string.IsNullOrWhiteSpace(prev.CustomTag) && string.IsNullOrWhiteSpace(prev.Note) && !prev.HasAnyMark)
        {
            _repository.DeleteOverride(_latestState.CharacterContentId, itemId);
        }
        else
        {
            _repository.UpsertOverride(_latestState.CharacterContentId, new UserItemOverride
            {
                ItemId = itemId,
                IsOffLimits = isOffLimits,
                ForcedDisposition = prev?.ForcedDisposition,
                PinnedContainerId = prev?.PinnedContainerId,
                CustomTag = prev?.CustomTag,
                Note = prev?.Note,
                MarkedForGcTurnIn = prev?.MarkedForGcTurnIn == true,
                MarkedForNpcSale = prev?.MarkedForNpcSale == true,
                MarkedForDesynth = prev?.MarkedForDesynth == true,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });
        }

        RecomputePlanFromCurrentState();
    }

    private void ExcludeFromNpcSale(uint itemId) => ToggleOffLimits(itemId, true);

    private void TriggerPriceFetchAsync() => TriggerPriceFetchAsync(forceRefresh: true);

    private void MaybeTriggerAutoPriceFetch(DateTimeOffset nowUtc)
    {
        if (Volatile.Read(ref _priceFetchRunning) != 0 || nowUtc < _nextAutoPriceAllowedUtc)
        {
            return;
        }

        var state = _latestState;
        if (state is null || state.CharacterContentId == 0 || string.IsNullOrWhiteSpace(state.HomeWorld))
        {
            return;
        }

        TriggerPriceFetchAsync(forceRefresh: false);
    }

    private void TriggerPriceFetchAsync(bool forceRefresh)
    {
        var state = _latestState;
        if (state is null || state.CharacterContentId == 0 || string.IsNullOrWhiteSpace(state.HomeWorld))
        {
            if (forceRefresh)
            {
                _dashboardView.SetFetchingStatus(false, "Unavailable (no character/world)");
            }
            return;
        }

        var scopeKey = $"{state.CharacterContentId}:{state.HomeWorld}:{state.DataCenter}";
        if (!string.Equals(_priceAttemptScopeKey, scopeKey, StringComparison.Ordinal))
        {
            _priceAttemptScopeKey = scopeKey;
            _lastPriceFetchAttemptUtc.Clear();
        }

        var distinctIds = state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .Where(i => ItemTradeability.CanSellOnMarket(i, _metadataService.GetItemMetadata(i.ItemId)))
            .Select(i => i.ItemId)
            .Distinct()
            .ToList();

        if (distinctIds.Count == 0)
        {
            return;
        }

        var nowCheck = DateTimeOffset.UtcNow;
        var cacheTtl = MarketDataSettings.DefaultCacheTtl;
        List<uint> idsToFetch;
        if (forceRefresh)
        {
            idsToFetch = distinctIds;
        }
        else
        {
            idsToFetch = [];
            foreach (var id in distinctIds)
            {
                if (_lastPriceFetchAttemptUtc.TryGetValue(id, out var lastAttempt) && (nowCheck - lastAttempt) < cacheTtl)
                {
                    continue;
                }

                var needsFetch = !_latestPrices.TryGetValue(id, out var eval)
                    || eval.Reliability is MarketDataReliability.Missing or MarketDataReliability.Stale
                    || (eval.Record is not null && (nowCheck - eval.Record.FetchedAtUtc) > cacheTtl);
                if (needsFetch)
                {
                    idsToFetch.Add(id);
                }
            }

            if (idsToFetch.Count == 0)
            {
                return;
            }
        }

        if (Interlocked.CompareExchange(ref _priceFetchRunning, 1, 0) != 0)
        {
            return;
        }

        _dashboardView.SetFetchingStatus(true, $"Fetching {idsToFetch.Count} items...");

        _ = Task.Run(async () =>
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                await _marketDataService.RefreshPricesAsync(
                    idsToFetch,
                    _metadataService,
                    state.HomeWorld,
                    state.DataCenter,
                    now,
                    forceRefresh: forceRefresh,
                    _disposeCts.Token).ConfigureAwait(false);

                var prices = _marketDataService.EvaluatePricesBatch(
                    distinctIds,
                    _metadataService,
                    state.HomeWorld,
                    state.DataCenter,
                    now);

                await _framework.RunOnFrameworkThread(() =>
                {
                    if (string.Equals(_priceAttemptScopeKey, scopeKey, StringComparison.Ordinal))
                    {
                        foreach (var id in idsToFetch)
                        {
                            _lastPriceFetchAttemptUtc[id] = now;
                        }
                    }

                    _nextAutoPriceAllowedUtc = DateTimeOffset.MinValue;
                    _latestPrices = prices;
                    if (!_isPlanLockedForExecution)
                    {
                        RecomputeDispositionsAndPlan(now);
                    }
                    _dashboardView.SetFetchingStatus(false, $"Updated {now:HH:mm:ss} UTC (30m cache)");
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Plugin disposing.
            }
            catch (Exception ex)
            {
                _pluginLog.Error(ex, "Failed to refresh Universalis market prices.");
                _nextAutoPriceAllowedUtc = DateTimeOffset.UtcNow + AutoPriceFailureBackoff;
                if (!_disposeCts.IsCancellationRequested)
                {
                    await _framework.RunOnFrameworkThread(() =>
                    {
                        _dashboardView.SetFetchingStatus(false, "Fetch failed (retrying automatically)");
                    }).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _priceFetchRunning, 0);
            }
        });
    }

    private MaidThemeSettings LoadThemeSettings()
    {
        try
        {
            var json = _repository.LoadSettingJson(ThemeSettingsKey);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var loaded = JsonSerializer.Deserialize<MaidThemeSettings>(json, SettingsJsonOptions);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            _pluginLog.Warning(ex, "Failed to load MaidThemeSettings; falling back to Night Maid defaults.");
        }

        return new MaidThemeSettings();
    }

    private void LoadGlobalPreferences()
    {
        try
        {
            var json = _repository.LoadSettingJson(GlobalPrefsKey);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            var loaded = JsonSerializer.Deserialize<PersistedGlobalPreferences>(json, SettingsJsonOptions);
            if (loaded is null)
            {
                return;
            }

            if (loaded.Rules is not null)
            {
                loaded.Rules.RuleEnabledOverrides.Remove(RuleSettings.ProtectedRuleId);
                loaded.Rules.RuleEnabledOverrides.Remove(RuleSettings.UnknownRuleId);
                CopyRuleSettings(loaded.Rules, _ruleSettings);
            }

            _planningSettings.PlayerInventoryFreeSlotReserve = Math.Clamp(loaded.PlayerInventoryFreeSlotReserve, 0, 140);
            _planningSettings.DefaultMaxUtilization = Math.Clamp(loaded.DefaultMaxUtilization, 0.10, 1.0);
            _planningSettings.AllowPaidRetainerFallbackToFree = loaded.AllowPaidRetainerFallbackToFree;
            _planningSettings.OrganizationMode = loaded.OrganizationMode;
            if (loaded.Curated is not null) _planningSettings.Curated = loaded.Curated;
            if (loaded.StorageGroups is not null)
            {
                _planningSettings.StorageGroups.ItemOverrides.Clear();
                foreach (var kvp in loaded.StorageGroups.ItemOverrides)
                {
                    _planningSettings.StorageGroups.ItemOverrides[kvp.Key] = kvp.Value;
                }
                _planningSettings.StorageGroups.UiCategoryMappings.Clear();
                foreach (var kvp in loaded.StorageGroups.UiCategoryMappings)
                {
                    _planningSettings.StorageGroups.UiCategoryMappings[kvp.Key] = kvp.Value;
                }
            }
            if (loaded.HeuristicCategoryPrioritiesByReceiver is not null)
            {
                _planningSettings.HeuristicCategoryPrioritiesByReceiver.Clear();
                foreach (var kvp in loaded.HeuristicCategoryPrioritiesByReceiver)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value is not null)
                        _planningSettings.HeuristicCategoryPrioritiesByReceiver[kvp.Key] = kvp.Value;
                }
            }

            _marketSettings.AllowDataCenterFallback = loaded.AllowDataCenterFallback;
            _marketSettings.MaxBatchSize = Math.Clamp(loaded.MarketMaxBatchSize, 20, 100);
            _marketSettings.MaxRequestsPerSecond = Math.Clamp(loaded.MarketMaxRequestsPerSecond, 1, 8);
            _marketSettings.HighVelocityCacheTtl = MarketDataSettings.DefaultCacheTtl;
            _marketSettings.LowVelocityCacheTtl = MarketDataSettings.DefaultCacheTtl;

            _freshnessSettings.RetainerMaxAge = TimeSpan.FromHours(Math.Clamp(loaded.RetainerFreshnessHours, 1, 168));
            _freshnessSettings.SaddlebagMaxAge = _freshnessSettings.RetainerMaxAge;

            _automationSettings.EnableAutomation = loaded.EnableAutomation ?? loaded.EnableAutomatedMode;
            _npcSaleSettings.AllowHqItems = loaded.AllowHqNpcSale;
            _npcSaleSettings.AllowRareItems = loaded.AllowRareNpcSale;
            _usageSettings.Enabled = loaded.UsageTrackingEnabled;
        }
        catch (Exception ex)
        {
            _pluginLog.Warning(ex, "Failed to load persisted global preferences; using safe defaults.");
        }
    }

    private void PersistAllSettings()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var themeJson = JsonSerializer.Serialize(_themeManager.Settings, SettingsJsonOptions);
            _repository.SaveSettingJson(ThemeSettingsKey, themeJson, now);

            var prefs = new PersistedGlobalPreferences
            {
                Rules = _ruleSettings,
                PlayerInventoryFreeSlotReserve = _planningSettings.PlayerInventoryFreeSlotReserve,
                DefaultMaxUtilization = _planningSettings.DefaultMaxUtilization,
                AllowPaidRetainerFallbackToFree = _planningSettings.AllowPaidRetainerFallbackToFree,
                OrganizationMode = _planningSettings.OrganizationMode,
                StorageGroups = _planningSettings.StorageGroups,
                Curated = _planningSettings.Curated,
                HeuristicCategoryPrioritiesByReceiver = _planningSettings.HeuristicCategoryPrioritiesByReceiver,
                AllowDataCenterFallback = _marketSettings.AllowDataCenterFallback,
                MarketMaxBatchSize = _marketSettings.MaxBatchSize,
                MarketMaxRequestsPerSecond = _marketSettings.MaxRequestsPerSecond,
                HighVelocityCacheHours = (int)_marketSettings.HighVelocityCacheTtl.TotalHours,
                LowVelocityCacheHours = (int)_marketSettings.LowVelocityCacheTtl.TotalHours,
                RetainerFreshnessHours = (int)_freshnessSettings.RetainerMaxAge.TotalHours,
                EnableAutomation = _automationSettings.EnableAutomation,
                EnableAutomatedMode = _automationSettings.EnableAutomation,
                AllowHqNpcSale = _npcSaleSettings.AllowHqItems,
                AllowRareNpcSale = _npcSaleSettings.AllowRareItems,
                UsageTrackingEnabled = _usageSettings.Enabled,
            };
            var prefsJson = JsonSerializer.Serialize(prefs, SettingsJsonOptions);
            _repository.SaveSettingJson(GlobalPrefsKey, prefsJson, now);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to persist plugin settings to SQLite.");
        }

        SyncRetainerNameAnonymization();
    }

    private void SyncRetainerNameAnonymization()
    {
        var anonymize = _themeManager.Settings.AnonymizeRetainerNames;
        if (_discoveryAdapter.AnonymizeRetainerNames == anonymize)
        {
            return;
        }

        // Auto-generated role names copy the retainer display name. Clear them before the
        // names change, so a real retainer name is not left behind on the container card.
        var rolesChanged = false;
        if (_latestState is not null)
        {
            foreach (var entry in _latestState.Containers)
            {
                var snapshot = entry.Snapshot;
                if (snapshot.Type is not (ContainerType.Retainer or ContainerType.RetainerMarket))
                {
                    continue;
                }
                if (_planningSettings.RetainerRoles.TryGetValue(snapshot.ContainerId, out var role)
                    && string.Equals(role.RoleName?.Trim(), snapshot.DisplayName?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    role.RoleName = string.Empty;
                    rolesChanged = true;
                }
            }
            if (rolesChanged && _latestState.CharacterContentId != 0)
            {
                _repository.SaveRetainerRoles(_latestState.CharacterContentId, _planningSettings.RetainerRoles, DateTimeOffset.UtcNow);
            }
        }

        _discoveryAdapter.AnonymizeRetainerNames = anonymize;
        _snapshotService.AnonymizeRetainerNames = anonymize;
        if (_discoveryAdapter.IsCharacterLoaded)
        {
            _scanDebouncer.Debounce();
        }
    }

    private static void CopyRuleSettings(RuleSettings source, RuleSettings target)
    {
        target.MinMarketPriceGil = source.MinMarketPriceGil;
        target.MinSaleVelocityPerDay = source.MinSaleVelocityPerDay;
        target.MarketTaxRate = source.MarketTaxRate;
        target.MaxNpcTrashMarketPriceGil = source.MaxNpcTrashMarketPriceGil;
        target.MaxNpcTrashSaleVelocityPerDay = source.MaxNpcTrashSaleVelocityPerDay;
        target.MaxNpcTrashRarity = source.MaxNpcTrashRarity;
        target.AllowHqNpcTrash = source.AllowHqNpcTrash;
        target.AllowCraftingIngredientNpcTrash = source.AllowCraftingIngredientNpcTrash;
        target.MinCommodityVendorValue = source.MinCommodityVendorValue;

        target.RuleEnabledOverrides.Clear();
        foreach (var kvp in source.RuleEnabledOverrides)
        {
            target.RuleEnabledOverrides[kvp.Key] = kvp.Value;
        }

        target.RulePriorityOverrides.Clear();
        foreach (var kvp in source.RulePriorityOverrides)
        {
            target.RulePriorityOverrides[kvp.Key] = kvp.Value;
        }

        target.CustomRules.Clear();
        target.CustomRules.AddRange(source.CustomRules);

        CopyIdSet(source.ImmediatelyUsefulItemIds, target.ImmediatelyUsefulItemIds);
        CopyIdSet(source.EssentialItemIds, target.EssentialItemIds);
        CopyIdSet(source.ActiveGoalItemIds, target.ActiveGoalItemIds);
        CopyIdSet(source.CommodityItemIds, target.CommodityItemIds);
        CopyIdSet(source.ProtectedItems.UserProtectedItemIds, target.ProtectedItems.UserProtectedItemIds);
        CopyIdSet(source.ProtectedItems.AdditionalSpecialAccessoryItemIds, target.ProtectedItems.AdditionalSpecialAccessoryItemIds);
        CopyIdSet(source.ProtectedItems.AdditionalFieldOperationItemIds, target.ProtectedItems.AdditionalFieldOperationItemIds);
        target.ProtectedItems.ProtectSpecialAccessories = source.ProtectedItems.ProtectSpecialAccessories;
        target.ProtectedItems.ProtectFieldOperationGear = source.ProtectedItems.ProtectFieldOperationGear;
        CopyIdSet(source.Reacquisition.VerifiedEasyItemIds, target.Reacquisition.VerifiedEasyItemIds);
        CopyIdSet(source.Reacquisition.NotEasyItemIds, target.Reacquisition.NotEasyItemIds);
    }

    private static void CopyIdSet(HashSet<uint> source, HashSet<uint> target)
    {
        target.Clear();
        foreach (var id in source)
        {
            target.Add(id);
        }
    }

    private sealed class PersistedGlobalPreferences
    {
        public RuleSettings? Rules { get; init; }
        public int PlayerInventoryFreeSlotReserve { get; init; } = 35;
        public double DefaultMaxUtilization { get; init; } = 0.95;
        public bool AllowPaidRetainerFallbackToFree { get; init; } = true;
        public OrganizationMode OrganizationMode { get; init; } = OrganizationMode.UserDefined;
        public StorageGroupSettings? StorageGroups { get; init; }
        public CuratedArrangementSettings? Curated { get; init; }
        public Dictionary<string, HeuristicCategoryPriorities>? HeuristicCategoryPrioritiesByReceiver { get; init; }
        public bool AllowDataCenterFallback { get; init; } = true;
        public int MarketMaxBatchSize { get; init; } = 100;
        public int MarketMaxRequestsPerSecond { get; init; } = 5;
        public int HighVelocityCacheHours { get; init; } = 6;
        public int LowVelocityCacheHours { get; init; } = 24;
        public int RetainerFreshnessHours { get; init; } = 24;
        public bool? EnableAutomation { get; init; }
        public bool EnableAutomatedMode { get; init; }
        public bool AllowHqNpcSale { get; init; }
        public bool AllowRareNpcSale { get; init; }
        public bool UsageTrackingEnabled { get; init; } = true;
    }
}
