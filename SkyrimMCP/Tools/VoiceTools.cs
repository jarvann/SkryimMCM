using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SkyrimMCP.Voice;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-293: voice lines for a character, made with ElevenLabs on the player's own key (INFRA-026), auditioned live (in the game at the
/// character when it can, else on the PC's speakers) and kept per character once the player approves them (<see cref="CharacterVoices"/>,
/// which the dialogue export reads).
/// </summary>
[McpServerToolType]
public class VoiceTools : ToolBase
{
    public VoiceTools(IPipeClient pipe) : base(pipe) { }

    // A take longer than this is a speech, not a line; and auditions above it are asked about first.
    private const int MaxLineCharacters = 1000, AskAboveCharacters = 400;

    // Stock, designed and Voice Library voices (shared by their owners for others to use; Cory, 2026-11-28). The player's own cloned
    // voices are left out: a clone made from a recording may be a real person's voice (a game's voice actor included) that isn't theirs.
    private static bool Cloned(ElevenLabsVoice.VoiceInfo v) => v.Category is ("cloned" or "professional") && !v.FromLibrary;

    // Library voice names from recent searches (voice ID -> name), so AddLibraryVoice can name the voice it adds.
    private static readonly Dictionary<string, string> LibraryNames = new(StringComparer.Ordinal);

    private const string ClonedRefusal = "SkyLink uses ElevenLabs' stock, designed and Voice Library voices, not the account's own clones: a clone " +
        "may be a real person's voice (a game's voice actor included) that isn't the player's to use. Pick another from ListElevenLabsVoices, " +
        "find one with SearchVoiceLibrary, or design one on ElevenLabs.";

    private static string LipNote()
    {
        var (_, _, why) = LipGen.Find();
        return "Auditions don't move the character's lips: lip sync comes with a line of dialogue. " +
            (why == null ? "Approved lines get a .lip file (FaceFXWrapper and FonixData.cdf were found), used when they become dialogue."
                         : "Approved lines would get a .lip file for dialogue, but: " + why);
    }

    private static string? CheckWhere(ref string where)
    {
        where = (where ?? "auto").Trim().ToLowerInvariant();
        return where is "auto" or "game" or "pc" ? null : "where must be auto, game or pc";
    }

    /// <summary>The character's name: SkyLink's slot record, else the game.</summary>
    private async Task<string?> NameOf(string refId)
    {
        if (CharacterVoices.KeyFor(refId).Name is string name) return name;
        try { return (await _pipe.SendRequestAsync("get_npc_detailed_info", new JsonObject { ["refId"] = CharacterVoices.NormalRef(refId) }))?["name"]?.ToString(); }
        catch (McpException) { return null; }
    }

    [McpServerTool]
    [Description("List the ElevenLabs voices the player's account can use for new spoken lines (FEAT-293; not the game's voice types), " +
        "each with a short description (gender, age, accent, " +
        "style) and a preview link the player can open in a browser to hear it for free. Cloned voices are left out (SkyLink uses stock and " +
        "designed voices only). search: words to match (name, accent, 'deep', 'old'...). pageToken: nextPageToken from the last reply. " +
        "Needs the player's ElevenLabs key (OpenApiKeyPage). Costs no credits.")]
    public async Task<object> ListElevenLabsVoices(string? search = null, string? pageToken = null)
    {
        var (voices, next, why) = await ElevenLabsVoice.ListVoicesAsync(search, pageToken, 30, CancellationToken.None);
        if (voices == null) return new { error = why };
        string[] order = ["gender", "age", "accent", "descriptive", "description", "use_case", "use case"];
        var kept = voices.Where(v => !Cloned(v)).ToList();
        return new
        {
            voices = kept.Select(v => new
            {
                voiceId = v.Id, name = v.Name,
                about = string.Join(", ", order.Where(v.Labels.ContainsKey).Select(k => v.Labels[k].Replace('_', ' ')).Distinct()),
                description = v.Description is { Length: > 160 } d ? d[..157] + "..." : v.Description,
                category = v.Category, preview = v.PreviewUrl,
            }),
            leftOut = voices.Count - kept.Count > 0 ? $"{voices.Count - kept.Count} of the account's own cloned voice(s)" : null,
            moreVoices = "SearchVoiceLibrary finds voices in ElevenLabs' public Voice Library; AddLibraryVoice adds one to the account.",
            nextPageToken = next,
            next = "Offer the player a few that suit the character (they can open preview to listen), then SetElevenLabsVoice. " +
                   "SpeakLine with voiceId auditions one in the character's mouth first (that costs credits).",
        };
    }

    [McpServerTool]
    [Description("Search ElevenLabs' public Voice Library (voices other people made and shared for use) by description: 'old woman', " +
        "'gruff Nord man', 'young British', 'calm narrator' (each word must match; gender and age words use the library's own filters). " +
        "Each result has ownerId and voiceId (for AddLibraryVoice), what it is, its accent and use, how many people use it, and a preview " +
        "link the player can open to hear it for free. Costs no credits. Needs the player's ElevenLabs key (OpenApiKeyPage); a free plan " +
        "can't use library voices through the API.")]
    public async Task<object> SearchVoiceLibrary(string description, int count = 15)
    {
        if (string.IsNullOrWhiteSpace(description)) return new { error = "description is needed: a few words about the voice ('old woman', 'deep calm man')." };
        var (voices, why) = await ElevenLabsVoice.SearchLibraryAsync(description, Math.Clamp(count, 1, 30), CancellationToken.None);
        if (voices == null) return new { error = why };
        // Steam test 2026-11-28: "old woman" listed Spanish, Indonesian and Catalan voices before the one English one. Unless a language
        // is asked for, English voices come first (the order is otherwise the library's).
        var askedLanguage = ElevenLabsVoice.SearchWords(description).Any(w => w is not ("english" or "british" or "american") &&
            voices.Any(v => string.Equals(v.Language, w, StringComparison.OrdinalIgnoreCase) || (v.Accent?.Contains(w, StringComparison.OrdinalIgnoreCase) ?? false)));
        if (!askedLanguage) voices = voices.OrderBy(v => v.Language is null or "en" ? 0 : 1).ToList();
        lock (LibraryNames) foreach (var v in voices) LibraryNames[v.VoiceId] = v.Name;
        return new
        {
            search = description.Trim(),
            voices = voices.Select(v => new
            {
                ownerId = v.OwnerId, voiceId = v.VoiceId, name = v.Name,
                about = string.Join(", ", new[] { v.Gender, v.Age, v.Accent, v.Descriptive, v.UseCase, v.Language }.Where(x => x != null).Select(x => x!.Replace('_', ' '))),
                description = v.Description is { Length: > 160 } d ? d[..157] + "..." : v.Description,
                kind = v.Category, usedBy = v.UsedBy, preview = v.PreviewUrl,
                freePlanOk = v.FreeUsersAllowed ? (bool?)null : false,
                // Some owners charge more per character for their voice (the library's rate): say so before the player picks it.
                creditsPerCharacter = v.Rate is double rate && Math.Abs(rate - 1) > 0.01 ? $"{rate:0.##} times the normal rate" : null,
            }),
            found = voices.Count,
            note = voices.Count == 0 ? "No library voice matched every word: try fewer or other words." : null,
            next = "Offer the player a few (they can open preview to listen). If they want one, AddLibraryVoice adds it to their account (asks first), " +
                   "then SetElevenLabsVoice gives it to a character.",
        };
    }

    [McpServerTool]
    [Description("Add a voice from ElevenLabs' public Voice Library to the player's account, so SetElevenLabsVoice can give it to a character. " +
        "ownerId and voiceId: from SearchVoiceLibrary. name: what it is called in the player's voice list (default: the library name). " +
        "Without confirm it only asks the player (adding changes their ElevenLabs account; plans limit how many library voices it can hold). " +
        "confirm: true once the player agreed. If ElevenLabs refuses the stored key for this, a key with Voices set to write is needed " +
        "(ElevenLabs: Developers, API keys; OpenApiKeyPage replaces the stored key). Costs no credits.")]
    public async Task<object> AddLibraryVoice(string ownerId, string voiceId, string? name = null, bool confirm = false)
    {
        // Steam test 2026-11-28: with no name the voice was saved as "Library <id>": the library name from the last search is the default.
        string? known;
        lock (LibraryNames) LibraryNames.TryGetValue(voiceId?.Trim() ?? "", out known);
        var label = string.IsNullOrWhiteSpace(name) ? known : name.Trim();
        if (!confirm)
        {
            return new
            {
                question = new Question("confirm", "Add voice", $"Add the library voice {label ?? voiceId} to your ElevenLabs voices? It counts towards your plan's voice slots.",
                    [Choice.Of("Add it", true), Choice.Of("Not now", false)]).ToReply(),
                howToAsk = PlayerQuestions.HowToAsk,
                note = "Nothing was added yet. Call again with confirm: true when the player says yes.",
            };
        }
        var (added, why) = await ElevenLabsVoice.AddLibraryVoiceAsync(ownerId?.Trim() ?? "", voiceId?.Trim() ?? "", label ?? $"Library {voiceId?.Trim()}", CancellationToken.None);
        if (added == null) return new { error = why };
        return new
        {
            added = true, voiceId = added, name = label,
            next = "SetElevenLabsVoice(refId, voiceId) gives it to a character; ListElevenLabsVoices lists it with the account's voices.",
        };
    }

    [McpServerTool]
    [Description("Choose a character's ElevenLabs voice (FEAT-293): the voice SpeakLine uses for new lines of theirs. Not the game's voice " +
        "type (that's MakeFollower's or SpawnNpc's voice, for the game's own lines). refId: the character (GetCrosshairRef or GetNearbyNPCs " +
        "give it; SkyLink's own characters are kept by slot, so their voice stays theirs in every save). voiceId: from ListElevenLabsVoices. " +
        "Costs no credits.")]
    public async Task<object> SetElevenLabsVoice(string refId, string voiceId)
    {
        var (voice, why) = await ElevenLabsVoice.GetVoiceAsync(voiceId?.Trim() ?? "", CancellationToken.None);
        if (voice == null) return new { error = why };
        if (Cloned(voice)) return new { error = ClonedRefusal };
        var name = await NameOf(refId);
        try { CharacterVoices.SetVoice(refId, name, voice); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new { error = "Couldn't save the choice: " + ex.Message }; }
        return new
        {
            character = name ?? CharacterVoices.NormalRef(refId), voice = voice.Name, voiceId = voice.Id,
            next = "SpeakLine with a line for them to hear it in the game.",
        };
    }

    [McpServerTool]
    [Description("Speak a line in a character's voice and play it at once (FEAT-293): in the game at the character through the game's sound " +
        "system when it can, else on the PC's speakers; the reply says which (playedOn). Each line is kept as a take: ApproveLine keeps one " +
        "for good, or speak it again to redo it. refId: the character. text: one line (up to 1,000 characters). lines: several lines at once " +
        "(not played; PlayVoiceLine plays each take). voiceId: try another voice without changing the character's (default: the one " +
        "SetElevenLabsVoice chose). model: eleven_multilingual_v2 (default, best quality, about 1 credit per character), eleven_v3 (most " +
        "expressive), eleven_flash_v2_5 (half the credits). where: auto, game or pc. Uses the player's ElevenLabs credits: several lines or a " +
        "long one come back first with the cost and a question; ASK THE PLAYER, then call again with confirmCost: true.")]
    public async Task<object> SpeakLine(string refId, string? text = null, string[]? lines = null, string? voiceId = null,
        string? model = null, string where = "auto", bool? confirmCost = null)
    {
        if (CheckWhere(ref where) is string bad) return new { error = bad };
        model = string.IsNullOrWhiteSpace(model) ? ElevenLabsVoice.DefaultModel : model.Trim();
        if (!ElevenLabsVoice.Models.TryGetValue(model, out var m)) return new { error = $"model must be one of: {string.Join(", ", ElevenLabsVoice.Models.Keys)}" };
        var texts = (lines is { Length: > 0 } ? lines : [text ?? ""]).Select(t => (t ?? "").Trim()).ToList();
        if (texts.Any(t => t.Length == 0)) return new { error = lines is { Length: > 0 } ? "One of the lines is empty." : "Give the line to speak (text)." };
        if (texts.FirstOrDefault(t => t.Length > MaxLineCharacters) is string longOne)
            return new { error = $"A line has {longOne.Length} characters; the most is {MaxLineCharacters}. Split it into shorter lines." };
        if (CharacterVoices.Synth.Check() is { Ready: false } key) return new { error = key.Why };

        // The voice: the one asked for (checked, and not cloned), else the character's.
        ElevenLabsVoice.VoiceInfo? asked = null;
        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            var (v, why) = await ElevenLabsVoice.GetVoiceAsync(voiceId.Trim(), CancellationToken.None);
            if (v == null) return new { error = why };
            if (Cloned(v)) return new { error = ClonedRefusal };
            asked = v;
        }
        var (charKey, _, _) = CharacterVoices.KeyFor(refId);
        var chosen = CharacterVoices.Load(charKey)["voice"] as JsonObject;
        var useId = asked?.Id ?? chosen?["id"]?.ToString();
        var useName = asked?.Name ?? chosen?["name"]?.ToString();
        if (useId == null) return new { error = "No voice is chosen for this character: ListElevenLabsVoices, then SetElevenLabsVoice (or pass voiceId to try one)." };

        // Credits: several lines or a long one are asked about first, with what's left this month when ElevenLabs says.
        var characters = texts.Sum(t => t.Length);
        var credits = (int)Math.Ceiling(characters * m.CreditsPerCharacter);
        if ((texts.Count > 1 || characters > AskAboveCharacters) && confirmCost != true)
        {
            var (plan, planWhy) = await ElevenLabsVoice.SubscriptionAsync(CancellationToken.None);
            var left = plan != null ? $" The account has {plan.Left:N0} of {plan.Limit:N0} left this period ({plan.Tier} plan{(plan.Resets is DateTime r ? $", resets {r:MMM d}" : "")})." : "";
            if (plan != null && credits > plan.Left && !plan.CanGoOver)
                return new { error = $"These {texts.Count} line(s) need about {credits:N0} credits; only {plan.Left:N0} are left this period.", resets = plan.Resets?.ToString("yyyy-MM-dd") };
            return new
            {
                needsChoice = new[] { "confirmCost" },
                // FEAT-312: as a question the client can put on a card.
                questions = new[]
                {
                    new Question("confirmCost", "Voice cost",
                        $"Make {texts.Count} line(s) in {useName ?? "this voice"} ({characters:N0} characters)? That uses about {credits:N0} ElevenLabs credits ({model}).{left}",
                        [Choice.Of("Yes, make them", true), Choice.Of("No (change or shorten the lines)", false)]).ToReply(),
                },
                howToAsk = PlayerQuestions.HowToAsk,
                quota = plan == null ? planWhy : null,
                note = "Nothing was made yet.",
            };
        }

        var name = await NameOf(refId);
        var takes = new List<VoiceTake>();
        string? failed = null;
        foreach (var line in texts)
        {
            var (wav, counted, why) = await ElevenLabsVoice.SpeakAsync(line, useId, model, CancellationToken.None);
            if (wav == null) { failed = why; break; }
            try { takes.Add(CharacterVoices.AddTake(refId, name, line, wav, useId, useName, model, counted)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = "Couldn't keep the take: " + ex.Message; break; }
        }
        if (takes.Count == 0) return new { error = failed };
        var used = takes.Sum(t => t.Characters ?? t.Text.Length);

        if (texts.Count > 1)
            return new
            {
                character = name ?? CharacterVoices.NormalRef(refId), voice = useName, model,
                takes = takes.Select(t => new { take = t.Id, text = t.Text, seconds = t.Seconds }),
                charactersUsed = used, creditsUsed = (int)Math.Ceiling(used * m.CreditsPerCharacter), stoppedEarly = failed,
                lipSync = LipNote(),
                next = "PlayVoiceLine plays each take; ApproveLine keeps the ones the player likes.",
            };

        var take = takes[0];
        var played = await Play(refId, take.WavPath, take.Text, name, where);
        return new
        {
            character = name ?? CharacterVoices.NormalRef(refId), take = take.Id, text = take.Text, voice = useName, triedVoice = asked != null && asked.Id != chosen?["id"]?.ToString() ? true : (bool?)null,
            seconds = take.Seconds, charactersUsed = used, model,
            // Steam test 2026-11-28: a single line was made without saying what it cost.
            creditsUsed = (int)Math.Ceiling(used * m.CreditsPerCharacter),
            played.PlayedOn, played.Problem, played.Note,
            lipSync = LipNote(),
            next = $"Ask the player: keep it (ApproveLine take {take.Id}), or redo it (SpeakLine again, perhaps reworded or with punctuation for pace).",
        };
    }

    private sealed record Played(string? PlayedOn, string? Problem, string? Note);

    /// <summary>Plays a take or line: in the game at the character when it can (subtitle as a notification), else on the PC.</summary>
    private async Task<Played> Play(string refId, string wavPath, string text, string? name, string where)
    {
        string? gameWhy = null, note = null;
        if (where != "pc")
        {
            byte[] wav;
            try { wav = await File.ReadAllBytesAsync(wavPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new Played(null, "The line's file couldn't be read: " + ex.Message, null); }
            // Bug 17 / FEAT-316: a made character with a dialogue slot says it as their own line (subtitles, lips, and none of their idle
            // chatter over it); a sound played at them can't hold their chatter off.
            string? sayWhy = null;
            if (SkyrimMCP.Characters.SlotRegistry.SlotForRef(CharacterVoices.NormalRef(refId)) != null)
            {
                sayWhy = await Dialogue.LiveSay.SayAsync(_pipe, CharacterVoices.NormalRef(refId), Dialogue.LiveDialogue.Plain(text), wav,
                    Path.Combine(SkyLinkSettings.Folder, "Dialogue", "said"));
                if (sayWhy == null) return new Played($"game, said by {name ?? "the character"} (subtitles and lip sync from the game)", null, null);
            }
            var (rel, stageWhy) = VoicePlayback.StageForGame(wav, WavPcm.Seconds(wav));
            if (rel != null)
            {
                try
                {
                    var r = await _pipe.SendRequestAsync("play_voice_file", new JsonObject { ["path"] = rel, ["refId"] = CharacterVoices.NormalRef(refId) });
                    var subtitle = $"{name ?? "?"}: {text}";
                    await NotifyInGame(subtitle.Length > 200 ? subtitle[..197] + "..." : subtitle);
                    var placed = r?["placed"]?.GetValue<bool>();
                    return new Played(placed == false ? "game (not placed: the character isn't loaded nearby)" : $"game, at {r?["speaker"] ?? name}",
                        null, sayWhy == null ? r?["note"]?.ToString() : $"Played as a sound, not said as their line ({sayWhy}), so their own chatter can talk over it.");
                }
                catch (McpException ex)
                {
                    gameWhy = ex.Message.Contains("Unknown action", StringComparison.OrdinalIgnoreCase)
                        ? "the game's SkyLink plugin is older than this server (play_voice_file needs the 1.7 plugin)" : ex.Message;
                }
            }
            else
            {
                gameWhy = stageWhy;
                // The stand-ins have to be there when the game starts: make missing ones now, with the game running or not.
                if (stageWhy != null && (stageWhy.Contains("don't exist yet") || stageWhy.Contains("isn't running")))
                {
                    var (written, problem) = VoicePlayback.PrepareStandIns();
                    if (problem != null) note = "SkyLink couldn't make its stand-in sound files, so lines play on the PC: " + problem;
                    else if (written > 0)
                        note = $"SkyLink put {written} silent stand-in sound files in {VoicePlayback.StandInFolder} (in Data, or MO2's overwrite): " +
                               "from the next game start, lines play in the game at the character.";
                }
                else if (stageWhy != null && stageWhy.Contains("next start"))
                    note = "From the next game start, lines play in the game at the character.";
            }
            if (where == "game") return new Played(null, "Not played in the game: " + gameWhy, note);
        }
        var pcWhy = VoicePlayback.PlayOnPc(wavPath);
        if (pcWhy != null) return new Played(null, "Not played: " + pcWhy + (gameWhy != null ? $" (and in the game: {gameWhy})" : ""), note);
        return new Played(gameWhy == null ? "PC speakers" : $"PC speakers ({gameWhy})", null, note);
    }

    [McpServerTool]
    [Description("Play a character's take or approved line again (FEAT-293), in the game at the character or on the PC (where: auto, game, " +
        "pc). id: a take (take-003) or line (line-001) from SpeakLine or VoiceLines. Costs no credits.")]
    public async Task<object> PlayVoiceLine(string refId, string id, string where = "auto")
    {
        if (CheckWhere(ref where) is string bad) return new { error = bad };
        id = (id ?? "").Trim();
        var line = CharacterVoices.ApprovedLines(refId).FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
        var take = line == null ? CharacterVoices.Takes(refId).FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) : null;
        if (line == null && take == null) return new { error = $"No take or line '{id}' for this character. VoiceLines lists them." };
        var name = await NameOf(refId);
        var played = await Play(refId, line?.Clip.WavPath ?? take!.WavPath, line?.Text ?? take!.Text, name, where);
        return new { character = name, id, text = line?.Text ?? take!.Text, played.PlayedOn, played.Problem, played.Note };
    }

    [McpServerTool]
    [Description("Keep a take as one of the character's voice lines (FEAT-293), when the player approves it. Approved lines are kept per " +
        "character in SkyLink's folder and can go into the character's exported mod as dialogue. Makes a .lip file for lip sync when " +
        "FaceFXWrapper and FonixData.cdf are installed (the reply says if not; the line plays either way). take: from SpeakLine. note: when " +
        "it's said, in the player's words (greeting, on recruit, in combat...).")]
    public async Task<object> ApproveLine(string refId, string take, string? note = null)
    {
        ApprovedLine? line;
        try { line = CharacterVoices.Approve(refId, (take ?? "").Trim(), note); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new { error = "Couldn't keep it: " + ex.Message }; }
        if (line == null) return new { error = $"No take '{take}' for this character (VoiceLines lists the takes; old ones are dropped after {CharacterVoices.TakesKept})." };
        var (lip, lipWhy) = await LipGen.MakeAsync(line.Clip.WavPath, line.Text, CancellationToken.None);
        if (lip != null) CharacterVoices.SetLip(refId, line.Id, lip);
        return new
        {
            line = line.Id, text = line.Text, seconds = line.Clip.Seconds, note = line.Note,
            lipFile = lip != null ? "made" : null, noLipFile = lipWhy,
            file = line.Clip.WavPath,
            approvedLines = CharacterVoices.ApprovedLines(refId).Count,
        };
    }

    [McpServerTool]
    [Description("A character's voice (FEAT-293): the ElevenLabs voice chosen, the approved lines (with whether each has a lip file) and the " +
        "recent takes. refId: the character; leave out to list every character with voice lines in this game.")]
    public object VoiceLines(string? refId = null)
    {
        if (string.IsNullOrWhiteSpace(refId))
            return new
            {
                characters = CharacterVoices.All().Select(c => new { c.Name, c.RefId, voice = c.VoiceName, approvedLines = c.Lines, key = c.Key }),
                folder = CharacterVoices.Root,
            };
        var (key, name, slot) = CharacterVoices.KeyFor(refId);
        var data = CharacterVoices.Load(key);
        return new
        {
            character = name ?? data["name"]?.ToString() ?? CharacterVoices.NormalRef(refId), slot,
            voice = data["voice"]?["name"]?.ToString(), voiceId = data["voice"]?["id"]?.ToString(),
            lines = CharacterVoices.ApprovedLines(refId).Select(l => new { line = l.Id, text = l.Text, seconds = l.Clip.Seconds, lipFile = l.Clip.LipPath != null, note = l.Note, voice = l.VoiceName }),
            takes = CharacterVoices.Takes(refId).Select(t => new { take = t.Id, text = t.Text, seconds = t.Seconds, voice = t.VoiceName, made = t.Made.ToString("MMM d HH:mm") }),
            folder = CharacterVoices.Folder(key),
        };
    }

    [McpServerTool]
    [Description("Delete one of a character's takes or approved lines (FEAT-293), files included, when the player asks. id: take-NNN or line-NNN.")]
    public object RemoveVoiceLine(string refId, string id)
    {
        try
        {
            return CharacterVoices.Remove(refId, (id ?? "").Trim())
                ? new { removed = id }
                : new { error = $"No take or line '{id}' for this character. VoiceLines lists them." };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new { error = "Couldn't remove it: " + ex.Message }; }
    }

    [McpServerTool]
    [Description("The player's ElevenLabs plan and credits (FEAT-293): used and left this period, when it resets, and what a line costs per " +
        "model. Costs no credits. Needs a key that may read the account (User read permission).")]
    public async Task<object> VoiceQuota()
    {
        var (plan, why) = await ElevenLabsVoice.SubscriptionAsync(CancellationToken.None);
        if (plan == null) return new { error = why };
        return new
        {
            plan = plan.Tier, status = plan.Status, used = plan.Used, limit = plan.Limit, left = plan.Left,
            resets = plan.Resets?.ToString("yyyy-MM-dd HH:mm"), canGoOverLimit = plan.CanGoOver,
            perModel = ElevenLabsVoice.Models.Select(kv => new { model = kv.Key, what = kv.Value.What, creditsPerCharacter = kv.Value.CreditsPerCharacter }),
            typicalLine = "A line of about 80 characters (a sentence or two) uses about 80 credits on eleven_multilingual_v2, 40 on eleven_flash_v2_5. " +
                "Replaying or approving a take costs nothing.",
        };
    }
}
