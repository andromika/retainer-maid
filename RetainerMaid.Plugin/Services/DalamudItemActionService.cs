using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Isolated unsafe adapter for native in-game item actions: item search, chat item links, and try-on.
/// </summary>
public interface IGameItemActionService
{
    bool SearchItem(uint itemId, bool isHq);
    bool EchoItemLink(uint itemId, bool isHq, string? itemName);
    bool TryOn(uint itemId, bool isHq);
}

public sealed unsafe class DalamudItemActionService : IGameItemActionService
{
    private readonly IChatGui _chatGui;
    private readonly IPluginLog _pluginLog;

    public DalamudItemActionService(IChatGui chatGui, IPluginLog pluginLog)
    {
        _chatGui = chatGui ?? throw new ArgumentNullException(nameof(chatGui));
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
    }

    public bool SearchItem(uint itemId, bool isHq)
    {
        if (itemId == 0)
        {
            return false;
        }

        try
        {
            var finder = ItemFinderModule.Instance();
            if (finder == null)
            {
                return false;
            }

            // Always include HQ and collectible variants so the clicked stack is found regardless of quality.
            finder->SearchForItem(itemId, true);
            return true;
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to open in-game item search for item {ItemId}.", itemId);
            return false;
        }
    }

    public bool EchoItemLink(uint itemId, bool isHq, string? itemName)
    {
        if (itemId == 0)
        {
            return false;
        }

        try
        {
            var link = new SeStringBuilder()
                .AddItemLink(itemId, isHq, itemName ?? string.Empty)
                .Build();
            _chatGui.Print(new XivChatEntry
            {
                Type = XivChatType.Echo,
                Message = link,
            });
            return true;
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to echo item link for item {ItemId}.", itemId);
            return false;
        }
    }

    public bool TryOn(uint itemId, bool isHq)
    {
        if (itemId == 0)
        {
            return false;
        }

        try
        {
            return AgentTryon.TryOn(0, itemId, 0, 0, 0, false);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to open in-game try-on for item {ItemId}.", itemId);
            return false;
        }
    }
}
