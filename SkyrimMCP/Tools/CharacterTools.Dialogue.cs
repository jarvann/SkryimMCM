using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SkyrimMCP.Characters;
using SkyrimMCP.Dialogue;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-294: a made character's own lines. The player and the AI write them (greetings, topics the player can bring up with the
/// character's reply, idle chatter); each is auditioned live (shown as a subtitle in the game, spoken on the PC when SkyLink's text to
/// speech is set up) and approved by the player; ExportCharacter writes the approved ones into the character's own mod as real dialogue.
/// </summary>
public partial class CharacterTools
{
    private static (int Slot, JsonObject Entry)? SlotEntry(string refId) =>
        SlotRegistry.SlotForRef(refId) is int slot && SlotRegistry.Load()[slot.ToString()] is JsonObject entry ? (slot, entry) : null;

    private const string NotASlot = "Only characters in SkyLinkAI.esp's NPC slots can have their own lines (SpawnNpc with the slot plugin).";

    [McpServerTool]
    [Description("Write a line for a made character (FEAT-294): kind 'greeting' (said when the player comes up to talk), 'topic' (prompt: what the " +
        "player says, shown in the dialogue menu; text: the character's reply) or 'idle' (said now and then while going about). Write them with " +
        "the player, in the character's voice; plain text, no stage directions. A long reply is split at sentence ends into the game's " +
        "responses (about 150 characters each, nine at most). lineId: change that line (it needs auditioning again); remove true deletes it. " +
        "New and changed lines aren't approved: audition each with AuditionCharacterLine. At most 30 of each kind. A changed or removed line " +
        "leaves the character's live dialogue (FEAT-316) until approved again.")]
    public async Task<object> WriteCharacterLine(string refId, string? kind = null, string? text = null, string? prompt = null, string? lineId = null, bool remove = false)
    {
        refId = refId.Trim();
        if (SlotEntry(refId) is not (var slot, var character)) return new { error = NotASlot };
        var name = character["name"]?.ToString() ?? "The character";
        JsonObject entry;
        try { entry = DialogueStore.For(slot, refId, name); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { return new { error = "dialogue.json couldn't be read: " + ex.Message }; }
        var lines = entry["lines"] as JsonArray ?? [];
        entry["lines"] = lines;
        JsonObject? line = lineId == null ? null : DialogueStore.Lines(entry).FirstOrDefault(l => l["id"]?.ToString() == lineId.Trim());
        if (lineId != null && line == null) return new { error = $"{name} has no line {lineId}.", lines = DialogueStore.Lines(entry).Select(l => l["id"]?.ToString()) };
        if (remove)
        {
            if (line == null) return new { error = "remove needs lineId." };
            lines.Remove(line);
            if (SaveLines(slot, entry) is string removeError) return new { error = removeError };
            return new { removed = lineId, left = lines.Count, liveDialogue = await SyncLiveDialogue(slot, refId) };
        }
        kind = (kind ?? line?["kind"]?.ToString() ?? "").Trim().ToLowerInvariant();
        if (!DialogueStore.Kinds.Contains(kind)) return new { error = "kind must be greeting, topic or idle." };
        text = (text ?? line?["text"]?.ToString())?.Trim();
        if (string.IsNullOrEmpty(text)) return new { error = "text is the character's words." };
        prompt = kind == "topic" ? (prompt ?? line?["prompt"]?.ToString())?.Trim() : null;
        if (kind == "topic" && string.IsNullOrEmpty(prompt)) return new { error = "A topic needs prompt: what the player says (shown in the dialogue menu)." };
        if (prompt is { Length: > 120 }) return new { error = "prompt: 120 characters at most (it is a line in the dialogue menu)." };
        List<string> responses;
        try { responses = DialogueVoice.SplitResponses(text); }
        catch (ArgumentException ex) { return new { error = ex.Message }; }
        if (line == null)
        {
            if (DialogueStore.Lines(entry).Count(l => l["kind"]?.ToString() == kind) >= DialogueStore.MaxPerKind)
                return new { error = $"{name} already has {DialogueStore.MaxPerKind} {kind} lines." };
            var next = DialogueStore.Lines(entry).Where(l => l["kind"]?.ToString() == kind)
                .Select(l => int.TryParse(l["id"]?.ToString()?[1..], out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
            line = new JsonObject { ["id"] = $"{kind[0]}{next}", ["kind"] = kind };
            lines.Add(line);
        }
        line["kind"] = kind;
        line["text"] = text;
        line["prompt"] = prompt;
        var wasApproved = line["approved"]?.GetValue<bool>() == true;
        line["clips"] = new JsonArray();
        line["approved"] = false;
        if (SaveLines(slot, entry) is string saveError) return new { error = saveError };
        return new
        {
            line = line["id"]?.ToString(), kind, prompt, responses,
            liveDialogue = wasApproved ? await SyncLiveDialogue(slot, refId) : null,
            next = "AuditionCharacterLine with this lineId shows it in the game (and speaks it when text to speech is set up); then ask the player whether to keep it.",
        };
    }

    private static string? SaveLines(int slot, JsonObject entry)
    {
        try { DialogueStore.Save(slot, entry); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return "The lines couldn't be saved: " + ex.Message;
        }
    }

    private static object Saved(int slot, JsonObject entry, object reply) => SaveLines(slot, entry) is string error ? new { error } : reply;

    [McpServerTool]
    [Description("A made character's own lines (FEAT-294): greetings, topics (the player's prompt and the reply) and idle chatter, each with whether " +
        "the player approved it and whether it has speech. Only approved lines go into an exported mod.")]
    public object ListCharacterLines(string refId)
    {
        refId = refId.Trim();
        try { LiveDialogue.TopicsOnly(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // BUG-155
        if (SlotEntry(refId) is not (var slot, var character)) return new { error = NotASlot };
        JsonObject? entry;
        try { entry = DialogueStore.Existing(slot, refId); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { return new { error = "dialogue.json couldn't be read: " + ex.Message }; }
        var (ready, why) = DialogueVoice.Check();
        var lines = entry == null ? [] : DialogueStore.Lines(entry).ToList();
        return new
        {
            character = character["name"]?.ToString(),
            lines = lines.Select(l => new
            {
                id = l["id"]?.ToString(), kind = l["kind"]?.ToString(), prompt = l["prompt"]?.ToString(), text = l["text"]?.ToString(),
                approved = l["approved"]?.GetValue<bool>() == true,
                spoken = Voiced(l) ? "yes" : "not yet (silent in an export unless spoken by then)",
            }),
            approved = lines.Count(l => l["approved"]?.GetValue<bool>() == true),
            // FEAT-316: which lines the character says in the game now (without exporting).
            liveInGame = character["talk"] is JsonObject talk
                ? new
                {
                    dialogueSlot = talk["slot"]?.GetValue<int>(), lines = (talk["live"] as JsonArray ?? []).Select(x => x?["line"]?.ToString()),
                    note = "Live in the game: the dialogue menu's topics (greetings and idle lines go into the export; live in SkyLink AI 1.7.1). The first time needs SkyLink AI 1.7's SkyLinkAI.esp " +
                           "(and Seq\\SkyLinkAI.seq) and a game restart; new voice files are heard from the next start.",
                }
                : (object)"None yet: approved topics become live dialogue (up to 4; greetings and idle lines go into the export, live in SkyLink AI 1.7.1).",
            speech = ready ? $"ready{((entry?["ttsVoice"]?.ToString() ?? Voice.CharacterVoices.VoiceOf(refId)) is string v ? $" (voice {v})" : ": choose a voice with SetElevenLabsVoice, or give ttsVoice in AuditionCharacterLine")}" : why,
            note = lines.Count == 0 ? "No lines yet: WriteCharacterLine adds them." : "Approved lines go into ExportCharacter's mod as the character's own dialogue.",
        };
    }

    private static bool Voiced(JsonObject line)
    {
        List<string> responses;
        try { responses = DialogueStore.Responses(line); } catch (ArgumentException) { return false; }
        return responses.Select((r, i) => DialogueStore.Clip(line, i, r) != null).All(x => x);
    }

    [McpServerTool]
    [Description("Audition a made character's line (FEAT-294): shows it in the game as subtitles (the player's prompt first for a topic) and, when " +
        "SkyLink's text to speech is set up, speaks it on the PC in the character's speech voice (ttsVoice: the voice to use, kept for the " +
        "character). lineId: default the next line not yet approved. Then ASK THE PLAYER whether to keep it and call again with approve true " +
        "(keep) or false (not yet); rewrite it with WriteCharacterLine if they want changes. Only approved lines go into the exported mod.")]
    public async Task<object> AuditionCharacterLine(string refId, string? lineId = null, bool? approve = null, string? ttsVoice = null)
    {
        refId = refId.Trim();
        if (SlotEntry(refId) is not (var slot, var character)) return new { error = NotASlot };
        var name = character["name"]?.ToString() ?? "The character";
        JsonObject entry;
        try { entry = DialogueStore.For(slot, refId, name); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { return new { error = "dialogue.json couldn't be read: " + ex.Message }; }
        if (!string.IsNullOrWhiteSpace(ttsVoice)) entry["ttsVoice"] = ttsVoice.Trim();
        var line = lineId != null
            ? DialogueStore.Lines(entry).FirstOrDefault(l => l["id"]?.ToString() == lineId.Trim())
            : DialogueStore.Lines(entry).FirstOrDefault(l => l["approved"]?.GetValue<bool>() != true);
        if (line == null)
            return lineId != null ? new { error = $"{name} has no line {lineId}." } : new { done = $"Every line of {name}'s is approved.", next = "ExportCharacter writes them into the mod." };
        if (approve is bool keep)
        {
            line["approved"] = keep;
            var left = DialogueStore.Lines(entry).Count(l => l["approved"]?.GetValue<bool>() != true);
            if (SaveLines(slot, entry) is string approveError) return new { error = approveError };
            return new { line = line["id"]?.ToString(), approved = keep, notApprovedYet = left, liveDialogue = await SyncLiveDialogue(slot, refId) };
        }

        List<string> responses;
        try { responses = DialogueStore.Responses(line); }
        catch (ArgumentException ex) { return new { error = ex.Message }; }
        var shownBy = "As notifications in the game (the real dialogue menu shows approved lines once they are live or exported).";

        // Speech: each response once per wording (a changed line is spoken again).
        var (ready, why) = DialogueVoice.Check();
        var voiceId = entry["ttsVoice"]?.ToString() ?? Voice.CharacterVoices.VoiceOf(refId);   // FEAT-293: the voice chosen with SetElevenLabsVoice
        string speech;
        if (!ready) speech = why ?? "text to speech isn't ready";
        else if (voiceId == null) speech = "No speech voice chosen for this character: pass ttsVoice (the voice to speak with).";
        else
        {
            var clips = line["clips"] as JsonArray ?? [];
            line["clips"] = clips;
            var wavs = new List<string>();
            string? failed = null;
            var madeCharacters = 0;
            for (var i = 0; i < responses.Count && failed == null; i++)
            {
                if (DialogueStore.Clip(line, i, responses[i]) is { } have) { wavs.Add(have["wav"]!.ToString()); continue; }
                try
                {
                    var folder = DialogueStore.ClipFolder(slot);
                    Directory.CreateDirectory(folder);
                    var (clip, problem) = await DialogueVoice.Synth!.SynthesizeAsync(responses[i], voiceId, folder, CancellationToken.None);
                    if (clip == null) { failed = problem ?? "the speech wasn't made"; break; }
                    foreach (var stale in clips.OfType<JsonObject>().Where(c => c["index"]?.GetValue<int>() == i).ToList()) clips.Remove(stale);
                    clips.Add(new JsonObject { ["index"] = i, ["text"] = responses[i], ["wav"] = clip.WavPath, ["lip"] = clip.LipPath, ["seconds"] = clip.Seconds });
                    wavs.Add(clip.WavPath);
                    madeCharacters += responses[i].Length;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or UnauthorizedAccessException or TaskCanceledException)
                {
                    failed = ex.Message;
                }
            }
            string? notSaid = "no speech";
            if (failed == null)
            {
                // Bug 17 / FEAT-316: said by the game at the character (subtitles, lips, no idle chatter over it), else on the PC.
                byte[]? joined = null;
                try { joined = LiveDialogue.JoinedClip(line, responses); }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { notSaid = ex.Message; }
                notSaid = joined == null ? notSaid : await LiveSay.SayAsync(_pipe, refId, LiveDialogue.Plain(string.Join(" ", responses)), joined, DialogueStore.ClipFolder(slot), line);
            }
            if (failed == null && notSaid == null) { speech = "Said by the character in the game now."; shownBy = "As the character's own subtitles in the game."; }
            else speech = failed != null ? "Speech failed: " + failed : PcAudio.PlayInTurn(wavs) is string notPlayed ? "Made, but not played: " + notPlayed : $"Playing on the PC now (not in the game: {notSaid}).";
            // Steam test 2026-11-28: auditions spent credits without saying so. About one credit a character (eleven_multilingual_v2).
            speech += madeCharacters > 0 ? $" Spoken now: {madeCharacters} characters, about {madeCharacters} ElevenLabs credits." : " Already spoken before in these words: no credits used.";
        }
        if (!speech.StartsWith("Said by", StringComparison.Ordinal))
        {
            if (line["kind"]?.ToString() == "topic") await NotifyInGame($"You: {line["prompt"]}");
            foreach (var r in responses) await NotifyInGame($"{name}: {r}");
        }
        if (SaveLines(slot, entry) is string auditionError) return new { error = auditionError };
        return new
        {
            line = line["id"]?.ToString(), kind = line["kind"]?.ToString(), prompt = line["prompt"]?.ToString(), responses,
            shown = shownBy, speech,
            // FEAT-312: as a question the client can put on a card.
            question = new Question("approve", "Keep line", $"Keep this line for {name}?",
                [Choice.Of("Keep it", true), Choice.Of("Not yet", false), Choice.Of("Rewrite it", "rewrite: WriteCharacterLine with this lineId")]).ToReply(),
            howToAsk = PlayerQuestions.HowToAsk,
        };
    }
}
