using Dalamud.Plugin.Services;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Plugin.Services;

namespace RetainerMaid.Plugin.Automation;

/// <summary>
/// Single compile-time composition seam for the optional automation module.
/// When built with -p:EnableAutomation=false, returns <see cref="NullAutomationService.Instance"/>
/// and zero automation code is compiled into the plugin.
/// </summary>
public static class AutomationFactory
{
    public static IAutomationService Create(
        AutomationFeatureSettings featureSettings,
        NpcSaleSettings npcSaleSettings,
        ICondition condition,
        IPlayerState playerState,
        IGameGui gameGui,
        IObjectTable objectTable,
        IDataManager dataManager,
        DalamudInventoryAdapter discoveryAdapter,
        IExecutionJournalRepository journalRepository,
        INpcSaleAuditRepository saleAuditRepository,
        IMetadataService metadataService,
        IGameUiStepHighlightService stepHighlightService,
        ILogSink logSink,
        Action<AutomatedRunFinishedEvent, DateTimeOffset> onAutomatedRunFinished,
        Action onRefreshAutomatedView,
        Action onNpcSaleRunFinished,
        Action onRefreshNpcSaleView,
        Action<string, bool> onGuidedFeedback,
        Action onGuidedOperationIssued)
    {
#if AUTOMATION_ENABLED
        return new PluginAutomationModule(
            featureSettings,
            npcSaleSettings,
            condition,
            playerState,
            gameGui,
            objectTable,
            dataManager,
            discoveryAdapter,
            journalRepository,
            saleAuditRepository,
            metadataService,
            stepHighlightService,
            logSink,
            onAutomatedRunFinished,
            onRefreshAutomatedView,
            onNpcSaleRunFinished,
            onRefreshNpcSaleView,
            onGuidedFeedback,
            onGuidedOperationIssued);
#else
        _ = (featureSettings, npcSaleSettings, condition, playerState, gameGui, objectTable, dataManager,
            discoveryAdapter, journalRepository, saleAuditRepository, metadataService, stepHighlightService,
            logSink, onAutomatedRunFinished, onRefreshAutomatedView, onNpcSaleRunFinished,
            onRefreshNpcSaleView, onGuidedFeedback, onGuidedOperationIssued);
        return NullAutomationService.Instance;
#endif
    }
}
