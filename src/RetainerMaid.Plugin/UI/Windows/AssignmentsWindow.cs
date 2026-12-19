using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Heuristics;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>Editable category-to-retainer assignments, staged into the organizer draft on request.</summary>
public sealed class AssignmentsWindow
{
    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadata;
    private readonly OrganizerState _organizer;
    private readonly InventoryHeuristicEngine _heuristics;
    private readonly PlanningSettings _planningSettings;
    private readonly Action _onPersistSettings;
    private readonly Action<IReadOnlyList<string>, string, int?> _onStageMove;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private OwnershipAnalysisResult? _ownership;
    private string? _activeCategoryPopup;

    public AssignmentsWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadata,
        OrganizerState organizer,
        InventoryHeuristicEngine heuristics,
        PlanningSettings planningSettings,
        Action onPersistSettings,
        Action<IReadOnlyList<string>, string, int?> onStageMove)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadata = metadata;
        _organizer = organizer;
        _heuristics = heuristics;
        _planningSettings = planningSettings;
        _onPersistSettings = onPersistSettings;
        _onStageMove = onStageMove;
    }

    public void UpdateHeuristicContext(
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        OwnershipAnalysisResult? ownership)
    {
        _prices = prices;
        _ownership = ownership;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var p = theme.Palette;
        var s = theme.Style;
        var state = _organizer.InventoryState;
        var allStacks = (state?.Containers ?? [])
            .SelectMany(c => c.Snapshot.Items.Select(item => (Container: c.Snapshot, Item: item)))
            .Where(x => _metadata.GetItemMetadata(x.Item.ItemId) is not null)
            .ToList();
        var stacksByCategory = allStacks
            .GroupBy(x => string.IsNullOrWhiteSpace(_metadata.GetItemMetadata(x.Item.ItemId)?.UiCategoryName)
                ? "Uncategorized"
                : _metadata.GetItemMetadata(x.Item.ItemId)!.UiCategoryName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var categoryNames = _metadata.GetAllUiCategoryNames()
            .Concat(stacksByCategory.Keys)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (categoryNames.Count == 0)
        {
            categoryNames.Add("Other");
        }
        var retainers = (state?.Containers ?? [])
            .Where(c => c.Snapshot.Type == ContainerType.Retainer
                && c.Snapshot.Capacity > 0
                && c.Snapshot.IsAvailable
                && c.Snapshot.Capabilities.HasFlag(ContainerCapabilities.MoveIn))
            .Select(c => c.Snapshot)
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ImGui.TextColored(p.TextPrimary, "ASSIGNMENTS");
        ImGui.SameLine();
        ImGui.TextColored(p.TextMuted, "Choose which retainer holds each item category before staging the organizer plan.");
        MaidPanel.DrawLaceSeparator(theme);

        DrawCategoryPopup(allStacks, theme);
        ImGui.TextColored(p.TextSecondary,
            $"{categoryNames.Count} categories  •  {allStacks.Count} stacks  •  Suggestions use current retainer occupancy and item volume.");
        if (retainers.Count == 0)
        {
            ImGui.TextColored(p.TextMuted, "No retainer inventory is loaded. You can still assign categories to logical retainer bags; staging becomes available after a scan.");
        }
        if (state is null || state.CharacterContentId == 0)
        {
            ImGui.TextColored(p.TextMuted, "Assignments are saved across sessions and characters. Log in and scan to see owned item grids and stage them into the organizer.");
        }
        ImGui.Spacing();

        using (var scroll = ImRaii.Child("##AssignmentsRows", new Vector2(0, -42f * s.Scale), true))
        {
            if (scroll)
            {
                foreach (var name in categoryNames)
                {
                    var items = stacksByCategory.GetValueOrDefault(name) ?? [];
                    var suggestion = EvaluateCategory(retainers, items);
                    var suggestedIndex = suggestion.RetainerIndex;
                    var destinationIndex = _planningSettings.CategoryRetainerAssignments.TryGetValue(name, out var savedIndex)
                        ? Math.Clamp(savedIndex, 1, 10)
                        : Math.Clamp(suggestedIndex ?? 1, 1, 10);
                    var current = destinationIndex <= retainers.Count ? retainers[destinationIndex - 1] : null;

                    using (ImRaii.Group())
                    {
                        MaidIcon.Draw(FontAwesomeIcon.FolderOpen, p.AccentSecondary);
                        ImGui.SameLine();
                        ImGui.TextColored(p.TextPrimary, name);
                        ImGui.SameLine();
                        ImGui.TextColored(p.TextMuted, $"{items.Count} stacks · {items.Sum(i => i.Item.Quantity):N0} items");

                        ImGui.NewLine();
                        ImGui.SetNextItemWidth(210f * s.Scale);
                        using (var combo = ImRaii.Combo($"##assignment_{name}", current?.DisplayName ?? $"Retainer Bag {destinationIndex}"))
                        {
                            if (combo)
                            {
                                for (var index = 1; index <= 10; index++)
                                {
                                    var label = index <= retainers.Count ? retainers[index - 1].DisplayName : $"Retainer Bag {index}";
                                    if (ImGui.Selectable(label, index == destinationIndex))
                                    {
                                        _planningSettings.CategoryRetainerAssignments[name] = index;
                                        _onPersistSettings();
                                    }
                                }
                            }
                        }
                        ImGui.SameLine();
                        ImGui.PushID(name);
                        if (MaidButton.Icon(FontAwesomeIcon.ThLarge, theme, "categoryItems", $"View all {name} items"))
                        {
                            _activeCategoryPopup = name;
                            ImGui.OpenPopup("##categoryInventory");
                        }
                        ImGui.PopID();
                        ImGui.SameLine();
                        if (_planningSettings.CategoryRetainerAssignments.ContainsKey(name)
                            && suggestedIndex.HasValue && destinationIndex != suggestedIndex.Value)
                        {
                            ImGui.TextColored(p.AccentGold, suggestedIndex.HasValue ? $"Engine suggests bag {suggestedIndex}" : "Manual assignment");
                        }
                        ImGui.TextWrapped(
                            $"{suggestion.MacroCategory} · {suggestion.SubCategory}  |  {suggestion.TargetStorage} · {suggestion.RecommendedAction} · {suggestion.Rarity}/{suggestion.Value} · score {suggestion.Score} · tier {suggestion.CascadeTier}{(suggestion.HardLockedCount > 0 ? $" · {suggestion.HardLockedCount} protected" : string.Empty)}");
                        if (ImGui.IsItemHovered())
                        {
                            using var tip = ImRaii.Tooltip();
                            if (tip.Alive)
                            {
                                ImGui.TextUnformatted($"Rule: {suggestion.MatchedRuleId}");
                                ImGui.TextUnformatted($"Retainer role: {suggestion.RetainerRole}");
                            }
                        }
                    }
                    ImGui.Separator();
                }
            }
        }

        using (ImRaii.Disabled(state is null || state.CharacterContentId == 0 || retainers.Count == 0))
        {
            if (MaidButton.Primary(FontAwesomeIcon.ArrowRight, "Stage category assignments in Organizer", theme, id: "stageAssignments"))
            {
                foreach (var name in categoryNames)
                {
                    var destinationIndex = _planningSettings.CategoryRetainerAssignments.TryGetValue(name, out var savedIndex)
                        ? Math.Clamp(savedIndex, 1, 10)
                        : Math.Clamp(EvaluateCategory(retainers, stacksByCategory.GetValueOrDefault(name) ?? []).RetainerIndex ?? 1, 1, 10);
                    if (destinationIndex > retainers.Count) continue;
                    var destination = retainers[destinationIndex - 1].ContainerId;
                    var slotKeys = (stacksByCategory.GetValueOrDefault(name) ?? [])
                        .Where(x => x.Container.IsAvailable
                            && x.Container.Capabilities.HasFlag(ContainerCapabilities.MoveOut)
                            && !string.Equals(x.Container.ContainerId, destination, StringComparison.Ordinal))
                        .Select(x => OwnershipAssessment.MakeSlotKey(x.Item.ContainerId, x.Item.SubContainerKey, x.Item.SlotIndex))
                        .ToList();
                    if (slotKeys.Count > 0) _onStageMove(slotKeys, destination, null);
                }
            }
        }
        ImGui.SameLine();
        ImGui.TextColored(p.TextMuted, "This edits the draft plan. Review it in Organizer before execution.");
    }

    private CategorySuggestion EvaluateCategory(IReadOnlyList<ContainerSnapshot> retainers,
        IReadOnlyList<(ContainerSnapshot Container, ItemStack Item)> items)
    {
        if (items.Count == 0) return CategorySuggestion.Empty;
        var count = Math.Max(2, retainers.Count);
        var occupancy = retainers
            .Select((container, i) => (container, index: i + 1))
            .ToDictionary(x => x.index, x => (double)x.container.Items.Count / x.container.Capacity);
        var profile = new PlayerStorageProfile(count, false, 0, 0, occupancy);
        var results = new List<(AssignmentResult Result, int Volume)>();
        foreach (var row in items)
        {
            var meta = _metadata.GetItemMetadata(row.Item.ItemId);
            if (meta is null) continue;
            var slotKey = OwnershipAssessment.MakeSlotKey(row.Item.ContainerId, row.Item.SubContainerKey, row.Item.SlotIndex);
            var assessment = _ownership?.AssessmentsBySlotKey.GetValueOrDefault(slotKey);
            var inGearset = assessment?.Evidences.Any(e => e.Source == OwnershipSource.Gearset && e.Status == OwnershipStatus.Owned) == true;
            var engineItem = new RetainerMaid.Core.Heuristics.ItemMetadata(
                meta.Name, meta.UiCategoryName, meta.Rarity, meta.EquipLevel, meta.ItemLevel,
                row.Item.IsHq, meta.IsUntradable, meta.IsUnique, meta.DesynthLevel > 0, meta.EquipLevel == 1,
                meta.IsArmoireEligible, inGearset, assessment?.Flags.HasFlag(OwnershipFlags.AlreadyOwned) == true,
                meta.IsCraftableResult, meta.IsCraftingIngredient, null, null, null,
                null, 0, IsCollectionUnlock(meta), IsTreasureMap(meta),
                IsCofferOrLockbox(meta), false, IsRelicOrQuestMaterial(meta), IsBuffManualOrTicket(meta),
                string.Equals(meta.UiCategoryName, "Demimateria", StringComparison.OrdinalIgnoreCase)
                    && meta.Name.Contains("Clear", StringComparison.OrdinalIgnoreCase), ParseMateriaTier(meta));
            UniversalisMetrics? market = null;
            if (_prices.TryGetValue(row.Item.ItemId, out var price)
                && price.Record is not null
                && price.Reliability is MarketDataReliability.Fresh or MarketDataReliability.Cached)
            {
                market = new UniversalisMetrics(
                    (uint)Math.Max(0, price.Record.MinPriceNq ?? 0),
                    (uint)Math.Max(0, price.Record.MinPriceHq ?? 0),
                    price.Record.EffectiveVelocity);
            }

            var result = _heuristics.Evaluate(engineItem, market, profile);
            results.Add((result, Math.Max(1, row.Item.Quantity)));
        }

        if (results.Count == 0) return CategorySuggestion.Empty;
        var winning = results
            .GroupBy(x => (x.Result.AssignedRetainerIndex, x.Result.TargetStorage, x.Result.RecommendedAction,
                x.Result.MacroCategory, x.Result.SubCategory, x.Result.MatchedRuleId))
            .Select(g => new { Key = g.Key, Volume = g.Sum(x => x.Volume), Results = g.ToList() })
            .OrderByDescending(g => g.Volume)
            .ThenBy(g => g.Key.AssignedRetainerIndex ?? int.MaxValue)
            .First();
        var representative = winning.Results[0].Result;
        return new CategorySuggestion(
            winning.Key.AssignedRetainerIndex,
            representative.MacroCategory,
            representative.SubCategory,
            representative.TargetStorage.ToString(),
            representative.RecommendedAction.ToString(),
            representative.Rarity.ToString(),
            representative.Value.ToString(),
            results.Count(x => x.Result.HardLocked),
            representative.MatchedRuleId,
            representative.CompositeScore,
            representative.CascadeTierUsed,
            representative.RetainerRole ?? string.Empty);
    }

    private static bool IsCollectionUnlock(RetainerMaid.Core.Metadata.ItemMetadata meta) =>
        meta.UiCategoryName is "Minion" or "Mount" or "Orchestrion Roll" or "Hairstyle" or "Emote";

    private static bool IsTreasureMap(RetainerMaid.Core.Metadata.ItemMetadata meta) =>
        meta.Name.Contains("Timeworn", StringComparison.OrdinalIgnoreCase)
        || meta.Name.Contains("Treasure Map", StringComparison.OrdinalIgnoreCase);

    private static bool IsCofferOrLockbox(RetainerMaid.Core.Metadata.ItemMetadata meta) =>
        meta.Name.Contains("Coffer", StringComparison.OrdinalIgnoreCase)
        || meta.Name.Contains("Lockbox", StringComparison.OrdinalIgnoreCase);

    private static bool IsRelicOrQuestMaterial(RetainerMaid.Core.Metadata.ItemMetadata meta) =>
        meta.Name.Contains("Relic", StringComparison.OrdinalIgnoreCase)
        || meta.Name.Contains("Anima", StringComparison.OrdinalIgnoreCase)
        || meta.Name.Contains("Resistance", StringComparison.OrdinalIgnoreCase);

    private static bool IsBuffManualOrTicket(RetainerMaid.Core.Metadata.ItemMetadata meta) =>
        meta.Name.Contains("Manual", StringComparison.OrdinalIgnoreCase)
        || meta.Name.Contains("Ticket", StringComparison.OrdinalIgnoreCase)
        || meta.Name.Contains("Tincture", StringComparison.OrdinalIgnoreCase)
        || meta.Name.Contains("Ethersand", StringComparison.OrdinalIgnoreCase);

    private static int? ParseMateriaTier(RetainerMaid.Core.Metadata.ItemMetadata meta)
    {
        if (!string.Equals(meta.UiCategoryName, "Materia", StringComparison.OrdinalIgnoreCase)) return null;
        for (var tier = 12; tier >= 1; tier--)
        {
            if (meta.Name.Contains($"Materia {ToRoman(tier)}", StringComparison.OrdinalIgnoreCase)) return tier;
        }
        return null;
    }

    private static string ToRoman(int value) => value switch
    {
        1 => "I", 2 => "II", 3 => "III", 4 => "IV", 5 => "V", 6 => "VI",
        7 => "VII", 8 => "VIII", 9 => "IX", 10 => "X", 11 => "XI", 12 => "XII", _ => string.Empty,
    };

    private sealed record CategorySuggestion(
        int? RetainerIndex,
        string MacroCategory,
        string SubCategory,
        string TargetStorage,
        string RecommendedAction,
        string Rarity,
        string Value,
        int HardLockedCount,
        string MatchedRuleId,
        int Score,
        int CascadeTier,
        string RetainerRole)
    {
        public static CategorySuggestion Empty { get; } = new(null, "Unknown", "No heuristic result", "—", "—", "—", "—", 0, "—", 0, 0, string.Empty);
    }

    private void DrawCategoryPopup(List<(ContainerSnapshot Container, ItemStack Item)> stacks, MaidTheme theme)
    {
        if (_activeCategoryPopup is null) return;
        var category = _activeCategoryPopup;
        ImGui.SetNextWindowSize(new Vector2(520f * theme.Style.Scale, 420f * theme.Style.Scale), ImGuiCond.Appearing);
        ImGui.PushID(category);
        if (!ImGui.BeginPopup("##categoryInventory"))
        {
            ImGui.PopID();
            _activeCategoryPopup = null;
            return;
        }

        try
        {
            ImGui.TextColored(theme.Palette.TextPrimary, $"{category} inventory");
            ImGui.Separator();
            var matching = stacks.Where(x => string.Equals(
                string.IsNullOrWhiteSpace(_metadata.GetItemMetadata(x.Item.ItemId)?.UiCategoryName)
                    ? "Uncategorized"
                    : _metadata.GetItemMetadata(x.Item.ItemId)!.UiCategoryName,
                category,
                StringComparison.OrdinalIgnoreCase)).ToList();
            if (matching.Count == 0)
            {
                ImGui.TextColored(theme.Palette.TextMuted, "No owned items in this category are available in the current snapshot.");
            }
            var cell = 54f * theme.Style.Scale;
            var columns = Math.Max(1, (int)(ImGui.GetContentRegionAvail().X / (cell + 6f)));
            using var scroll = ImRaii.Child("##categoryInventoryGrid", new Vector2(0, 0), true);
            if (scroll)
            {
                for (var i = 0; i < matching.Count; i++)
                {
                    var (container, stack) = matching[i];
                    var meta = _metadata.GetItemMetadata(stack.ItemId);
                    if (i % columns > 0) ImGui.SameLine();
                    var pos = ImGui.GetCursorScreenPos();
                    ImGui.InvisibleButton($"##categoryItem_{stack.ContainerId}_{stack.SubContainerKey}_{stack.SlotIndex}", new Vector2(cell, cell));
                    var draw = ImGui.GetWindowDrawList();
                    draw.AddRectFilled(pos, pos + new Vector2(cell), MaidColors.ToU32(theme.Palette.CellBg), theme.Style.CellRounding);
                    if (meta is not null && _assets.TryGetItemIcon(meta.IconId, stack.IsHq, out var texture) && texture is not null)
                        draw.AddImage(texture.Handle, pos + new Vector2(4), pos + new Vector2(cell - 4));
                    draw.AddText(pos + new Vector2(4, cell - 17), MaidColors.ToU32(theme.Palette.TextPrimary), stack.Quantity.ToString());
                    if (ImGui.IsItemHovered())
                    {
                        using var tip = ImRaii.Tooltip();
                        if (tip.Alive) ImGui.TextUnformatted($"{meta?.Name ?? $"Item #{stack.ItemId}"}\n{container.DisplayName} · ×{stack.Quantity}");
                    }
                }
            }
        }
        finally
        {
            ImGui.EndPopup();
            ImGui.PopID();
        }
    }
}
