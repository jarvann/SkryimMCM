using System.Text.Json;
using System.Text.Json.Nodes;

namespace SkyrimMCP.Voice;

/// <summary>
/// Voices the player added from ElevenLabs' public Voice Library through SkyLink (AddLibraryVoice). Cory, 2026-11-28: voices shared
/// in the library by their owners may be used, though many are clones; the player's own uploaded clones still aren't. Kept in
/// SkyLinkAI\Voice\library-voices.json (account voice ID -> the shared voice it came from), so such a voice is recognised even when
/// ElevenLabs' reply doesn't say where it came from.
/// </summary>
public static class LibraryVoices
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(SkyLinkSettings.Folder, "Voice", "library-voices.json");

    private static JsonObject Load()
    {
        try { return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? new JsonObject() : new JsonObject(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new JsonObject(); }
    }

    /// <summary>Whether this account voice was added from the Voice Library through SkyLink.</summary>
    public static bool Added(string voiceId)
    {
        if (string.IsNullOrEmpty(voiceId)) return false;
        lock (Gate) return Load().ContainsKey(voiceId);
    }

    public static void Remember(string accountVoiceId, string ownerId, string sharedVoiceId)
    {
        lock (Gate)
        {
            var all = Load();
            all[accountVoiceId] = new JsonObject { ["owner"] = ownerId, ["sharedVoice"] = sharedVoiceId, ["added"] = DateTime.Now.ToString("s") };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("library-voices.json not written: " + ex.Message); }
        }
    }
}
