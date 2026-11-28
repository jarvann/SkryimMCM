using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-298: what SkyLink has cost the conversation in tokens, with ways to spend fewer, and the replies held back for being large.
/// </summary>
[McpServerToolType]
public class TokenTools : ToolBase
{
    public TokenTools(IPipeClient pipe) : base(pipe) { }

    [McpServerTool]
    [Description("What SkyLink has cost this conversation in tokens (approximate): the tool schemas the client loads, and every reply and " +
        "picture this server sent since it started (or since reset), per tool, with the heaviest first and ways to spend fewer (page=0 " +
        "counts, filters, showImage=false, a smaller tool set). Use it when the conversation is getting long or a model struggles. " +
        "reset: true starts counting again (for a new conversation: some clients keep one SkyLink server for all their chats). " +
        "Doesn't touch the game.")]
    public object GetTokenUse(McpServer server, bool reset = false)
    {
        var lines = TokenCare.Lines();
        var since = TokenCare.Since;
        var currentSchema = ToolProfiles.SchemaTotal(ToolProfiles.Current);
        var fullSchema = ToolProfiles.SchemaTotal();
        var coreSchema = ToolProfiles.SchemaTotal(ToolProfiles.Core.Concat(ToolProfiles.Always));
        var toolCount = ToolProfiles.Current.Count();
        var replyTokens = lines.Sum(l => l.ReplyTokens);
        var imageTokens = lines.Sum(l => l.ImageTokens);
        var argTokens = lines.Sum(l => l.ArgumentTokens);
        var images = lines.Sum(l => l.Images);
        var held = lines.Sum(l => l.Held);
        var (limit, limitFrom) = TokenCare.HoldLimit();

        var heaviest = lines.OrderByDescending(l => l.ReplyTokens + l.ImageTokens).Take(8).Select(l => new
        {
            tool = l.Tool,
            calls = l.Calls,
            approxTokens = l.ReplyTokens + l.ImageTokens,
            pictures = l.Images > 0 ? l.Images : (int?)null,
            largestReply = l.Largest,
            held = l.Held > 0 ? l.Held : (int?)null,
            errors = l.Errors > 0 ? l.Errors : (int?)null,
            smaller = TokenCare.SmallerForms(l.Tool) is { Count: > 0 } s ? s : null,
        }).ToList();

        var tips = new List<string>();
        if (ToolProfiles.Hidden.Count == 0 && currentSchema > 15000)
            tips.Add($"The full tool set's schemas are about {currentSchema:N0} tokens in every conversation with SkyLink on. For a model with a small " +
                     $"context, or one that picks the wrong tools, the core set ({ToolProfiles.Core.Length + ToolProfiles.Always.Length} everyday tools, about " +
                     $"{coreSchema:N0} tokens) helps: SetSkyLinkSetting toolSet core, or the launcher argument --tools core, then restart the AI client. " +
                     "Groups can be added: 'core,character' adds the character tools.");
        if (ToolProfiles.Hidden.Count > 0)
            tips.Add($"Tool set '{ToolProfiles.Spec}' ({ToolProfiles.From}) leaves out {ToolProfiles.Hidden.Count} tools. 'full' brings them back (restart the AI client).");
        foreach (var l in lines.Where(l => l.ReplyTokens + l.ImageTokens > 3000).OrderByDescending(l => l.ReplyTokens + l.ImageTokens).Take(4))
            if (TokenCare.SmallerForms(l.Tool) is { Count: > 0 } s)
                tips.Add($"{l.Tool}: about {l.ReplyTokens + l.ImageTokens:N0} tokens in {l.Calls} call{(l.Calls == 1 ? "" : "s")}. Smaller: {string.Join("; ", s)}.");
        if (images > 0)
            tips.Add($"{images} picture{(images == 1 ? "" : "s")} cost about {imageTokens:N0} tokens. When only the saved file is needed (to compare later, or for the " +
                     "player to look at), pass showImage=false; a smaller previewWidth makes a cheaper picture.");
        if (held > 0)
            tips.Add($"{held} large repl{(held == 1 ? "y was" : "ies were")} held instead of sent (limit {limit:N0} tokens, {limitFrom}). " +
                     "SetSkyLinkSetting replyTokenLimit changes the limit (0: never hold).");
        tips.Add("Before a long list, ask for page=0 (counts and totals only), then just the page or type needed.");
        tips.Add("PollEvents with eventTypes (or excludeTypes) instead of every event; GetPlayerInfo before the larger GetCharacterBlueprint.");

        var clientName = server.ClientInfo is { } ci ? $"{ci.Name} {ci.Version}".Trim() : null;
        var report = new
        {
            since = since.ToString("yyyy-MM-dd HH:mm:ss"),
            client = clientName,
            approxTotalTokens = currentSchema + ToolProfiles.InstructionTokens + replyTokens + imageTokens + argTokens,
            schemas = new
            {
                toolSet = ToolProfiles.Spec,
                from = ToolProfiles.From,
                tools = toolCount,
                approxTokens = currentSchema,
                serverInstructionsTokens = ToolProfiles.InstructionTokens,
                fullSetTokens = fullSchema,
                coreSetTokens = coreSchema,
                toolListRequests = TokenCare.ListCalls,
                unknownInToolSet = ToolProfiles.Unknown.Count > 0 ? ToolProfiles.Unknown : null,
            },
            replies = new
            {
                calls = lines.Sum(l => l.Calls),
                approxTextTokens = replyTokens,
                pictures = images,
                approxPictureTokens = imageTokens,
                approxArgumentTokens = argTokens,
                held = held > 0 ? held : (int?)null,
                heldWaiting = TokenCare.HeldWaiting() is int w and > 0 ? w : (int?)null,
                holdAbove = limit,
                noteAbove = TokenCare.NoteAbove,
            },
            heaviest,
            tips,
            note = "Approximate (about 4 letters a token; pictures by Claude's count). It covers what this SkyLink server sent and received since " +
                   "it started: one server can serve several chats (Claude Desktop keeps one for all of them), so pass reset: true at the start " +
                   "of a conversation to count only that one. Schemas sit in the context of every conversation; clients that load tools on demand " +
                   "pay less. The client's own figures are exact where it shows them.",
        };
        if (reset) TokenCare.Reset();
        return reset ? new { report, reset = "Counting starts again now." } : report;
    }

    [McpServerTool]
    [Description("A reply SkyLink held back for being large (the held reply's message gives the id and its size). part 0 (default): the " +
        "whole reply; part 1..n: one piece within the size limit, when the whole would be too big for the conversation. Kept 15 minutes; " +
        "the whole is handed over once. Doesn't run the original call again.")]
    public CallToolResult GetHeldReply(string id, int part = 0)
    {
        var (result, parts, tool) = TokenCare.TakeHeld(id, part);
        if (result == null)
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"No held reply '{id}': it was already handed over, or more than 15 minutes have passed. Call the tool again (with a smaller form if one fits)." }],
                IsError = true,
            };
        if (part > 0 && result.IsError != true)
            result.Content.Insert(0, new TextContentBlock { Text = $"[{tool}: part {part} of {parts}]" });
        return result;
    }
}
