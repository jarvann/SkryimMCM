using SkyrimMCP.Characters;
using System.ComponentModel;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SkyrimMCP.Dialogue;
using SkyrimMCP.Face;
using SkyrimMCP.Plugins;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-283: a character as the player's own mod: an NPC record in a light plugin, its face files, its hair colour and outfit, and a small
/// quest that places it at an existing base game marker (no script and no edited cell, so it doesn't clash with mods that change the place).
/// It needs neither SkyLink nor RaceMenu to run.
/// </summary>
public partial class CharacterTools
{
    [McpServerTool]
    [Description("Export a spawned character as the player's own standalone mod (FEAT-283): a light plugin with the character, its face files, hair " +
        "colour, voice and outfit, placed in the world without scripts or cell edits, plus a README with the mods it needs, zipped. Needs neither " +
        "SkyLink nor RaceMenu afterwards. Written to SkyLink's Build folder, never into Data. modName: the plugin's name. outfit: 'worn' (what it " +
        "wears now) or 'none'. follower: can be recruited; marryable: can be married (not with a kept family role that rules it out; step-siblings may). ASK THE PLAYER both " +
        "(the question says what the character is now): left out, nothing is written and the questions come back. home: a reference from homeChoices (default the nearest " +
        "marker). textureSize: of the face's skin texture (1024 or 2048). author: shown in the plugin. dryRun (default true) says what would be made, " +
        "with the requirements and whose meshes the face file contains (permission to share those is theirs to give). family: for a character with a " +
        "Player Family role, ask the player too, then pass it: true keeps the role (the faction is in SkyLinkAI.esp, so the mod then " +
        "needs SkyLink AI installed, a master), false drops it (fully standalone). dialogue (default true when there are approved lines): the " +
        "character's own lines (WriteCharacterLine) as real dialogue with their voice files, spoken or silent. behaviour (default true when set): " +
        "the routine from SetCharacterBehaviour. To see it: install it, remove the spawned one, start a save.")]
    public async Task<object> ExportCharacter(string refId, string modName, string? author = null, string outfit = "worn", bool? follower = null,
        string? home = null, int textureSize = 1024, bool? family = null, bool? marryable = null, bool dryRun = true, bool? dialogue = null, bool? behaviour = null,
        McpServer? server = null, CancellationToken cancellationToken = default)
    {
        modName = (modName ?? "").Trim();
        if (modName.EndsWith(".esp", StringComparison.OrdinalIgnoreCase)) modName = modName[..^4];
        if (modName.Length is < 3 or > 60 || modName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return new { error = "modName: 3 to 60 characters that can be in a file name." };
        outfit = outfit.Trim().ToLowerInvariant();
        if (outfit is not ("worn" or "none")) return new { error = "outfit must be 'worn' or 'none'" };
        if (textureSize is not (1024 or 2048)) return new { error = "textureSize must be 1024 or 2048" };
        refId = refId.Trim();
        JsonNode? data, markers;
        try
        {
            data = await _pipe.SendRequestAsync("character_forms", new JsonObject { ["refId"] = refId });
            markers = await _pipe.SendRequestAsync("home_markers", new JsonObject { ["refId"] = refId });
        }
        catch (McpException ex) { return new { error = ex.Message }; }
        if (data?["slot"] is not JsonValue slot) return new { error = "Only characters in SkyLink's NPC slots can be exported (SkyLinkAI.esp). This one is a preview or not SkyLink's." };
        if (SlotRegistry.Load()[slot.ToString()] is not JsonObject entry || SlotRegistry.FaceFiles(entry["objectId"]!.ToString()) is not { } face || !File.Exists(face.mesh) || !File.Exists(face.tint))
            return new { error = "This character has no face files of its own, so its face would be wrong in the exported mod." };

        var forms = (data["forms"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        string? One(string kind) => forms.FirstOrDefault(f => f["kind"]?.ToString() == kind)?["stableId"]?.ToString();
        // FEAT-295: a live routine puts SkyLinkAI.esp's behaviour packages first; the export writes its own copies, so they aren't taken.
        string? OwnPackage() => forms.FirstOrDefault(f => f["kind"]?.ToString() == "package" && !string.Equals(f["plugin"]?.ToString(), "SkyLinkAI.esp", StringComparison.OrdinalIgnoreCase))?["stableId"]?.ToString();
        bool InFaction(string id) => forms.Any(f => f["kind"]?.ToString() == "faction" && f["stableId"]?.ToString() == id);
        // Player Family only when asked: its faction is SkyLinkAI.esp's, so the mod then depends on SkyLink AI (Cory, 2026-11-23).
        var familyRole = entry["family"]?.GetValue<string?>();
        int? familyRank = null;
        var roleMarryable = false;
        if (familyRole != null)
        {
            JsonNode? roles;
            try { roles = await _pipe.SendRequestAsync("family_roles"); }
            catch (McpException ex) { return new { error = ex.Message }; }
            var role = (roles?["roles"] as JsonArray ?? []).OfType<JsonObject>()
                .FirstOrDefault(r => string.Equals(r["role"]?.ToString(), familyRole, StringComparison.OrdinalIgnoreCase));
            familyRank = role?["rank"]?.GetValue<int>();
            roleMarryable = role?["marryable"]?.GetValue<bool>() == true;
        }
        // Every character made: the player says whether it follows and whether it can be married (Cory, 2026-11-23).
        if (CharacterChoices.Ask(data["name"]?.ToString() ?? "The character", follower, marryable, familyRole,
                "Nothing was written. Ask the player, then export again with them set.", askFamily: true, family: family,
                current: (InFaction("Skyrim.esm|05C84D"), InFaction("Skyrim.esm|019809")), roleMarryable: roleMarryable) is { } ask)
        {
            // FEAT-312: the client's own form when it has one; the answers go back through the same checks (no second form).
            var form = await PlayerQuestions.AskWithForm(server, ask.FormMessage, ask.Questions, cancellationToken);
            if (form.Answers == null) return ask.ToReply(form.Note);
            return await ExportCharacter(refId, modName, author, outfit, form.Bool("follower") ?? follower, home, textureSize,
                form.Bool("family") ?? family, form.Bool("marryable") ?? marryable, dryRun, dialogue, behaviour, server: null, cancellationToken);
        }
        var isFollower = follower == true;
        var marry = marryable == true && !(familyRole != null && family == true && !roleMarryable);
        if (isFollower && data["voiceHasFollowerLines"]?.GetValue<bool>() == false)
            return new { error = $"{data["name"]}'s voice has no follower lines, so the recruit dialogue wouldn't appear in the exported mod. Make them a follower in the game first (MakeFollower, which gives them a voice that has them), then export." };
        if (marry && data["voiceHasMarriageLines"]?.GetValue<bool?>() == false)
            return new { error = $"{data["name"]}'s voice has no marriage proposal lines, so the Amulet of Mara talk wouldn't appear in the exported mod. Give them an even-toned voice in the game first (MakeFollower with voice), or export with marryable false." };
        if (family == true)
        {
            if (familyRole == null) return new { error = "This character has no Player Family role (SetFamilyRole gives one), so family can't be kept." };
            if (familyRank == null) return new { error = $"The role '{familyRole}' isn't in SkyLinkAI.esp's Player Family faction." };
        }
        else familyRank = null;
        var choices = (markers?["markers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        // The plugin ranks them: markers, then map markers, beds and seats, then doors (BUG-113).
        var homeRef = home?.Trim() ?? choices.FirstOrDefault()?["stableId"]?.ToString();
        if (homeRef == null) return new { error = "No lasting base game reference was found in this place to put the character at. Move it somewhere else (an inn, a town) and export again." };
        if (home != null && choices.All(m => m["stableId"]?.ToString() != homeRef)) return new { error = "home isn't one of homeChoices.", homeChoices = choices };

        var id = new string(modName.Where(char.IsLetterOrDigit).ToArray());
        if (id.Length == 0 || !char.IsLetter(id[0])) id = "Char" + id;
        var look = data["faceData"] as JsonObject;
        (byte, byte, byte)? Rgb(string key) => look?[key]?.ToString() is { Length: 7 } h ? (Convert.ToByte(h[1..3], 16), Convert.ToByte(h[3..5], 16), Convert.ToByte(h[5..7], 16)) : null;
        var records = new List<NewRecord>();
        List<(string, sbyte)> factions = [];
        if (isFollower) { factions.Add(("Skyrim.esm|0005C84D", 0)); factions.Add(("Skyrim.esm|0005C84E", -1)); }
        if (marry) factions.Add(("Skyrim.esm|00019809", 0));
        if (familyRank is int rank) factions.Add(("SkyLinkAI.esp|00000A00", (sbyte)rank));
        // BUG-114: an item with no model for the character's race shows nothing; it stays out of the outfit (and isn't a master).
        var wornForms = outfit == "worn" ? forms.Where(f => f["kind"]?.ToString() == "worn").ToList() : [];
        var noModel = wornForms.Where(f => f["noModelForRace"]?.GetValue<bool>() == true).Select(f => f["name"]?.ToString() ?? f["stableId"]?.ToString()).ToList();
        var worn = wornForms.Where(f => f["noModelForRace"]?.GetValue<bool>() != true).Select(f => f["stableId"]?.ToString()).OfType<string>().Distinct().ToList();
        var hair = Rgb("hairColor");
        records.Add(new NewNpc
        {
            EditorId = id, ObjectId = 0x800, Name = data["name"]?.ToString(), Female = data["sex"]?.ToString() == "female", Unique = true,
            Essential = data["essential"]?.GetValue<bool>() == true, Protected = isFollower || data["protected"]?.GetValue<bool>() == true,
            Race = One("race")!, Voice = One("voice"), Class = One("class"), CombatStyle = One("combat style"), Skin = One("skin"),
            Packages = [isFollower ? "Skyrim.esm|0x000956B8" : OwnPackage() ?? "Skyrim.esm|0x000956B8"], Factions = factions,
            HeadParts = forms.Where(f => f["kind"]?.ToString() == "head part").Select(f => f["stableId"]?.ToString()).OfType<string>().ToList(),
            HairColour = hair != null ? id + "HairColour" : null, HeadTexture = One("head texture set"), BodyTint = Rgb("bodyTint"),
            Outfit = worn.Count > 0 ? id + "Outfit" : null, LevelsWithPlayer = isFollower, Level = (ushort)Math.Clamp(data["level"]?.GetValue<int>() ?? 1, 1, 200),
            Aggression = (byte)(isFollower ? 1 : 0), Confidence = (byte)(isFollower ? 4 : 2), Assistance = (byte)(isFollower ? 2 : 0),
            Height = data["height"]?.GetValue<float>() is float tall && tall > 0.1f ? tall : 1f, Weight = look?["weight"]?.GetValue<float>() ?? 50f,
        });
        if (hair is { } hc) records.Add(new NewColour { EditorId = id + "HairColour", ObjectId = 0x801, Red = hc.Item1, Green = hc.Item2, Blue = hc.Item3 });
        if (worn.Count > 0) records.Add(new NewOutfit { EditorId = id + "Outfit", ObjectId = 0x802, Items = worn });
        // The recruit line asks for an ally: the relationship is written, as vanilla does for housecarls (an exported one had none).
        if (isFollower || marry || entry["family"]?.GetValue<string?>() != null)
            records.Add(new NewPlayerRelationship { EditorId = id + "PlayerRelationship", ObjectId = 0x804, Npc = id, Rank = 1 });
        // FEAT-295: the routine, as packages the Character alias runs, each place an alias of this quest at a lasting base game
        // reference near it (the home marker when home has none). DialogueFollower (priority 50) still wins while following.
        var behaviourNotes = new List<string>();
        var routinePackages = new List<NewPackage>();
        var placeAliases = new List<NewAlias>();
        if (behaviour != false && entry["behaviour"] is JsonObject routine && routine["plan"] is JsonObject plan)
        {
            var aliasFor = new Dictionary<int, uint>();
            var byRef = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { [homeRef] = 0 };
            foreach (var (placeIndex, key) in new[] { (Behaviour.Home, "home"), (Behaviour.Work, "work"), (Behaviour.Guard, "guard") })
            {
                if (routine["places"]?[key] is not JsonObject at) continue;
                var lasting = at["lasting"]?["stableId"]?.ToString();
                if (lasting == null && placeIndex == Behaviour.Home) { aliasFor[placeIndex] = 0; continue; }
                if (lasting == null) continue;
                if (!byRef.TryGetValue(lasting, out var alias))
                {
                    alias = (uint)(2 + placeAliases.Count);
                    byRef[lasting] = alias;
                    placeAliases.Add(new NewAlias(alias, char.ToUpperInvariant(key[0]) + key[1..] + "Place", Forced: lasting, Flags: 0x2));
                }
                aliasFor[placeIndex] = alias;
            }
            if (aliasFor.TryGetValue(Behaviour.Home, out var homeAlias)) aliasFor[Behaviour.Sleep] = homeAlias;
            routinePackages = Behaviour.ExportPackages(id, id + "Home", plan, aliasFor, behaviourNotes);
            records.AddRange(routinePackages);
        }
        else if (behaviour == true) return new { error = $"{data["name"]} has no routine (SetCharacterBehaviour gives one)." };
        // Starts with the game and keeps running: the character is made once, at the marker.
        records.Add(new NewQuest
        {
            EditorId = id + "Home", ObjectId = 0x803, StartGameEnabled = true, RunOnce = true, Priority = 10,
            Aliases = [new NewAlias(0, "Home", Forced: homeRef), new NewAlias(1, "Character", Create: id, CreateAt: 0, Packages: routinePackages.Select(p => p.EditorId).ToList()), .. placeAliases],
        });
        // FEAT-294: the approved lines as the character's own dialogue.
        List<VoiceLine> voiceLines = [];
        string? talkQuest = null;
        var approvedLines = new List<JsonObject>();
        JsonObject? lineEntry = null;
        try { lineEntry = DialogueStore.Existing(slot.GetValue<int>(), refId); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { return new { error = "dialogue.json couldn't be read: " + ex.Message }; }
        if (lineEntry != null) approvedLines = DialogueStore.Lines(lineEntry).Where(l => l["approved"]?.GetValue<bool>() == true).ToList();
        var voiceType = forms.FirstOrDefault(f => f["kind"]?.ToString() == "voice")?["editorId"]?.ToString();
        if (dialogue == true && approvedLines.Count == 0) return new { error = $"{data["name"]} has no approved lines (WriteCharacterLine, then AuditionCharacterLine to approve)." };
        if (dialogue != false && approvedLines.Count > 0)
        {
            if (voiceType == null) return new { error = "The character's voice type has no editor ID, so the voice files' folder can't be named. Export with dialogue false, or give them a game voice (MakeFollower voice)." };
            try
            {
                var (talkRecords, voice, quest) = DialogueExport.Build(id, id, approvedLines);
                records.AddRange(talkRecords);
                voiceLines = voice;
                talkQuest = quest;
            }
            catch (ArgumentException ex) { return new { error = "A line can't be written: " + ex.Message }; }
        }

        var plugin = modName + ".esp";
        BuiltPlugin built;
        NewPlugin spec;
        try
        {
            LoadOrderState? lo = null;
            try { lo = LoadOrder.Read(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            int? Position(string m) { var b = Array.FindIndex(LoadOrder.BaseMasters, x => x.Equals(m, StringComparison.OrdinalIgnoreCase)); return b >= 0 ? b : lo?.IndexOf(m); }
            spec = new NewPlugin { Name = plugin, Author = author ?? "", Description = $"{data["name"]}, made with SkyLink AI.", Light = true, Masters = ["Skyrim.esm"], Records = records };
            built = PluginWriter.Build(spec, Position, reference => GameRecords.Read(reference, type: "PACK"));
        }
        catch (ArgumentException ex) { return new { error = ex.Message }; }
        if (family != true && built.Masters.Any(m => m.Equals("SkyLinkAI.esp", StringComparison.OrdinalIgnoreCase)))
            return new { error = "Something in this character still depends on SkyLinkAI.esp, so it wouldn't stand alone. Nothing was written.", masters = built.Masters };

        const string objectId = "00000800";
        byte[] mesh, tint;
        try
        {
            mesh = NifTextures.Replace(File.ReadAllBytes(face.mesh), p => p.Contains(@"facetint\", StringComparison.OrdinalIgnoreCase)
                ? $@"data\textures\actors\character\facegendata\facetint\{plugin}\{objectId}.dds" : null).Bytes;
            tint = TintTexture.Shrink(File.ReadAllBytes(face.tint), textureSize);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return new { error = "The face files couldn't be read: " + ex.Message }; }

        var requirements = JsonSerializer.SerializeToNode(await Task.Run(() => Requirements(data!))) as JsonObject ?? new JsonObject();
        if (outfit == "none") requirements["optional"] = new JsonArray();
        // A mod whose plugin is a master has to be there, worn or not.
        if (requirements["optional"] is JsonArray optional && requirements["required"] is JsonArray needed)
            foreach (var m in optional.OfType<JsonObject>().Where(m => (m["plugins"] as JsonArray ?? []).Any(p => built.Masters.Contains(p?.ToString() ?? "", StringComparer.OrdinalIgnoreCase))).ToList())
            {
                optional.Remove(m);
                needed.Add(m);
            }
        if (family == true && requirements["required"] is JsonArray required)
            required.Add(new JsonObject
            {
                ["mod"] = "SkyLink AI", ["nexusId"] = 175682, ["link"] = "https://www.nexusmods.com/skyrimspecialedition/mods/175682",
                ["plugins"] = new JsonArray("SkyLinkAI.esp"), ["why"] = new JsonArray($"the Player Family faction ({familyRole})"),
            });
        var embedded = EmbeddedMeshes(mesh, forms);
        var folder = Path.Combine(SkyLinkSettings.Folder, "Build", modName);
        var files = new Dictionary<string, byte[]>
        {
            [plugin] = built.Bytes,
            [$@"meshes\actors\character\facegendata\facegeom\{plugin}\{objectId}.nif"] = mesh,
            [$@"textures\actors\character\facegendata\facetint\{plugin}\{objectId}.dds"] = tint,
        };
        // FEAT-294: a voice file for every response, where the game looks for it: the spoken clip, made now if speech is set up and it
        // wasn't auditioned with speech, else a silent one the length of the words (the subtitle stays up that long).
        var (spoken, silent) = (0, 0);
        string? speechNote = null;
        if (talkQuest != null)
        {
            var (speechReady, speechWhy) = DialogueVoice.Check();
            var ttsVoice = lineEntry?["ttsVoice"]?.ToString() ?? Voice.CharacterVoices.VoiceOf(refId);   // FEAT-293: the voice chosen with SetElevenLabsVoice
            var linesChanged = false;
            foreach (var v in voiceLines)
            {
                var formId = built.Assigned.First(a => a.EditorId.Equals(v.InfoKey, StringComparison.OrdinalIgnoreCase)).FormId;
                var path = PluginWriter.VoicePath(plugin, voiceType!, talkQuest, v.TopicEditorId, formId, v.Response);
                var clip = DialogueStore.Clip(v.Line, v.Index, v.Text);
                if (clip == null && !dryRun && speechReady && ttsVoice != null)
                {
                    try
                    {
                        var folder2 = DialogueStore.ClipFolder(slot.GetValue<int>());
                        Directory.CreateDirectory(folder2);
                        var (made, why) = await DialogueVoice.Synth!.SynthesizeAsync(v.Text, ttsVoice, folder2, CancellationToken.None);
                        if (made != null)
                        {
                            var clips = v.Line["clips"] as JsonArray ?? [];
                            v.Line["clips"] = clips;
                            clips.Add(new JsonObject { ["index"] = v.Index, ["text"] = v.Text, ["wav"] = made.WavPath, ["lip"] = made.LipPath, ["seconds"] = made.Seconds });
                            clip = DialogueStore.Clip(v.Line, v.Index, v.Text);
                            linesChanged = true;
                        }
                        else speechNote = "Some lines were left silent: " + why;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or UnauthorizedAccessException or TaskCanceledException)
                    {
                        speechNote = "Some lines were left silent: " + ex.Message;
                    }
                }
                try
                {
                    if (clip != null)
                    {
                        files[path + ".wav"] = File.ReadAllBytes(clip["wav"]!.ToString());
                        if (clip["lip"]?.ToString() is string lip && File.Exists(lip)) files[path + ".lip"] = File.ReadAllBytes(lip);
                        spoken++;
                        continue;
                    }
                }
                catch (IOException ex) { speechNote = $"A clip couldn't be read ({ex.Message}); that response is silent."; }
                files[path + ".wav"] = DialogueVoice.SilentWav(DialogueVoice.SecondsFor(v.Text));
                silent++;
            }
            if (linesChanged && lineEntry != null && SaveLines(slot.GetValue<int>(), lineEntry) is string unsaved) speechNote = unsaved;
            if (silent > 0 && speechNote == null) speechNote = speechReady ? (ttsVoice == null ? "No speech voice chosen (AuditionCharacterLine ttsVoice), so lines are silent." : dryRun ? "Lines not spoken yet are made when it is written." : null) : speechWhy;
            // Start-game-enabled quests with dialogue need the plugin's SEQ file, or the lines can be missing on a save that had no mod before.
            files[$@"seq\{Path.GetFileNameWithoutExtension(plugin)}.seq"] = PluginWriter.SeqFile(spec, built);
        }
        files[$"{modName} README.txt"] = Encoding.UTF8.GetBytes(Readme(modName, data, built, requirements, embedded, worn.Count, isFollower, family == true ? familyRole : null,
            talkQuest == null ? null : approvedLines, routinePackages.Count));
        if (!dryRun)
        {
            try
            {
                foreach (var (rel, bytes) in files)
                {
                    var target = Path.Combine(folder, "Data", rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllBytes(target, bytes);
                }
                var zip = Path.Combine(folder, modName + ".zip");
                if (File.Exists(zip)) File.Delete(zip);
                using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
                foreach (var (rel, bytes) in files)
                {
                    using var s = archive.CreateEntry(rel.Replace('\\', '/'), CompressionLevel.Optimal).Open();
                    s.Write(bytes);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new { error = "Couldn't write the mod: " + ex.Message }; }
        }
        if (!dryRun)
        {
            // FEAT-301: the slot record says which mod the character became.
            var copy = entry.DeepClone().AsObject();
            copy["exported"] = new JsonObject { ["mod"] = modName, ["zip"] = Path.Combine(folder, modName + ".zip"), ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") };
            SlotRegistry.Reserve(slot.GetValue<int>(), copy);
        }
        return new
        {
            dryRun, character = data["name"]?.ToString(), plugin, masters = built.Masters, light = (built.Flags & 0x200) != 0,
            follower = isFollower, marryable = marry, family = family == true ? $"{familyRole} (rank {familyRank}, needs SkyLink AI)" : null, outfitItems = worn.Count,
            dialogue = talkQuest == null ? (approvedLines.Count == 0 ? "none (no approved lines)" : "left out") : (object)new
            {
                lines = approvedLines.Count, responses = voiceLines.Count, spoken, silent, voiceFolder = $@"sound\voice\{plugin}\{voiceType}", speech = speechNote,
                voiceFilesKb = files.Where(f => f.Key.StartsWith(@"sound\", StringComparison.OrdinalIgnoreCase)).Sum(f => (long)f.Value.Length) / 1024,
                notApproved = lineEntry == null ? 0 : DialogueStore.Lines(lineEntry).Count(l => l["approved"]?.GetValue<bool>() != true),
            },
            routine = routinePackages.Count == 0 ? null : new { packages = routinePackages.Select(p => p.EditorId), places = placeAliases.Select(a => a.Name), left = behaviourNotes },
            leftOutOfOutfit = noModel.Count > 0 ? new { items = noModel, why = "No model for this character's race and sex: worn, but nothing shows." } : null,
            placedAt = new
            {
                place = choices.FirstOrDefault(m => m["stableId"]?.ToString() == homeRef)?["place"]?.ToString() ?? markers?["cell"]?.ToString(),
                reference = homeRef, what = choices.FirstOrDefault(m => m["stableId"]?.ToString() == homeRef)?["what"]?.ToString(),
            },
            homeChoices = choices.Take(6),
            // The voice files are counted under dialogue, not listed one by one.
            files = files.Where(f => !f.Key.StartsWith(@"sound\", StringComparison.OrdinalIgnoreCase)).Select(f => new { file = f.Key, kb = f.Value.Length / 1024 }),
            zip = dryRun ? null : Path.Combine(folder, modName + ".zip"),
            requirements,
            meshesInTheFaceFile = embedded,
            sharing = "Before sharing it (Nexus included): the face file contains other authors' meshes (meshesInTheFaceFile), so check each mod's permissions and credit them; list the required mods. For your own game no permission is needed.",
            next = dryRun ? "dryRun: false writes it to SkyLink's Build folder." : "Install the zip with the mod manager, start the game, load a save: the character appears at its place. Remove the spawned one (RemoveSpawnedNpc) so there aren't two.",
        };
    }

    /// <summary>Head parts of other mods whose meshes are inside the face file (hair, brows, eyes...).</summary>
    private static List<object> EmbeddedMeshes(byte[] mesh, List<JsonObject> forms)
    {
        var nif = NifDocument.Read(mesh);
        var names = Enumerable.Range(0, nif.Blocks.Count).Where(b => nif.IsShape(b) && nif.Lighting(b) != null).Select(nif.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return forms.Where(f => f["kind"]?.ToString() == "head part" && names.Contains(f["editorId"]?.ToString() ?? ""))
            .Where(f => !BaseGame.Contains(f["plugin"]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase))
            .Select(f => (object)new { part = f["editorId"]?.ToString(), plugin = f["plugin"]?.ToString() }).ToList();
    }

    private static string Readme(string modName, JsonNode data, BuiltPlugin built, JsonObject requirements, List<object> embedded, int wornItems, bool isFollower, string? familyRole,
        List<JsonObject>? lines, int routinePackages)
    {
        var t = new StringBuilder();
        t.AppendLine(modName).AppendLine(new string('=', modName.Length)).AppendLine();
        t.AppendLine(familyRole == null
            ? $"{data["name"]}: a standalone character{(isFollower ? " and follower" : "")} made with SkyLink AI. Neither SkyLink AI nor RaceMenu is needed to use it."
            : $"{data["name"]}: the player's {familyRole.ToLowerInvariant()}{(isFollower ? " and follower" : "")}, made with SkyLink AI. SkyLink AI must be installed: " +
              "the Player Family faction is in its plugin, SkyLinkAI.esp. RaceMenu isn't needed.").AppendLine();
        t.AppendLine("Required plugins (masters): " + string.Join(", ", built.Masters)).AppendLine();
        void List(string title, string key)
        {
            if (requirements[key] is not JsonArray { Count: > 0 } all) return;
            // What the export left out (made for another race) isn't in the mod, so it isn't listed.
            static IEnumerable<string?> Kept(JsonObject m) => (m["why"] as JsonArray ?? []).Select(w => w?.ToString()).Where(w => w?.Contains("left out of an export") != true);
            var mods = all.OfType<JsonObject>().Where(m => Kept(m).Any()).ToList();
            if (mods.Count == 0) return;
            t.AppendLine(title);
            foreach (var m in mods)
                t.AppendLine($"- {m["mod"]}{(m["link"] is JsonNode link ? " " + link : "")}: {string.Join("; ", Kept(m).Take(3))}");
            t.AppendLine();
        }
        List("Needed mods:", "required");
        if (wornItems > 0) List("Worn items and textures (optional unless listed as a master):", "optional");
        if (embedded.Count > 0)
        {
            t.AppendLine("The face file contains meshes from these mods. Check their permissions and credit their authors before sharing:");
            foreach (var p in embedded.Select(e => JsonSerializer.SerializeToNode(e)).OfType<JsonObject>().Select(e => e["plugin"]?.ToString()).Distinct()) t.AppendLine("- " + p);
            t.AppendLine();
        }
        if (lines is { Count: > 0 })
        {
            t.AppendLine($"Dialogue: {lines.Count(l => l["kind"]?.ToString() == "greeting")} greetings, {lines.Count(l => l["kind"]?.ToString() == "topic")} topics and " +
                         $"{lines.Count(l => l["kind"]?.ToString() == "idle")} idle lines of their own (Sound\\Voice\\{modName}.esp, Seq\\{modName}.seq).");
            t.AppendLine();
        }
        if (routinePackages > 0) t.AppendLine($"A daily routine of {routinePackages} AI packages (it pauses while they follow the player).").AppendLine();
        t.AppendLine("Install with a mod manager. The character appears at their place the next time a save is loaded with the plugin on.");
        return t.ToString();
    }
}
