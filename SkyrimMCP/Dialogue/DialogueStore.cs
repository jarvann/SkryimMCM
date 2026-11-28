using System.Text.Json.Nodes;
using SkyrimMCP.Plugins;

namespace SkyrimMCP.Dialogue;

/// <summary>
/// FEAT-294: a made character's own lines (greetings, player topics with the character's replies, idle chatter), kept per NPC slot in
/// dialogue.json in the game's SkyLink folder, with the voice clips made for them in Dialogue\slot&lt;n&gt;\. An entry belongs to the
/// character whose reference it names: a slot taken by someone new starts with no lines.
/// </summary>
public static class DialogueStore
{
    public static readonly string[] Kinds = ["greeting", "topic", "idle"];
    public const int MaxPerKind = 30;
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(SkyLinkSettings.Folder, "dialogue.json");

    public static string ClipFolder(int slot) => Path.Combine(SkyLinkSettings.Folder, "Dialogue", $"slot{slot}");

    private static JsonObject LoadAll()
    {
        if (!File.Exists(FilePath)) return new JsonObject();
        // Not a silent reset: a damaged file would otherwise lose every line on the next save.
        return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? throw new InvalidDataException("dialogue.json isn't a JSON object");
    }

    /// <summary>The slot's entry when it is this character's (refId), else a new empty one (not saved until <see cref="Save"/>).</summary>
    public static JsonObject For(int slot, string refId, string? name)
    {
        lock (Gate)
        {
            var all = LoadAll();
            if (all[slot.ToString()] is JsonObject e && string.Equals(e["refId"]?.ToString(), refId, StringComparison.OrdinalIgnoreCase))
                return (JsonObject)e.DeepClone();
            return new JsonObject { ["refId"] = refId, ["name"] = name, ["lines"] = new JsonArray() };
        }
    }

    /// <summary>The slot's entry if it belongs to this character, else null.</summary>
    public static JsonObject? Existing(int slot, string refId)
    {
        lock (Gate)
        {
            return LoadAll()[slot.ToString()] is JsonObject e && string.Equals(e["refId"]?.ToString(), refId, StringComparison.OrdinalIgnoreCase)
                ? (JsonObject)e.DeepClone() : null;
        }
    }

    public static void Save(int slot, JsonObject entry)
    {
        lock (Gate)
        {
            var all = LoadAll();
            // A different character in the slot before: its clips go with it.
            if (all[slot.ToString()] is JsonObject old && !string.Equals(old["refId"]?.ToString(), entry["refId"]?.ToString(), StringComparison.OrdinalIgnoreCase))
                try { if (Directory.Exists(ClipFolder(slot))) Directory.Delete(ClipFolder(slot), true); }
                catch (IOException ex) { Console.Error.WriteLine($"FEAT-294: old clips of slot {slot} not removed: {ex.Message}"); }
            all[slot.ToString()] = entry.DeepClone();
            Directory.CreateDirectory(SkyLinkSettings.Folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, all.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            SkyLinkSettings.ReplaceFile(temp, FilePath);
        }
    }

    public static IEnumerable<JsonObject> Lines(JsonObject entry) => (entry["lines"] as JsonArray ?? []).OfType<JsonObject>();

    /// <summary>A line's responses as the game will show them (its text split at sentence ends).</summary>
    public static List<string> Responses(JsonObject line) => DialogueVoice.SplitResponses(line["text"]?.ToString() ?? "");

    /// <summary>The clip made for a response of this text, or null (none made, or made for words since changed).</summary>
    public static JsonObject? Clip(JsonObject line, int index, string text) =>
        (line["clips"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(c => c["index"]?.GetValue<int>() == index && c["text"]?.ToString() == text && File.Exists(c["wav"]?.ToString() ?? ""));
}

/// <summary>A response's voice file to write: which topic and INFO it belongs to, its number, its words and the line it came from.</summary>
public sealed record VoiceLine(string TopicEditorId, string InfoKey, int Response, string Text, JsonObject Line, int Index);

/// <summary>
/// FEAT-294: a character's approved lines as dialogue records: one start-game-enabled quest whose dialogue only this character speaks,
/// a greeting topic and an idle topic (one response picked at random each time), and per player topic a top-level branch, the topic
/// with the player's line, and the character's reply. Every response is conditioned on GetIsID == the character.
/// </summary>
public static class DialogueExport
{
    public static (List<NewRecord> Records, List<VoiceLine> Voice, string Quest) Build(string id, string npc, IReadOnlyList<JsonObject> lines)
    {
        var quest = id + "Talk";
        var isThem = new NewCondition(NewCondition.GetIsID, 1f, npc);
        var records = new List<NewRecord>
        {
            new NewQuest
            {
                EditorId = quest, Name = null, StartGameEnabled = true, ExtraFlags = 0x0010, Priority = 60,
                DialogueConditions = [isThem],
            },
        };
        var voice = new List<VoiceLine>();
        var n = 0;
        NewInfo Info(JsonObject line, string topic, ushort flags)
        {
            var key = $"{id}Line{++n}";
            var responses = DialogueStore.Responses(line);
            for (var i = 0; i < responses.Count; i++) voice.Add(new VoiceLine(topic, key, i + 1, responses[i], line, i));
            return new NewInfo { EditorId = key, Responses = responses, Conditions = [isThem], Flags = flags };
        }
        var greetings = lines.Where(l => l["kind"]?.ToString() == "greeting").ToList();
        if (greetings.Count > 0)
        {
            var hello = NewTopic.Hello(id + "Hello", quest);
            hello.Infos.AddRange(greetings.Select(g => Info(g, hello.EditorId, 0x0002)));
            records.Add(hello);
        }
        var idles = lines.Where(l => l["kind"]?.ToString() == "idle").ToList();
        if (idles.Count > 0)
        {
            var idle = NewTopic.Idle(id + "Idle", quest);
            idle.Infos.AddRange(idles.Select(g => Info(g, idle.EditorId, 0x0002)));
            records.Add(idle);
        }
        var k = 0;
        foreach (var line in lines.Where(l => l["kind"]?.ToString() == "topic"))
        {
            k++;
            var branch = $"{id}Branch{k}";
            var topic = NewTopic.PlayerTopic($"{id}Topic{k}", quest, branch, line["prompt"]?.ToString() ?? "");
            topic.Infos.Add(Info(line, topic.EditorId, 0));
            records.Add(new NewBranch { EditorId = branch, Quest = quest, StartTopic = topic.EditorId });
            records.Add(topic);
        }
        return (records, voice, quest);
    }
}
