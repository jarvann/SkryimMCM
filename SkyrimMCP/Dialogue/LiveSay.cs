using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using SkyrimMCP.Characters;
using SkyrimMCP.Voice;

namespace SkyrimMCP.Dialogue;

/// <summary>
/// FEAT-316 / bug 17: SkyLink's lines said by the game itself. A made character with a dialogue slot says a line through the slot's
/// audition topic (ObjectReference.Say): its words written into the pool response, its clip over the response's voice file. The game
/// then treats it as the character's own dialogue: subtitles, lip sync, and no idle chatter of theirs over it (the game doesn't start a
/// new line for someone already speaking), which a sound played at them can't give.
/// </summary>
public static class LiveSay
{
    /// <summary>The character's dialogue slot record in slots.json, or null.</summary>
    public static JsonObject? Talk(string refId) =>
        SlotRegistry.SlotForRef(refId) is int slot ? SlotRegistry.Load()[slot.ToString()]?["talk"] as JsonObject : null;

    /// <summary>A slot character with no dialogue slot gets one now, with no lines live yet (they come with approval). Null when none is free.</summary>
    public static JsonObject? Assign(string refId)
    {
        if (SlotRegistry.SlotForRef(refId) is not int slot || SlotRegistry.Load()[slot.ToString()] is not JsonObject entry) return null;
        if (entry["talk"] is JsonObject have) return have;
        if (LiveDialogue.FreeSlot(SlotRegistry.Load(), null) is not int talkSlot) return null;
        var talk = new JsonObject
        {
            ["slot"] = talkSlot,
            ["plan"] = new JsonObject { ["slot"] = talkSlot, ["greetings"] = 0, ["topics"] = 0, ["idles"] = 0, ["prompts"] = new JsonArray() },
            ["live"] = new JsonArray(),
        };
        var copy = entry.DeepClone().AsObject();
        copy["talk"] = talk;
        SlotRegistry.Reserve(slot, copy);
        return talk.DeepClone().AsObject();
    }

    /// <summary>
    /// A clip with its .lip: made once per clip (FaceFXWrapper, when installed) and kept beside it. Null lip when none can be made.
    /// </summary>
    public static async Task<byte[]?> LipFor(string folder, byte[] wav, string text)
    {
        var key = Convert.ToHexString(SHA1.HashData([.. wav, .. Encoding.UTF8.GetBytes(text)]))[..12];
        var wavPath = Path.Combine(folder, $"said-{key}.wav");
        var lipPath = Path.ChangeExtension(wavPath, ".lip");
        if (File.Exists(lipPath)) return await File.ReadAllBytesAsync(lipPath);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(wavPath, wav);
        var (lip, _) = await LipGen.MakeAsync(wavPath, text, CancellationToken.None);
        return lip != null && File.Exists(lip) ? await File.ReadAllBytesAsync(lip) : null;
    }

    /// <summary>
    /// Has a slot character say text now with this clip (16-bit PCM .wav). Null when the game said it; else why not (the caller then
    /// plays it the old way). Needs: a dialogue slot, the audition voice file known to the game (from the start after it was made).
    /// </summary>
    /// <param name="line">The dialogue line being said, when it is one: a line already live in these words is said through its own
    /// topic, so nothing is written (the game keeps SkyLinkAI.esp open once it has read a live line, Steam test 2026-11-29).</param>
    public static async Task<string?> SayAsync(IPipeClient pipe, string refId, string text, byte[] wav, string clipFolder, JsonObject? line = null)
    {
        var talk = Talk(refId) ?? Assign(refId);
        if (talk?["plan"] is not JsonObject plan || talk["slot"]?.GetValue<int>() is not int slot)
            return SlotRegistry.SlotForRef(refId) == null ? "not a SkyLink slot character" : $"all {LiveDialogue.Slots} dialogue slots are in use";
        JsonNode? applied;
        try { applied = await pipe.SendRequestAsync("apply_live_dialogue", new JsonObject { ["refId"] = refId, ["plan"] = plan.DeepClone() }); }
        catch (McpException ex) { return ex.Message; }
        var voiceType = applied?["voiceType"]?.ToString();
        var topic = applied?["auditionTopic"]?.ToString();
        if (voiceType == null || topic == null) return "the character's voice type has no editor ID";
        var rel = LiveDialogue.VoiceRel(voiceType, LiveDialogue.AuditionEditorId(slot), LiveDialogue.AuditionInfo(slot));
        if (!LiveDialogue.KnownToGame(rel + ".wav"))
        {
            await LiveDialogue.PrepareStandIns(slot, voiceType);
            return "the game doesn't know this character's voice files yet (made now: the game says lines itself from the next start)";
        }
        if (LiveDialogue.InstalledPlugin() is not string plugin) return "SkyLinkAI.esp wasn't found";
        if (OwnTopic(talk, slot, line, voiceType, topic, plugin, text) is string own) return await Say(pipe, refId, own);
        if (LiveDialogue.WriteResponses(plugin, new Dictionary<uint, string> { [LiveDialogue.AuditionInfo(slot)] = text }).Values.FirstOrDefault() is string notWritten)
            return notWritten;
        var lip = await LipFor(clipFolder, wav, text);
        if (LiveDialogue.WriteVoice(rel, wav, lip) is string voiceNote) return voiceNote;
        return await Say(pipe, refId, topic);
    }

    private static async Task<string?> Say(IPipeClient pipe, string refId, string topic)
    {
        try
        {
            await pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "ObjectReference", ["functionName"] = "Say", ["target"] = refId, ["args"] = new JsonArray(topic, null, false),
            });
            return null;
        }
        catch (McpException ex) { return "Say failed: " + ex.Message; }
    }

    /// <summary>
    /// The live topic (form ID) that says this line as it stands, or null: the line is live, its words in the plugin are these, its voice
    /// file is known to the game, and the topic can only pick this response (one greeting or idle line live, or a player topic).
    /// </summary>
    private static string? OwnTopic(JsonObject talk, int slot, JsonObject? line, string voiceType, string auditionTopic, string plugin, string text)
    {
        var id = line?["id"]?.ToString();
        if (id == null || talk["live"] is not JsonArray live || talk["plan"] is not JsonObject plan) return null;
        var entry = live.OfType<JsonObject>().FirstOrDefault(l => l["line"]?.ToString() == id);
        if (entry == null || !uint.TryParse(entry["info"]?.ToString(), System.Globalization.NumberStyles.HexNumber, null, out var info)) return null;
        var kind = entry["kind"]?.ToString();
        (uint Dial, string EditorId)? own = kind switch
        {
            "greeting" when plan["greetings"]?.GetValue<int>() == 1 => (LiveDialogue.HelloTopic, LiveDialogue.HelloEditorId),
            "idle" when plan["idles"]?.GetValue<int>() == 1 => (LiveDialogue.IdleTopic, LiveDialogue.IdleEditorId),
            "topic" => Enumerable.Range(0, LiveDialogue.Topics).Where(j => LiveDialogue.TopicInfo(slot, j) == info)
                           .Select(j => ((uint, string)?)(LiveDialogue.TopicDial(slot, j), LiveDialogue.TopicEditorId(slot, j))).FirstOrDefault(),
            _ => null,
        };
        if (own is not { } found) return null;
        var (dial, editorId) = found;
        if (LiveDialogue.WordsIn(plugin, info) != LiveDialogue.Plain(text)) return null;
        if (!LiveDialogue.KnownToGame(LiveDialogue.VoiceRel(voiceType, editorId, info) + ".wav")) return null;
        // The audition topic's runtime form ID carries the plugin's light-plugin prefix: the same prefix with the topic's own ID.
        if (!uint.TryParse(auditionTopic, System.Globalization.NumberStyles.HexNumber, null, out var audition)) return null;
        return $"{(audition & 0xFFFFF000) | dial:X8}";
    }
}
