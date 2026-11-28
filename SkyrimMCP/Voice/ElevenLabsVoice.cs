using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkyrimMCP.Secrets;

namespace SkyrimMCP.Voice;

/// <summary>
/// FEAT-293: text to speech with ElevenLabs, on the player's own key (INFRA-026, Windows Credential Manager). The key goes only into
/// the xi-api-key header of requests to api.elevenlabs.io: never into a reply, an error message or a log.
/// API used (2026-11): POST /v1/text-to-speech/{voice_id}?output_format=pcm_22050, GET /v2/voices, GET /v1/voices/{voice_id},
/// GET /v1/user/subscription.
/// </summary>
public sealed class ElevenLabsVoice : IVoiceSynth
{
    public const string Service = "elevenlabs";
    public const string DefaultModel = "eleven_multilingual_v2";

    // Raw signed 16-bit mono PCM: no decoding needed, and unlike pcm_44100 it needs no Pro plan.
    private const string OutputFormat = "pcm_22050";
    private const int OutputRate = 22050;

    /// <summary>Models offered: what each is, credits per character on ElevenLabs' plans, the most characters per request.</summary>
    public static readonly IReadOnlyDictionary<string, (string What, double CreditsPerCharacter, int MaxCharacters)> Models =
        new Dictionary<string, (string, double, int)>
        {
            [DefaultModel] = ("Multilingual v2: the steadiest quality (ElevenLabs' recommendation for quality)", 1.0, 10000),
            ["eleven_v3"] = ("v3: the most expressive; understands tags like [whispers] or [laughs]", 1.0, 5000),
            ["eleven_flash_v2_5"] = ("Flash v2.5: fast, half the credits, a little flatter", 0.5, 40000),
        };

    private static readonly HttpClient Http = new() { BaseAddress = new Uri("https://api.elevenlabs.io/"), Timeout = TimeSpan.FromSeconds(90) };

    /// <summary>The model used by <see cref="SynthesizeAsync"/>.</summary>
    public string Model { get; init; } = DefaultModel;

    /// <summary>The player's key, or why there is none. Not for replies.</summary>
    private static (string? Key, string? Why) Key()
    {
        try
        {
            var key = CredentialStore.Read(Service);
            return key == null
                ? (null, "No ElevenLabs key is stored. OpenApiKeyPage opens a page on this PC where the player types it (it never goes through the chat).")
                : (key, null);
        }
        catch (Exception ex) when (ex is Win32Exception or PlatformNotSupportedException)
        {
            return (null, "Windows' Credential Manager couldn't be read: " + ex.Message);
        }
    }

    /// <summary>
    /// Whether an ElevenLabs key is stored. The voice is chosen per character (<see cref="CharacterVoices.Check"/> checks both a key and
    /// that character's voice); this only checks the key, without a network call.
    /// </summary>
    public (bool Ready, string? Why) Check()
    {
        var (key, why) = Key();
        return (key != null, why);
    }

    /// <summary>
    /// Speaks text in the voice into a new "line_yyyyMMdd_HHmmss_fff.wav" in outputFolder (16-bit mono PCM, 22,050 Hz), and a .lip
    /// beside it when FaceFXWrapper and FonixData.cdf are found (see <see cref="LipGen"/>); the clip's LipPath is null otherwise.
    /// Uses <see cref="Model"/>. Costs the player's ElevenLabs credits (about one per character on the default model).
    /// </summary>
    public async Task<(VoiceClip? Clip, string? Why)> SynthesizeAsync(string text, string voiceId, string outputFolder, CancellationToken ct)
    {
        var (wav, _, why) = await SpeakAsync(text, voiceId, Model, ct);
        if (wav == null) return (null, why);
        string path;
        try
        {
            Directory.CreateDirectory(outputFolder);
            path = Path.Combine(outputFolder, $"line_{DateTime.Now:yyyyMMdd_HHmmss_fff}.wav");
            await File.WriteAllBytesAsync(path, wav, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, "Couldn't write the line: " + ex.Message); }
        var (lip, _) = await LipGen.MakeAsync(path, text, ct);
        return (new VoiceClip(path, lip, WavPcm.Seconds(wav)), null);
    }

    /// <summary>
    /// One line as .wav bytes (16-bit mono PCM, 22,050 Hz), with the characters ElevenLabs counted (its x-character-count header, when
    /// sent), or null and why.
    /// </summary>
    internal static async Task<(byte[]? Wav, int? Characters, string? Why)> SpeakAsync(string text, string voiceId, string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null, "There's no text to speak.");
        if (string.IsNullOrWhiteSpace(voiceId) || voiceId.Any(c => !char.IsLetterOrDigit(c))) return (null, null, "voiceId must be an ElevenLabs voice ID (letters and digits).");
        if (!Models.TryGetValue(model, out var m)) return (null, null, $"Unknown model '{model}'. Use one of: {string.Join(", ", Models.Keys)}.");
        if (text.Length > m.MaxCharacters) return (null, null, $"{model} takes at most {m.MaxCharacters} characters per line.");
        var (key, why) = Key();
        if (key == null) return (null, null, why);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/text-to-speech/{voiceId}?output_format={OutputFormat}")
        {
            Content = JsonContent.Create(new JsonObject { ["text"] = text, ["model_id"] = model }),
        };
        request.Headers.Add("xi-api-key", key);
        try
        {
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return (null, null, await Problem(response, ct));
            var audio = await response.Content.ReadAsByteArrayAsync(ct);
            if (audio.Length < 64) return (null, null, "ElevenLabs sent back no audio.");
            int? characters = response.Headers.TryGetValues("x-character-count", out var counts) && int.TryParse(counts.FirstOrDefault(), out var n) ? n : null;
            // Raw PCM as asked; a .wav (or any other rate) is converted the same way.
            return (WavPcm.ToSkyrim(audio, OutputRate), characters, null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return (null, null, "ElevenLabs didn't answer within 90 seconds."); }
        catch (HttpRequestException ex) { return (null, null, "Couldn't reach ElevenLabs: " + ex.Message); }
        catch (InvalidDataException ex) { return (null, null, "ElevenLabs' audio couldn't be read: " + ex.Message); }
    }

    /// <summary>A voice on the player's ElevenLabs account.</summary>
    public sealed record VoiceInfo(string Id, string Name, string? Category, string? Description, IReadOnlyDictionary<string, string> Labels, string? PreviewUrl);

    /// <summary>One page of the account's voices (GET /v2/voices), or why not.</summary>
    internal static async Task<(List<VoiceInfo>? Voices, string? NextPage, string? Why)> ListVoicesAsync(string? search, string? pageToken, int pageSize, CancellationToken ct)
    {
        var query = $"v2/voices?page_size={Math.Clamp(pageSize, 1, 100)}&include_total_count=false";
        if (!string.IsNullOrWhiteSpace(search)) query += "&search=" + Uri.EscapeDataString(search.Trim());
        if (!string.IsNullOrWhiteSpace(pageToken)) query += "&next_page_token=" + Uri.EscapeDataString(pageToken.Trim());
        var (json, why) = await GetJson(query, ct);
        if (json == null) return (null, null, why);
        var voices = (json["voices"] as JsonArray ?? []).OfType<JsonObject>().Select(Voice).ToList();
        var next = json["has_more"]?.GetValue<bool>() == true ? json["next_page_token"]?.GetValue<string>() : null;
        return (voices, next, null);
    }

    /// <summary>One voice by ID (GET /v1/voices/{id}), or why not.</summary>
    internal static async Task<(VoiceInfo? Voice, string? Why)> GetVoiceAsync(string voiceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(voiceId) || voiceId.Any(c => !char.IsLetterOrDigit(c))) return (null, "voiceId must be an ElevenLabs voice ID (letters and digits).");
        var (json, why) = await GetJson($"v1/voices/{voiceId}", ct);
        return json == null ? (null, why) : (Voice(json), null);
    }

    private static VoiceInfo Voice(JsonObject v)
    {
        var labels = (v["labels"] as JsonObject ?? [])
            .Where(kv => kv.Value is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            .ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());
        return new VoiceInfo(v["voice_id"]?.GetValue<string>() ?? "", v["name"]?.GetValue<string>() ?? "", v["category"]?.GetValue<string>(),
            v["description"]?.GetValue<string>(), labels, v["preview_url"]?.GetValue<string>());
    }

    /// <summary>The plan and this period's characters (GET /v1/user/subscription).</summary>
    public sealed record Subscription(string Tier, long Used, long Limit, DateTime? Resets, bool CanGoOver, string? Status)
    {
        public long Left => Math.Max(0, Limit - Used);
    }

    internal static async Task<(Subscription? Plan, string? Why)> SubscriptionAsync(CancellationToken ct)
    {
        var (json, why) = await GetJson("v1/user/subscription", ct);
        if (json == null) return (null, why);
        long Num(string k) => json[k] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
        DateTime? resets = json["next_character_count_reset_unix"] is JsonValue r && r.TryGetValue<long>(out var unix) && unix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime : null;
        return (new Subscription(json["tier"]?.GetValue<string>() ?? "?", Num("character_count"), Num("character_limit"), resets,
            json["can_extend_character_limit"]?.GetValue<bool>() == true, json["status"]?.GetValue<string>()), null);
    }

    /// <summary>What the key page learns from a key before saving it: refused, accepted, or accepted with a warning.</summary>
    internal static async Task<(bool Accept, string? Note)> CheckKeyAsync(string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/user/subscription");
        request.Headers.Add("xi-api-key", key);
        try
        {
            using var response = await Http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return (true, null);
            var (status, _) = await ErrorDetail(response, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && status == "invalid_api_key")
                return (false, "ElevenLabs didn't accept this key. Copy it again from ElevenLabs (Developers, API keys) and paste it whole.");
            if (status == "missing_permissions")
                return (true, "Saved. This key may not read the account's usage, so SkyLink can't show how many credits are left; " +
                    "it still works for voices if it has the Text to Speech and Voices permissions.");
            return (true, $"Saved, but ElevenLabs couldn't check it just now ({(int)response.StatusCode}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (true, "Saved, but ElevenLabs couldn't be reached to check it.");
        }
    }

    private static async Task<(JsonObject? Json, string? Why)> GetJson(string path, CancellationToken ct)
    {
        var (key, why) = Key();
        if (key == null) return (null, why);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("xi-api-key", key);
        try
        {
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return (null, await Problem(response, ct));
            return (await response.Content.ReadFromJsonAsync<JsonObject>(ct), null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return (null, "ElevenLabs didn't answer in time."); }
        catch (HttpRequestException ex) { return (null, "Couldn't reach ElevenLabs: " + ex.Message); }
        catch (JsonException) { return (null, "ElevenLabs' reply couldn't be read."); }
    }

    /// <summary>ElevenLabs' error body: {"detail": {"status", "message"}}, {"detail": "text"} or, for bad input, {"detail": [{"msg"}]}.</summary>
    private static async Task<(string? Status, string? Message)> ErrorDetail(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (JsonNode.Parse(body) is not JsonObject json) return (null, null);
            return json["detail"] switch
            {
                JsonObject d => (d["status"]?.ToString(), d["message"]?.ToString()),
                JsonValue v => (null, v.ToString()),
                JsonArray a => ("invalid_request", string.Join("; ", a.OfType<JsonObject>().Select(e => e["msg"]?.ToString()).Where(m => m != null))),
                _ => (null, null),
            };
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException) { return (null, null); }
    }

    /// <summary>A plain reason for a failed request.</summary>
    private static async Task<string> Problem(HttpResponseMessage response, CancellationToken ct)
    {
        var (status, message) = await ErrorDetail(response, ct);
        var code = (int)response.StatusCode;
        var said = string.IsNullOrWhiteSpace(message) ? "" : $" ElevenLabs said: {message}";
        return (code, status) switch
        {
            (_, "invalid_api_key") or (401, null) => "ElevenLabs didn't accept the stored key. OpenApiKeyPage replaces it." + said,
            (_, "missing_permissions") => "The stored ElevenLabs key isn't allowed to do this (its permissions are set on ElevenLabs' API keys page)." + said,
            (_, "quota_exceeded") => "Not enough ElevenLabs credits left for this. VoiceQuota shows what's left and when it resets." + said,
            (_, "voice_not_found") or (404, _) => "ElevenLabs has no such voice on this account. ListElevenLabsVoices shows the ones it has." + said,
            (429, _) => "ElevenLabs is busy or this account's limit of requests at once was reached: try again in a few seconds." + said,
            (402, _) => "ElevenLabs needs a paid plan or more credits for this." + said,
            (422 or 400, _) => "ElevenLabs refused the request." + said,
            _ => $"ElevenLabs answered {code}." + said,
        };
    }
}
