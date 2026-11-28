using SkyrimMCP.Characters;
using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SkyrimMCP.Face;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-122 / INFRA-024 (1.6, batch A): spawn a new character next to the player. The NPC base is a runtime copy of a
/// plain NPC of the chosen race and sex; its face is either that template's (it has FaceGen files, so no dark face) or the
/// player's current face through RaceMenu's CharGen (SaveCharacter, then LoadCharacter onto the NPC), which is how a face
/// built with the face builder becomes an NPC. Runtime forms aren't kept by saves: without SkyLink's NPC slot plugin a
/// spawn is a preview for this session, and the lasting result is the player's own plugin (FEAT-283).
/// </summary>
public partial class CharacterTools
{
    // refId -> preset, so removing a spawned NPC removes the face files made for it. Kept in a file: the spike's server restarted
    // between calls and left the files behind.
    private static string SpawnFile => Path.Combine(SkyLinkSettings.Folder, "spawned_npcs.json");

    private static JsonObject LoadSpawns()
    {
        try { return File.Exists(SpawnFile) ? JsonNode.Parse(File.ReadAllText(SpawnFile)) as JsonObject ?? new JsonObject() : new JsonObject(); }
        catch (Exception) { return new JsonObject(); }
    }

    private static void SaveSpawns(JsonObject spawns)
    {
        try { Directory.CreateDirectory(SkyLinkSettings.Folder); File.WriteAllText(SpawnFile, spawns.ToJsonString()); } catch (Exception) { }
    }

    /// <summary>
    /// Exports the player's head where LoadCharacter looks for the tint, Textures\CharGen\Exported\<name>.dds (and .nif), by giving
    /// ExportHead a name that leads there from its own CharGen folder. The game writes the files itself, so under MO2 they land in
    /// overwrite AND the running game sees them: a copy SkyLink made there was invisible to the game until a restart, and the face
    /// showed purple (BUG-106, 2026-11-23). Null when done, else what went wrong.
    /// </summary>
    private async Task<string?> ExportTintFor(string preset)
    {
        foreach (var file in ExportedFiles(preset)) { TryDelete(file.dds); TryDelete(file.nif); }   // never take an old export
        await RaceMenu.Papyrus("CharGen", "ExportHead", @"..\..\..\Textures\CharGen\Exported\" + preset);
        long last = -1;
        for (var i = 0; i < 60; i++)
        {
            foreach (var (dds, _) in ExportedFiles(preset))
            {
                if (!File.Exists(dds)) continue;
                var size = new FileInfo(dds).Length;
                if (size > 128 && size == last)
                {
                    // No skin-tone layers on the player: a flat grey tint. The skin colour instead, as the game's own tints are.
                    var bytes = await File.ReadAllBytesAsync(dds);
                    if (Face.TintTexture.IsFlat(bytes))
                    {
                        try
                        {
                            var skin = (await _pipe.SendRequestAsync("head_materials", new JsonObject { ["refId"] = "00000014" }))?["bodyTint"]?.ToString();
                            if (skin != null) await File.WriteAllBytesAsync(dds, Face.TintTexture.Fill(bytes, skin));
                        }
                        catch (McpException) { }   // left grey: still a face, not a purple one
                    }
                    // Kept until SpawnNpc has used them: ExportedHead reads both and deletes the mesh; LoadCharacter needs the tint.
                    return null;
                }
                last = size;
            }
            await Task.Delay(250);
        }
        return "RaceMenu's ExportHead didn't write the skin texture (Textures\\CharGen\\Exported\\" + preset + ".dds) within 15 s, so the face would turn purple. Nothing was spawned.";
    }

    /// <summary>Where an export of this name lands, in each folder the game's Data may be (MO2's overwrite among them).</summary>
    private static IEnumerable<(string dds, string nif)> ExportedFiles(string preset) =>
        SkyLinkSettings.ConfigFolders().Select(plugins =>
        {
            var dds = Path.Combine(Path.GetFullPath(Path.Combine(plugins, "..", "..")), "Textures", "CharGen", "Exported", preset + ".dds");
            return (dds, Path.ChangeExtension(dds, ".nif"));
        });

    private static void TryDelete(string path) { try { File.Delete(path); } catch (Exception) { } }

    [McpServerTool]
    [Description("Spawn a new NPC next to the player (FEAT-122, 1.6). name: what the game calls them. race: the name the game shows (Nord, High Elf...), editor ID or form ID " +
        "(default the template's, or the player's); female: true or false (likewise); template: an NPC to copy stats, " +
        "outfit and voice from (default: a plain NPC of that race and sex). face: 'template' (the template's own face, works " +
        "everywhere) or 'player' (the player's current face, e.g. one built with the face builder; needs RaceMenu). " +
        "essential: can't be killed. The character stays around where it stands and belongs to no faction; keepSchedule true keeps " +
        "the template's daily schedule, job, factions and temper (a court wizard walks home). voice: a voice type's editor ID or form ID (e.g. " +
        "FemaleYoungEager; SearchForms type voicetype lists them), default the template's. face 'player' also copies the player's OBody " +
        "preset. outfit: 'template' or 'player' (copies of what the player wears; default with face 'player'). marryable: can be " +
        "asked to marry, adults only. family: a role in the Player Family faction (Father, Mother, Brother, Sister, Cousin...; SetFamilyRole " +
        "without a role lists them), any race, adults only, marryable only in a role that allows it (step-siblings; family_roles says). resemblance 0-1 (needs RaceMenu and face 'template'; " +
        "default by role: twin 0.85, parents, children and siblings 0.5, grandparents 0.35, aunts, uncles 0.3, cousins 0.2, step and in-law family 0; else 0): how much the " +
        "face and hair colour take after the player's, in any race or sex. age: young, adult or old, picks a template that looks it (old: an elder's " +
        "complexion and grey hair; a family role suggests one: grandparents old, parents, aunts and uncles adult, children young). Each new character " +
        "gets a template no other of the player's characters was made from, when the race has one. follower: can be recruited with the game's own dialogue (give it a voice " +
        "that has follower lines, such as FemaleYoungEager, FemaleEvenToned or MaleEvenToned; without one it gets the even-toned voice). With SkyLinkAI.esp (25 slots of each race and sex) the character is kept by saves. With no free slot (or no SkyLinkAI.esp) nothing is " +
        "spawned unless preview is true: a PREVIEW is a runtime NPC for this session only, and a save made while one is in a loaded cell (even " +
        "after RemoveSpawnedNpc) can crash on load. Tell the player not to save until it's removed and they've left the area. Remove it with RemoveSpawnedNpc. " +
        "ASK THE PLAYER whether it should be a follower and (unless its family role rules marriage out) whether it can be married, " +
        "then pass follower and marryable: left out, nothing is spawned and the questions come back (with options for a question card; a client with MCP forms asks the player directly). home: where it lives (asked too): 'here', " +
        "'family', one of the player's houses or a SkyLink home (SetHome lists them); a relative's first home becomes the family home. attraction: who the character is attracted " +
        "to (women, men, everyone, no one, or 'mods decide'), asked only when a mod that keeps it is installed (ORomance, OSL Aroused); the " +
        "questions say so. Same-sex marriage needs nothing: the game lets anyone marry anyone. dryRun (default true) says what would be spawned.")]
    public async Task<object> SpawnNpc(string name, string? race = null, bool? female = null, string? template = null,
        string face = "template", bool essential = false, bool keepSchedule = false, string? voice = null, string? outfit = null, bool? marryable = null, string? family = null, double? resemblance = null, bool? follower = null, string? attraction = null, string? home = null, bool dryRun = true, bool preview = false, string? age = null,
        McpServer? server = null, CancellationToken cancellationToken = default)
    {
        face = face.Trim().ToLowerInvariant();
        if (face is not ("template" or "player")) return new { error = "face must be 'template' or 'player'" };
        if (string.IsNullOrWhiteSpace(name)) return new { error = "name is required" };
        var ageAsked = FamilyAges.Normal(age);
        if (!string.IsNullOrWhiteSpace(age) && ageAsked == null) return new { error = "age must be young, adult or old" };
        if (await SafetyBlock("move") is string blocked) return new { error = "Not now: " + blocked };
        if (face == "player" && await RaceMenu.RaceMenuOpenError() is string open) return new { error = open };
        var likenessNote = face == "player" && resemblance > 0 ? "resemblance isn't used with face 'player': it is the player's face" : null;
        var dress = string.IsNullOrWhiteSpace(outfit) ? face : outfit.Trim().ToLowerInvariant();
        if (dress is not ("template" or "player")) return new { error = "outfit must be 'template' or 'player'" };

        // A role such as Sister says the sex; the plugin checks it against the character's.
        string? familyRole = null;
        var roleMarryable = false;
        if (!string.IsNullOrWhiteSpace(family))
        {
            JsonNode? roles;
            try { roles = await _pipe.SendRequestAsync("family_roles"); }
            catch (McpException ex) { return new { error = ex.Message }; }
            var match = (roles?["roles"] as JsonArray ?? []).FirstOrDefault(r => string.Equals(r?["role"]?.ToString(), family.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null) return new { error = $"No family role called '{family}'.", roles = (roles?["roles"] as JsonArray ?? []).Select(r => r?["role"]?.ToString()) };
            familyRole = match["role"]!.ToString();
            if (match["sex"]?.ToString() is string roleSex)
            {
                if (female is bool asked && asked != (roleSex == "female")) return new { error = $"{familyRole} is a {roleSex} role." };
                female = roleSex == "female";
            }
            roleMarryable = match["marryable"]?.GetValue<bool>() == true;
            // BUG-120: asked for as marryable in a blood role, it was quietly made not marryable.
            if (!roleMarryable && marryable == true)
                return new { error = $"A {familyRole} is kin by blood, so can't be married (only step roles can). Nothing was spawned: ask again with marryable false, or a step role." };
            if (!roleMarryable) marryable = false;
        }
        // FEAT-313: the role suggests an age and how much the relative takes after the player (step and in-law family: not at all).
        var ageChoice = ageAsked ?? FamilyAges.AgeFor(familyRole);
        var likeness = face == "player" ? 0f : (float)Math.Clamp(resemblance ?? FamilyAges.ResemblanceFor(familyRole), 0, 1);
        if (!string.IsNullOrWhiteSpace(template) && ageAsked != null) likenessNote = (likenessNote + " age isn't used with a named template: the template is the look.").Trim();

        // BUG-119: the dry run echoed any race text; the race is checked before anything else now.
        string? raceName = null;
        if (!string.IsNullOrWhiteSpace(race))
        {
            JsonNode? found;
            try { found = await _pipe.SendRequestAsync("resolve_race", new JsonObject { ["race"] = race.Trim() }); }
            catch (McpException ex) { return new { error = ex.Message }; }
            if (found?["error"] != null) return DeserializeResponse(found);
            raceName = found?["name"]?.ToString();
        }
        // BUG-123: a named voice without follower lines kept, and the follower couldn't be recruited. The two answers conflict: ask.
        if (!string.IsNullOrWhiteSpace(voice))
        {
            JsonNode? info;
            try { info = await _pipe.SendRequestAsync("voice_info", new JsonObject { ["voice"] = voice.Trim() }); }
            catch (McpException ex) { return new { error = ex.Message }; }
            if (info?["error"] != null) return DeserializeResponse(info);
            var lacks = new List<string>();
            if (follower == true && info?["followerLines"]?.GetValue<bool?>() == false) lacks.Add("follower lines (the recruit dialogue)");
            if (marryable == true && info?["marriageLines"]?.GetValue<bool?>() == false) lacks.Add("marriage proposal lines");
            if (lacks.Count > 0)
                return new
                {
                    error = $"The voice {info!["voice"]} has no {string.Join(" or ", lacks)}, so that part wouldn't work. Nothing was spawned: ask the player for another voice " +
                            "(the even-toned voices have both), or leave voice out and SkyLink picks one that has them.",
                };
        }

        // Every new character: the player says whether it follows and whether it can be married (Cory, 2026-11-23).
        if (CharacterChoices.Attraction(attraction) is { } badAttraction) return new { error = badAttraction };
        var attractionMods = await AttractionModNames();
        var (homeChoices, homeCharacter, _) = await HomeChoices();
        if (CharacterChoices.Ask(name.Trim(), follower, marryable, roleMarryable ? null : familyRole, "Nothing was spawned. Ask the player, then call again with them set.",
            attractionMods: attractionMods, attraction: attraction, homeOptions: HomeOptionNames(homeChoices, homeCharacter), home: home,
            firstFamilyHome: familyRole != null && FamilyHomeHere(homeChoices, homeCharacter) == null) is { } ask)
        {
            // FEAT-312: the client's own form when it has one; the answers go back through the same checks (no second form).
            var form = await PlayerQuestions.AskWithForm(server, ask.FormMessage, ask.Questions, cancellationToken);
            if (form.Answers == null) return ask.ToReply(form.Note);
            return await SpawnNpc(name, race, female, template, face, essential, keepSchedule, voice, outfit, form.Bool("marryable") ?? marryable,
                family, resemblance, form.Bool("follower") ?? follower, form.Text("attraction") ?? attraction, form.Text("home") ?? home, dryRun, preview, age,
                server: null, cancellationToken);
        }
        if (home != null && !home.Trim().StartsWith("here", StringComparison.OrdinalIgnoreCase) && ResolveHome(home, homeChoices, homeCharacter) == null)
            return new { error = $"No home called {home}.", choices = HomeOptionNames(homeChoices, homeCharacter) };

        if (dryRun)
            return new
            {
                dryRun = true,
                name,
                family = familyRole,
                resemblance = likeness,
                age = string.IsNullOrWhiteSpace(template) ? ageChoice ?? "any (the player's generation preferred)" : "the named template's",
                race = raceName ?? (template != null ? "the template's race" : "the player's race"),
                sex = female is bool f ? (f ? "female" : "male") : template != null ? "the template's sex" : "the player's sex",
                template = template ?? "a plain NPC of that race and sex",
                face = face == "player" ? "the player's current face (RaceMenu CharGen)" : "the template's own face",
                follower,
                marryable,
                attraction = attractionMods.Count == 0 ? null : attraction,
                note = "Pass dryRun: false to spawn. It takes a free SkyLinkAI.esp slot and is kept by saves; with none free nothing is spawned (unless preview).",
            };

        // The face files first: if the export fails nothing has been spawned. SaveCharacter writes the preset (.jslot) but, seen
        // on Steam, no tint texture, and a missing tint shows purple; ExportHead does write it (with the head's mesh).
        var presetName = "SkyLink_" + new string(name.Trim().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        if (face == "player")
        {
            await RaceMenu.Papyrus("CharGen", "SaveCharacter", presetName);
            if (await ExportTintFor(presetName) is string tintError) return new { error = tintError };
        }

        var p = new JsonObject { ["name"] = name.Trim(), ["face"] = face, ["essential"] = essential, ["keepSchedule"] = keepSchedule, ["marryable"] = marryable == true };
        if (!string.IsNullOrWhiteSpace(race)) p["race"] = race.Trim();
        if (female is bool sex) p["female"] = sex;
        if (!string.IsNullOrWhiteSpace(template)) p["template"] = template.Trim();
        p["allowPreview"] = preview;
        if (string.IsNullOrWhiteSpace(template))
        {
            // FEAT-313: a template that looks the age, and not one another of this player's characters was made from (one face twice).
            if (ageChoice != null) p["age"] = ageChoice;
            p["avoidTemplates"] = new JsonArray((await UsedTemplates()).Select(t => (JsonNode)t).ToArray());
            p["seed"] = Random.Shared.Next(1, int.MaxValue);
        }
        p["avoidSlots"] = new JsonArray(SlotRegistry.Reserved().Select(i => (JsonNode)i).ToArray());
        // FEAT-305: a slot whose face files the game listed at start shows the new face at once.
        p["preferSlots"] = new JsonArray(SlotRegistry.KnownFreeSlots().Select(i => (JsonNode)i).ToArray());
        JsonNode? spawned;
        try { spawned = await _pipe.SendRequestAsync("spawn_npc", p); }
        catch (McpException ex)
        {
            // The plugin's refusals come as exceptions: the exported head's files would be left behind.
            if (face == "player") ExportedHead(presetName);
            if (SlotsFull.Match(ex.Message) is { Success: true } full)
                return await SlotsFullReply(name.Trim(), int.Parse(full.Groups[1].Value), int.Parse(full.Groups[2].Value), full.Groups[3].Value);
            return new { error = ex.Message };
        }
        if (spawned?["error"] != null)
        {
            if (face == "player") ExportedHead(presetName);   // the exported head's files aren't needed
            return DeserializeResponse(spawned);
        }
        var refId = spawned?["refId"]?.ToString();

        object? voiceResult = null;
        if (!string.IsNullOrWhiteSpace(voice) && refId != null)
        {
            try
            {
                var set = await _pipe.SendRequestAsync("set_npc_voice", new JsonObject { ["refId"] = refId, ["voice"] = voice.Trim() });
                voiceResult = DeserializeResponse(set);
                if (set?["voiceStableId"] is JsonNode stable && spawned?["faceData"] is JsonObject fd) fd["voice"] = stable.DeepClone();
            }
            catch (McpException ex) { voiceResult = new { error = ex.Message, note = "Spawned with the template's voice." }; }
        }

        object? faceResult = null;
        if (face == "player" && refId != null)
        {
            try
            {
                var loaded = await RaceMenu.Papyrus("CharGen", "LoadCharacter", refId, spawned?["race"]?.ToString(), presetName);
                // The 3D is rebuilt from the changed base: off, then on again a moment later.
                await _pipe.SendRequestAsync("set_spawned_npc_enabled", new JsonObject { ["refId"] = refId, ["enable"] = false });
                await Task.Delay(1500);
                await _pipe.SendRequestAsync("set_spawned_npc_enabled", new JsonObject { ["refId"] = refId, ["enable"] = true });
                var spawns = LoadSpawns();
                spawns[refId] = presetName;
                SaveSpawns(spawns);
                // The player's body shape, when OBody is installed (its script function isn't there otherwise).
                string? body = null;
                try
                {
                    body = (await RaceMenu.Papyrus("OBodyNative", "GetPresetAssignedToActor", "00000014"))?.ToString();
                    if (!string.IsNullOrEmpty(body)) await RaceMenu.Papyrus("OBodyNative", "ApplyPresetByName", refId, body);
                }
                catch (McpException) { body = null; }
                faceResult = new { bodyPreset = string.IsNullOrEmpty(body) ? "none (OBody isn't installed, or gave none)" : body, preset = presetName, loaded = loaded?.ToString(), hairColor = "the player's", bodyTone = "the player's" };
            }
            catch (McpException ex) { faceResult = new { error = ex.Message, note = "The NPC was spawned, but its face may be wrong." }; }
        }

        object? familyResult = null;
        if (familyRole != null && refId != null)
        {
            try { familyResult = (await SetFamily(refId, familyRole)).Reply; }
            catch (McpException ex) { familyResult = new { error = ex.Message, note = "Spawned, but not in the family." }; }
        }

        object? followerResult = null;
        if (follower == true && refId != null)
        {
            try { followerResult = (await SetFollower(refId, true, chooseVoice: string.IsNullOrWhiteSpace(voice), spawned)).Reply; }
            catch (McpException ex) { followerResult = new { error = ex.Message, note = "Spawned, but not as a follower." }; }
        }

        // BUG-128 (GOG, 2026-11-25): the proposal needs the character to like the player (Friend or better); a follower is an ally
        // already, anyone else marryable started as an acquaintance and had no proposal line.
        string? friendNote = null;
        if (marryable == true && follower != true && familyRole == null && refId != null && await SetRelationshipToPlayer(refId, 1) is string notFriend)
            friendNote = "The relationship rank (Friend, which the proposal needs) wasn't set: " + notFriend;
        // BUG-129: on a game that never met Maramal (a direct-cell start) no proposal line shows until The Bonds of Matrimony has
        // started; say so rather than set the quest.
        string? marriageQuestNote = null;
        if (marryable == true && refId != null)
        {
            try
            {
                var stage = await _pipe.SendRequestAsync("execute_command", new JsonObject { ["command"] = "GetStage 00074793" });
                if (System.Text.RegularExpressions.Regex.Match(stage?["output"]?.ToString() ?? "", @">>\s*([0-9.]+)") is { Success: true } sm &&
                    double.TryParse(sm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var st) && st < 10)
                    marriageQuestNote = "No one can be proposed to yet in this game: The Bonds of Matrimony hasn't started. Maramal in Riften's Temple of Mara (or The Bee and Barb early on) starts it.";
            }
            catch (McpException) { }
        }

        // The proposal only shows for voices in the game's marriage voice lists (GOG, 2026-11-23): one without them gets the even-toned
        // voice when none was asked for (it has follower lines too), else a note.
        string? marriageVoice = null;
        if (marryable == true && refId != null)
        {
            try
            {
                var forms = await _pipe.SendRequestAsync("character_forms", new JsonObject { ["refId"] = refId });
                if (forms?["voiceHasMarriageLines"]?.GetValue<bool?>() == false)
                {
                    if (string.IsNullOrWhiteSpace(voice))
                    {
                        var isFemale = spawned?["female"]?.GetValue<bool>() ?? false;
                        var changed = await _pipe.SendRequestAsync("set_npc_voice", new JsonObject { ["refId"] = refId, ["voice"] = isFemale ? "00013ADD" : "00013AD2" });
                        if (changed?["voiceStableId"] is JsonNode stable && spawned?["faceData"] is JsonObject fd) fd["voice"] = stable.DeepClone();
                        marriageVoice = $"Its voice had no marriage proposal lines, so it now has {changed?["voice"]}.";
                    }
                    else marriageVoice = $"The voice {voice} has no marriage proposal lines, so the Amulet of Mara talk won't appear. Even-toned voices have them.";
                }
            }
            catch (McpException) { }
        }

        object? attractionResult = null;
        object? homeResult = null;
        if (attractionMods.Count > 0 && attraction != null && refId != null)
        {
            try { attractionResult = await SetAttractionIn(refId, attraction); }
            catch (McpException ex) { attractionResult = new { error = ex.Message, note = "Spawned, but the attraction wasn't set." }; }
        }

        object? outfitResult = null;
        if (dress == "player" && refId != null)
        {
            try { outfitResult = DeserializeResponse(await _pipe.SendRequestAsync("copy_outfit", new JsonObject { ["refId"] = refId })); }
            catch (McpException ex) { outfitResult = new { error = ex.Message, note = "Spawned in the template's outfit." }; }
        }

        var inSlot = spawned?["slot"] is JsonValue;
        object? slotFace = null;
        if (inSlot && refId != null)
        {
            // The slot's own face files, so the face survives a restart (the pointer to the template's isn't saved).
            var objectId = spawned!["slotObjectId"]!.ToString();
            byte[]? mesh = null, tint = null;
            var slotIndex = spawned["slot"]!.GetValue<int>();
            HeadRepair.Result? repair = null;
            object? likenessResult = likenessNote;
            if (face == "player" && ExportedHead(presetName) is { } exported)
            {
                (mesh, tint) = (exported.mesh, exported.tint);
                try
                {
                    var look = await _pipe.SendRequestAsync("get_appearance", new JsonObject { ["refId"] = refId });
                    var parts = (look?["headParts"] as JsonArray ?? []).Where(h => h?["editorId"] != null)
                        .Select(h => (h!["editorId"]!.ToString(), h["model"]?.ToString())).ToList();
                    repair = HeadRepair.Repair(mesh, parts, MeshFiles.Read);
                    mesh = repair.Bytes;
                }
                catch (Exception ex) when (ex is McpException or InvalidDataException or IOException)
                {
                    repair = new HeadRepair.Result(mesh, [], [], [], ["The exported head wasn't checked: " + ex.Message]);
                }
            }
            else if (face == "template" && spawned["faceSource"] is JsonObject src && src["plugin"]?.ToString() is string facePlugin)
            {
                (mesh, tint) = SlotRegistry.ReadFace(facePlugin, src["objectId"]!.ToString());
                if (likeness > 0 && mesh != null) (mesh, likenessResult) = await FamilyFace(mesh, refId, likeness, spawned, elder: ageChoice == "old");
            }
            var known = SlotRegistry.KnownToTheGame(objectId);
            var problem = SlotRegistry.WriteFace(objectId, mesh, tint, out var files);
            string? characterId = null;
            try { characterId = (await _pipe.SendRequestAsync("get_appearance"))?["characterId"]?.ToString(); } catch (Exception) { }
            SlotRegistry.Reserve(slotIndex, new JsonObject
            {
                ["name"] = name.Trim(), ["refId"] = refId, ["baseId"] = spawned["baseId"]?.ToString(), ["objectId"] = objectId,
                ["face"] = face, ["family"] = familyRole, ["attraction"] = attractionMods.Count > 0 ? attraction?.Trim().ToLowerInvariant() : null, ["template"] = spawned["template"]?.ToString(),
                // What saves don't keep: the plugin puts it back at start-up and after loads (ReapplySlots).
                ["raceId"] = spawned["raceId"]?.DeepClone(), ["faceData"] = spawned["faceData"]?.DeepClone(), ["preset"] = face == "player" ? presetName : null, ["characterId"] = characterId,
                ["created"] = DateTime.Now.ToString("s"), ["files"] = new JsonArray(files.Select(f => (JsonNode)f).ToArray()),
            });
            // A template's character shows the template's file until told otherwise. A file the game listed at start is read again
            // when replaced, under MO2 too (FEAT-305: the overwrite files SkyLink prepared before the start).
            if (problem == null && known && face == "template")
            {
                try
                {
                    await _pipe.SendRequestAsync("use_own_face", new JsonObject { ["refId"] = refId });
                    await _pipe.SendRequestAsync("set_spawned_npc_enabled", new JsonObject { ["refId"] = refId, ["enable"] = false });
                    await Task.Delay(1500);
                    await _pipe.SendRequestAsync("set_spawned_npc_enabled", new JsonObject { ["refId"] = refId, ["enable"] = true });
                }
                catch (McpException) { }
            }
            // Stand-ins for the next free slots, so the next character after a restart shows its face at once too.
            var prepared = SlotRegistry.PrepareFaces();
            slotFace = problem == null
                ? new { written = files, resemblance = likenessResult, repairs = repair == null ? null : new { textures = repair.Textures, standIns = repair.StandIns, physicsBones = repair.Bones, notes = repair.Problems }, note = known ? "Seen at once." : "Their own face is seen after the next game start" + (face == "template" ? "; until then they show the template's." : ".") +
                    (known || prepared.Problem != null ? "" : " From then on, new characters show their faces at once (FEAT-305).") }
                : (object)new { problem, note = "Until the face files exist, the face turns dark after the game restarts." };
        }
        else if (face == "player") ExportedHead(presetName);   // a preview keeps nothing
        // The home last: the slot record exists by now, and a follower can't be given one once recruited (set_home refuses).
        if (home != null && refId != null)
        {
            try { homeResult = await ApplyHome(refId, home, familyRole); }
            catch (McpException ex) { homeResult = new { error = ex.Message, note = "Spawned, but not given its home." }; }
        }
        await NotifyInGame($"{name.Trim()} spawned" + (inSlot ? "" : " (preview)"));
        return new
        {
            spawned = DeserializeResponse(spawned),
            age = string.IsNullOrWhiteSpace(template)
                ? new { asked = ageChoice, template = spawned?["templateName"]?.ToString(), templateLooks = spawned?["templateLooks"]?.DeepClone() }
                : null,
            face = faceResult,
            voice = voiceResult,
            family = familyResult,
            follower = followerResult,
            attraction = attractionResult,
            home = homeResult,
            marriageVoice,
            friendship = friendNote,
            marriageQuest = marriageQuestNote,
            outfit = outfitResult,
            slotFace,
            lasting = inSlot,
            note = inSlot
                ? "Uses one of SkyLinkAI.esp's slots, so the game keeps this character in saves. RemoveSpawnedNpc removes it and frees the slot. " +
                  "When the player is happy with them: FinalizeCharacter (live in this save, or their own mod)."
                : "A PREVIEW for this session: don't save while it's here. A save made while it (or its removed reference) is in a loaded cell can crash on load. RemoveSpawnedNpc it, leave the area, then save. It won't survive a save and load" +
                  (spawned?["slotPluginLoaded"]?.GetValue<bool>() == true ? " (every slot of that sex in SkyLinkAI.esp is in use)." : " (SkyLinkAI.esp, the optional plugin with NPC slots, isn't in the load order).") +
                  " GetNPCDetailedInfo(refId) shows it; RemoveSpawnedNpc removes it.",
        };
    }

    /// <summary>
    /// FEAT-313: templates already used by this player's characters in slots (all slots when the player character isn't known), so a new
    /// relative gets another face.
    /// </summary>
    private async Task<List<string>> UsedTemplates()
    {
        string? cid = null;
        try { cid = (await _pipe.SendRequestAsync("get_appearance"))?["characterId"]?.ToString(); }
        catch (McpException) { }
        return SlotRegistry.Load().Select(kv => kv.Value as JsonObject).OfType<JsonObject>()
            .Where(e => string.IsNullOrEmpty(cid) || CharacterIds.Same(e["characterId"]?.ToString(), cid))
            .Select(e => e["template"]?.ToString()).OfType<string>().Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// FEAT-304: the relative's face file with part of the player's features, and the player's hair colour on the character. FEAT-313: an
    /// elder keeps grey hair instead (the template's when it is grey, else a grey).
    /// </summary>
    private async Task<(byte[] Mesh, object Result)> FamilyFace(byte[] mesh, string refId, float amount, JsonNode spawned, bool elder = false)
    {
        const string export = "SkyLink_FamilyHead";
        try
        {
            if (await RaceMenu.RaceMenuOpenError() is string open) return (mesh, new { problem = open + " The relative has their own face." });
            if (await ExportTintFor(export) is string exportError) return (mesh, new { problem = exportError });
            var head = ExportedHead(export);
            foreach (var (dds, _) in ExportedFiles(export)) TryDelete(dds);   // the tint is for LoadCharacter, not used here
            if (head is not { } playerHead) return (mesh, new { problem = "The player's head wasn't exported." });

            var player = await _pipe.SendRequestAsync("get_appearance");
            var theirs = await _pipe.SendRequestAsync("get_appearance", new JsonObject { ["refId"] = refId });
            static string? Model(JsonNode? look, Func<JsonNode, bool> which) =>
                (look?["headParts"] as JsonArray ?? []).FirstOrDefault(h => h != null && which(h))?["model"]?.ToString();
            var plainPath = Model(player, h => h["typeName"]?.ToString() == "face");
            if (plainPath == null || MeshFiles.Read(plainPath) is not byte[] plain) return (mesh, new { problem = "The player's plain head mesh wasn't found." });
            var blend = FaceBlend.Blend(mesh, playerHead.mesh, plain,
                part => Model(theirs, h => string.Equals(h["editorId"]?.ToString(), part, StringComparison.OrdinalIgnoreCase)) is string m ? MeshFiles.Read(m) : null, amount);
            string? hair = null;
            var templateHair = spawned["faceData"]?["hairColor"]?.ToString();
            var wanted = !elder ? player?["hairColor"]?.ToString() : FamilyAges.IsGrey(templateHair) ? null : FamilyAges.ElderGrey;
            if (elder && wanted == null) hair = templateHair;   // the template's grey, already in its face file
            if (wanted is { Length: 7 } colour)
            {
                var set = await _pipe.SendRequestAsync("set_face_data", new JsonObject { ["refId"] = refId, ["hairColor"] = colour });
                if (set?["hairColor"]?.ToString() is string now) { hair = now; if (spawned["faceData"] is JsonObject fd) fd["hairColor"] = now; }
            }
            var bytes = blend.Bytes;
            if (hair is { Length: 7 })
                bytes = FaceBlend.HairColour(bytes, Convert.ToByte(hair[1..3], 16), Convert.ToByte(hair[3..5], 16), Convert.ToByte(hair[5..7], 16));
            return (bytes, new
            {
                amount, hairColor = hair, hairFrom = elder ? "grey (an elder), not the player's" : "the player's", headVertices = blend.HeadVertices, averageMove = Math.Round(blend.AverageMove, 3), largestMove = Math.Round(blend.LargestMove, 2),
                ownFeaturesReduced = blend.OwnFeaturesReduced,
            });
        }
        catch (Exception ex) when (ex is McpException or InvalidDataException or IOException or ArgumentException)
        {
            return (mesh, new { problem = "The family look couldn't be made (" + ex.Message + "). The relative has their own face." });
        }
    }

    private async Task<(bool Ok, object Reply)> SetFollower(string refId, bool follower, bool chooseVoice, JsonNode? spawned = null)
    {
        var set = await _pipe.SendRequestAsync("set_follower", new JsonObject { ["refId"] = refId, ["follower"] = follower });
        if (set?["error"] != null) return (false, DeserializeResponse(set));
        string? note = null;
        if (follower && set?["voiceHasFollowerLines"]?.GetValue<bool>() == false)
        {
            if (chooseVoice)
            {
                // FemaleEvenToned and MaleEvenToned: in every list of follower voices.
                var female = (await _pipe.SendRequestAsync("get_appearance", new JsonObject { ["refId"] = refId }))?["sex"]?.ToString()?.StartsWith("f", StringComparison.OrdinalIgnoreCase)
                    ?? spawned?["female"]?.GetValue<bool>() ?? false;
                var changed = await _pipe.SendRequestAsync("set_npc_voice", new JsonObject { ["refId"] = refId, ["voice"] = female ? "00013ADD" : "00013AD2" });
                if (changed?["voiceStableId"] is JsonNode stable && spawned?["faceData"] is JsonObject fd) fd["voice"] = stable.DeepClone();
                var newVoice = changed?["voice"] ?? changed?["voiceId"];
                // Steam 2026-11-28: the reply kept set_follower's voice (MaleCondescending, no follower lines) beside this note.
                if (set is JsonObject setObj && changed?["error"] == null)
                {
                    setObj["voiceWas"] = setObj["voice"]?.DeepClone();
                    setObj["voice"] = newVoice?.DeepClone();
                    setObj["voiceHasFollowerLines"] = true;
                }
                note = $"Its voice had no follower lines, so it now has {newVoice}.";
            }
            else note = "This voice has no follower lines, so the recruit dialogue won't appear. Give it one of followerVoices.";
        }
        if (follower && await SetRelationshipToPlayer(refId, 3) is string failed) note = (note + " The relationship rank wasn't set: " + failed).Trim();
        return (true, new { result = DeserializeResponse(set), note });
    }

    /// <summary>
    /// The character's relationship rank with the player (3 ally, 0 acquaintance). Null when set, else why not. A character spawned
    /// moments ago isn't bound in the script engine yet, so Papyrus refuses it (seen on GOG, 2026-11-23); the console's
    /// setrelationshiprank does the same and works at once.
    /// </summary>
    private async Task<string?> SetRelationshipToPlayer(string refId, int rank)
    {
        try
        {
            await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "Actor", ["functionName"] = "SetRelationshipRank", ["target"] = refId, ["args"] = new JsonArray("00000014", rank),
            });
            return null;
        }
        catch (McpException) { }
        try
        {
            var target = char.IsDigit(refId[0]) ? $"\"{refId}\"" : refId;
            var run = await _pipe.SendRequestAsync("execute_command", new JsonObject { ["command"] = $"{target}.setrelationshiprank player {rank}" });
            return run?["error"]?.ToString();
        }
        catch (McpException ex) { return ex.Message; }
    }

    [McpServerTool]
    [Description("Make a spawned character recruitable with the game's own follower dialogue (FEAT-282), or not (follower false). Sets the follower " +
        "factions, ally of the player, brave and helpful, protected, level with the player, and checks that the voice has follower lines " +
        "(followerVoices lists those that do). voice: one to give it first (a voice type's editor ID or form ID); left out, a voice without " +
        "follower lines becomes the even-toned one. Follower frameworks such as Nether's pick it up when it's recruited. Adults only.")]
    public async Task<object> MakeFollower(string refId, bool follower = true, string? voice = null)
    {
        refId = refId.Trim();
        // A slot character's voice is put back from SkyLink's record after every load, so a new one goes in there too.
        var slot = SlotRegistry.SlotForRef(refId);
        var entry = slot is int i ? SlotRegistry.Load()[i.ToString()]?.DeepClone() as JsonObject : null;
        var holder = new JsonObject { ["faceData"] = entry?["faceData"]?.DeepClone() ?? new JsonObject() };
        if (follower && !string.IsNullOrWhiteSpace(voice))
        {
            var set = await _pipe.SendRequestAsync("set_npc_voice", new JsonObject { ["refId"] = refId, ["voice"] = voice.Trim() });
            if (set?["error"] != null) return DeserializeResponse(set);
            if (set?["voiceStableId"] is JsonNode stable) holder["faceData"]!["voice"] = stable.DeepClone();
        }
        var (ok, reply) = await SetFollower(refId, follower, chooseVoice: follower && string.IsNullOrWhiteSpace(voice), holder);
        if (ok && entry != null && slot is int s2 && holder["faceData"]?["voice"]?.ToString() != entry["faceData"]?["voice"]?.ToString())
        {
            entry["faceData"] = holder["faceData"]!.DeepClone();
            SlotRegistry.Reserve(s2, entry);
        }
        return reply;
    }

    private async Task<(bool Ok, object Reply)> SetFamily(string refId, string role)
    {
        var set = await _pipe.SendRequestAsync("set_family", new JsonObject { ["refId"] = refId, ["role"] = role });
        if (set?["error"] != null) return (false, DeserializeResponse(set));
        // Ally (3) for family. Taken out: ally still for a follower, Friend for someone marryable (the proposal needs it), else
        // acquaintance (BUG-135: a follower dropped to acquaintance, which ended the following and the proposal).
        var rank = 3;
        if (set?["role"] is not JsonValue)
        {
            var forms = await _pipe.SendRequestAsync("character_forms", new JsonObject { ["refId"] = refId });
            bool In(string id) => (forms?["forms"] as JsonArray ?? []).OfType<JsonObject>().Any(f => f["kind"]?.ToString() == "faction" && f["stableId"]?.ToString() == id);
            rank = In("Skyrim.esm|05C84D") ? 3 : In("Skyrim.esm|019809") ? 1 : 0;
        }
        var failed = await SetRelationshipToPlayer(refId, rank);
        var liking = failed == null ? null : "The relationship rank wasn't set: " + failed;
        return (true, new { member = DeserializeResponse(set), relationship = liking ?? rank switch { 3 => "ally", 1 => "friend", _ => "acquaintance" } });
    }

    /// <summary>The loaded mods that keep whom an NPC is attracted to (FEAT-306); none when the plugin can't say.</summary>
    private async Task<List<string>> AttractionModNames()
    {
        try { return ((await _pipe.SendRequestAsync("attraction_mods"))?["mods"] as JsonObject)?.Select(m => m.Key).ToList() ?? []; }
        catch (McpException) { return []; }
    }

    /// <summary>Writes the attraction into each loaded mod that keeps it. 'no one' and 'mods decide' write nothing.</summary>
    private async Task<object> SetAttractionIn(string refId, string attraction)
    {
        attraction = attraction.Trim().ToLowerInvariant();
        if (attraction is "no one")
            return new { attraction, note = "None of the installed mods has 'attracted to no one', so it's kept in SkyLink's record only and each mod uses its own default." };
        if (attraction is "mods decide") return new { attraction, note = "Left to the mods: each picks its own." };
        var set = await _pipe.SendRequestAsync("set_attraction", new JsonObject { ["refId"] = refId, ["attraction"] = attraction });
        if (set?["error"] != null) return DeserializeResponse(set);
        string? oromance = null;
        if (set?["ORomance"] is JsonObject or)
        {
            // Seeded first: ORomance rolls every stat (orientation too) the first time it meets an NPC, over what's stored.
            var call = (string fn, JsonArray args, bool wait) => _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "ORomanceScript", ["functionName"] = fn, ["target"] = or["quest"]!.ToString(), ["args"] = args, ["wait"] = wait,
            });
            try
            {
                // Seeding makes dozens of script calls and took over the 5 s a call waits with a large load order (Steam, 2026-11-24):
                // start it, wait until ORomance says the NPC is seeded, then store the choice over what it rolled.
                await call("SeedIfNeeded", new JsonArray(refId), false);
                var seeded = false;
                for (var i = 0; i < 30 && !seeded; i++)
                {
                    seeded = (await call("isSeeded", new JsonArray(refId), true))?["result"]?.ToString() is "true" or "True";
                    if (!seeded) await Task.Delay(1000);
                }
                if (!seeded) throw new McpException("ORomance hadn't finished meeting this NPC after 30 seconds; try again in a minute");
                await call("StoreSexuality", new JsonArray(refId, or["value"]!.GetValue<int>()), true);
                oromance = or["sexualityOption"]?.GetValue<bool>() == true ? "set" :
                    "set; ORomance's Sexuality option is off (its MCM), so for now it treats everyone as open to everyone";
            }
            catch (McpException ex) { oromance = "not set: " + ex.Message; }
        }
        return new { attraction, oslAroused = set?["OSL Aroused"] != null ? "set" : null, oromance };
    }

    [McpServerTool]
    [Description("Who a character is attracted to (FEAT-306): women, men, everyone, no one, or 'mods decide', written into each installed mod " +
        "that keeps it (ORomance, OSL Aroused). Without attraction: which of those mods are installed. Ask the player; never assume.")]
    public async Task<object> SetAttraction(string? refId = null, string? attraction = null)
    {
        var mods = await AttractionModNames();
        if (string.IsNullOrWhiteSpace(refId) || string.IsNullOrWhiteSpace(attraction))
            return new
            {
                mods,
                // FEAT-312: the choice as a question the client can put on a card.
                question = mods.Count == 0 ? null : new Question("attraction", "Attraction", $"Who is the character attracted to? ({string.Join(" and ", mods)} use it.)",
                    CharacterChoices.AttractionOptions).ToReply(),
                howToAsk = mods.Count == 0 ? null : PlayerQuestions.HowToAsk,
                note = mods.Count == 0 ? "No installed mod keeps whom an NPC is attracted to, so there is nothing to set." : null,
            };
        if (CharacterChoices.Attraction(attraction) is { } bad) return new { error = bad };
        if (mods.Count == 0) return new { error = "No installed mod keeps whom an NPC is attracted to (ORomance, OSL Aroused), so there is nothing to set." };
        var reply = await SetAttractionIn(refId.Trim(), attraction);
        if (SlotRegistry.SlotForRef(refId.Trim()) is int slot && SlotRegistry.Load()[slot.ToString()] is JsonObject entry)
        {
            var copy = entry.DeepClone().AsObject();
            copy["attraction"] = attraction.Trim().ToLowerInvariant();
            SlotRegistry.Reserve(slot, copy);
        }
        return reply;
    }

    [McpServerTool]
    [Description("Player Family (FEAT-304): give a spawned character a role in the player's family (a rank of the Player Family faction in " +
        "SkyLinkAI.esp), so dialogue and other mods can ask for it. Without role: the list of roles (Father, Mother, Brother, Sister, Son, " +
        "Daughter, Cousin, step and in-law roles and more). role 'none' takes the character out. Any race, adults only; only roles that aren't kin by blood (step-siblings) can be married.")]
    public async Task<object> SetFamilyRole(string? refId = null, string? role = null)
    {
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(refId))
        {
            // FEAT-313: each role with the age and family look SpawnNpc gives it unless told otherwise.
            var roles = await _pipe.SendRequestAsync("family_roles");
            foreach (var r in roles?["roles"] as JsonArray ?? [])
                if (r is JsonObject o && o["role"]?.ToString() is string title)
                {
                    o["age"] = FamilyAges.AgeFor(title);
                    o["resemblance"] = FamilyAges.ResemblanceFor(title);
                }
            if (roles is JsonObject listed)
                listed["note"] = "age and resemblance are what SpawnNpc uses for a new relative in that role unless given (age null: the player's own generation). " +
                                "An existing character keeps the look it was made with.";
            return DeserializeResponse(roles);
        }
        var (ok, reply) = await SetFamily(refId.Trim(), role.Trim());
        if (ok && SlotRegistry.SlotForRef(refId.Trim()) is int slot && SlotRegistry.Load()[slot.ToString()] is JsonObject entry)
        {
            var copy = entry.DeepClone().AsObject();
            copy["family"] = role.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? null : role.Trim();
            SlotRegistry.Reserve(slot, copy);
        }
        return reply;
    }

    /// <summary>The head RaceMenu exported for a preset (mesh and tint). Deletes the mesh; the tint stays for LoadCharacter.</summary>
    private static (byte[] mesh, byte[] tint)? ExportedHead(string preset)
    {
        foreach (var (dds, nif) in ExportedFiles(preset))
        {
            if (!File.Exists(dds) || !File.Exists(nif)) continue;
            try
            {
                var result = (File.ReadAllBytes(nif), File.ReadAllBytes(dds));
                TryDelete(nif);
                return result;
            }
            catch (Exception) { }
        }
        return null;
    }

    [McpServerTool]
    [Description("The characters kept in SkyLinkAI.esp's NPC slots (INFRA-024): slot, name, how the face was made, which character " +
        "(save) made it, and whether its face files are in place. Slots are shared by all saves of the game, so a slot stays taken " +
        "until RemoveSpawnedNpc (or freeSlot: the number of a slot whose character is gone from every save).")]
    public async Task<object> ListNpcSlots(int? freeSlot = null)
    {
        if (freeSlot is int f)
        {
            if (SlotRegistry.Load()[f.ToString()] == null) return new { error = $"Slot {f} isn't reserved." };
            return new
            {
                freed = f, filesCleared = SlotRegistry.Release(f),
                note = "If a save still holds this character it keeps its place, with a blank stand-in for a face. The slot takes a new character " +
                       "from the next game start (a slot freed in the same session crashed the game when reused, BUG-108).",
            };
        }
        JsonNode? state = null;
        try { state = await _pipe.SendRequestAsync("get_session_state"); } catch (Exception) { }
        var all = SlotRegistry.Load();
        return new
        {
            registry = all.Select(kv => new
            {
                slot = kv.Key, name = kv.Value?["name"]?.ToString(), family = kv.Value?["family"]?.ToString(), face = kv.Value?["face"]?.ToString(), characterId = kv.Value?["characterId"]?.ToString(),
                created = kv.Value?["created"]?.ToString(), finalized = kv.Value?["finalized"]?["how"]?.ToString(), filesInPlace = (kv.Value?["files"] as JsonArray)?.All(x => File.Exists(x?.ToString() ?? "")),
            }),
            taken = all.Count,
            note = all.Count == 0 ? "No slots taken." : "25 slots of each race and sex; a free slot is needed for a lasting character.",
        };
    }

    [McpServerTool]
    [Description("Remove an NPC spawned with SpawnNpc (FEAT-122): disables and deletes the reference. Only works on SkyLink's " +
        "spawned NPCs (runtime bases), never on the game's own characters. dismiss: true for a follower too far away to dismiss in conversation (the game's own dismissal, or the follower flags cleared), then removed.")]
    public async Task<object> RemoveSpawnedNpc(string refId, bool dismiss = false)
    {
        var id = refId.Trim();
        // BUG-142 (GOG, 2026-11-25): a follower far away couldn't be dismissed in conversation, so couldn't be removed. The plugin's
        // refusal comes back as an exception (a failed request), not as a reply with an error: the first fix looked for the reply
        // and never dismissed anyone (retest, 2026-11-25).
        JsonNode? r;
        string? dismissed = null;
        try { r = await _pipe.SendRequestAsync("remove_spawned_npc", new JsonObject { ["refId"] = id }); }
        catch (McpException ex) when (dismiss && ex.Message.Contains("following the player", StringComparison.Ordinal))
        {
            dismissed = await DismissFollower(id);
            try { r = await _pipe.SendRequestAsync("remove_spawned_npc", new JsonObject { ["refId"] = id }); }
            catch (McpException again) when (again.Message.Contains("following the player", StringComparison.Ordinal))
            {
                // The game's dismissal didn't take (or not yet): the follower flags themselves.
                dismissed = await ClearFollowerFlags(id);
                r = await _pipe.SendRequestAsync("remove_spawned_npc", new JsonObject { ["refId"] = id });
            }
        }
        var spawns = LoadSpawns();
        if (r?["error"] == null && spawns[id]?.ToString() is string preset && preset.StartsWith("SkyLink_", StringComparison.Ordinal))
        {
            spawns.Remove(id);
            SaveSpawns(spawns);
            // Only the files SpawnNpc made for this NPC (named SkyLink_...).
            foreach (var plugins in SkyLinkSettings.ConfigFolders())
            {
                var dataRoot = Path.GetFullPath(Path.Combine(plugins, "..", ".."));
                foreach (var file in new[] { Path.Combine(plugins, "CharGen", "Exported", preset + ".jslot"), Path.Combine(dataRoot, "Textures", "CharGen", "Exported", preset + ".dds") })
                    try { if (File.Exists(file)) File.Delete(file); } catch (Exception) { }
            }
        }
        if (r?["error"] == null && SlotRegistry.SlotForRef(id) is int slotIndex)
        {
            // FEAT-295: the markers SkyLink placed for their routine go with them.
            if (SlotRegistry.Load()[slotIndex.ToString()]?["behaviour"]?["markers"] is JsonArray markers)
                await RemoveMarkers(markers.Select(m => m?.ToString()).OfType<string>().ToList());
            // FEAT-316: their dialogue slot is freed with the NPC slot; its factions come off the slot record now (or at the next load).
            if (SlotRegistry.Load()[slotIndex.ToString()]?["talk"] != null)
            {
                try { await _pipe.SendRequestAsync("clear_live_dialogue", new JsonObject { ["refId"] = id }); }
                catch (McpException ex) { Console.Error.WriteLine($"FEAT-316: dialogue factions of {id} left for the next load: {ex.Message}"); }
            }
            SlotRegistry.Release(slotIndex);
        }
        if (dismissed != null && r is JsonObject reply) reply["dismissed"] = dismissed;
        // BUG-144 (GOG, 2026-11-25): deleted in the same instant the game was still moving the character, and crashed. Switched off
        // first; deleted once the game has let go of it (a few seconds, and the next removal waits behind this one).
        if (r?["error"] == null && r?["deleteNext"]?.GetValue<bool>() == true && r is JsonObject removedReply)
        {
            await RemovalGate.WaitAsync();
            try
            {
                await Task.Delay(3000);
                var deleted = await _pipe.SendRequestAsync("delete_spawned_npc", new JsonObject { ["refId"] = id });
                removedReply.Remove("deleteNext");
                removedReply["deleted"] = deleted?["deleted"]?.GetValue<bool>() == true;
            }
            catch (McpException ex) { removedReply["deleted"] = false; removedReply["deleteError"] = ex.Message; }
            finally { RemovalGate.Release(); }
        }
        return DeserializeResponse(r);
    }

    // One removal's delete at a time, so a batch of removals doesn't delete characters back to back while the game moves them.
    private static readonly SemaphoreSlim RemovalGate = new(1, 1);

    /// <summary>
    /// Ends following without a conversation: the game's own DismissFollower when its follower alias holds the character (so its
    /// quest is left tidy), else the teammate flag off and the follower faction rank back to -1.
    /// </summary>
    private async Task<string> DismissFollower(string refId)
    {
        const string FollowerQuest = "000750BA";   // DialogueFollower
        try
        {
            var h = await _pipe.SendRequestAsync("alias_handle", new JsonObject { ["quest"] = FollowerQuest, ["alias"] = "Follower" });
            if (h?["error"] == null)
            {
                var held = await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
                {
                    ["className"] = h!["type"]!.ToString(), ["functionName"] = "GetActorRef", ["target"] = h["handle"]!.ToString(), ["args"] = new JsonArray(),
                });
                if (string.Equals(held?["result"]?.ToString(), refId, StringComparison.OrdinalIgnoreCase))
                {
                    await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
                    {
                        ["className"] = "DialogueFollowerScript", ["functionName"] = "DismissFollower", ["target"] = FollowerQuest, ["args"] = new JsonArray(0, 0),
                    });
                    return "dismissed the game's way (DialogueFollower)";
                }
            }
        }
        catch (McpException) { }
        return await ClearFollowerFlags(refId);
    }

    /// <summary>The teammate flag off and CurrentFollowerFaction back to -1: following ends without the follower quest.</summary>
    private async Task<string> ClearFollowerFlags(string refId)
    {
        try
        {
            await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "Actor", ["functionName"] = "SetPlayerTeammate", ["target"] = refId, ["args"] = new JsonArray(false, true),
            });
            await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "Actor", ["functionName"] = "SetFactionRank", ["target"] = refId, ["args"] = new JsonArray("0005C84E", -1),
            });
            return "follower flags cleared (a follower mod may still list them until its own menu forgets them)";
        }
        catch (McpException ex) { return "couldn't dismiss: " + ex.Message; }
    }
}
