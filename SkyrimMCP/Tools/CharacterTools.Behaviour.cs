using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SkyrimMCP.Characters;

namespace SkyrimMCP.Tools;

/// <summary>
/// FEAT-295: what a made character does through the day, beyond standing about: stay at a place, a daily routine (sleep, meals, work),
/// guard a spot, or go between two places by the hour. Live through SkyLinkAI.esp's behaviour packages, kept in slots.json and put back
/// after every load by the plugin (ReapplySlots); ExportCharacter writes the same routine into the character's own mod.
/// </summary>
public partial class CharacterTools
{
    [McpServerTool]
    [Description("Give a made character (SkyLinkAI.esp slot) a routine (FEAT-295). routine: 'stay' (stays around a place all day, sleeps there at " +
        "night), 'daily' (sleeps and eats at home, works at a place by day), 'guard' (stands watch at a spot by day, sleeps at home) or 'travel' " +
        "(spends set hours at another place, the rest at home). place: the stay place, work place, guard post or other place: 'here' (where the " +
        "player stands now; walk the player there first) or a reference ID (a bed, a chair, a marker). home: 'home' (the home SetHome gave, the " +
        "default when there is one), 'here' or a reference ID. Hours 0-23: sleepAt/wakeAt (default 22 and 6), breakfastAt/dinnerAt (7 and 18), " +
        "from/to (work 8-18, guard 8-20, travel 8-18). sleep false: no bedtime. meals: breakfast and dinner (default on for daily). Kept with the " +
        "character in every save of this game and in an export. Following the player comes first: a follower keeps it for when dismissed.")]
    public async Task<object> SetCharacterBehaviour(string refId, string routine, string? place = null, string? home = null, int sleepAt = 22, int wakeAt = 6,
        int breakfastAt = 7, int dinnerAt = 18, int? from = null, int? to = null, bool sleep = true, bool? meals = null)
    {
        refId = refId.Trim();
        routine = (routine ?? "").Trim().ToLowerInvariant();
        if (routine is not ("stay" or "daily" or "guard" or "travel")) return new { error = "routine must be stay, daily, guard or travel." };
        foreach (var (label, hour) in new[] { ("sleepAt", sleepAt), ("wakeAt", wakeAt), ("breakfastAt", breakfastAt), ("dinnerAt", dinnerAt), ("from", from ?? 0), ("to", to ?? 0) })
            if (hour is < 0 or > 23) return new { error = $"{label} is an hour from 0 to 23." };
        if (SlotRegistry.SlotForRef(refId) is not int slot || SlotRegistry.Load()[slot.ToString()] is not JsonObject entry)
            return new { error = "Only characters in SkyLinkAI.esp's NPC slots can be given a routine (SpawnNpc made with the slot plugin)." };
        if (routine == "travel" && string.IsNullOrWhiteSpace(place)) return new { error = "travel needs place: the other place ('here' or a reference ID)." };
        if (sleep && HoursBetween(sleepAt, wakeAt) == 0) return new { error = "sleepAt and wakeAt are the same hour." };
        var (dayFrom, dayTo) = (from ?? 8, to ?? (routine == "guard" ? 20 : 18));
        if (routine != "stay" && HoursBetween(dayFrom, dayTo) == 0 && (routine != "daily" || place != null)) return new { error = "from and to are the same hour." };
        var eat = meals ?? routine == "daily";

        var old = entry["behaviour"] as JsonObject;
        var slotNumber = Behaviour.FreeSlot(SlotRegistry.Load(), old?["plan"]?["slot"]?.GetValue<int>());
        if (slotNumber is not int behaviourSlot) return new { error = $"All {Behaviour.Slots} behaviour slots are in use: clear another character's routine first (ClearCharacterBehaviour)." };

        // The places, each found or marked once: "here" twice is one marker.
        var made = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var newMarkers = new List<string>();
        async Task<JsonObject> Find(string text)
        {
            text = text.Trim();
            if (made.TryGetValue(text, out var known)) return known;
            JsonObject p;
            if (text.Equals("here", StringComparison.OrdinalIgnoreCase)) p = new JsonObject { ["mode"] = "here" };
            else if (text.Equals("home", StringComparison.OrdinalIgnoreCase))
                p = new JsonObject { ["mode"] = "ref", ["refId"] = entry["home"]?["ref"]?.ToString() ?? throw new McpException("This character has no home yet (SetHome gives one): use home 'here' or a reference ID.") };
            else p = new JsonObject { ["mode"] = "ref", ["refId"] = text };
            var found = await _pipe.SendRequestAsync("behaviour_place", p) as JsonObject ?? throw new McpException("The plugin gave no place.");
            if (found["placed"]?.GetValue<bool>() == true && found["refId"]?.ToString() is string marker) newMarkers.Add(marker);
            made[text] = found;
            return found;
        }
        var homeText = home ?? (entry["home"]?["ref"] != null ? "home" : null);
        var places = new Dictionary<int, JsonObject>();
        try
        {
            switch (routine)
            {
                case "stay":
                    places[Behaviour.Home] = await Find(place ?? homeText ?? "here");
                    break;
                case "daily" or "travel":
                    places[Behaviour.Home] = await Find(homeText ?? "here");
                    if (place != null) places[Behaviour.Work] = await Find(place);
                    break;
                case "guard":
                    places[Behaviour.Guard] = await Find(place ?? "here");
                    places[Behaviour.Home] = homeText != null ? await Find(homeText) : places[Behaviour.Guard];
                    break;
            }
        }
        catch (McpException ex)
        {
            await RemoveMarkers(newMarkers);
            return new { error = ex.Message };
        }
        places[Behaviour.Sleep] = places[Behaviour.Home];

        var activities = new List<(int Index, int Hour, int Minutes)>();
        if (sleep) activities.Add((0, sleepAt, HoursBetween(sleepAt, wakeAt) * 60));
        if (eat) { activities.Add((1, breakfastAt, 60)); activities.Add((2, dinnerAt, 60)); }
        if (places.ContainsKey(Behaviour.Work)) activities.Add((3, dayFrom, HoursBetween(dayFrom, dayTo) * 60));
        if (routine == "guard") activities.Add((4, dayFrom, HoursBetween(dayFrom, dayTo) * 60));
        activities.Add((5, -1, 0));
        var plan = Behaviour.Plan(behaviourSlot, activities, places);

        JsonNode? applied;
        try { applied = await _pipe.SendRequestAsync("apply_behaviour", new JsonObject { ["refId"] = refId, ["plan"] = plan.DeepClone() }); }
        catch (McpException ex)
        {
            await RemoveMarkers(newMarkers);
            return new { error = ex.Message };
        }

        // Markers of the routine this one replaces that it no longer uses.
        var keep = places.Values.Select(p => p["refId"]?.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var oldMarkers = (old?["markers"] as JsonArray ?? []).Select(m => m?.ToString()).OfType<string>().ToList();
        await RemoveMarkers(oldMarkers.Where(m => !keep.Contains(m)));
        var behaviour = new JsonObject
        {
            ["routine"] = routine, ["plan"] = plan, ["set"] = DateTime.Now.ToString("s"),
            ["places"] = new JsonObject(places.Where(kv => kv.Key != Behaviour.Sleep).Select(kv => KeyValuePair.Create(Behaviour.PlaceNames[kv.Key], (JsonNode?)kv.Value.DeepClone()))),
            ["markers"] = new JsonArray(oldMarkers.Where(keep.Contains).Concat(newMarkers).Distinct().Select(m => (JsonNode)m).ToArray()),
        };
        var copy = entry.DeepClone().AsObject();
        copy["behaviour"] = behaviour;
        SlotRegistry.Reserve(slot, copy);
        var name = entry["name"]?.ToString() ?? "The character";
        await NotifyInGame($"{name}: new routine ({routine})");
        return new
        {
            routine = Describe(name, behaviour),
            places = PlaceSummary(behaviour),
            doingNow = DoingNow(applied?["current"]),
            following = applied?["following"]?.GetValue<bool>() == true ? "Following the player now: the routine starts once dismissed." : null,
            notInThisSave = applied?["skipped"] is JsonArray { Count: > 0 } skipped ? skipped : null,
            note = "Kept with the character and put back after every load. ExportCharacter writes it into their own mod (places near lasting base game references).",
        };
    }

    [McpServerTool]
    [Description("The routines of made characters (FEAT-295): what each does by the hour and where. refId: one character, with what the game has them doing now.")]
    public async Task<object> ListCharacterBehaviour(string? refId = null)
    {
        var all = SlotRegistry.Load();
        var rows = all.Where(kv => kv.Value?["behaviour"] is JsonObject && (refId == null || string.Equals(kv.Value?["refId"]?.ToString(), refId.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Select(kv => new
            {
                slot = kv.Key, name = kv.Value!["name"]?.ToString(), refId = kv.Value["refId"]?.ToString(),
                routine = Describe(kv.Value["name"]?.ToString() ?? "They", (JsonObject)kv.Value["behaviour"]!), places = PlaceSummary((JsonObject)kv.Value["behaviour"]!),
            }).ToList();
        object? now = null;
        if (refId != null)
        {
            try
            {
                var status = await _pipe.SendRequestAsync("behaviour_status", new JsonObject { ["refId"] = refId.Trim() }) as JsonObject;
                if (status != null && status["current"] != null) status["current"] = DoingNow(status["current"]);
                now = DeserializeResponse(status);
            }
            catch (McpException ex) { now = new { error = ex.Message }; }
        }
        return new
        {
            characters = rows, now,
            note = rows.Count == 0 ? "No made character has a routine; they stay around where they are (or keep their template's schedule)." : $"{rows.Count} of {Behaviour.Slots} behaviour slots in use.",
        };
    }

    [McpServerTool]
    [Description("Take a made character's routine away (FEAT-295): they stay around where they are again, and the markers made for it are removed.")]
    public async Task<object> ClearCharacterBehaviour(string refId)
    {
        refId = refId.Trim();
        if (SlotRegistry.SlotForRef(refId) is not int slot || SlotRegistry.Load()[slot.ToString()] is not JsonObject entry) return new { error = "Not a character in SkyLinkAI.esp's NPC slots." };
        if (entry["behaviour"] is not JsonObject behaviour) return new { error = $"{entry["name"]} has no routine." };
        JsonNode? cleared;
        try { cleared = await _pipe.SendRequestAsync("clear_behaviour", new JsonObject { ["refId"] = refId }); }
        catch (McpException ex) { return new { error = ex.Message }; }
        var removed = await RemoveMarkers((behaviour["markers"] as JsonArray ?? []).Select(m => m?.ToString()).OfType<string>());
        var copy = entry.DeepClone().AsObject();
        copy.Remove("behaviour");
        SlotRegistry.Reserve(slot, copy);
        return new { cleared = entry["name"]?.ToString(), markersRemoved = removed, doingNow = DoingNow(cleared?["current"]), note = "They stay around where they are now." };
    }

    private static int HoursBetween(int from, int to) => Behaviour.HoursBetween(from, to);

    /// <summary>Removes markers SkyLink placed for routines; returns how many went. A marker not in this save is skipped.</summary>
    private async Task<int> RemoveMarkers(IEnumerable<string> markers)
    {
        var n = 0;
        foreach (var m in markers)
        {
            try { await _pipe.SendRequestAsync("remove_object", new JsonObject { ["refId"] = m }); n++; }
            catch (McpException ex)
            {
                // Steam test 2026-11-28: markersRemoved said 0 when the marker was gone (cleared with the routine first). A marker
                // that no longer exists counts as removed.
                if (!await InThisGame(m)) n++;
                else Console.Error.WriteLine($"FEAT-295: marker {m} not removed: {ex.Message}");
            }
        }
        return n;
    }

    private static object PlaceSummary(JsonObject behaviour) =>
        (behaviour["places"] as JsonObject ?? []).Select(kv => new
        {
            place = kv.Key, at = kv.Value?["cell"]?.ToString() ?? kv.Value?["location"]?.ToString(), reference = kv.Value?["refId"]?.ToString(),
            markerMadeBySkyLink = kv.Value?["placed"]?.GetValue<bool>() == true,
            forExport = kv.Value?["lasting"] is JsonObject l ? $"{l["what"]} {l["distance"]} units away" : "none near (an export leaves out what happens here)",
        }).ToList();

    /// <summary>The routine in plain words, hour by hour.</summary>
    private static string Describe(string name, JsonObject behaviour)
    {
        static string H(int h) => $"{h:00}:00";
        var parts = new List<string>();
        foreach (var p in (behaviour["plan"]?["packages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var i = p["index"]?.GetValue<int>() ?? -1;
            var hour = p["hour"]?.GetValue<int>() ?? 0;
            var end = (hour + (p["minutes"]?.GetValue<int>() ?? 0) / 60) % 24;
            parts.Add(i switch
            {
                0 => $"sleeps {H(hour)}-{H(end)} at home",
                1 => $"has breakfast at {H(hour)}",
                2 => $"has dinner at {H(hour)}",
                3 => $"spends {H(hour)}-{H(end)} at {behaviour["places"]?["work"]?["cell"] ?? "the other place"}",
                4 => $"stands guard {H(hour)}-{H(end)}",
                5 => behaviour["routine"]?.ToString() == "stay" ? "otherwise stays around the place" : "otherwise stays around home",
                _ => "",
            });
        }
        return $"{name} {string.Join(", ", parts.Where(s => s.Length > 0))}.";
    }

    /// <summary>
    /// The package a character is running, with the routine's activity in words when it is one of SkyLinkAI.esp's behaviour packages
    /// (Steam test 2026-11-28: ListCharacterBehaviour gave only "SkyLinkAI.esp|000B13").
    /// </summary>
    private static JsonNode? DoingNow(JsonNode? current)
    {
        if (current is not JsonObject o) return current?.DeepClone();
        var copy = o.DeepClone().AsObject();
        var stable = o["stableId"]?.ToString() ?? "";
        var bar = stable.IndexOf('|');
        if (bar > 0 && stable[..bar].Equals("SkyLinkAI.esp", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(stable[(bar + 1)..], System.Globalization.NumberStyles.HexNumber, null, out var local)
            && local >= Behaviour.PackageBase && local < Behaviour.PackageBase + 16 * Behaviour.Stride)
        {
            var index = (int)((local - Behaviour.PackageBase) % Behaviour.Stride);
            if (index < Behaviour.Activities.Length) copy["activity"] = Behaviour.Activities[index].Name;
        }
        else copy["activity"] = "not part of the routine (a follower, quest or scene package, or the game's own)";
        return copy;
    }
}
