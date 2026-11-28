using System.Text.Json;
using System.Text.Json.Nodes;
using SkyrimMCP.Characters;

namespace SkyrimMCP.Voice;

/// <summary>A voice line the player approved for a character: its words, its audio (and .lip when one was made), and the voice it was made with.</summary>
/// <param name="Id">"line-001" and so on, unique per character.</param>
/// <param name="Text">The words spoken (subtitles and lip shapes come from these).</param>
/// <param name="Clip">The .wav (16-bit mono PCM, 22,050 Hz) and the .lip beside it, or a null LipPath when none could be made.</param>
/// <param name="VoiceId">The ElevenLabs voice it was spoken in.</param>
/// <param name="VoiceName">That voice's name when it was made.</param>
/// <param name="Model">The ElevenLabs model it was made with.</param>
/// <param name="Approved">When the player approved it (local time).</param>
/// <param name="Note">The player's note on when it's said ("greeting", "on recruit"...), or null.</param>
public sealed record ApprovedLine(string Id, string Text, VoiceClip Clip, string VoiceId, string? VoiceName, string Model, DateTime Approved, string? Note);

/// <summary>A take: a line spoken but not approved yet. Kept until approved, removed or pushed out by newer takes.</summary>
public sealed record VoiceTake(string Id, string Text, string WavPath, double Seconds, string VoiceId, string? VoiceName, string Model, int? Characters, DateTime Made);

/// <summary>
/// FEAT-293: each character's ElevenLabs voice, the takes auditioned and the lines the player approved. Kept per game in
/// Documents\My Games\&lt;game&gt;\SkyLinkAI\Voice\&lt;character key&gt;\ (voice.json, takes\, lines\), like the other per-character data.
///
/// For the dialogue export (FEAT-294) and anything else that needs a character's voice lines, the public API is:
/// <list type="bullet">
/// <item><see cref="ApprovedLines(string)"/>: the approved lines of a character, oldest first, each with its .wav and .lip paths.</item>
/// <item><see cref="VoiceOf(string)"/>: the character's chosen ElevenLabs voice ID (to voice new lines in the same voice).</item>
/// <item><see cref="Check(string)"/>: whether new lines can be voiced for the character now (a key and a voice), and why not.</item>
/// <item><see cref="Synth"/>: the <see cref="IVoiceSynth"/> to voice them with (ElevenLabs on the player's key).</item>
/// </list>
/// A character is named by its reference ID (refId, hex). A character in one of SkyLinkAI.esp's NPC slots is keyed by slot and creation
/// time, so its lines stay its own whatever save is loaded, and a later character in the same slot starts with none; any other NPC
/// is keyed by its reference ID. Files are read-only for callers: copy them, don't move or edit them.
/// </summary>
public static class CharacterVoices
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Takes kept per character before the oldest are deleted.</summary>
    public const int TakesKept = 12;

    /// <summary>The text-to-speech used for character lines: ElevenLabs on the player's own key, default model.</summary>
    public static IVoiceSynth Synth { get; } = new ElevenLabsVoice();

    /// <summary>The folder holding every character's voice data, for the running game.</summary>
    public static string Root => Path.Combine(SkyLinkSettings.Folder, "Voice");

    /// <summary>
    /// The approved lines of the character with this reference ID, oldest first; empty when it has none. The paths are absolute and
    /// the files exist when returned (a line whose .wav was deleted by hand is left out).
    /// </summary>
    public static IReadOnlyList<ApprovedLine> ApprovedLines(string refId)
    {
        var (key, _, _) = KeyFor(refId);
        return ApprovedLinesByKey(key);
    }

    /// <summary>The same, by character key (from <see cref="KeyFor"/>), for a character no longer in the game.</summary>
    public static IReadOnlyList<ApprovedLine> ApprovedLinesByKey(string key)
    {
        var folder = Folder(key);
        var data = Load(key);
        return (data["lines"] as JsonArray ?? []).OfType<JsonObject>().Select(l => Line(folder, l)).Where(l => l != null && File.Exists(l.Clip.WavPath)).ToList()!;
    }

    /// <summary>The character's chosen ElevenLabs voice ID, or null when none was chosen (SetElevenLabsVoice).</summary>
    public static string? VoiceOf(string refId) => Load(KeyFor(refId).Key)["voice"]?["id"]?.GetValue<string>();

    /// <summary>Whether new lines can be voiced for this character now: a stored ElevenLabs key and a chosen voice. Makes no network call.</summary>
    public static (bool Ready, string? Why, string? VoiceId) Check(string refId)
    {
        var (ready, why) = Synth.Check();
        var voice = VoiceOf(refId);
        if (!ready) return (false, why, voice);
        return voice == null
            ? (false, "No voice is chosen for this character yet: ListElevenLabsVoices, then SetElevenLabsVoice.", null)
            : (true, null, voice);
    }

    /// <summary>
    /// The character key for a reference ID, with the slot record's name when it is one of SkyLink's characters. "slot012-20261123T141500"
    /// for a slot character (slot and creation time), "ref-000A2C94" for any other.
    /// </summary>
    public static (string Key, string? Name, int? Slot) KeyFor(string refId)
    {
        var id = NormalRef(refId);
        if (SlotRegistry.SlotForRef(id) is int slot && SlotRegistry.Load()[slot.ToString()] is JsonObject entry)
        {
            var created = entry["created"]?.GetValue<string>();
            var stamp = DateTime.TryParse(created, out var when) ? when.ToString("yyyyMMddTHHmmss") : "x";
            return ($"slot{slot:000}-{stamp}", entry["name"]?.GetValue<string>(), slot);
        }
        return ($"ref-{new string(id.Where(char.IsLetterOrDigit).ToArray())}", null, null);
    }

    /// <summary>A reference ID as 8 upper-case hex digits ("player" is 00000014).</summary>
    public static string NormalRef(string? refId)
    {
        var id = (refId ?? "").Trim().ToUpperInvariant();
        if (id.StartsWith("0X")) id = id[2..];
        if (id is "" or "PLAYER" or "14") id = "00000014";
        if (id.Length < 8 && id.All(Uri.IsHexDigit)) id = id.PadLeft(8, '0');
        return id;
    }

    /// <summary>Every character with voice data in the running game: key, name, refId, voice name and how many approved lines.</summary>
    public static List<(string Key, string? Name, string? RefId, string? VoiceName, int Lines)> All()
    {
        var all = new List<(string, string?, string?, string?, int)>();
        if (!Directory.Exists(Root)) return all;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var key = Path.GetFileName(dir);
            var data = Load(key);
            all.Add((key, data["name"]?.GetValue<string>(), data["refId"]?.GetValue<string>(), data["voice"]?["name"]?.GetValue<string>(),
                (data["lines"] as JsonArray)?.Count ?? 0));
        }
        return all;
    }

    // --- Used by VoiceTools ---

    internal static string Folder(string key) => Path.Combine(Root, key);

    internal static JsonObject Load(string key)
    {
        lock (Gate)
        {
            var path = Path.Combine(Folder(key), "voice.json");
            try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject(); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new JsonObject(); }
        }
    }

    private static void Save(string key, JsonObject data)
    {
        lock (Gate)
        {
            var folder = Folder(key);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "voice.json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, data.ToJsonString(Indented));
            SkyLinkSettings.ReplaceFile(temp, path);
        }
    }

    /// <summary>Runs a change on a character's record and saves it, filling in who it is.</summary>
    private static T Change<T>(string refId, string? name, Func<JsonObject, string, T> change)
    {
        lock (Gate)
        {
            var (key, slotName, slot) = KeyFor(refId);
            var data = Load(key);
            data["key"] = key;
            data["refId"] = NormalRef(refId);
            if (slot != null) data["slot"] = slot;
            if ((slotName ?? name) is string n && n.Length > 0) data["name"] = n;
            var result = change(data, Folder(key));
            Save(key, data);
            return result;
        }
    }

    internal static void SetVoice(string refId, string? name, ElevenLabsVoice.VoiceInfo voice) =>
        Change(refId, name, (data, _) =>
        {
            data["voice"] = new JsonObject { ["id"] = voice.Id, ["name"] = voice.Name, ["category"] = voice.Category, ["chosen"] = DateTime.Now.ToString("s") };
            return true;
        });

    private static string NextId(JsonObject data, string kind)
    {
        var next = data["next"] as JsonObject ?? new JsonObject();
        data["next"] = next;
        var n = next[kind] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 1;
        next[kind] = n + 1;
        return $"{kind}-{n:000}";
    }

    /// <summary>Keeps a new take's audio; the oldest takes beyond <see cref="TakesKept"/> are deleted.</summary>
    internal static VoiceTake AddTake(string refId, string? name, string text, byte[] wav, string voiceId, string? voiceName, string model, int? characters) =>
        Change(refId, name, (data, folder) =>
        {
            var id = NextId(data, "take");
            var rel = Path.Combine("takes", id + ".wav");
            Directory.CreateDirectory(Path.Combine(folder, "takes"));
            File.WriteAllBytes(Path.Combine(folder, rel), wav);
            var takes = data["takes"] as JsonArray ?? [];
            data["takes"] = takes;
            var seconds = Math.Round(WavPcm.Seconds(wav), 2);
            var made = DateTime.Now;
            takes.Add(new JsonObject
            {
                ["id"] = id, ["text"] = text, ["wav"] = rel, ["seconds"] = seconds, ["voiceId"] = voiceId, ["voiceName"] = voiceName,
                ["model"] = model, ["characters"] = characters, ["made"] = made.ToString("s"),
            });
            while (takes.Count > TakesKept)
            {
                if (takes[0]?["wav"]?.GetValue<string>() is string old) TryDelete(Path.Combine(folder, old));
                takes.RemoveAt(0);
            }
            return new VoiceTake(id, text, Path.Combine(folder, rel), seconds, voiceId, voiceName, model, characters, made);
        });

    internal static IReadOnlyList<VoiceTake> Takes(string refId)
    {
        var key = KeyFor(refId).Key;
        var folder = Folder(key);
        return (Load(key)["takes"] as JsonArray ?? []).OfType<JsonObject>().Select(t => new VoiceTake(
            t["id"]?.GetValue<string>() ?? "", t["text"]?.GetValue<string>() ?? "", Path.Combine(folder, t["wav"]?.GetValue<string>() ?? ""),
            t["seconds"]?.GetValue<double>() ?? 0, t["voiceId"]?.GetValue<string>() ?? "", t["voiceName"]?.GetValue<string>(),
            t["model"]?.GetValue<string>() ?? "", t["characters"] is JsonValue c && c.TryGetValue<int>(out var chars) ? chars : null,
            DateTime.TryParse(t["made"]?.GetValue<string>(), out var m) ? m : DateTime.MinValue)).ToList();
    }

    /// <summary>
    /// Moves a take to the approved lines (its audio to lines\line-NNN.wav). Returns the new line and its folder-relative .wav path,
    /// or null when there is no such take.
    /// </summary>
    internal static ApprovedLine? Approve(string refId, string takeId, string? note) =>
        Change(refId, null, (data, folder) =>
        {
            var takes = data["takes"] as JsonArray ?? [];
            if (takes.OfType<JsonObject>().FirstOrDefault(t => string.Equals(t["id"]?.GetValue<string>(), takeId, StringComparison.OrdinalIgnoreCase)) is not JsonObject take)
                return null;
            var from = Path.Combine(folder, take["wav"]?.GetValue<string>() ?? "");
            if (!File.Exists(from)) return null;
            var id = NextId(data, "line");
            var rel = Path.Combine("lines", id + ".wav");
            Directory.CreateDirectory(Path.Combine(folder, "lines"));
            File.Move(from, Path.Combine(folder, rel), overwrite: true);
            takes.Remove(take);
            var lines = data["lines"] as JsonArray ?? [];
            data["lines"] = lines;
            var line = new JsonObject
            {
                ["id"] = id, ["text"] = take["text"]?.GetValue<string>(), ["wav"] = rel, ["lip"] = null, ["seconds"] = take["seconds"]?.DeepClone(),
                ["voiceId"] = take["voiceId"]?.DeepClone(), ["voiceName"] = take["voiceName"]?.DeepClone(), ["model"] = take["model"]?.DeepClone(),
                ["approved"] = DateTime.Now.ToString("s"), ["note"] = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), ["fromTake"] = takeId,
            };
            lines.Add(line);
            return Line(folder, line);
        });

    /// <summary>Records the .lip made for an approved line (path beside its .wav).</summary>
    internal static void SetLip(string refId, string lineId, string lipPath) =>
        Change(refId, null, (data, folder) =>
        {
            if ((data["lines"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(l => l["id"]?.GetValue<string>() == lineId) is JsonObject line)
                line["lip"] = Path.GetRelativePath(folder, lipPath);
            return true;
        });

    /// <summary>Deletes an approved line or a take, files and all. False when there is none with that ID.</summary>
    internal static bool Remove(string refId, string id) =>
        Change(refId, null, (data, folder) =>
        {
            foreach (var list in new[] { data["lines"] as JsonArray, data["takes"] as JsonArray })
            {
                if (list?.OfType<JsonObject>().FirstOrDefault(x => string.Equals(x["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase)) is not JsonObject found) continue;
                foreach (var file in new[] { found["wav"]?.GetValue<string>(), found["lip"]?.GetValue<string>() })
                    if (file != null) TryDelete(Path.Combine(folder, file));
                list.Remove(found);
                return true;
            }
            return false;
        });

    private static ApprovedLine? Line(string folder, JsonObject l)
    {
        if (l["id"]?.GetValue<string>() is not string id || l["wav"]?.GetValue<string>() is not string wav) return null;
        var lip = l["lip"]?.GetValue<string>() is string rel && File.Exists(Path.Combine(folder, rel)) ? Path.Combine(folder, rel) : null;
        return new ApprovedLine(id, l["text"]?.GetValue<string>() ?? "", new VoiceClip(Path.Combine(folder, wav), lip, l["seconds"]?.GetValue<double>() ?? 0),
            l["voiceId"]?.GetValue<string>() ?? "", l["voiceName"]?.GetValue<string>(), l["model"]?.GetValue<string>() ?? ElevenLabsVoice.DefaultModel,
            DateTime.TryParse(l["approved"]?.GetValue<string>(), out var a) ? a : DateTime.MinValue, l["note"]?.GetValue<string>());
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a file in use stays; its record is gone */ }
    }
}
