using System.Text.Json.Nodes;
using SkyrimMCP.Plugins;

namespace SkyrimMCP.Characters;

/// <summary>
/// FEAT-295: a made character's routine. Places: home, a sleeping place, a work place and a guard post. Activities, in the order the
/// game tries them (the first whose hours have come and whose place exists wins): sleep, breakfast, dinner, work, guard, then home
/// (any time). Live, they are SkyLinkAI.esp's behaviour packages (copies of the game's own) and links from the character to its places;
/// exported, they are copies in the character's own plugin whose places are its quest's aliases.
/// </summary>
public static class Behaviour
{
    // SkyLinkAI.esp, kept in step with scripts/build-slot-plugin.py and BehaviourManager.cpp; fixed once released.
    public const uint KeywordBase = 0xB00, PackageBase = 0xB10, Stride = 8;
    public const int Slots = 16;
    public static readonly string[] PlaceNames = ["home", "sleep", "work", "guard"];
    public const int Home = 0, Sleep = 1, Work = 2, Guard = 3;

    /// <summary>One activity: the game package it copies, the place it uses, how far from it the character goes.</summary>
    public sealed record Activity(int Index, string Name, string Template, int Place, int Radius, int Hour, int Minutes);

    // The game's own packages copied (Skyrim.esm): DefaultSleepEditorLoc22x6, DefaultEatEditorLoc6x1NOUNLOCK (twice),
    // DefaultSandboxLinkCustom02512 (work and home), DefaultHoldPositionLinkedRef512 (guard). Hours here are the plugin's defaults.
    public static readonly Activity[] Activities =
    [
        new(0, "sleep", "Skyrim.esm|0x0010DEB5", Sleep, 1500, 22, 8 * 60),
        new(1, "breakfast", "Skyrim.esm|0x000FFF3A", Home, 800, 7, 60),
        new(2, "dinner", "Skyrim.esm|0x000FFF3A", Home, 800, 18, 60),
        new(3, "work", "Skyrim.esm|0x000DD837", Work, 600, 8, 10 * 60),
        new(4, "guard", "Skyrim.esm|0x0010EB26", Guard, 128, 8, 12 * 60),
        new(5, "home", "Skyrim.esm|0x000DD837", Home, 800, -1, 0),
    ];

    public static string KeywordEditorId(int place) => "SkyLinkPlace" + char.ToUpperInvariant(PlaceNames[place][0]) + PlaceNames[place][1..];
    public static string PackageEditorId(int slot, int index) => $"SkyLinkB{slot:00}{char.ToUpperInvariant(Activities[index].Name[0])}{Activities[index].Name[1..]}";

    /// <summary>SkyLinkAI.esp's behaviour records: the place keywords and, per behaviour slot, the six packages (linked to the places).</summary>
    public static List<NewRecord> SlotPluginRecords()
    {
        var records = new List<NewRecord>();
        for (var p = 0; p < PlaceNames.Length; p++) records.Add(new NewKeyword { EditorId = KeywordEditorId(p), ObjectId = KeywordBase + (uint)p });
        for (var slot = 0; slot < Slots; slot++)
            foreach (var a in Activities)
                records.Add(new NewPackage
                {
                    EditorId = PackageEditorId(slot, a.Index), ObjectId = PackageBase + (uint)slot * Stride + (uint)a.Index, Template = a.Template,
                    Location = new PackageLocation(PackageLocationKind.LinkedReference, a.Radius, KeywordEditorId(a.Place)),
                    Schedule = a.Hour < 0 ? null : new PackageSchedule(a.Hour, a.Minutes),
                });
        return records;
    }

    /// <summary>Hours between two clock hours, going forward (22 to 6 is 8).</summary>
    public static int HoursBetween(int from, int to) => ((to - from) % 24 + 24) % 24;

    /// <summary>
    /// The plan BehaviourManager applies: the slot, the activities in order with their hours, and the place links. places: by place
    /// index, the place objects behaviour_place returned (refId, base, x, y, z).
    /// </summary>
    public static JsonObject Plan(int slot, IEnumerable<(int Index, int Hour, int Minutes)> activities, IReadOnlyDictionary<int, JsonObject> places)
    {
        var packages = new JsonArray();
        foreach (var (index, hour, minutes) in activities) packages.Add(new JsonObject { ["index"] = index, ["hour"] = hour, ["minutes"] = minutes });
        var links = new JsonArray();
        foreach (var (place, at) in places)
            links.Add(new JsonObject
            {
                ["place"] = place, ["ref"] = at["refId"]?.ToString(), ["base"] = at["base"]?.ToString(),
                ["x"] = at["x"]?.DeepClone(), ["y"] = at["y"]?.DeepClone(), ["z"] = at["z"]?.DeepClone(),
            });
        return new JsonObject { ["slot"] = slot, ["packages"] = packages, ["links"] = links };
    }

    /// <summary>A free behaviour slot among the characters in slots.json (keep: the one this character already has).</summary>
    public static int? FreeSlot(JsonObject registry, int? keep)
    {
        if (keep is int k) return k;
        var used = registry.Select(kv => kv.Value?["behaviour"]?["plan"]?["slot"]?.GetValue<int>()).OfType<int>().ToHashSet();
        for (var i = 0; i < Slots; i++) if (!used.Contains(i)) return i;
        return null;
    }

    /// <summary>
    /// The routine as packages for an exported character: copies of the same game packages, run from the character's alias, each place
    /// one of the quest's aliases (placeAlias: place index -> alias ID). ownerQuest: the quest whose aliases they name.
    /// </summary>
    public static List<NewPackage> ExportPackages(string id, string ownerQuest, JsonObject plan, IReadOnlyDictionary<int, uint> placeAlias, List<string> notes)
    {
        var list = new List<NewPackage>();
        foreach (var p in (plan["packages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var index = p["index"]?.GetValue<int>() ?? -1;
            if (index < 0 || index >= Activities.Length) continue;
            var a = Activities[index];
            if (!placeAlias.TryGetValue(a.Place, out var alias))
            {
                notes.Add($"{a.Name}: its place ({PlaceNames[a.Place]}) has no lasting base game reference near it, so the exported character doesn't do it.");
                continue;
            }
            list.Add(new NewPackage
            {
                EditorId = $"{id}Routine{char.ToUpperInvariant(a.Name[0])}{a.Name[1..]}", Template = a.Template, OwnerQuest = ownerQuest,
                Location = new PackageLocation(PackageLocationKind.Alias, a.Radius, AliasId: alias),
                Schedule = a.Hour < 0 ? null : new PackageSchedule(p["hour"]?.GetValue<int>() ?? a.Hour, p["minutes"]?.GetValue<int>() ?? a.Minutes),
            });
        }
        return list;
    }
}
