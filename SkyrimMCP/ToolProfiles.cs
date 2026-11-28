using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SkyrimMCP;

/// <summary>
/// FEAT-298: a smaller tool set for models that struggle with SkyLink's ~200 tools (their schemas alone are ~35,000 tokens in every
/// conversation). Chosen when the server starts: the SKYLINK_TOOLS variable (the launcher's --tools sets it), else settings.json
/// toolSet, else the full set. A choice lists names separated by commas: "full", "core", a group (a tool class: character, racemenu,
/// save, crash...), a tool's own name, and "-name" to leave one out, e.g. "core,character,-teleport".
/// </summary>
internal static class ToolProfiles
{
    /// <summary>In every set: connecting, token care and settings.</summary>
    public static readonly string[] Always =
    [
        "check_connection", "wait_for_skyrim", "get_token_use", "get_held_reply", "get_sky_link_settings", "set_sky_link_setting",
    ];

    /// <summary>Everyday play: the player, items, quests, people nearby, places, combat, saves, screenshots, help.</summary>
    public static readonly string[] Core =
    [
        "get_player_info", "get_gold_count", "get_skill_levels", "get_perks", "get_known_spells", "get_appearance",
        "get_inventory", "get_equipped_items", "add_item", "remove_item", "equip_items", "unequip_items", "search_forms",
        "get_quest_info", "get_journal", "get_quest_stages",
        "get_nearby_np_cs", "get_npc_detailed_info", "get_followers", "make_follower", "get_crosshair_ref",
        "get_cell_info", "get_nearby_objects", "teleport", "get_weather", "set_weather",
        "get_combat_state", "get_threats",
        "execute_console_command", "show_notification", "poll_events",
        "save_game", "list_saves", "load_save",
        "take_screenshot", "get_game_safety", "get_menu_state", "read_message_box", "answer_message_box",
        "get_crash_log", "search_guidebook", "get_guidebook_page", "get_load_order", "get_game_environment",
    ];

    /// <summary>Tool name -> its group (the tool class's name without "Tools", lower case: PlayerTools -> player).</summary>
    public static readonly Dictionary<string, string> Groups = BuildGroups();

    // What was chosen at start, for GetTokenUse and the hidden-tool message.
    public static string Spec { get; private set; } = "full";
    public static string From { get; private set; } = "default";
    public static List<string> Unknown { get; private set; } = [];
    public static HashSet<string> Hidden { get; } = new(StringComparer.Ordinal);
    public static Dictionary<string, int> SchemaTokens { get; } = new(StringComparer.Ordinal);
    public static int InstructionTokens { get; private set; }

    static Dictionary<string, string> BuildGroups()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in typeof(ToolProfiles).Assembly.GetTypes().Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() != null))
        {
            var group = (type.Name.EndsWith("Tools", StringComparison.Ordinal) ? type.Name[..^5] : type.Name).ToLowerInvariant();
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                if (m.GetCustomAttribute<McpServerToolAttribute>() is { } attr)
                    map[string.IsNullOrEmpty(attr.Name) ? JsonNamingPolicy.SnakeCaseLower.ConvertName(m.Name) : attr.Name] = group;
        }
        return map;
    }

    /// <summary>The choice: SKYLINK_TOOLS, else settings.json toolSet, else full.</summary>
    public static (string Spec, string From) Choice()
    {
        if (Environment.GetEnvironmentVariable("SKYLINK_TOOLS") is { Length: > 0 } env && env.Trim().Length > 0)
            return (env.Trim(), "SKYLINK_TOOLS variable");
        try
        {
            if (SkyLinkSettings.Load()["toolSet"] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return (s.Trim(), "settings.json toolSet");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[SkyLink] settings.json unreadable ({ex.Message}): the full tool set is used.");
        }
        return ("full", "default");
    }

    /// <summary>A tool name as the SDK names it: GetInventory and get_inventory are the same tool.</summary>
    public static string Normal(string name)
    {
        var n = name.Trim();
        return n.Contains('_') || n.All(c => !char.IsUpper(c)) ? n.ToLowerInvariant() : JsonNamingPolicy.SnakeCaseLower.ConvertName(n);
    }

    /// <summary>
    /// The tools a choice keeps, out of all; null for the full set. unknown: words that name no set, group or tool.
    /// </summary>
    public static HashSet<string>? Resolve(string spec, IReadOnlyCollection<string> all, out List<string> unknown)
    {
        unknown = [];
        var words = spec.Split([',', ';', ' ', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0 || words.All(w => w.ToLowerInvariant() is "full" or "all")) return null;
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var drop = new HashSet<string>(StringComparer.Ordinal);
        var groups = Groups.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var raw in words)
        {
            var remove = raw.StartsWith('-');
            var word = remove ? raw[1..] : raw;
            var lower = word.ToLowerInvariant();
            IEnumerable<string> names;
            if (lower is "full" or "all") names = all;
            else if (lower == "core") names = Core;
            else if (groups.Contains(lower)) names = Groups.Where(kv => kv.Value == lower).Select(kv => kv.Key);
            else if (lower.EndsWith('s') && groups.Contains(lower[..^1])) names = Groups.Where(kv => kv.Value == lower[..^1]).Select(kv => kv.Key);
            else if (all.Contains(Normal(word))) names = [Normal(word)];
            else { unknown.Add(raw); continue; }
            (remove ? drop : keep).UnionWith(names);
        }
        keep.UnionWith(Always);
        keep.ExceptWith(drop.Except(Always));
        keep.IntersectWith(all);
        return keep.Count >= all.Count ? null : keep;
    }

    /// <summary>
    /// Runs once when the server starts, after the tools are collected: measures every tool's schema, then removes the tools the
    /// chosen set leaves out.
    /// </summary>
    public static void Apply(McpServerOptions options)
    {
        var collection = options.ToolCollection;
        if (collection == null) return;
        foreach (var tool in collection)
            SchemaTokens[tool.ProtocolTool.Name] = TokenCare.EstimateTokens(JsonSerializer.Serialize(tool.ProtocolTool, TokenCare.Json));
        InstructionTokens = TokenCare.EstimateTokens(options.ServerInstructions);

        var (spec, from) = Choice();
        Spec = spec;
        From = from;
        var all = collection.Select(t => t.ProtocolTool.Name).ToList();
        var keep = Resolve(spec, all, out var unknown);
        Unknown = unknown;
        if (unknown.Count > 0)
            Console.Error.WriteLine($"[SkyLink] Tool set '{spec}' ({from}): no set, group or tool called {string.Join(", ", unknown)}; ignored.");
        if (keep == null) return;
        foreach (var tool in collection.ToArray())
        {
            if (keep.Contains(tool.ProtocolTool.Name)) continue;
            collection.Remove(tool);
            Hidden.Add(tool.ProtocolTool.Name);
        }
        Console.Error.WriteLine($"[SkyLink] Tool set '{spec}' ({from}): {collection.Count} of {all.Count} tools.");
    }

    /// <summary>Schema tokens of a set of tools (all measured tools when null).</summary>
    public static int SchemaTotal(IEnumerable<string>? names = null) =>
        names == null ? SchemaTokens.Values.Sum() : names.Distinct().Sum(n => SchemaTokens.TryGetValue(n, out var t) ? t : 0);

    /// <summary>The tools in use now.</summary>
    public static IEnumerable<string> Current => SchemaTokens.Keys.Where(n => !Hidden.Contains(n));

    /// <summary>A call to a tool the set leaves out gets a plain answer instead of the SDK's "unknown tool".</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var name = context.Params?.Name;
            if (name != null && Hidden.Contains(name))
                return new CallToolResult
                {
                    Content = [new TextContentBlock { Text = $"{name} isn't in SkyLink's current tool set ('{Spec}', from {From}). Tell the player: to have it, " +
                        $"add '{name}' or its group '{(Groups.TryGetValue(name, out var g) ? g : "?")}' to the set (SetSkyLinkSetting toolSet, or the " +
                        "launcher's --tools), or use 'full'; then restart the AI client." }],
                    IsError = true,
                };
            return await next(context, cancellationToken);
        };
}
