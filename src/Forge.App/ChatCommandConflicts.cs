using System.Text.Json;

namespace Forge.App;

/// <summary>Finds chat commands that other Forge plugins already answer.</summary>
internal static class ChatCommandConflicts
{
    private const string ChatGames = "tools.forge.chat-games";
    private const string CategorySwitcher = "tools.forge.category-switcher";

    // Each Chat Games command: its setting, its default, and the switch that turns its game off.
    private static readonly (string Key, string Default, string? Toggle)[] GameCommands =
    [
        ("pointsCommand", "!points", null), ("leaderboardCommand", "!top", null), ("slotsCommand", "!slots", "slotsEnabled"),
        ("rouletteCommand", "!roulette", "rouletteEnabled"), ("blackjackCommand", "!blackjack", "blackjackEnabled"),
        ("hitCommand", "!hit", "blackjackEnabled"), ("standCommand", "!stand", "blackjackEnabled"), ("bossCommand", "!boss", "bossEnabled")
    ];

    /// <summary>Returns the name of the enabled plugin that uses this command, or null.</summary>
    public static string? FindOwner(string command, Func<string, bool> isActive, Func<string, Dictionary<string, JsonElement>> loadSettings)
    {
        if (isActive(ChatGames))
        {
            var settings = loadSettings(ChatGames);
            if (IsOn(settings, "economyEnabled") && (Same(command, "!pointsadd") ||
                GameCommands.Any(game => (game.Toggle is null || IsOn(settings, game.Toggle)) && Same(command, Text(settings, game.Key) ?? game.Default))))
                return "Chat Games";
        }
        if (isActive(CategorySwitcher) && loadSettings(CategorySwitcher).TryGetValue("mappingEntries", out var mappings) && mappings.ValueKind == JsonValueKind.Array &&
            mappings.EnumerateArray().Any(mapping => mapping.ValueKind == JsonValueKind.Object && mapping.TryGetProperty("ChatCommand", out var used) && used.ValueKind == JsonValueKind.String && Same(command, used.GetString()!)))
            return "Category Switcher";
        return null;
    }

    private static bool Same(string command, string other) => command.Equals(other.Trim(), StringComparison.OrdinalIgnoreCase);
    private static bool IsOn(Dictionary<string, JsonElement> settings, string key) => !settings.TryGetValue(key, out var value) || value.ValueKind != JsonValueKind.False;
    private static string? Text(Dictionary<string, JsonElement> settings, string key) => settings.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
