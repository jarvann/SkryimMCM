using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SkyrimMCP;

/// <summary>
/// FEAT-291: how many in-game notifications SkyLink shows on its own (setting "notifications"): off (none), normal (default: the
/// short HUD messages tools already send, ToolBase.NotifyInGame) or verbose (also one naming each tool that changed something in
/// the game and sent none of its own). ShowNotification, a message the AI sends on purpose, isn't affected.
/// </summary>
public static class Notifications
{
    public const string Off = "off", Normal = "normal", Verbose = "verbose";

    /// <summary>The notifications setting; normal when unset or unreadable.</summary>
    public static string Level()
    {
        var v = SkyLinkSettings.Load()["notifications"]?.ToString()?.Trim().ToLowerInvariant();
        return v is Off or Verbose ? v : Normal;
    }

    /// <summary>Per tool call: set when the tool sent a notification of its own, so verbose doesn't add a second.</summary>
    internal static readonly AsyncLocal<StrongBox<bool>?> SentThisCall = new();

    // Tools whose name starts like these only read (or only plan): verbose says nothing for them.
    static readonly string[] ReadPrefixes =
    [
        "get_", "list_", "check_", "find_", "search_", "read_", "compare_", "scan_", "measure_", "preview_", "explain_", "describe_",
        "wait_", "ping", "stack_report", "run_self_test", "take_screenshot", "show_notification", "lookup_", "analyze_", "diagnose_",
    ];

    /// <summary>The words players see for a tool: clean_and_reload -> "Clean and reload".</summary>
    public static string Words(string toolName)
    {
        var words = toolName.Replace('_', ' ').Trim();
        return words.Length == 0 ? toolName : char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <summary>Whether verbose should name this call: a tool that changes things, not a dry run or unconfirmed preview.</summary>
    public static bool WorthNaming(string toolName, IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (ReadPrefixes.Any(p => toolName.StartsWith(p, StringComparison.Ordinal))) return false;
        // The value passed, else the tool's default (CleanSave's dryRun defaults to true: a call without it changes nothing).
        bool? Effective(string key)
        {
            if (args != null && args.TryGetValue(key, out var v))
                return v.ValueKind == JsonValueKind.True ? true : v.ValueKind == JsonValueKind.False ? false : null;
            return Defaults.TryGetValue((toolName, key), out var d) ? d : null;
        }
        return Effective("dryRun") != true && Effective("confirm") != false;
    }

    // Each tool's default for its dryRun and confirm parameters, by the SDK's snake_case tool name.
    static readonly Dictionary<(string Tool, string Param), bool> Defaults = BuildDefaults();

    static Dictionary<(string, string), bool> BuildDefaults()
    {
        var map = new Dictionary<(string, string), bool>();
        foreach (var type in typeof(Notifications).Assembly.GetTypes().Where(t => t.GetCustomAttributes(typeof(McpServerToolTypeAttribute), false).Length > 0))
            foreach (var m in type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static))
            {
                if (m.GetCustomAttributes(typeof(McpServerToolAttribute), false).FirstOrDefault() is not McpServerToolAttribute attr) continue;
                var name = string.IsNullOrEmpty(attr.Name) ? JsonNamingPolicy.SnakeCaseLower.ConvertName(m.Name) : attr.Name;
                foreach (var p in m.GetParameters())
                    if (p.Name is "dryRun" or "confirm" && p.ParameterType == typeof(bool) && p.HasDefaultValue && p.DefaultValue is bool d)
                        map[(name, p.Name)] = d;
            }
        return map;
    }

    // Most tools refuse with a normal reply carrying "error" (or success: false) rather than a tool error.
    public static bool RefusedInReply(CallToolResult result)
    {
        if (result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text is not { Length: > 0 } text || text[0] != '{') return false;
        try
        {
            var node = JsonNode.Parse(text) as JsonObject;
            return (node?["error"] is JsonNode e && e.GetValueKind() != JsonValueKind.Null)
                || (node?["success"] is JsonValue v && v.GetValueKind() == JsonValueKind.False);
        }
        catch (JsonException) { return false; }
    }

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var sent = new StrongBox<bool>();
            SentThisCall.Value = sent;
            var result = await next(context, cancellationToken);
            var name = context.Params?.Name;
            if (name == null || result.IsError == true || sent.Value || Level() != Verbose || RefusedInReply(result) || !WorthNaming(name, context.Params?.Arguments)) return result;
            if (context.Services?.GetService(typeof(IPipeClient)) is IPipeClient pipe)
            {
                try { await pipe.SendRequestAsync("show_notification", new JsonObject { ["message"] = "SkyLink: " + Words(name) }); }
                catch (ModelContextProtocol.McpException) { /* the game isn't there to show it; the tool's own reply stands */ }
            }
            return result;
        };
}
