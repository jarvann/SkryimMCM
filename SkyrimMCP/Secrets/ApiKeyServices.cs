namespace SkyrimMCP.Secrets;

/// <summary>
/// INFRA-026: the services whose keys the key page takes. One entry per service: ElevenLabs now (FEAT-293); the in-game AI's
/// providers can be added here for 2.0. MCP clients (Claude Desktop and others) sign in by themselves and need nothing here.
/// </summary>
public static class ApiKeyServices
{
    /// <summary>A service: its ID (the Credential Manager name is "SkyLinkAI/&lt;id&gt;"), name, where the player gets a key, what it's for,
    /// and a check against the service before saving (null: saved without one).</summary>
    public sealed record Service(string Id, string Name, string KeyPage, string UsedFor, string Hint,
        Func<string, CancellationToken, Task<(bool Accept, string? Note)>>? Verify);

    public static readonly IReadOnlyList<Service> All =
    [
        new("elevenlabs", "ElevenLabs", "https://elevenlabs.io/app/settings/api-keys",
            "Voice lines for characters (SpeakLine and the other voice tools).",
            "On ElevenLabs: Developers, API keys, Create key. It starts with sk_. Give it Text to Speech and Voices (read) access; " +
            "User (read) lets SkyLink show the credits left.",
            Voice.ElevenLabsVoice.CheckKeyAsync),
    ];

    public static Service? Find(string? id) =>
        All.FirstOrDefault(s => string.Equals(s.Id, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when the text could be a key (printable, no spaces, 16 to 256 characters), else why not. Says nothing of the key itself.</summary>
    public static string? Shape(string key)
    {
        if (key.Length is < 16 or > 256) return "That doesn't look like a whole key (keys are 16 to 256 characters).";
        if (key.Any(c => c is <= ' ' or > '~')) return "A key has no spaces or special characters: copy it again and paste only the key.";
        return null;
    }
}
