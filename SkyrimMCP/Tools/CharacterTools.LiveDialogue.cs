using System.Text.Json.Nodes;
using ModelContextProtocol;
using SkyrimMCP.Characters;
using SkyrimMCP.Dialogue;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-316: keeps a made character's live dialogue in step with their approved lines (see <see cref="LiveDialogue"/>). Called when a
/// line is approved, changed or removed. A character gets one of the 16 dialogue slots the first time it has approved lines and keeps
/// it until removed (RemoveSpawnedNpc); its first four topics are live; greetings and idle lines wait for a later version (BUG-155).
/// </summary>
public partial class CharacterTools
{
    private sealed record LiveLine(string Id, string Kind, int Index, uint Info, string Topic, string Text, string? Prompt, JsonObject Line);

    /// <summary>Applies the character's approved lines as live dialogue. Returns what is live and anything left for later, or null when it has no lines.</summary>
    private async Task<object?> SyncLiveDialogue(int slot, string refId)
    {
        try { LiveDialogue.TopicsOnly(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // BUG-155
        if (SlotRegistry.Load()[slot.ToString()] is not JsonObject character) return null;
        JsonObject? lines;
        try { lines = DialogueStore.Existing(slot, refId); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { return new { problem = "dialogue.json couldn't be read: " + ex.Message }; }
        var approved = lines == null ? [] : DialogueStore.Lines(lines).Where(l => l["approved"]?.GetValue<bool>() == true).ToList();
        var old = character["talk"] as JsonObject;
        if (approved.Count == 0 && old == null) return null;
        if (LiveDialogue.FreeSlot(SlotRegistry.Load(), old?["slot"]?.GetValue<int>()) is not int talkSlot)
            return new { problem = $"All {LiveDialogue.Slots} live dialogue slots are in use by other characters: their lines go into an export, but aren't live in the game. Removing a character frees its slot." };

        // The lines that fit: the first of each kind, each short enough for its 511-character field.
        var live = new List<LiveLine>();
        var notLive = new List<object>();
        // BUG-155 (Steam test 2026-11-29): greetings and idle lines from the shared SkyLinkHello/SkyLinkIdle topics show their subtitle
        // and move the lips but make no sound when said in the world (Say, idle chatter); topic lines (a topic each) and an export's
        // lines (a topic each, in its own quest) are heard. Cory, 2026-11-29: ship topics only in 1.7; greetings and idle lines become
        // live in a later version (2.0), rebuilt the export's way. They are still kept and exported.
        foreach (var (kind, max) in new[] { ("greeting", 0), ("topic", LiveDialogue.Topics), ("idle", 0) })
        {
            var n = 0;
            foreach (var l in approved.Where(l => l["kind"]?.ToString() == kind))
            {
                var text = LiveDialogue.Plain(string.Join(" ", DialogueStore.Responses(l)));
                var id = l["id"]?.ToString() ?? "?";
                if (text.Length >= LiveDialogue.Capacity) { notLive.Add(new { line = id, why = $"longer than {LiveDialogue.Capacity - 1} characters" }); continue; }
                if (max == 0) { notLive.Add(new { line = id, why = "greetings and idle lines aren't live in the game yet (a later SkyLink version); they go into the character's export" }); continue; }
                if (n >= max) { notLive.Add(new { line = id, why = $"only the first {max} {kind} lines are live" }); continue; }
                var (info, topic) = kind switch
                {
                    "greeting" => (LiveDialogue.GreetingInfo(talkSlot, n), LiveDialogue.HelloEditorId),
                    "idle" => (LiveDialogue.IdleInfo(talkSlot, n), LiveDialogue.IdleEditorId),
                    _ => (LiveDialogue.TopicInfo(talkSlot, n), LiveDialogue.TopicEditorId(talkSlot, n)),
                };
                live.Add(new LiveLine(id, kind, n, info, topic, text, kind == "topic" ? LiveDialogue.Plain(l["prompt"]?.ToString() ?? "") : null, l));
                n++;
            }
        }
        var plan = new JsonObject
        {
            ["slot"] = talkSlot, ["greetings"] = live.Count(l => l.Kind == "greeting"), ["topics"] = live.Count(l => l.Kind == "topic"),
            ["idles"] = live.Count(l => l.Kind == "idle"), ["prompts"] = new JsonArray(live.Where(l => l.Kind == "topic").Select(l => (JsonNode?)l.Prompt).ToArray()),
        };

        // In the game: factions and the topics' lines (now, and after every load from slots.json).
        string? voiceType = old?["voiceType"]?.ToString(), gameNote = null;
        try
        {
            var applied = await _pipe.SendRequestAsync("apply_live_dialogue", new JsonObject { ["refId"] = refId, ["plan"] = plan.DeepClone() });
            voiceType = applied?["voiceType"]?.ToString() ?? voiceType;
        }
        catch (McpException ex) { gameNote = "Not applied in the game now (" + ex.Message + "); it is after the next load."; }
        var copy = character.DeepClone().AsObject();
        copy["talk"] = new JsonObject
        {
            ["slot"] = talkSlot, ["plan"] = plan, ["voiceType"] = voiceType,
            ["live"] = new JsonArray(live.Select(l => (JsonNode)new JsonObject { ["line"] = l.Id, ["kind"] = l.Kind, ["info"] = $"{l.Info:X3}", ["text"] = l.Text }).ToArray()),
        };
        SlotRegistry.Reserve(slot, copy);

        // The words, over the pool responses in the installed plugin.
        string? textNote = null;
        if (LiveDialogue.InstalledPlugin() is string plugin)
        {
            var wrote = LiveDialogue.WriteResponses(plugin, live.ToDictionary(l => l.Info, l => l.Text));
            if (wrote.Values.FirstOrDefault(v => v != null) is string why) { textNote = "The words aren't in yet: " + why; LiveDialogue.WordsWaiting(); }
        }
        else textNote = "SkyLinkAI.esp wasn't found, so the words couldn't be written.";

        // The voice files, for the character's voice type: stand-ins first (the game sees files that existed when it started).
        string? voiceNote = null;
        var spoken = 0;
        if (voiceType == null) voiceNote = gameNote == null ? "The character's voice type has no editor ID, so its voice files can't be named." : "Voice files are written once the game says the character's voice type.";
        else
        {
            var (made, standInProblem) = await LiveDialogue.PrepareStandIns(talkSlot, voiceType);
            var nextStart = made > 0;
            foreach (var l in live)
            {
                List<string> responses;
                try { responses = DialogueStore.Responses(l.Line); } catch (ArgumentException) { continue; }
                byte[]? wav = null;
                try { wav = LiveDialogue.JoinedClip(l.Line, responses); }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { voiceNote = $"{l.Id}'s clip couldn't be read: {ex.Message}"; }
                byte[]? lip = null;
                if (wav != null) { spoken++; lip = await LiveSay.LipFor(DialogueStore.ClipFolder(slot), wav, l.Text); }
                else wav = Voice.WavPcm.Silence(DialogueVoice.SecondsFor(l.Text));
                var rel = LiveDialogue.VoiceRel(voiceType, l.Topic, l.Info);
                if (LiveDialogue.WriteVoice(rel, wav, lip) is string note) { if (note.Contains("next game start")) nextStart = true; else voiceNote = note; }
            }
            if (nextStart) voiceNote ??= "New voice files were made: the lines are heard (and lips move) from the next game start" + (textNote == null ? "; the words show at once." : ".");
            if (standInProblem != null) voiceNote = (voiceNote + " Lip files: " + standInProblem).Trim();
        }
        return new
        {
            dialogueSlot = talkSlot,
            live = live.Select(l => new { line = l.Id, l.Kind, prompt = l.Prompt, spoken = DialogueStore.Clip(l.Line, 0, DialogueStore.Responses(l.Line)[0]) != null }),
            notLive = notLive.Count == 0 ? null : notLive, spokenLines = spoken,
            game = gameNote, words = textNote, voice = voiceNote,
            note = "Talk to them in the game: their topics are in the dialogue menu (greetings and idle lines go into the export; live in a later version). The first time needs SkyLink AI 1.7's SkyLinkAI.esp and Seq\\SkyLinkAI.seq installed and a game restart.",
        };
    }
}
