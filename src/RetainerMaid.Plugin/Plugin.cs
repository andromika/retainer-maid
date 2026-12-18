using Dalamud.Game.Command;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Persistence;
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
    private readonly DalamudInventoryAdapter _discoveryAdapter;
    private readonly InventorySnapshotService _snapshotService;
    private readonly WindowSystem _windowSystem = new("RetainerMaid");
    private readonly DashboardWindow _dashboardWindow;
    private readonly IDebouncer _scanDebouncer;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IPlayerState playerState,
        IDataManager dataManager,
        IGameInventory gameInventory,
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

        _repository = new SqliteSnapshotRepository(dbPath);
        _repository.Initialize();

        var identityService = new InventoryIdentityService();
        var itemResolver = new LuminaItemNameResolver(dataManager);

        _discoveryAdapter = new DalamudInventoryAdapter(_clientState, _playerState, identityService, itemResolver);
        _snapshotService = new InventorySnapshotService(_discoveryAdapter, _repository, freshnessSettings, logSink);

        _dashboardWindow = new DashboardWindow(itemResolver, TriggerScanOnFrameworkThread, TriggerReloadFromDb);
        _windowSystem.AddWindow(_dashboardWindow);

        _scanDebouncer = _framework.CreateDebouncer(TimeSpan.FromMilliseconds(350), PerformScan);

        _commandManager.AddHandler(PrimaryCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggle the Retainer Maid read-only inventory dashboard.",
        });
        _commandManager.AddHandler(AliasCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /rmaid.",
        });

        _pluginInterface.UiBuilder.Draw += DrawUi;
        _pluginInterface.UiBuilder.OpenMainUi += ToggleDashboard;
        _gameInventory.InventoryChanged += OnInventoryChanged;
        _clientState.Login += OnLogin;

        if (_discoveryAdapter.IsCharacterLoaded)
        {
            TriggerScanOnFrameworkThread();
        }
    }

    public void Dispose()
    {
        _clientState.Login -= OnLogin;
        _gameInventory.InventoryChanged -= OnInventoryChanged;
        _pluginInterface.UiBuilder.OpenMainUi -= ToggleDashboard;
        _pluginInterface.UiBuilder.Draw -= DrawUi;

        _commandManager.RemoveHandler(PrimaryCommand);
        _commandManager.RemoveHandler(AliasCommand);

        _scanDebouncer.Dispose();
        _windowSystem.RemoveAllWindows();
        _repository.Dispose();
    }

    private void OnCommand(string command, string args)
    {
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

    private void DrawUi()
    {
        _windowSystem.Draw();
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
            var state = _snapshotService.ScanAndPersist(DateTimeOffset.UtcNow);
            _dashboardWindow.UpdateState(state);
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
            var state = _snapshotService.LoadFromCache(
                _discoveryAdapter.CurrentCharacterContentId,
                _discoveryAdapter.CurrentCharacterName,
                _discoveryAdapter.CurrentHomeWorld,
                DateTimeOffset.UtcNow);
            _dashboardWindow.UpdateState(state);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to load cached snapshots from SQLite.");
        }
    }
}
