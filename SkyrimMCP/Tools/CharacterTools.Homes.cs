using SkyrimMCP.Characters;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-307: home layouts. A homestead built in game (place_object) is saved as JSON (base objects, offsets from its centre
/// marker, angles) and built again anywhere: at its own spot, or in front of the player turned the way they look.
/// </summary>
public partial class CharacterTools
{
    private const string XMarker = "Skyrim.esm|00003B";
    private static string ShippedLayouts => Path.Combine(AppContext.BaseDirectory, "HomeLayouts");
    private static string SavedLayouts => Path.Combine(SkyLinkSettings.Folder, "HomeLayouts");

    private static IEnumerable<(string File, bool Shipped)> LayoutFiles() =>
        new[] { (SavedLayouts, false), (ShippedLayouts, true) }.Where(d => Directory.Exists(d.Item1))
            .SelectMany(d => Directory.GetFiles(d.Item1, "*.json").Select(f => (f, d.Item2)));

    private static string LayoutSlug(string name) =>
        new string(name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');

    private async Task<string?> Console1(string command) =>
        (await _pipe.SendRequestAsync("execute_command", new JsonObject { ["command"] = command }))?["output"]?.ToString();

    private static double? Number(string? output) =>
        output != null && output.LastIndexOf(">>", StringComparison.Ordinal) is var i and >= 0 && double.TryParse(output[(i + 2)..].Trim().Split(' ')[0],
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    private sealed record HomeChoice(string Name, string Kind, string Ref, string? Location);

    /// <summary>Where a character can live: the player's houses, the family homes, SkyLink homes (built for this character).</summary>
    private async Task<(List<HomeChoice> Homes, string? CharacterId, string? Error)> HomeChoices()
    {
        var cid = await CharacterId();
        var homes = new List<HomeChoice>();
        string? error = null;
        try
        {
            var houses = await _pipe.SendRequestAsync("owned_houses");
            if (houses?["error"] != null) error = houses["error"]!.ToString();
            foreach (var h in (houses?["owned"] as JsonArray ?? []).OfType<JsonObject>())
                if (h["ref"]?.ToString() is string r) homes.Add(new(h["name"]?.ToString() ?? r, "house", r, h["location"]?.ToString()));
        }
        catch (McpException ex) { error = ex.Message; }
        // The registry keeps every save's homes; offer only the ones in this game (Steam, 2026-11-24: a homestead built in a session
        // that was never saved was picked as the family home, "Not a reference").
        foreach (var (center, entry) in HomeRegistry.Load())
            if (entry is JsonObject e && (CharacterIds.Same(e["characterId"]?.ToString(), cid) || e["characterId"] == null) && await InThisGame(center))
                homes.Add(new(e["name"]?.ToString() ?? center, "skylink", center, null));
        // Two homes built from one layout share its name: the reference tells them apart.
        foreach (var same in homes.GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            foreach (var h in same.ToList())
                homes[homes.IndexOf(h)] = h with { Name = $"{h.Name} ({h.Ref})" };
        return (homes, cid, error);
    }

    /// <summary>Whether a reference exists in the game that's loaded (a home's centre marker).</summary>
    private async Task<bool> InThisGame(string reference)
    {
        try { return Number(await Console1($"{reference}.getpos x")) != null; }
        catch (McpException) { return false; }
    }

    /// <summary>The main family home if it's in this game: a SkyLink home must be among the homes found here.</summary>
    private static JsonObject? FamilyHomeHere(List<HomeChoice> homes, string? characterId) =>
        FamilyHomes.Of(characterId).FirstOrDefault(f => f["kind"]?.ToString() != "skylink" || homes.Any(h => h.Ref == f["ref"]?.ToString()));

    /// <summary>The home a choice names: "here", "family" (the main family home), a house or SkyLink home by name, or a reference.</summary>
    private static HomeChoice? ResolveHome(string home, List<HomeChoice> homes, string? characterId)
    {
        var key = home.Trim();
        if (key.StartsWith("family", StringComparison.OrdinalIgnoreCase))
            return FamilyHomeHere(homes, characterId) is { } f ? new(f["name"]!.ToString(), f["kind"]!.ToString(), f["ref"]!.ToString(), f["location"]?.ToString()) : null;
        key = key.Replace("(SkyLink home)", "", StringComparison.OrdinalIgnoreCase).Trim();
        return homes.FirstOrDefault(h => h.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || h.Ref.Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? homes.FirstOrDefault(h => h.Name.StartsWith(key, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> HomeOptionNames(List<HomeChoice> homes, string? characterId)
    {
        var names = new List<string> { "here (stays where it stands)" };
        if (FamilyHomeHere(homes, characterId) is { } f) names.Add($"family ({f["name"]})");
        names.AddRange(homes.Select(h => h.Kind == "skylink" ? $"{h.Name} (SkyLink home)" : h.Name));
        return names.Distinct().ToList();
    }

    /// <summary>
    /// Gives a character its home: the spouse through the marriage quest (SetSpouseHome), anyone else through set_home (lives there,
    /// the place counts as theirs). A relative's first home becomes the family home.
    /// </summary>
    private async Task<object> ApplyHome(string refId, string home, string? familyRole)
    {
        if (home.Trim().StartsWith("here", StringComparison.OrdinalIgnoreCase)) return new { home = "here", note = "Stays where it stands." };
        var (homes, cid, error) = await HomeChoices();
        if (ResolveHome(home, homes, cid) is not { } chosen)
            return new { error = $"No home called {home}.", choices = HomeOptionNames(homes, cid), houses = error, note = CharacterChoices.HouseNote };
        string? spouse = null;
        try { spouse = (await SpouseAlias("LoveInterest", "GetActorRef"))?["result"]?.ToString(); } catch (McpException) { }
        object applied;
        if (string.Equals(spouse, refId, StringComparison.OrdinalIgnoreCase))
            applied = chosen.Kind == "skylink" ? await SetSpouseHome("skylink", chosen.Ref) : await SetSpouseHome(chosen.Name);
        else
        {
            var set = await _pipe.SendRequestAsync("set_home", new JsonObject { ["refId"] = refId, ["at"] = chosen.Ref });
            applied = DeserializeResponse(set);
            if (set?["error"] != null) return applied;
        }
        string? family = null;
        if (familyRole != null && cid != null && FamilyHomeHere(homes, cid) == null)
        {
            FamilyHomes.Add(cid, new JsonObject { ["name"] = chosen.Name, ["kind"] = chosen.Kind, ["ref"] = chosen.Ref, ["location"] = chosen.Location }, main: true);
            family = $"{chosen.Name} is now the family home.";
        }
        if (SlotRegistry.SlotForRef(refId) is int slot && SlotRegistry.Load()[slot.ToString()] is JsonObject entry)
        {
            var copy = entry.DeepClone().AsObject();
            copy["home"] = new JsonObject { ["name"] = chosen.Name, ["kind"] = chosen.Kind, ["ref"] = chosen.Ref };
            SlotRegistry.Reserve(slot, copy);
            // FEAT-295: set_home puts the stay-put package on them; a routine they have goes back on (with its own places).
            if (entry["behaviour"]?["plan"] is JsonObject plan)
            {
                string routineNote;
                try
                {
                    await _pipe.SendRequestAsync("apply_behaviour", new JsonObject { ["refId"] = refId, ["plan"] = plan.DeepClone() });
                    routineNote = "Their routine still uses its own places: SetCharacterBehaviour with home 'home' moves it to the new home.";
                }
                catch (McpException ex) { routineNote = "Their routine wasn't put back until the next load: " + ex.Message; }
                return new { home = chosen.Name, kind = chosen.Kind, applied, familyHome = family, routine = routineNote };
            }
        }
        return new { home = chosen.Name, kind = chosen.Kind, applied, familyHome = family };
    }

    [McpServerTool]
    [Description("Where a spawned character lives (FEAT-307). Without home: the choices (the player's own houses, the family home, SkyLink homes). " +
        "home: 'here', 'family', a house by name (Breezehome...) or a SkyLink home. The spouse moves through the marriage quest (SetSpouseHome), so " +
        "'your spouse's house' follows. A relative's first home becomes the family home. Ask the player which.")]
    public async Task<object> SetHome(string refId, string? home = null)
    {
        var (homes, cid, error) = await HomeChoices();
        // FEAT-312: the choices as a question the client can put on a card.
        if (string.IsNullOrWhiteSpace(home))
            return new
            {
                question = new Question("home", "Home", "Where does this character live?",
                    HomeOptionNames(homes, cid).Select(o => o.StartsWith("here", StringComparison.OrdinalIgnoreCase) ? Choice.Of("Here, where they stand", "here") : Choice.Of(o)).ToList()).ToReply(),
                howToAsk = PlayerQuestions.HowToAsk,
                houses = error,
                note = CharacterChoices.HouseNote,
            };
        string? role = null;
        if (SlotRegistry.SlotForRef(refId.Trim()) is int slot) role = SlotRegistry.Load()[slot.ToString()]?["family"]?.GetValue<string?>();
        return await ApplyHome(refId.Trim(), home, role);
    }

    [McpServerTool]
    [Description("The family's homes (FEAT-307), kept per player character: one of the player's own houses or a SkyLink home. Without home: " +
        "the family homes and the choices. home: add one (main: true makes it the one relatives are offered first). remove: a family home's name.")]
    public async Task<object> SetFamilyHome(string? home = null, bool main = true, string? remove = null)
    {
        var (homes, cid, error) = await HomeChoices();
        if (cid == null) return new { error = "No player character (load a game first)." };
        if (!string.IsNullOrWhiteSpace(remove))
            return FamilyHomes.Remove(cid, remove.Trim()) ? new { removed = remove.Trim(), familyHomes = FamilyHomes.Of(cid) } : new { error = $"No family home called {remove}." };
        if (string.IsNullOrWhiteSpace(home))
            return new
            {
                familyHomes = FamilyHomes.Of(cid),
                // FEAT-312: the choices as a question the client can put on a card.
                question = homes.Count == 0 ? null : new Question("home", "Family home", "Which home should the family have?",
                    homes.Select(h => Choice.Of(h.Kind == "skylink" ? $"{h.Name} (SkyLink home)" : h.Name)).ToList()).ToReply(),
                howToAsk = homes.Count == 0 ? null : PlayerQuestions.HowToAsk,
                houses = error,
                note = homes.Count == 0 ? "The player owns no house yet: buy one, or build a SkyLink home (BuildHomeLayout)." : CharacterChoices.HouseNote,
            };
        if (ResolveHome(home, homes, null) is not { } chosen || home.Trim().StartsWith("family", StringComparison.OrdinalIgnoreCase))
            return new { error = $"No house or SkyLink home called {home}.", choices = homes.Select(h => h.Name) };
        FamilyHomes.Add(cid, new JsonObject { ["name"] = chosen.Name, ["kind"] = chosen.Kind, ["ref"] = chosen.Ref, ["location"] = chosen.Location }, main);
        return new { familyHomes = FamilyHomes.Of(cid) };
    }

    /// <summary>A home's own pieces: those given, else SkyLink's record of the home; null when neither exists.</summary>
    private static HashSet<string>? OwnPieces(string center, string? given) =>
        string.IsNullOrWhiteSpace(given)
            ? HomeRegistry.Pieces(center)
            : given.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().ToUpperInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task<string?> CharacterId()
    {
        try { return (await _pipe.SendRequestAsync("get_appearance"))?["characterId"]?.ToString(); } catch (McpException) { return null; }
    }

    [McpServerTool]
    [Description("Save a homestead built in game as a home layout (FEAT-307): every object placed at run time within radius of its centre " +
        "marker (center: that reference, e.g. the marker SetSpouseHome or set_home used), as base objects, offsets and angles, to " +
        "Documents\\My Games\\...\\SkyLinkAI\\HomeLayouts. Only the home's own pieces: those SkyLink built (it keeps a record), or pieces " +
        "(reference IDs) for a home it didn't; never the game's own objects nearby. " +
        "BuildHomeLayout builds it again, here or anywhere.")]
    public async Task<object> SaveHomeLayout(string name, string center, double radius = 1500, bool overwrite = false, string? pieces = null)
    {
        if (string.IsNullOrWhiteSpace(name) || LayoutSlug(name).Length == 0) return new { error = "name is required" };
        var found = await _pipe.SendRequestAsync("placed_objects", new JsonObject { ["center"] = center.Trim(), ["radius"] = radius });
        if (found?["error"] != null) return DeserializeResponse(found);
        var near = (found?["pieces"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var own = OwnPieces(center, pieces);
        if (own == null)
            return new
            {
                error = "SkyLink has no record of this home's pieces. Pass pieces (their reference IDs, comma-separated) from the list below; " +
                    "the game places objects of its own nearby (critters and others), which aren't part of the home.",
                placedNearby = near.Select(p => new { refId = p["refId"]?.ToString(), type = p["type"]?.ToString(), what = p["what"]?.ToString(), offset = p["offset"] }),
            };
        var chosen = near.Where(p => own.Contains(p["refId"]?.ToString() ?? "")).ToList();
        if (chosen.Count == 0) return new { error = "None of the home's pieces are in this game (another save?)." };
        if (pieces != null) HomeRegistry.Record(center.Trim(), name.Trim(), await CharacterId(), chosen.Select(p => p["refId"]!.ToString()));
        var file = Path.Combine(SavedLayouts, LayoutSlug(name) + ".json");
        if (File.Exists(file) && !overwrite) return new { error = $"A layout called {name} exists ({file}). Pass overwrite: true to replace it." };
        var layout = new JsonObject
        {
            ["name"] = name.Trim(),
            ["note"] = "Saved by SkyLink from objects placed in game. Offsets are world units from the centre marker; facing is the marker's angle.",
            ["saved"] = DateTime.Now.ToString("s"),
            ["facing"] = Math.Round(found!["facing"]?.GetValue<double>() ?? 0, 1),
            ["world"] = new JsonObject { ["center"] = found["center"]?.DeepClone() },
            ["pieces"] = new JsonArray(chosen.Select(p => (JsonNode)new JsonObject
            {
                ["role"] = "piece", ["base"] = p["base"]?.DeepClone(), ["offset"] = p["offset"]?.DeepClone(), ["angle"] = p["angle"]?.DeepClone(),
                ["what"] = p["what"]?.DeepClone(), ["placedRef"] = p["refId"]?.DeepClone(),
            }).ToArray()),
        };
        Directory.CreateDirectory(SavedLayouts);
        await File.WriteAllTextAsync(file, layout.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return new { saved = file, pieces = chosen.Count, note = "The centre marker itself isn't a piece: BuildHomeLayout places a new one." };
    }

    [McpServerTool]
    [Description("Build a saved home layout in the world (FEAT-307). Without name: the layouts there are. where: 'here' (default: centred " +
        "distance units in front of the player, turned to face the way the player looks, as when it was built) or 'original' (its " +
        "own spot), or a reference such as an old home's centre marker (rebuilt in the same place, turned the same way; build first, then RemoveHomeLayout the old one). resident: a spawned NPC who lives there (a spouse also moves the marriage quest's house, as SetSpouseHome does). " +
        "The building and its foundation stand with the door at ground level; each yard piece stands on its own ground (the land only: rocks " +
        "aren't seen, so check pieces near rocks). With where 'here' and fit (default true), SkyLink surveys the ground first and moves the " +
        "home up to 300 units or turns it up to 30 degrees to keep pieces off rocks, trees and steep ground; site says what was found. " +
        "clear (FEAT-311; ask the player first): switch off the rocks, trees and clutter in the way (not cliffs and mountain pieces, which " +
        "hide the land's seams); RemoveHomeLayout switches them back on. Check the cleared spots afterwards (seams says which were sunk deep). " +
        "dryRun (default true) says what would be built and where. RemoveHomeLayout takes it away.")]
    public async Task<object> BuildHomeLayout(string? name = null, string where = "here", double distance = 700, string? resident = null, bool dryRun = true,
        bool fit = true, bool clear = false)
    {
        var files = LayoutFiles().ToList();
        if (string.IsNullOrWhiteSpace(name))
            return new
            {
                layouts = files.Select(f =>
                {
                    try { var d = JsonNode.Parse(File.ReadAllText(f.File)); return (object)new { name = d?["name"]?.ToString(), pieces = (d?["pieces"] as JsonArray)?.Count, shipped = f.Shipped, file = f.File }; }
                    catch (Exception ex) { return new { name = Path.GetFileNameWithoutExtension(f.File), error = ex.Message }; }
                }),
            };
        var match = files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f.File).Equals(LayoutSlug(name), StringComparison.OrdinalIgnoreCase)
            || (JsonNode.Parse(File.ReadAllText(f.File))?["name"]?.ToString() ?? "").Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match.File == null) return new { error = $"No layout called {name}. BuildHomeLayout without name lists them." };
        var layout = JsonNode.Parse(await File.ReadAllTextAsync(match.File))!;
        var facing = layout["facing"]?.GetValue<double>() ?? 0;
        var origin = layout["world"]?["center"] as JsonArray;
        where = where.Trim().ToLowerInvariant();

        double cx, cy, cz, turn;
        if (where == "original")
        {
            if (origin is not { Count: 3 }) return new { error = "This layout has no original spot." };
            (cx, cy, cz, turn) = (origin[0]!.GetValue<double>(), origin[1]!.GetValue<double>(), origin[2]!.GetValue<double>(), 0);
        }
        else if (where == "here")
        {
            var px = Number(await Console1("player.getpos x")); var py = Number(await Console1("player.getpos y"));
            var pz = Number(await Console1("player.getpos z")); var heading = Number(await Console1("player.getangle z"));
            if (px == null || py == null || pz == null || heading == null) return new { error = "The player's position couldn't be read." };
            var h = heading.Value * Math.PI / 180;
            (cx, cy, cz, turn) = (px.Value + distance * Math.Sin(h), py.Value + distance * Math.Cos(h), pz.Value, heading.Value - facing);
        }
        else if (System.Text.RegularExpressions.Regex.IsMatch(where, "^[0-9a-f]{8}$"))
        {
            // A home's centre marker (or any reference): rebuild in the same place, turned the same way.
            var rx = Number(await Console1($"{where}.getpos x")); var ry = Number(await Console1($"{where}.getpos y"));
            var rz = Number(await Console1($"{where}.getpos z")); var ra = Number(await Console1($"{where}.getangle z"));
            if (rx == null || ry == null || rz == null || ra == null) return new { error = $"No reference {where} to build at." };
            (cx, cy, cz, turn) = (rx.Value, ry.Value, rz.Value, ra.Value - facing);
        }
        else return new { error = "where must be 'here', 'original' or a reference (a home's centre marker)" };

        var pieces = (layout["pieces"] as JsonArray ?? []).OfType<JsonObject>().Where(p => p["role"]?.ToString() != "center").ToList();
        // The player stands where no piece may go (Steam, 2026-11-24: a fitted home put the tent over Arya).
        (double X, double Y)? playerAt = null;
        if (Number(await Console1("player.getpos x")) is double plx && Number(await Console1("player.getpos y")) is double ply) playerAt = (plx, ply);
        var site = await SurveySite(pieces, cx, cy, turn, fit && where == "here", playerAt, clear);
        if (site.Error != null && where == "here") return new { error = site.Error };
        if (site.Best is { } best) (cx, cy, turn) = (best.X, best.Y, best.Turn);
        var toClear = clear && site.Best != null ? site.Best.Clearable : [];
        var seams = toClear.Where(c => c["sunk"]?.GetValue<double>() > 100 && c["radius"]?.GetValue<double>() > 150)
            .Select(c => $"{c["what"]} ({c["ref"]}) was sunk {c["sunk"]} units into the land: look for a seam or hole where it was").ToList();
        var siteReport = site.Best == null ? null : new
        {
            moved = Math.Round(site.Best.Shift), turnedMore = Math.Round(site.Best.ExtraTurn),
            clear = clear ? new { objects = toClear.Select(c => $"{c["what"]} ({c["ref"]})"), leftStanding = site.Best.TooBig.Count > 0 ? site.Best.TooBig : null, seams = seams.Count > 0 ? seams : null } : null,
            problems = site.Best.Problems.Count > 0 ? site.Best.Problems : null,
            asked = site.Asked is { } a && a != site.Best ? new { problems = a.Problems } : null,
            note = site.Best.Problems.Count == 0 ? "The ground is clear for every piece." :
                site.Best.Score > 1500 ? "No good fit near here: try another spot (more open, flatter)." : "The best fit near here; check these pieces once built.",
        };
        // BUG-134 (GOG, 2026-11-25): rebuilt in place (where a reference) with the player standing in it, pieces went on top of her.
        // Only 'here' can move the home away from her; elsewhere she steps aside first.
        var onPlayer = (site.Best?.Problems ?? []).Where(pr => pr.EndsWith("where the player stands", StringComparison.Ordinal)).ToList();
        if (!dryRun && onPlayer.Count > 0 && !(fit && where == "here"))
            return new { error = "The player is standing where the home goes. Nothing was built: step away from the site (a few metres out), then build again.", pieces = onPlayer };
        var t = turn * Math.PI / 180;
        if (dryRun)
            return new { dryRun = true, layout = layout["name"]?.ToString(), center = new[] { Math.Round(cx), Math.Round(cy) }, turned = Math.Round(turn, 1), pieces = pieces.Count, site = siteReport, note = "Pass dryRun: false to build it." };

        // FEAT-311: room first. The cleared objects are recorded with the home so RemoveHomeLayout puts them back.
        var clearedRefs = new List<string>();
        if (toClear.Count > 0)
        {
            var off = await _pipe.SendRequestAsync("set_refs_enabled", new JsonObject
            {
                ["refs"] = new JsonArray(toClear.Select(c => (JsonNode)c["ref"]!.ToString()).Distinct().ToArray()), ["enabled"] = false,
            });
            clearedRefs = (off?["done"] as JsonArray ?? []).Select(r => r?.ToString()).OfType<string>().ToList();
        }

        // The centre marker on the ground first; every piece then sits where it did relative to it.
        var marker = await _pipe.SendRequestAsync("place_object", new JsonObject { ["base"] = XMarker, ["x"] = cx, ["y"] = cy, ["z"] = cz, ["angle"] = (facing + turn) % 360, ["onGround"] = true });
        if (marker?["error"] != null) return DeserializeResponse(marker);
        var markerRef = marker!["refId"]!.ToString();
        var groundZ = marker["z"]!.GetValue<double>();
        var placed = new List<object>();
        var placedRefs = new List<string>();
        var failed = new List<object>();

        // Where each piece goes, turned clockwise by `turn`, as Skyrim measures angles (0 north, 90 east).
        var spots = new List<(JsonObject Piece, double X, double Y, double Oz)>();
        foreach (var p in pieces)
        {
            if (p["offset"] is not JsonArray { Count: 3 } o) continue;
            double ox = o[0]!.GetValue<double>(), oy = o[1]!.GetValue<double>();
            spots.Add((p, cx + ox * Math.Cos(t) + oy * Math.Sin(t), cy - ox * Math.Sin(t) + oy * Math.Cos(t), o[2]!.GetValue<double>()));
        }
        // Steam, 2026-11-24: all at the marker's height plus the layout's offsets, a slope buried the uphill pieces (the door) and left
        // the downhill ones in the air (table, chairs, the pot over the fire). Now the building and its foundation move as one, with
        // the door at ground level (footing walls hide a drop behind, the hill takes a rise), and each yard piece stands on its own
        // ground; a piece stacked on another (a bed in the tent, the pot over the fire) keeps its height above it.
        var house = spots.FirstOrDefault(s => s.Piece["role"]?.ToString() == "house");
        double? houseZ = null;
        if (house.Piece != null)
        {
            var dx = cx - house.X; var dy = cy - house.Y; var len = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
            var door = new JsonArray(house.X + dx / len * 250, house.Y + dy / len * 250);
            var probe = await _pipe.SendRequestAsync("ground_heights", new JsonObject { ["points"] = new JsonArray(door) });
            if ((probe?["heights"] as JsonArray)?.FirstOrDefault() is JsonValue h && h.TryGetValue<double>(out var doorGround)) houseZ = doorGround - 10;
        }
        var anchors = new Dictionary<(long, long), (double Oz, double Z)>();
        // GOG, 2026-11-25: the pot hung in the air over the fire. Vanilla hangs it from a small cooking spit that stands over the fire
        // (Skyrim.esm, 55 pairs): a piece with aboveGround stands that far above the land at its own spot (the campfire's own height
        // isn't the ground: it sat 30 units under it), and a piece with hangsFrom keeps its height against the piece it names.
        var hung = new Dictionary<string, (double Oz, double Z)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (p, x, y, oz) in spots.OrderBy(s => s.Piece["hangsFrom"] != null ? 1 : 0).ThenBy(s => s.Oz))
        {
            var role = p["role"]?.ToString();
            var built = role is "house" or "foundation" or "footing";
            var key = ((long)Math.Round(x / 20), (long)Math.Round(y / 20));
            var hangsFrom = p["hangsFrom"]?.ToString();
            var aboveGround = p["aboveGround"]?.GetValue<double>();
            double? landZ = null;
            if (aboveGround != null)
            {
                var probe = await _pipe.SendRequestAsync("ground_heights", new JsonObject { ["points"] = new JsonArray(new JsonArray(x, y)) });
                if ((probe?["heights"] as JsonArray)?.FirstOrDefault() is JsonValue g && g.TryGetValue<double>(out var land)) landZ = land;
            }
            var fixedHeight = hangsFrom != null && hung.ContainsKey(hangsFrom) || landZ != null;
            var stacked = !built && !fixedHeight && anchors.ContainsKey(key);
            double z = hangsFrom != null && hung.TryGetValue(hangsFrom, out var from) ? from.Z + oz - from.Oz
                : landZ is double lz ? lz + aboveGround!.Value
                : built && houseZ is double hz ? hz + oz - house.Oz
                : stacked ? anchors[key].Z + oz - anchors[key].Oz
                : groundZ + oz;
            var res = await _pipe.SendRequestAsync("place_object", new JsonObject
            {
                ["base"] = p["base"]?.ToString(), ["x"] = x, ["y"] = y, ["z"] = z,
                ["angle"] = ((p["angle"]?.GetValue<double>() ?? 0) + turn + 360) % 360,
                ["onGround"] = !built && !stacked && !fixedHeight,
            });
            if (res?["error"] != null) { failed.Add(new { what = p["what"]?.ToString(), error = res["error"]!.ToString() }); continue; }
            placed.Add(new { what = p["what"]?.ToString(), refId = res!["refId"]?.ToString() });
            if (res["refId"]?.ToString() is string placedRef) placedRefs.Add(placedRef);
            var placedZ = res["z"]?.GetValue<double>() ?? z;
            if (p["what"]?.ToString() is string what) hung[what] = (oz, placedZ);
            if (!built && !stacked && !fixedHeight) anchors[key] = (oz, placedZ);
        }

        HomeRegistry.Record(markerRef, layout["name"]?.ToString() ?? name, await CharacterId(), placedRefs, clearedRefs);

        object? residentResult = null;
        if (!string.IsNullOrWhiteSpace(resident))
        {
            // BUG-136 (GOG, 2026-11-25): a relative living here didn't make it the family home, and wasn't recorded as living here.
            // The same path as SetHome: the spouse through the marriage quest, a relative's first home becomes the family home.
            var role = SlotRegistry.SlotForRef(resident.Trim()) is int rs ? SlotRegistry.Load()[rs.ToString()]?["family"]?.ToString() : null;
            residentResult = await ApplyHome(resident.Trim(), markerRef, role);
        }
        return new { built = layout["name"]?.ToString(), center = markerRef, placed = placed.Count, failed, site = siteReport, resident = residentResult, pieces = placed,
            note = "The marker is the home's centre: set_home and SetSpouseHome take it, SaveHomeLayout and RemoveHomeLayout start from it." };
    }

    private sealed record SiteFit(double X, double Y, double Turn, double Shift, double ExtraTurn, double Score, List<string> Problems,
        List<JsonObject> Clearable, List<string> TooBig);

    /// <summary>FEAT-311: objects bigger than this (cliffs, mountain pieces) stay: they often hide the land's seams.</summary>
    private const double ClearMaxRadius = 600;

    /// <summary>
    /// FEAT-307: the ground under each piece where the home would go, and (fit) the best of that spot moved up to 300 units or turned up
    /// to 30 degrees (Cory, 2026-11-24, after a Reach build had the tent in rocks and the door in the ground). Scored by objects in the
    /// way and rise under each footprint; the building takes more slope than a yard piece (its foundation and footing hide a drop).
    /// </summary>
    private async Task<(SiteFit? Best, SiteFit? Asked, string? Error)> SurveySite(List<JsonObject> pieces, double cx, double cy, double turn, bool fit,
        (double X, double Y)? playerAt = null, bool clear = false)
    {
        var candidates = new List<(double X, double Y, double Turn, double Shift, double ExtraTurn)> { (cx, cy, turn, 0, 0) };
        if (fit)
            foreach (var extra in new[] { 0.0, -30, 30, -15, 15 })
                foreach (var r in new[] { 0.0, 150, 300 })
                    for (var k = 0; k < (r == 0 ? 1 : 8); k++)
                    {
                        if (r == 0 && extra == 0) continue;
                        var a = k * Math.PI / 4;
                        candidates.Add((cx + r * Math.Sin(a), cy + r * Math.Cos(a), turn + extra, r, extra));
                    }
        var points = new JsonArray();
        var placedPieces = pieces.Where(p => p["offset"] is JsonArray { Count: 3 }).ToList();
        foreach (var c in candidates)
        {
            var t = c.Turn * Math.PI / 180;
            foreach (var p in placedPieces)
            {
                var o = (JsonArray)p["offset"]!;
                double ox = o[0]!.GetValue<double>(), oy = o[1]!.GetValue<double>();
                points.Add(new JsonObject
                {
                    ["x"] = c.X + ox * Math.Cos(t) + oy * Math.Sin(t), ["y"] = c.Y - ox * Math.Sin(t) + oy * Math.Cos(t),
                    ["base"] = p["base"]?.ToString(), ["angle"] = ((p["angle"]?.GetValue<double>() ?? 0) + c.Turn + 360) % 360,
                });
            }
        }
        JsonNode? survey;
        try { survey = await _pipe.SendRequestAsync("ground_survey", new JsonObject { ["points"] = points }); }
        catch (McpException ex) { return (null, null, ex.Message); }
        if (survey?["error"] != null) return (null, null, survey["error"]!.ToString());
        var spots = survey?["spots"] as JsonArray ?? [];
        SiteFit? best = null, asked = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            double score = c.Shift * 0.3 + Math.Abs(c.ExtraTurn) * 2;
            var problems = new List<string>();
            var clearable = new Dictionary<string, JsonObject>();
            var tooBig = new HashSet<string>();
            // The building: its foundation and footing hide a drop behind it down to the footing's depth, and the door stands at ground
            // level, so the slope that matters is ground behind the house higher than at the house (it buries the back wall) or lower than
            // the footing reaches (it floats). The GOG homestead stood on a 290-unit slope falling away behind it, as designed.
            double? houseGround = null, houseOz = null, footingDepth = null;
            for (var j = 0; j < placedPieces.Count; j++)
                if (placedPieces[j]["role"]?.ToString() == "house" && spots[i * placedPieces.Count + j]?["ground"] is JsonValue hg)
                {
                    houseGround = hg.GetValue<double>();
                    houseOz = ((JsonArray)placedPieces[j]["offset"]!)[2]!.GetValue<double>();
                }
            var lowest = placedPieces.Where(p => p["role"]?.ToString() is "foundation" or "footing").Select(p => ((JsonArray)p["offset"]!)[2]!.GetValue<double>()).DefaultIfEmpty().Min();
            if (houseOz is double ho) footingDepth = ho - lowest;
            // Stacked pieces (the bed in the tent, the pot over the fire) share their base's spot: count each spot once.
            var seen = new HashSet<(long, long)>();
            for (var j = 0; j < placedPieces.Count; j++)
            {
                var p = placedPieces[j];
                var s = spots[i * placedPieces.Count + j] as JsonObject;
                var what = p["what"]?.ToString() is { Length: > 0 } named ? named : p["base"]?.ToString() ?? "a piece";
                var o = (JsonArray)p["offset"]!;
                if (p["hangsFrom"] != null) continue;   // hangs from another piece (the pot from the spit), off the ground
                if (!seen.Add(((long)Math.Round(o[0]!.GetValue<double>() / 20), (long)Math.Round(o[1]!.GetValue<double>() / 20)))) continue;
                if (s?["land"]?.GetValue<bool>() != true) { score += 10000; problems.Add($"{what}: no land under it"); continue; }
                if (playerAt is { } pl && points[i * placedPieces.Count + j] is JsonObject pt &&
                    Math.Sqrt(Math.Pow(pt["x"]!.GetValue<double>() - pl.X, 2) + Math.Pow(pt["y"]!.GetValue<double>() - pl.Y, 2)) < s["radius"]!.GetValue<double>() + 80)
                {
                    score += 5000;
                    problems.Add($"{what}: where the player stands");
                }
                var role = p["role"]?.ToString();
                var built = role is "house" or "foundation" or "footing";
                var rise = s["rise"]!.GetValue<double>();
                var objects = s["objects"]!.GetValue<int>();
                if (!built && rise > 40) { score += (rise - 40) * 1.5; if (rise > 60) problems.Add($"{what}: ground rises {Math.Round(rise)} units under it"); }
                if (built && role != "house" && houseGround is double hg2 && s["ground"] is JsonValue g)
                {
                    var diff = g.GetValue<double>() - hg2;
                    if (diff > 60) { score += (diff - 60) * 3; problems.Add($"{what}: the ground behind the house is {Math.Round(diff)} units higher (the back would be buried)"); }
                    else if (footingDepth is double depth && -diff > depth - 40) { score += (-diff - depth + 40) * 3; problems.Add($"{what}: the ground drops {Math.Round(-diff)} units, below the footing"); }
                }
                if (objects > 0)
                {
                    var inWay = (s["refs"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                    // With clear, what can be switched off costs little (a nearer, flatter spot still wins); cliffs stay and count.
                    var staying = clear ? inWay.Where(r => r["radius"]!.GetValue<double>() > ClearMaxRadius).ToList() : inWay;
                    if (clear)
                    {
                        foreach (var r in inWay.Where(r => r["radius"]!.GetValue<double>() <= ClearMaxRadius)) { clearable[r["ref"]!.ToString()] = r; score += 20; }
                        foreach (var r in staying) tooBig.Add($"{r["what"]} ({r["ref"]})");
                    }
                    if (staying.Count > 0)
                    {
                        score += staying.Count * (built ? 400 : 150) + staying.Max(r => r["radius"]!.GetValue<double>()) * 0.5;
                        problems.Add($"{what}: {staying.Count} in the way ({string.Join(", ", staying.Select(r => r["what"]?.ToString()).Distinct())})");
                    }
                }
            }
            var result = new SiteFit(c.X, c.Y, c.Turn, c.Shift, c.ExtraTurn, Math.Round(score), problems, clearable.Values.ToList(), tooBig.ToList());
            if (i == 0) asked = result;
            if (best == null || result.Score < best.Score) best = result;
        }
        return (best, asked, null);
    }

    [McpServerTool]
    [Description("Take a home built in game away (FEAT-307): every object placed at run time within radius of its centre marker, and the " +
        "marker. Residents stay where they are (the result names them: give them another home); a family home stops being one; what was cleared to " +
        "make room (BuildHomeLayout clear) is switched back on. dryRun (default true) lists what would go.")]
    public async Task<object> RemoveHomeLayout(string center, double radius = 1500, bool dryRun = true, string? pieces = null)
    {
        var found = await _pipe.SendRequestAsync("placed_objects", new JsonObject { ["center"] = center.Trim(), ["radius"] = radius });
        if (found?["error"] != null) return DeserializeResponse(found);
        var own = OwnPieces(center, pieces);
        if (own == null) return new { error = "SkyLink has no record of this home's pieces, so nothing was removed. Pass pieces (reference IDs, comma-separated)." };
        var refs = (found?["pieces"] as JsonArray ?? []).OfType<JsonObject>().Where(p => own.Contains(p["refId"]?.ToString() ?? ""))
            .Select(p => (p["refId"]?.ToString(), p["what"]?.ToString())).ToList();
        refs.Add((center.Trim(), "centre marker"));
        if (dryRun) return new { dryRun = true, wouldRemove = refs.Select(r => new { refId = r.Item1, what = r.Item2 }), wouldRestore = HomeRegistry.Cleared(center).Count, note = "Pass dryRun: false to remove them." };
        var removed = 0;
        foreach (var (refId, _) in refs)
            if ((await _pipe.SendRequestAsync("remove_object", new JsonObject { ["refId"] = refId }))?["removed"]?.GetValue<bool>() == true) removed++;
        // FEAT-311: what was cleared for the home comes back.
        var cleared = HomeRegistry.Cleared(center);
        object? restored = null;
        if (cleared.Count > 0)
        {
            var on = await _pipe.SendRequestAsync("set_refs_enabled", new JsonObject { ["refs"] = new JsonArray(cleared.Select(r => (JsonNode)r).ToArray()), ["enabled"] = true });
            restored = new { objects = (on?["done"] as JsonArray)?.Count ?? 0, of = cleared.Count };
        }
        if (removed == refs.Count) HomeRegistry.Forget(center);
        // Steam, 2026-11-24: a removed homestead stayed the family home, pointing at a marker that was gone.
        var familyLists = FamilyHomes.RemoveEverywhere(center.Trim());
        var residents = SlotRegistry.Load().Select(kv => kv.Value as JsonObject)
            // BUG-133 (GOG, 2026-11-25): a spouse's home was kept as a bare reference, and reading ["ref"] of it threw after the
            // home was already gone, so the reply was a bare error and named no one. Both forms are read now.
            .Where(e => string.Equals(e?["home"] switch { JsonObject h => h["ref"]?.ToString(), JsonValue v => v.ToString(), _ => null },
                center.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(e => $"{e!["name"]} ({e["refId"]})").ToList();
        return new
        {
            removed, of = refs.Count, restored,
            familyHome = familyLists > 0 ? "It was the family home and isn't any more: SetFamilyHome sets another." : null,
            residents = residents.Count > 0 ? residents : null,
            note = residents.Count > 0 ? "These lived there: give each another home (SetHome)." : null,
        };
    }

    // The game's marriage quest after the wedding (RelationshipMarriageFIN) and its house numbers (RelationshipMarriageSpouseHouseScript).
    private const string SpouseQuest = "00021382";
    private static readonly (int Number, string Alias, string[] Names)[] PlayerHouses =
    [
        (1, "SolitudeHouse", ["solitude", "proudspire", "proudspire manor"]),
        (2, "WindhelmHouse", ["windhelm", "hjerim"]),
        (3, "MarkarthHouse", ["markarth", "vlindrel", "vlindrel hall"]),
        (4, "RiftenHouse", ["riften", "honeyside"]),
        (5, "WhiterunHouse", ["whiterun", "breezehome"]),
        (6, "FalkreathHouse", ["falkreath", "lakeview", "lakeview manor"]),
        (7, "HjaalmarchHouse", ["hjaalmarch", "morthal", "windstad", "windstad manor"]),
        (8, "PaleHouse", ["pale", "dawnstar", "heljarchen", "heljarchen hall"]),
    ];

    /// <summary>Calls a ReferenceAlias function on one of the marriage quest's aliases.</summary>
    private async Task<JsonNode?> SpouseAlias(string alias, string function, params JsonNode?[] args)
    {
        var h = await _pipe.SendRequestAsync("alias_handle", new JsonObject { ["quest"] = SpouseQuest, ["alias"] = alias });
        if (h?["error"] != null) throw new McpException(h["error"]!.ToString());
        return await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
        {
            ["className"] = h!["type"]!.ToString(), ["functionName"] = function, ["target"] = h["handle"]!.ToString(), ["args"] = new JsonArray(args),
        });
    }

    [McpServerTool]
    [Description("Move or reset where the player's spouse lives, after the wedding (FEAT-307), for any spouse (a SkyLink character or the " +
        "game's own). home: one of the player's houses (Breezehome/Whiterun, Honeyside/Riften, Proudspire/Solitude, Hjerim/Windhelm, " +
        "Vlindrel Hall/Markarth, Lakeview/Falkreath, Windstad/Hjaalmarch, Heljarchen/Pale), moved the way the game's own 'live in my house' " +
        "talk does; or 'skylink' with at: a reference (a SkyLink home's marker) for a spawned spouse, who then lives there and the quest's " +
        "'Visit your spouse's house' marker points to it. completeVisit: mark that objective done. Ask the player which home first.")]
    public async Task<object> SetSpouseHome(string home, string? at = null, bool completeVisit = false)
    {
        string? spouse;
        try { spouse = (await SpouseAlias("LoveInterest", "GetActorRef"))?["result"]?.ToString(); }
        catch (McpException ex) { return new { error = ex.Message }; }
        // BUG-138: before any wedding the empty alias came back as something that isn't a reference, and the move failed with a raw
        // script error. Married means a real reference.
        if (!uint.TryParse(spouse?.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var spouseId) || spouseId == 0)
            return new { error = "The player isn't married (the marriage quest has no spouse). Nothing was changed." };
        // GOG retest, 2026-11-25: the quest still named a spouse removed with RemoveSpawnedNpc, and was "moved".
        try
        {
            var gone = await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "ObjectReference", ["functionName"] = "IsDeleted", ["target"] = spouse!.Trim(), ["args"] = new JsonArray(),
            });
            var disabled = await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "ObjectReference", ["functionName"] = "IsDisabled", ["target"] = spouse.Trim(), ["args"] = new JsonArray(),
            });
            if (gone?["result"]?.GetValue<bool?>() == true || disabled?["result"]?.GetValue<bool?>() == true)
                return new { error = $"The marriage quest still names {spouse}, who has been removed from the game. Nothing was changed.", spouse };
        }
        catch (McpException) { }
        var key = home.Trim().ToLowerInvariant();
        var steps = new List<string>();
        try
        {
            if (PlayerHouses.FirstOrDefault(h => h.Names.Contains(key) || h.Alias.Equals(home.Trim(), StringComparison.OrdinalIgnoreCase)) is { Alias: not null } house)
            {
                // BUG-139 (GOG, 2026-11-25): Breezehome was given to the spouse though the player owned no house. Only her own houses.
                var owned = await _pipe.SendRequestAsync("owned_houses");
                var ownedList = (owned?["owned"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                if (ownedList.FirstOrDefault(o => house.Names.Contains(o["name"]?.ToString()?.ToLowerInvariant() ?? "")) is not { } houseInfo)
                    return new
                    {
                        error = $"The player doesn't own {home.Trim()}, so the spouse can't move there. Nothing was changed.",
                        ownedHouses = ownedList.Select(o => o["name"]?.ToString()).ToList(),
                        note = ownedList.Count == 0 ? "The player owns no house yet: a SkyLink home ('skylink' with at) is the other way." : null,
                    };
                // The game's own move: clears every house alias and puts the spouse in this one, whose package keeps them there.
                var moved = await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
                {
                    ["className"] = "RelationshipMarriageSpouseHouseScript", ["functionName"] = "MoveSpouseAdoption", ["target"] = SpouseQuest,
                    ["args"] = new JsonArray(spouse, house.Number),
                });
                if (moved?["error"] != null) return DeserializeResponse(moved);
                steps.Add($"moved to {house.Alias} (the game's own move)");
                completeVisit = true;  // the spouse's own house no longer matters
                // GOG, 2026-11-25: the game's move left the editor location (and SkyLink's record) at the SkyLink home the spouse had
                // before. The house becomes their place too, so packages "near editor location" and FinalizeCharacter agree.
                if (houseInfo["ref"]?.ToString() is string houseRef)
                {
                    var set = await _pipe.SendRequestAsync("set_home", new JsonObject { ["refId"] = spouse, ["at"] = houseRef });
                    if (set?["error"] == null) steps.Add($"{houseInfo["name"]} is their place (editor location)");
                    // BUG-141: the quest's house marker stayed at the SkyLink home they had before. It points at the house now.
                    try { await SpouseAlias("HouseCenter", "ForceRefTo", houseRef); steps.Add("the quest's house marker points to it"); }
                    catch (McpException) { }
                    if (SlotRegistry.SlotForRef(spouse) is int houseSlot && SlotRegistry.Load()[houseSlot.ToString()] is JsonObject houseEntry)
                    {
                        var copy = houseEntry.DeepClone().AsObject();
                        copy["home"] = new JsonObject { ["name"] = houseInfo["name"]?.ToString(), ["kind"] = "house", ["ref"] = houseRef };
                        SlotRegistry.Reserve(houseSlot, copy);
                    }
                }
            }
            else if (key == "skylink")
            {
                if (string.IsNullOrWhiteSpace(at)) return new { error = "at: the home's marker reference is needed with home 'skylink'." };
                foreach (var h in PlayerHouses) await SpouseAlias(h.Alias, "Clear");
                for (var i = 1; i <= 20; i++) { try { await SpouseAlias($"CCHouse{i:00}", "Clear"); } catch (McpException) { } }
                // SpouseHouse has no package of its own: the spouse keeps their own AI, which SkyLink's home gives them.
                await SpouseAlias("SpouseHouse", "ForceRefTo", spouse);
                var set = await _pipe.SendRequestAsync("set_home", new JsonObject { ["refId"] = spouse, ["at"] = at.Trim() });
                if (set?["error"] != null) return DeserializeResponse(set);
                await SpouseAlias("HouseCenter", "ForceRefTo", at.Trim());
                // The map follows the alias at once; the compass keeps its old target until the objective is shown again (GOG, 2026-11-23).
                foreach (var shown in new[] { "[10, false, false]", "[10, true, true]" })
                {
                    await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
                    {
                        ["className"] = "Quest", ["functionName"] = "SetObjectiveDisplayed", ["target"] = SpouseQuest, ["args"] = JsonNode.Parse(shown),
                    });
                }
                steps.Add("lives at the SkyLink home; the quest's house marker (map and compass) points there");
                if (SlotRegistry.SlotForRef(spouse) is int slot && SlotRegistry.Load()[slot.ToString()] is JsonObject entry)
                {
                    var copy = entry.DeepClone().AsObject();
                    copy["home"] = new JsonObject
                    {
                        ["name"] = HomeRegistry.Load()[at.Trim()]?["name"]?.ToString() ?? "SkyLink home", ["kind"] = "skylink", ["ref"] = at.Trim(),
                    };
                    SlotRegistry.Reserve(slot, copy);
                }
            }
            else return new { error = "home: one of the player's houses (Breezehome, Honeyside, Proudspire, Hjerim, Vlindrel Hall, Lakeview, Windstad, Heljarchen) or 'skylink' with at." };
            if (completeVisit)
            {
                // BUG-141 (GOG, 2026-11-25): setting stage 25 left 'Visit your spouse's house' open on the journal, though the reply said
                // completed. The objective itself is marked done now, and read back.
                await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
                {
                    ["className"] = "Quest", ["functionName"] = "SetObjectiveCompleted", ["target"] = SpouseQuest, ["args"] = new JsonArray(10, true),
                });
                var done = await _pipe.SendRequestAsync("call_papyrus_function", new JsonObject
                {
                    ["className"] = "Quest", ["functionName"] = "IsObjectiveCompleted", ["target"] = SpouseQuest, ["args"] = new JsonArray(10),
                });
                steps.Add(done?["result"]?.GetValue<bool?>() == true ? "'Visit your spouse's house' completed" : "'Visit your spouse's house' couldn't be marked done");
            }
        }
        catch (McpException ex) { return new { error = ex.Message, done = steps }; }
        return new { spouse, home, done = steps };
    }
}
