namespace RetainerMaid.Core.Configuration;

/// <summary>
/// Runtime feature flag controlling whether optional automated game-interaction features
/// (automated movement, guided one-click item moves/auto-sort, and automated NPC vendor selling)
/// are enabled. Defaults to disabled for Dalamud compliance.
/// </summary>
public sealed class AutomationFeatureSettings
{
    public bool EnableAutomation { get; set; }
}
