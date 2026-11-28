using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using SkyrimMCP.Characters;

namespace SkyrimMCP.Tools;

/// <summary>
/// When every NPC slot of a race and sex is in use, SpawnNpc said only that. Now it says how many there are and who holds them (name, the
/// player character that made them, whether they're alive and where, when this save has them), and offers the ways out as questions for
/// the player: remove one, export one as its own mod and then remove it, or make a preview for this session.
/// </summary>
public partial class CharacterTools
{
    // The plugin's refusal names the block: "... is in use (slots 50-74: Nord women): ...".
    private static readonly Regex SlotsFull = new(@"Every slot of that race and sex .*\(slots (\d+)-(\d+): ([^)]+)\)", RegexOptions.Compiled);

    private async Task<object> SlotsFullReply(string name, int first, int last, string kind)
    {
        var all = SlotRegistry.Load();
        var freed = SlotRegistry.FreedThisGame().Where(i => i >= first && i <= last).ToList();
        string? currentId = null, currentName = null;
        try
        {
            var me = await _pipe.SendRequestAsync("get_appearance");
            (currentId, currentName) = (me?["characterId"]?.ToString(), me?["name"]?.ToString());
        }
        catch (McpException) { }

        var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var holders = new List<object>();
        var removable = new List<string>();
        for (var slot = first; slot <= last; slot++)
        {
            if (all[slot.ToString()] is not JsonObject e) continue;
            var refId = e["refId"]?.ToString();
            var cid = e["characterId"]?.ToString();
            var mine = CharacterIds.Same(cid, currentId);
            string? where = null;
            bool? alive = null, inThisSave = null;
            if (refId != null)
            {
                try
                {
                    var info = await _pipe.SendRequestAsync("get_npc_detailed_info", new JsonObject { ["refId"] = refId });
                    // The registry is shared by every save: in another save the same reference ID can be something else.
                    inThisSave = string.Equals(info?["baseId"]?.ToString(), e["baseId"]?.ToString(), StringComparison.OrdinalIgnoreCase);
                    if (inThisSave == true) { where = info?["cellName"]?.ToString(); alive = info?["isDead"]?.GetValue<bool>() != true; }
                }
                catch (McpException) { inThisSave = false; }
            }
            if (inThisSave == true) removable.Add($"{e["name"]} ({refId})");
            holders.Add(new
            {
                slot, name = e["name"]?.ToString(), refId, family = e["family"]?.ToString(),
                madeBy = mine ? $"this character ({currentName})" : string.IsNullOrEmpty(cid) ? "unknown" : $"another character ({PlayerNameOf(cid, names) ?? cid})",
                inThisSave, alive, where = string.IsNullOrEmpty(where) ? null : where,
                finalized = e["finalized"]?["how"]?.ToString(), created = e["created"]?.ToString(),
            });
        }
        var total = last - first + 1;
        var untracked = total - holders.Count - freed.Count;
        var options = new List<string>();
        options.AddRange(removable.Take(6).Select(h => $"remove {h}: RemoveSpawnedNpc, then make {name} after the next game start (a slot freed now can't be reused this session)"));
        if (removable.Count > 0)
            options.Add($"export one of them as its own mod first (FinalizeCharacter how 'standalone', or ExportCharacter), then RemoveSpawnedNpc it to free its slot for {name}");
        options.Add($"make {name} as a preview for this session only (SpawnNpc preview true): not kept by saves, and nothing may be saved while it's here");
        options.Add($"make {name} another race, if the story allows (other races have their own slots)");
        return new
        {
            error = $"Every one of the {total} {kind} slots in SkyLinkAI.esp is in use, so {name} can't be kept by saves. Nothing was spawned.",
            slots = new
            {
                total, heldByCharacters = holders.Count,
                freedThisSession = freed.Count > 0 ? freed : null,
                freedNote = freed.Count > 0 ? "Freed while this game has been running: these take a new character from the next game start (BUG-108)." : null,
                untracked = untracked > 0 ? untracked : (int?)null,
                untrackedNote = untracked > 0 ? "In use in this save by characters SkyLink has no record of (made before its slot list, or the list was reset). ListNpcSlots shows the list." : null,
            },
            holders,
            needsChoice = new[] { "slot" },
            // FEAT-312: as a question the client can put on a card.
            questions = new[] { new Question("slot", "Slots full", $"All {total} {kind} slots are taken. What should happen for {name}?", options.Select(Choice.Of).ToList()).ToReply() },
            howToAsk = PlayerQuestions.HowToAsk,
            note = "Ask the player; don't remove anyone without their word. Characters made by another player character are in that character's saves: " +
                   "removing them from here frees the slot, but those saves then show them with a blank face.",
        };
    }

    /// <summary>The player name in a save of this character ID (game-made save names carry it), or null.</summary>
    private static string? PlayerNameOf(string characterId, Dictionary<string, string?> cache)
    {
        if (cache.TryGetValue(characterId, out var known)) return known;
        string? found = null;
        try
        {
            var folder = SaveTools.SaveFolder();
            var ids = CharacterIds.All(characterId);
            var file = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.ess").FirstOrDefault(f => ids.Any(id => Path.GetFileName(f).Contains("_" + id + "_", StringComparison.OrdinalIgnoreCase)))
                : null;
            if (file != null) found = Saves.EssScanner.ReadHeader(file).PlayerName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            found = null;   // the ID is shown instead of a name
        }
        return cache[characterId] = found;
    }
}
