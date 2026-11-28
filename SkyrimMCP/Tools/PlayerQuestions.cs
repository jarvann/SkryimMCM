using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SkyrimMCP.Tools;

/// <summary>One answer the player can pick: what they see, and the value SkyLink takes for it.</summary>
internal sealed record Choice(string Label, JsonNode Value)
{
    public static Choice Of(string label, bool value) => new(label, JsonValue.Create(value));
    public static Choice Of(string label, string value) => new(label, JsonValue.Create(value));
    public static Choice Of(string text) => new(text, JsonValue.Create(text));
}

/// <summary>
/// A fixed-choice question for the player (FEAT-312). Header: a short title for a card (12 characters or less). OwnAnswer: the
/// player may answer in their own words as well (a homeland not listed).
/// </summary>
internal sealed record Question(string Parameter, string Header, string Text, IReadOnlyList<Choice> Options, bool OwnAnswer = false)
{
    public object ToReply() => new
    {
        parameter = Parameter,
        header = Header,
        askThePlayer = Text,
        // Steam 2026-11-28: the home question listed 39 houses as {label, value} pairs repeated in every reply (~1,500 tokens).
        // When every option's value is its label, the options are plain strings: pass the chosen one back as it is.
        options = Options.All(o => o.Value is JsonValue v && v.TryGetValue<string>(out var t) && t == o.Label)
            ? (object)Options.Select(o => o.Label).ToList()
            : Options.Select(o => new { label = o.Label, value = o.Value.DeepClone() }),
        ownAnswer = OwnAnswer ? true : (bool?)null,
    };
}

/// <summary>What came of asking through the client's own form.</summary>
internal sealed record FormResult(Dictionary<string, JsonNode>? Answers, string? Note)
{
    public static readonly FormResult NotAsked = new(null, null);

    public bool? Bool(string parameter) => Answers?.TryGetValue(parameter, out var v) == true && v is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : null;

    public string? Text(string parameter) => Answers?.TryGetValue(parameter, out var v) == true && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>
/// FEAT-312: fixed-choice questions asked the same way everywhere. A reply carries the questions with their options (label and the
/// value to pass) and HowToAsk, so a client with a multiple-choice tool (Claude Desktop's question cards) can show a card and one
/// without asks in conversation. When the client supports MCP elicitation, SkyLink asks the player through the client's own form
/// first and carries on with the answers; a form that is dismissed, or a client without forms, falls back to the questions.
/// Free-text questions (the family's arrival, who is alive...) stay in conversation.
/// </summary>
internal static class PlayerQuestions
{
    /// <summary>The instruction that goes with fixed-choice questions.</summary>
    public const string HowToAsk =
        "Fixed choices: if you have a multiple-choice or question tool (a question card), ask with it, using each question's header, text " +
        "and option labels (several questions can share one card; if it takes fewer options than listed, show the first ones: the player " +
        "can always type their own answer). Without such a tool, ask " +
        "in conversation. Never choose for the player: if a card is skipped or would assume an answer, ask again instead. Then call again " +
        "with each parameter set to the chosen option's value.";

    private static readonly TimeSpan FormWait = TimeSpan.FromMinutes(10);

    /// <summary>Whether SkyLink may use the client's forms (settings clientForms, default true).</summary>
    private static bool FormsAllowed()
    {
        try { return SkyLinkSettings.Load()["clientForms"] is not JsonValue v || !v.TryGetValue<bool>(out var allowed) || allowed; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Whether the connected client takes MCP elicitation requests.</summary>
    public static bool ClientHasForms(McpServer? server) => server?.ClientCapabilities?.Elicitation != null;

    /// <summary>
    /// Asks the player through the client's form (MCP elicitation), when the client has forms and the setting allows it. Answers is
    /// set only when the player answered every question with one of its options; Note says why not otherwise (null: no form was
    /// shown because the client has none).
    /// </summary>
    public static async Task<FormResult> AskWithForm(McpServer? server, string message, IReadOnlyList<Question> questions, CancellationToken cancellationToken = default)
    {
        if (questions.Count == 0 || !ClientHasForms(server) || !FormsAllowed()) return FormResult.NotAsked;
        var request = BuildRequest(message, questions);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FormWait);
        ElicitResult result;
        try
        {
            result = await server!.ElicitAsync(request, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new FormResult(null, "The player didn't answer SkyLink's form within 10 minutes: ask in conversation.");
        }
        catch (Exception ex) when (ex is McpException or InvalidOperationException or JsonException or IOException)
        {
            // The client said it has forms but the request failed: log it, and ask in conversation instead.
            Console.Error.WriteLine($"[SkyLink] Asking through the client's form failed: {ex.GetType().Name}: {ex.Message}");
            return new FormResult(null, $"SkyLink's form couldn't be shown ({ex.Message}): ask in conversation.");
        }

        if (!result.IsAccepted)
            return new FormResult(null, result.Action == "decline"
                ? "The player declined SkyLink's form: ask in conversation if they still want to go on."
                : "The player closed SkyLink's form without answering: ask in conversation.");

        var answers = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var q in questions)
        {
            if (result.Content?.TryGetValue(q.Parameter, out var picked) != true || picked.ValueKind != JsonValueKind.String) continue;
            var text = picked.GetString();
            var match = q.Options.FirstOrDefault(o => ValueText(o.Value) == text);
            if (match != null) answers[q.Parameter] = match.Value.DeepClone();
        }
        if (answers.Count < questions.Count)
            return new FormResult(null, "SkyLink's form came back without every answer: ask in conversation.");
        return new FormResult(answers, null);
    }

    /// <summary>The elicitation request: one enum per question (values as strings, labels as enumNames), all required.</summary>
    internal static ElicitRequestParams BuildRequest(string message, IReadOnlyList<Question> questions)
    {
        var properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>();
        foreach (var q in questions)
            properties[q.Parameter] = new ElicitRequestParams.EnumSchema
            {
                Title = q.Header,
                Description = q.Text,
                Enum = q.Options.Select(o => ValueText(o.Value)).ToList(),
                EnumNames = q.Options.Select(o => o.Label).ToList(),
            };
        return new ElicitRequestParams
        {
            Message = message,
            RequestedSchema = new ElicitRequestParams.RequestSchema { Properties = properties, Required = questions.Select(q => q.Parameter).ToList() },
        };
    }

    /// <summary>A value as the form's enum holds it (enums are strings): true, false, or the text.</summary>
    private static string ValueText(JsonNode value) =>
        value is JsonValue v && v.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : value.ToString();
}
