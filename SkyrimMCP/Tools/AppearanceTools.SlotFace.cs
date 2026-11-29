using System.Text.Json.Nodes;
using ModelContextProtocol;
using SkyrimMCP.Characters;
using SkyrimMCP.Face;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-310: hair and other head parts on a character in one of SkyLinkAI.esp's slots. Its face file holds the head parts, and the game
/// uses the file only while the record's parts match it, so changing the record alone broke the face after a restart (Steam,
/// 2026-11-24, Test Aunt). SkyLink owns a slot's face file, so it rebuilds the file with the new part (FaceParts), and only once that has
/// worked changes the record, writes the file and shows the new face. Nothing is changed when the file can't be rebuilt safely.
/// </summary>
public partial class AppearanceTools
{
    private static readonly string[] BaseGame = ["Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm"];

    /// <summary>The slot and its registry entry when refId is a character in a SkyLinkAI.esp slot, else null.</summary>
    private static (int Slot, JsonObject Entry)? SlotCharacter(string? refId)
    {
        if (string.IsNullOrWhiteSpace(refId) || refId.Trim().Equals("player", StringComparison.OrdinalIgnoreCase)) return null;
        var id = SlotRegistry.NormalRef(refId);
        return SlotRegistry.SlotForRef(id) is int slot && SlotRegistry.Load()[slot.ToString()] is JsonObject entry ? (slot, entry) : null;
    }

    private async Task<object> ChangeSlotHeadPart(string refId, int slot, JsonObject entry, string? part, string? type, int index, bool remove)
    {
        refId = SlotRegistry.NormalRef(refId);
        var request = new JsonObject { ["refId"] = refId, ["index"] = index, ["remove"] = remove };
        if (!string.IsNullOrEmpty(part)) request["part"] = part.Trim();
        if (!string.IsNullOrEmpty(type)) request["type"] = type.Trim();
        JsonNode? plan;
        try { plan = await _pipe.SendRequestAsync("head_part_plan", request); }
        catch (McpException ex) { return new { error = ex.Message }; }
        var name = plan?["name"]?.ToString() is { Length: > 0 } n ? n : entry["name"]?.ToString() ?? refId;
        // The registry is shared by every save: in another save the same reference ID can be someone else.
        if (!string.Equals(plan?["baseId"]?.ToString(), entry["baseId"]?.ToString(), StringComparison.OrdinalIgnoreCase))
            return new { error = $"{refId} isn't {entry["name"]} (slot {slot}) in this save, so SkyLink won't touch that slot's face file. Nothing was changed." };
        // SMP-310: asked for a part the character already has, its shapes are copied again from its meshes: the repair for a face file
        // an earlier build got wrong. The record doesn't change.
        var repair = plan?["unchanged"]?.GetValue<bool>() == true;
        var recopy = new List<string>();
        void Collect(JsonObject? p)
        {
            if (p?["editorId"]?.ToString() is { Length: > 0 } id) recopy.Add(id);
            foreach (var e in (p?["extraParts"] as JsonArray ?? []).OfType<JsonObject>()) Collect(e);
        }
        if (repair) Collect(plan?["part"] as JsonObject);

        var objectId = entry["objectId"]?.ToString() ?? SlotRegistry.SlotObjectId(slot);
        if (SlotRegistry.FaceFiles(objectId) is not { } files) return new { error = "The game's Data folder wasn't found, so the face file can't be rebuilt. Nothing was changed." };
        if (!File.Exists(files.mesh))
            return new { error = $"{name} has no face file of their own ({files.mesh}), so there's nothing to rebuild. Nothing was changed." };
        byte[] face;
        try { face = await File.ReadAllBytesAsync(files.mesh); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new { error = $"{name}'s face file can't be read ({ex.Message}). Nothing was changed." }; }

        // Every part afterwards, extra parts included, and which old part each new one takes the place of.
        var after = (plan?["after"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var final = new List<FaceParts.Part>();
        void Flatten(JsonObject p)
        {
            var textures = p["textures"] is JsonArray t ? t.Select(x => x?.ToString() ?? "").ToList() : null;
            if (p["editorId"]?.ToString() is { Length: > 0 } id && !final.Any(f => f.EditorId.Equals(id, StringComparison.OrdinalIgnoreCase)))
                final.Add(new FaceParts.Part(id, p["model"]?.ToString(), p["type"]?.ToString() ?? "", textures, p["extra"]?.GetValue<bool>() == true));
            foreach (var extra in (p["extraParts"] as JsonArray ?? []).OfType<JsonObject>()) Flatten(extra);
        }
        after.ForEach(Flatten);
        var follows = new Dictionary<string, FaceParts.Follow>(StringComparer.OrdinalIgnoreCase);
        if (plan?["part"] is JsonObject newPart && plan["replaces"] is JsonObject oldPart)
        {
            Follows(newPart, oldPart, follows);
            var oldExtras = (oldPart["extraParts"] as JsonArray ?? []).OfType<JsonObject>()
                .Concat((plan["alsoReplaces"] as JsonArray ?? []).OfType<JsonObject>()).ToList();   // a hairline listed on its own (bug 12)
            foreach (var extra in (newPart["extraParts"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var match = oldExtras.FirstOrDefault(o => o["type"]?.ToString() == extra["type"]?.ToString());
                if (match != null) { oldExtras.Remove(match); Follows(extra, match, follows); }
            }
        }
        var hair = entry["faceData"]?["hairColor"]?.ToString();

        FaceParts.Outcome outcome;
        try { outcome = await Task.Run(() => FaceParts.Rebuild(face, final, follows, hair, MeshFiles.Read, recopy)); }
        catch (FacePartException ex)
        {
            return new
            {
                error = $"{name}'s face file can't be rebuilt safely: {ex.Message}. Nothing was changed.",
                instead = "A wig (an equippable hair item) changes the look without touching the face, or a new character (SpawnNpc) can start with the part wanted.",
            };
        }

        // The record (and the loaded head) only now; then the file. If the file can't be written, the record goes back.
        var previous = remove ? plan?["removes"] : plan?["replaces"];
        if (!repair)
        {
            try
            {
                var set = new JsonObject { ["refId"] = refId, ["refresh"] = false };
                if (remove) set["part"] = plan!["removes"]!["formId"]!.ToString();
                else set["part"] = plan!["part"]!["formId"]!.ToString();
                await _pipe.SendRequestAsync(remove ? "remove_head_part" : "set_head_part", set);
            }
            catch (McpException ex) { return new { error = $"The head part couldn't be changed on {name}: {ex.Message}. The face file wasn't touched." }; }
        }
        else
        {
            // Bug 12 (Steam test 2026-11-29): a repair of a record an older build left with the old hair's hairline listed on its own
            // takes that hairline off the record too (a real change does it through ChangeHeadPart).
            foreach (var gone in (plan?["alsoReplaces"] as JsonArray ?? []).OfType<JsonObject>())
                if (gone["formId"]?.ToString() is string goneId)
                    try { await _pipe.SendRequestAsync("remove_head_part", new JsonObject { ["refId"] = refId, ["part"] = goneId, ["refresh"] = false }); }
                    catch (McpException ex) { return new { error = $"{gone["editorId"]} couldn't be taken off {name}'s record: {ex.Message}. The face file wasn't touched." }; }
        }

        var known = SlotRegistry.KnownToTheGame(objectId);
        if (SlotRegistry.WriteFaceMesh(objectId, outcome.Bytes, out var backup) is string writeProblem)
        {
            string? undone = null;
            try
            {
                if (repair) { }   // the record wasn't changed
                else if (remove || previous is JsonObject)
                    await _pipe.SendRequestAsync("set_head_part", new JsonObject { ["refId"] = refId, ["part"] = (remove ? plan!["removes"] : previous)!["formId"]!.ToString(), ["refresh"] = false });
                else if (plan?["part"]?["formId"]?.ToString() is string added)
                    await _pipe.SendRequestAsync("remove_head_part", new JsonObject { ["refId"] = refId, ["part"] = added, ["refresh"] = false });
            }
            catch (McpException ex) { undone = ex.Message; }
            return new
            {
                error = $"{name}'s face file couldn't be written: {writeProblem}." + (undone == null
                    ? (repair ? " The face file is as it was." : " The head part was put back as it was.")
                    : $" Putting the head part back failed too ({undone}): give it back with SetHeadPart before saving, or the face breaks after a restart."),
            };
        }

        // The parts go in SkyLink's record too: the plugin puts them back after loading a save made before this change (ReapplySlots).
        var copy = entry.DeepClone().AsObject();
        copy["headParts"] = new JsonArray(after.Select(p => p["stableId"]?.ToString()).OfType<string>().Select(s => (JsonNode)s).ToArray());
        copy["headPartsChanged"] = DateTime.Now.ToString("s");
        SlotRegistry.Reserve(slot, copy);

        // Seen at once when the game listed the file at start: the character is switched off and on to rebuild the head from it.
        string refresh;
        if (!known) refresh = "The new face file is read at the next game start (the game hadn't listed this file when it started). Until then the head may show without its skin texture if it's reloaded.";
        else if (plan?["loaded"]?.GetValue<bool>() != true) refresh = "Shows the next time they're loaded.";
        else
        {
            try
            {
                await _pipe.SendRequestAsync("use_own_face", new JsonObject { ["refId"] = refId });
                await _pipe.SendRequestAsync("set_spawned_npc_enabled", new JsonObject { ["refId"] = refId, ["enable"] = false });
                await Task.Delay(1500);
                await _pipe.SendRequestAsync("set_spawned_npc_enabled", new JsonObject { ["refId"] = refId, ["enable"] = true });
                refresh = "Rebuilt now (switched off and on).";
            }
            catch (McpException ex) { refresh = "Changed, but the head wasn't rebuilt (" + ex.Message + "): it shows after a cell change or a save and load."; }
        }
        await NotifyInGame(remove ? "Head part removed" : "Head part changed");

        var newOne = remove ? null : plan?["part"] as JsonObject;
        return new
        {
            character = name,
            slot,
            rebuilt = repair ? $"{name} already had it: its shapes were copied again from its meshes (the repair for a face file an earlier build got wrong)." : null,
            removed = remove ? previous?.DeepClone() : null,
            part = newOne?.DeepClone(),
            previous = remove ? null : previous?.DeepClone(),
            warnings = plan?["warnings"]?.DeepClone(),
            faceFile = new
            {
                written = files.mesh, backup, outcome.Added, outcome.Removed, fit = outcome.Fit,
                standIns = outcome.Repair.StandIns.Count > 0 ? outcome.Repair.StandIns : null,
                physics = outcome.Repair.Bones.Count > 0 ? outcome.Repair.Bones : null,
                notes = outcome.Notes.Concat(outcome.Repair.Problems).ToList() is { Count: > 0 } all ? all : null,
            },
            physicsFiles = newOne == null ? null : PhysicsFiles(newOne),
            from = newOne == null ? null : Sources(newOne),
            refresh,
            note = "Kept by saves (the record) and by SkyLink's slot record, which puts the parts back after loading an older save. " +
                   (newOne == null ? "" : "CharacterRequirements now lists the mod it comes from. ") +
                   "The previous face file is kept in SkyLink's face-backups folder.",
        };
    }

    private static void Follows(JsonObject newPart, JsonObject oldPart, Dictionary<string, FaceParts.Follow> into)
    {
        if (newPart["editorId"]?.ToString() is { Length: > 0 } id && oldPart["editorId"]?.ToString() is { Length: > 0 } old)
            into[id] = new FaceParts.Follow(old, oldPart["model"]?.ToString());
    }

    /// <summary>The plugin and installed mod (Vortex or MO2) of a part and its extra parts, with the Nexus page when known.</summary>
    private static object Sources(JsonObject part)
    {
        var parts = new List<JsonObject> { part };
        parts.AddRange((part["extraParts"] as JsonArray ?? []).OfType<JsonObject>());
        var plugins = parts.Select(p => p["mod"]?.ToString()).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var meshes = parts.Select(p => p["model"]?.ToString()).OfType<string>().Select(m => Path.Combine("meshes", m)).ToList();
        Dictionary<string, ModSources.Mod> found;
        try { found = ModSources.Find(plugins.Concat(meshes)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { found = []; }
        return plugins.Select(p =>
        {
            if (BaseGame.Contains(p, StringComparer.OrdinalIgnoreCase)) return (object)new { plugin = p, mod = "the base game" };
            var mod = found.TryGetValue(p, out var m) ? m : meshes.Select(x => found.GetValueOrDefault(ModSources.Normal(x))).FirstOrDefault(x => x != null);
            return new { plugin = p, mod = mod?.Name ?? "not traced (installed by hand, or packed in an archive)", nexusId = mod?.NexusId, link = mod?.Link };
        }).ToList();
    }

    /// <summary>The physics settings (FSMP/HDT XML) the part's meshes name, and whether each file is installed.</summary>
    private static object? PhysicsFiles(JsonObject part)
    {
        var models = new List<string>();
        foreach (var p in new[] { part }.Concat((part["extraParts"] as JsonArray ?? []).OfType<JsonObject>()))
            if (p["model"]?.ToString() is { Length: > 0 } m) models.Add(m);
        var list = new List<object>();
        foreach (var model in models)
        {
            if (MeshFiles.Read(model) is not byte[] bytes) continue;
            NifDocument nif;
            try { nif = NifDocument.Read(bytes); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException) { continue; }
            for (var b = 0; b < nif.Blocks.Count; b++)
            {
                if (nif.StringExtraData(b) is not { } marker || !marker.Name.StartsWith("HDT", StringComparison.OrdinalIgnoreCase)) continue;
                var path = ModSources.Normal(marker.Text);
                if (path.StartsWith("data\\", StringComparison.OrdinalIgnoreCase)) path = path[5..];
                var installed = SkyLinkSettings.GameFileFolders().Any(f => File.Exists(Path.Combine(f, path))) || MeshFiles.ReadFromArchives(path) != null;
                list.Add(new { file = marker.Text, installed, note = installed ? null : "not installed: the hair won't move until it is" });
            }
        }
        return list.Count == 0 ? null : list;
    }
}
