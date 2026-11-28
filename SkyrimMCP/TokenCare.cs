using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SkyrimMCP;

/// <summary>
/// FEAT-298: token care. Every reply passes through here (a call-tool filter): its size is estimated, counted per tool for
/// GetTokenUse, and a large one gets a note on how to ask for less. A very large one is held back: the AI gets its size and the
/// smaller ways to ask, and GetHeldReply hands over the reply itself if it's still wanted (the call has run either way, so asking
/// again never repeats an action). Estimates are approximate: about 4 letters per token, digits and punctuation cost more.
/// </summary>
internal static class TokenCare
{
    /// <summary>
    /// How tool replies are written to JSON: the SDK's options without escaping apostrophes, accents and the like. The default
    /// writes ' as ', which the model reads as six characters (three or four tokens instead of one) in every reply.
    /// The replies go to an AI client, never into a web page, so HTML-safe escaping isn't needed.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(McpJsonUtilities.DefaultOptions)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // SkyLink's own notes (anonymous objects), written the same way.
    private static readonly JsonSerializerOptions Plain = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
    /// <summary>Above this many tokens a reply gets a note on how to ask for less (once per tool). SKYLINK_REPLY_NOTE_ABOVE changes it (tests).</summary>
    /// <summary>Above this many tokens a reply gets a note on how to ask for less (once per tool).</summary>
    public static readonly int NoteAbove =
        int.TryParse(Environment.GetEnvironmentVariable("SKYLINK_REPLY_NOTE_ABOVE"), out var n) && n > 0 ? n : 4000;

    /// <summary>Above this many tokens a reply is held (settings replyTokenLimit or SKYLINK_REPLY_TOKEN_LIMIT; 0 = never).</summary>
    public const int DefaultHoldAbove = 20000;

    private static readonly TimeSpan HeldFor = TimeSpan.FromMinutes(15);

    // Tools whose reply is never held: the ones that hand back a held reply or report on token use.
    private static readonly HashSet<string> NeverHeld = new(StringComparer.Ordinal) { "get_held_reply", "get_token_use" };

    private sealed class ToolUse
    {
        public int Calls, Errors, Images, Held;
        public long ReplyTokens, ImageTokens, ArgumentTokens;
        public int Largest;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, ToolUse> PerTool = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (CallToolResult Result, DateTime At, string Tool, int Tokens)> HeldReplies = new(StringComparer.Ordinal);
    private static int _heldCounter;
    private static int _listCalls;
    private static DateTime _since = DateTime.Now;

    /// <summary>When counting started (server start, or the last reset).</summary>
    public static DateTime Since { get { lock (Gate) return _since; } }

    /// <summary>How many times the client asked for the tool list.</summary>
    public static int ListCalls { get { lock (Gate) return _listCalls; } }

    public static void Reset()
    {
        lock (Gate)
        {
            PerTool.Clear();
            Noted.Clear();
            _listCalls = 0;
            _since = DateTime.Now;
        }
    }

    // ------------------------------------------------------------------ estimates

    /// <summary>
    /// Approximate tokens for text as models' tokenizers split it: a word of letters is a token per ~4 letters, digits go in ones
    /// to threes, punctuation (JSON's quotes, braces, colons) mostly one each, a run of whitespace one, other scripts about one
    /// per character. A guide, not a count: tokenizers differ between models.
    /// </summary>
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double letters = 0, digits = 0, punctuation = 0, wide = 0, spaceRuns = 0;
        // A single space joins the next word's token; a longer run or a line break is a token of its own.
        var run = 0;
        var lineBreak = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) { run++; lineBreak |= c != ' '; continue; }
            if (run >= 2 || lineBreak) spaceRuns++;
            run = 0;
            lineBreak = false;
            if (c < 128)
            {
                if (char.IsAsciiLetter(c)) letters++;
                else if (char.IsAsciiDigit(c)) digits++;
                else punctuation++;
            }
            else wide++;
        }
        if (run >= 2 || lineBreak) spaceRuns++;
        return (int)Math.Ceiling(letters / 4.0 + digits / 2.0 + punctuation / 1.5 + wide + spaceRuns);
    }

    /// <summary>
    /// Approximate tokens for an image the way Claude counts them (width x height / 750, after scaling the long side to at most
    /// 1568 px and the area to about 1.15 megapixels). Other models count differently (Gemini: 258 per 768 px tile), so this is a
    /// guide. Unknown size: 1,600 (a full-size picture).
    /// </summary>
    public static int EstimateImageTokens(string? base64)
    {
        var size = ImageSize(base64);
        if (size is not (int w, int h) || w <= 0 || h <= 0) return 1600;
        double scale = Math.Min(1.0, Math.Min(1568.0 / Math.Max(w, h), Math.Sqrt(1_150_000.0 / ((double)w * h))));
        return (int)Math.Ceiling(w * scale * (h * scale) / 750.0);
    }

    /// <summary>Width and height of a base64 PNG or JPEG, read from its header; null when it's neither or can't be read.</summary>
    public static (int Width, int Height)? ImageSize(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        byte[] bytes;
        try
        {
            // The header is near the start; a JPEG's frame marker can come after EXIF data, so take up to 256 KB.
            var take = Math.Min(base64.Length, 349_528) / 4 * 4;
            bytes = Convert.FromBase64String(base64[..take]);
        }
        catch (FormatException) { return null; }
        if (bytes.Length >= 24 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return (BigEndian(bytes, 16), BigEndian(bytes, 20));
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < bytes.Length)
            {
                if (bytes[i] != 0xFF) { i++; continue; }
                var marker = bytes[i + 1];
                if (marker == 0xFF) { i++; continue; }
                if (marker is 0xD8 or 0x01 || marker is >= 0xD0 and <= 0xD7) { i += 2; continue; }
                var length = (bytes[i + 2] << 8) | bytes[i + 3];
                // Start-of-frame markers (C0-CF except C4 DHT, C8 JPG, CC DAC) carry the size.
                if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                    return ((bytes[i + 7] << 8) | bytes[i + 8], (bytes[i + 5] << 8) | bytes[i + 6]);
                i += 2 + length;
            }
        }
        return null;

        static int BigEndian(byte[] b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];
    }

    /// <summary>Text tokens and image tokens of a reply (text blocks, structured content, images; anything else by its JSON).</summary>
    public static (int Text, int Images, int ImageCount) Measure(CallToolResult result)
    {
        int text = 0, images = 0, count = 0;
        foreach (var block in result.Content ?? [])
        {
            switch (block)
            {
                case TextContentBlock t: text += EstimateTokens(t.Text); break;
                case ImageContentBlock img: images += EstimateImageTokens(img.Data); count++; break;
                default: text += EstimateTokens(JsonSerializer.Serialize(block, Json)); break;
            }
        }
        if (result.StructuredContent is JsonNode structured) text += EstimateTokens(structured.ToJsonString());
        return (text, images, count);
    }

    // ------------------------------------------------------------------ the hold limit

    /// <summary>The hold limit in tokens: SKYLINK_REPLY_TOKEN_LIMIT, else settings replyTokenLimit, else 20,000. 0 = never hold.</summary>
    public static (int Limit, string From) HoldLimit()
    {
        if (Environment.GetEnvironmentVariable("SKYLINK_REPLY_TOKEN_LIMIT") is { Length: > 0 } env && int.TryParse(env.Trim(), out var e) && e >= 0)
            return (e, "SKYLINK_REPLY_TOKEN_LIMIT variable");
        try
        {
            if (SkyLinkSettings.Load()["replyTokenLimit"] is JsonValue v &&
                (v.TryGetValue<int>(out var s) || (v.TryGetValue<string>(out var str) && int.TryParse(str, out s))) && s >= 0)
                return (s, "settings.json replyTokenLimit");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* settings unreadable: the default */ }
        return (DefaultHoldAbove, "default");
    }

    // ------------------------------------------------------------------ filters

    /// <summary>Counts each reply, notes large ones, holds very large ones.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var name = context.Params?.Name ?? "?";
            var result = await next(context, cancellationToken);
            try { return Observe(name, context.Params?.Arguments, result); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Counting must never cost the player the reply itself.
                Console.Error.WriteLine($"[SkyLink] Token count failed for {name}: {ex.GetType().Name}: {ex.Message}");
                return result;
            }
        };

    /// <summary>Records one reply and returns what to send: the reply, the reply with a note, or a notice that it's held.</summary>
    internal static CallToolResult Observe(string name, IReadOnlyDictionary<string, JsonElement>? arguments, CallToolResult result)
    {
        var (text, images, imageCount) = Measure(result);
        var total = text + images;
        var argTokens = arguments == null || arguments.Count == 0 ? 0 : EstimateTokens(JsonSerializer.Serialize(arguments, Json));
        var (limit, _) = HoldLimit();
        var hold = limit > 0 && total > limit && result.IsError != true && !NeverHeld.Contains(name);
        bool note;
        lock (Gate)
        {
            if (!PerTool.TryGetValue(name, out var use)) PerTool[name] = use = new ToolUse();
            use.Calls++;
            if (result.IsError == true) use.Errors++;
            use.ArgumentTokens += argTokens;
            use.Images += imageCount;
            use.ImageTokens += images;
            if (hold) use.Held++;
            else use.ReplyTokens += text;
            use.Largest = Math.Max(use.Largest, total);
            note = !hold && total > NoteAbove && result.IsError != true && !NeverHeld.Contains(name) && Noted.Add(name);
        }

        if (hold) return Hold(name, result, total, text, images, limit);
        if (note)
        {
            var smaller = SmallerForms(name);
            result.Content ??= [];
            result.Content.Add(new TextContentBlock
            {
                Text = JsonSerializer.Serialize(new
                {
                    tokenCare = $"That reply was about {total:N0} tokens{(images > 0 ? $" ({images:N0} of them in {imageCount} picture{(imageCount == 1 ? "" : "s")})" : "")}. " +
                                (smaller.Count > 0 ? "Smaller next time: " + string.Join("; ", smaller) + "." : "Ask for one thing at a time to keep replies small.") +
                                " (Said once per tool; GetTokenUse has the totals.)",
                }, Plain),
            });
        }
        return result;
    }

    private static CallToolResult Hold(string name, CallToolResult result, int total, int text, int images, int limit)
    {
        string id;
        lock (Gate)
        {
            foreach (var old in HeldReplies.Where(kv => DateTime.Now - kv.Value.At > HeldFor).Select(kv => kv.Key).ToList()) HeldReplies.Remove(old);
            id = "r" + (++_heldCounter);
            HeldReplies[id] = (result, DateTime.Now, name, total);
        }
        var parts = Parts(result, limit).Count;
        var smaller = SmallerForms(name);
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        held = id,
                        tool = name,
                        approxTokens = total,
                        imageTokens = images > 0 ? images : (int?)null,
                        limit,
                        message = $"The call ran, but its reply is large (about {total:N0} tokens, over SkyLink's limit of {limit:N0}), so it is held " +
                                  "instead of filling the conversation. Prefer a smaller form if it gives what's needed" +
                                  (smaller.Count > 0 ? ": " + string.Join("; ", smaller) : "") + ". " +
                                  $"Or get this reply: GetHeldReply id '{id}'" + (parts > 1 ? $" (whole, or part 1 to {parts}, each within the limit)" : "") +
                                  ". If it's unclear which the player wants, ask them. Held for 15 minutes. Asking again for a smaller form doesn't repeat " +
                                  "anything for read tools; for a tool that changed the game, use GetHeldReply instead of calling it again.",
                        parts = parts > 1 ? parts : (int?)null,
                    }, Plain),
                },
            ],
        };
    }

    /// <summary>A held reply: the whole (part 0) or one part. Null when there's no such reply (unknown, taken or expired).</summary>
    public static (CallToolResult? Result, int Parts, string? Tool) TakeHeld(string id, int part)
    {
        (CallToolResult Result, DateTime At, string Tool, int Tokens) held;
        lock (Gate)
        {
            if (!HeldReplies.TryGetValue(id.Trim(), out held) || DateTime.Now - held.At > HeldFor) return (null, 0, null);
        }
        var parts = Parts(held.Result, Math.Max(HoldLimit().Limit, 1000));
        // What is handed over is counted under get_held_reply, as it passes through the filter.
        if (part <= 0)
        {
            lock (Gate) HeldReplies.Remove(id.Trim());
            return (held.Result, parts.Count, held.Tool);
        }
        if (part > parts.Count) return (new CallToolResult { Content = [new TextContentBlock { Text = $"The reply has {parts.Count} parts." }], IsError = true }, parts.Count, held.Tool);
        return (new CallToolResult { Content = [new TextContentBlock { Text = parts[part - 1] }] }, parts.Count, held.Tool);
    }

    /// <summary>The reply's text cut into pieces within the limit (images are only in the whole reply).</summary>
    private static List<string> Parts(CallToolResult result, int limit)
    {
        var text = string.Join("\n", (result.Content ?? []).OfType<TextContentBlock>().Select(t => t.Text));
        var pieces = new List<string>();
        var at = 0;
        // Cut at about the limit's worth of characters, at a comma or brace boundary when one is near.
        var span = Math.Max(2000, (int)(limit * 3.0));
        while (at < text.Length)
        {
            var end = Math.Min(text.Length, at + span);
            if (end < text.Length)
            {
                var cut = text.LastIndexOfAny([',', '}', ']', '\n'], end - 1, Math.Min(500, end - at));
                if (cut > at) end = cut + 1;
            }
            pieces.Add(text[at..end]);
            at = end;
        }
        return pieces.Count == 0 ? [""] : pieces;
    }

    /// <summary>Counts tool-list requests.</summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListFilter(McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            lock (Gate) _listCalls++;
            return await next(context, cancellationToken);
        };

    // ------------------------------------------------------------------ smaller forms

    /// <summary>
    /// Ways to ask a tool for less, from its parameters: counts-only pages, filters, fewer items, no picture.
    /// </summary>
    public static List<string> SmallerForms(string tool)
    {
        if (!ToolParameterCheck.Parameters.TryGetValue(tool, out var ps)) return [];
        var has = new HashSet<string>(ps, StringComparer.OrdinalIgnoreCase);
        var tips = new List<string>();
        if (has.Contains("page")) tips.Add("page=0 for counts and totals only" + (has.Contains("pageSize") ? ", or a smaller pageSize" : ""));
        else if (has.Contains("pageSize")) tips.Add("a smaller pageSize");
        if (has.Contains("showImage")) tips.Add("showImage=false when the saved file is enough (no picture in the reply)");
        if (has.Contains("previewWidth")) tips.Add("a smaller previewWidth");
        string[] filters = ["type", "types", "category", "categories", "eventTypes", "excludeTypes", "nameContains", "filter", "query", "search", "contains", "mod", "plugin", "radius", "since", "section"];
        var f = filters.Where(has.Contains).Select(x => ps.First(p => p.Equals(x, StringComparison.OrdinalIgnoreCase))).ToList();
        if (f.Count > 0) tips.Add("filter with " + string.Join(" or ", f));
        string[] fewer = ["maxEvents", "maxResults", "limit", "max", "top", "count", "lines", "maxLines", "tail"];
        var n = fewer.Where(has.Contains).Select(x => ps.First(p => p.Equals(x, StringComparison.OrdinalIgnoreCase))).ToList();
        if (n.Count > 0) tips.Add("a lower " + string.Join(" or ", n));
        foreach (var p in ps.Where(p => p is "brief" or "summary" or "summaryOnly" or "compact" or "short")) tips.Add($"{p}=true");
        foreach (var p in ps.Where(p => p is "full" or "verbose" or "detail" or "details" or "includeAll" || p.StartsWith("include", StringComparison.Ordinal)))
            tips.Add($"{p}=false");
        return tips;
    }

    // ------------------------------------------------------------------ the report

    public sealed record ToolLine(string Tool, int Calls, int Errors, long ReplyTokens, long ImageTokens, int Images, long ArgumentTokens, int Largest, int Held);

    public static List<ToolLine> Lines()
    {
        lock (Gate)
            return PerTool.Select(kv => new ToolLine(kv.Key, kv.Value.Calls, kv.Value.Errors, kv.Value.ReplyTokens, kv.Value.ImageTokens, kv.Value.Images,
                kv.Value.ArgumentTokens, kv.Value.Largest, kv.Value.Held)).ToList();
    }

    public static int HeldWaiting()
    {
        lock (Gate) return HeldReplies.Count(kv => DateTime.Now - kv.Value.At <= HeldFor);
    }
}
