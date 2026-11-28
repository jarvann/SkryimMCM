using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SkyrimMCP;

/// <summary>
/// FEAT-289: save rules from save-limiting mods, checked before SkyLink saves. SkyLink's save is the console's, which doesn't ask
/// the game whether saving is allowed, so without this it saved around a mod's rules.
///
/// How the rules are read:
/// - The game's own switch: Game.SetInChargen(abDisableSaving, ...) sets a flag on the player that the save menu obeys. Mods that
///   limit saving to beds, inns or safe places flip it as the player moves (Save Restrictions by Styyx1 sets it outside the places
///   it allows; bed-only mods turn it off and allow a save after sleeping), and the game's opening does too. The plugin reports it
///   as savingDisabledByScript in get_game_safety. It is the one rule SkyLink enforces: on, and SkyLink doesn't save.
/// - Known mods' settings, to say why: Save Restrictions (saveRestrictions.toml and saveRestrictions_custom.toml).
/// - Other mods with save in their plugin or SKSE DLL name: listed, with their save-related MCM Helper settings
///   (MCM\Config\&lt;mod&gt;\settings.ini defaults, MCM\Settings\&lt;mod&gt;.ini the player's values).
/// </summary>
public static partial class SaveRules
{
    public sealed record Rule(string Mod, string Text, string? Source);

    public sealed record Result(bool Asked, bool Blocked, string? Refusal, List<Rule> Rules, List<string> SaveMods, List<object> Settings, bool? WaitingDisabled);

    /// <summary>
    /// The full check: the game's flag, the save-related mods in the load order and their settings, as plain rules. full: false
    /// asks the game only for the flag and gathers the rest only when it is on (the check before every save).
    /// </summary>
    public static async Task<Result> Check(IPipeClient pipe, bool full = true)
    {
        JsonNode? safety = null;
        try { safety = await pipe.SendRequestAsync("get_game_safety"); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        var blocked = safety?["savingDisabledByScript"] is JsonValue b && b.TryGetValue<bool>(out var off) && off;
        bool? waiting = safety?["waitingDisabledByScript"] is JsonValue w && w.TryGetValue<bool>(out var noWait) ? noWait : null;
        var asked = safety?["savingDisabledByScript"] != null;
        if (!blocked && !full) return new Result(asked, false, null, [], [], [], waiting);

        var plugins = new List<string>();
        var dlls = new List<string>();
        try
        {
            var lo = await pipe.SendRequestAsync("get_load_order");
            plugins.AddRange((lo?["mods"] as JsonArray ?? []).Select(m => m?["name"]?.ToString() ?? "").Where(n => n.Length > 0));
            var skse = await pipe.SendRequestAsync("get_loaded_skse_plugins");
            dlls.AddRange((skse?["plugins"] as JsonArray ?? []).Select(p => p?["name"]?.ToString() ?? "").Where(n => n.Length > 0));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }

        var rules = new List<Rule>();
        var saveMods = plugins.Concat(dlls).Where(IsSaveRelated).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (dlls.Any(d => d.Contains("save-restrictions", StringComparison.OrdinalIgnoreCase) || d.Contains("saverestrictions", StringComparison.OrdinalIgnoreCase)))
            rules.AddRange(SaveRestrictionsRules());
        var settings = await Task.Run(() => McmSaveSettings(saveMods));

        string? refusal = null;
        if (blocked)
        {
            var who = rules.Count > 0 ? string.Join("; ", rules.Select(r => $"{r.Mod}: {r.Text}"))
                : saveMods.Count > 0 ? $"a mod limiting saves has switched saving off (save-related mods here: {string.Join(", ", saveMods.Take(6))})"
                : "a script has switched saving off (no save-limiting mod recognised; the game's opening and some quests do this too)";
            refusal = $"Saving isn't allowed here right now: {who}. SkyLink didn't save around it. The game's own save menu is refused the same way. " +
                      "To save anyway, the player has to ask for it; then call again with ignoreSaveRules: true.";
        }
        return new Result(asked, blocked, refusal, rules, saveMods, settings, waiting);
    }

    // Plugin or SKSE DLL names that point at save handling (save, autosave, quicksave, Sleep to Save, SaveGuard...). SkyLink's own
    // files and "ReSaver" helpers aren't save rules.
    static bool IsSaveRelated(string name) =>
        SaveName().IsMatch(name) && !name.Contains("ReSaver", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("SkyLink", StringComparison.OrdinalIgnoreCase)
        && !name.StartsWith("SkyrimMCP", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"save|ironman|hardcore|rest.?and.?remember|diehard", RegexOptions.IgnoreCase)]
    private static partial Regex SaveName();

    /// <summary>
    /// Save Restrictions (Styyx1, SKSE): its toml settings in plain words. Location levels, from its README: 0 anywhere, 1 non-dangerous
    /// places, 2 outdoors, 3 cities and towns, 4 cities, 5 inns (inns, temples and player houses always count; the player's own home too).
    /// </summary>
    public static List<Rule> SaveRestrictionsRules()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<string>();
        foreach (var file in new[] { "saveRestrictions.toml", "saveRestrictions_custom.toml" })
        {
            // The first copy found is the one used (MO2's highest priority).
            if (SkyLinkSettings.FindConfigFile(file).FirstOrDefault() is not string path) continue;
            try
            {
                foreach (var (k, v) in ReadToml(File.ReadAllLines(path))) values[k] = v;
                sources.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        const string Mod = "Save Restrictions";
        if (sources.Count == 0) return [new Rule(Mod, "its settings file (saveRestrictions.toml) wasn't found, so its rules can't be read", null)];
        var src = string.Join("; ", sources);
        var rules = new List<Rule>();
        var level = values.TryGetValue("Saving.Settings.iSaveDifficulty", out var lv) && int.TryParse(lv, out var n) ? n : 2;
        var where = level switch
        {
            <= 0 => "saving anywhere",
            1 => "saving only outside dangerous places (dungeons, camps, lairs and the like)",
            2 => "saving only outdoors",
            3 => "saving only in cities and towns",
            4 => "saving only in cities",
            _ => "saving only in inns, temples and player houses",
        };
        var scaled = values.TryGetValue("Saving.Toggles.bScaleSaveDifficulty", out var sc) && sc.Equals("true", StringComparison.OrdinalIgnoreCase);
        rules.Add(new Rule(Mod, $"{where} (iSaveDifficulty {level}{(scaled ? ", scaled by the game difficulty" : "")}); the player's own home always allows it", src));
        if (!values.TryGetValue("Saving.Toggles.bOnlyWhileSitting", out var sit) || sit.Equals("true", StringComparison.OrdinalIgnoreCase))
            rules.Add(new Rule(Mod, "sitting down (a chair or bench) allows saving anywhere", src));
        if (!values.TryGetValue("Saving.Toggles.bDisableSavesInCombat", out var combat) || combat.Equals("true", StringComparison.OrdinalIgnoreCase))
            rules.Add(new Rule(Mod, "no saving in combat", src));
        return rules;
    }

    /// <summary>Flat "Section.key" -> value pairs of a simple TOML file (sections, key = value; quotes and comments dropped).</summary>
    public static IEnumerable<(string Key, string Value)> ReadToml(IEnumerable<string> lines)
    {
        var section = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (value.StartsWith('"')) { var end = value.IndexOf('"', 1); value = end > 0 ? value[1..end] : value.Trim('"'); }
            else if (value.IndexOf('#') is var hash and > 0) value = value[..hash].Trim();
            yield return (section.Length > 0 ? $"{section}.{key}" : key, value);
        }
    }

    /// <summary>
    /// Save-related MCM Helper settings: for each MCM\Config folder named like a save mod (or like the plugins given), the keys
    /// with save in their name, the player's value (MCM\Settings\&lt;mod&gt;.ini) over the default.
    /// </summary>
    static List<object> McmSaveSettings(List<string> saveMods)
    {
        var bases = saveMods.Select(Path.GetFileNameWithoutExtension).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, (string Mod, Dictionary<string, string> Values, List<string> Files)>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in SkyLinkSettings.GameFileFolders())
        {
            var config = Path.Combine(folder, "MCM", "Config");
            try
            {
                if (Directory.Exists(config))
                    foreach (var dir in Directory.EnumerateDirectories(config))
                    {
                        var mod = Path.GetFileName(dir);
                        if (!bases.Contains(mod) && !IsSaveRelated(mod)) continue;
                        Merge(mod, Path.Combine(dir, "settings.ini"));
                    }
                var user = Path.Combine(folder, "MCM", "Settings");
                if (Directory.Exists(user))
                    foreach (var file in Directory.EnumerateFiles(user, "*.ini"))
                    {
                        var mod = Path.GetFileNameWithoutExtension(file);
                        if (found.ContainsKey(mod) || bases.Contains(mod) || IsSaveRelated(mod)) Merge(mod, file);
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found.Values.Where(f => f.Values.Count > 0)
            .Select(f => (object)new { mod = f.Mod, settings = f.Values, files = f.Files }).Take(12).ToList();

        // Later folders win (GameFileFolders is lowest priority first), as MO2 and the game do.
        void Merge(string mod, string ini)
        {
            if (!File.Exists(ini)) return;
            if (!found.TryGetValue(mod, out var entry)) found[mod] = entry = (mod, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);
            var section = "";
            foreach (var raw in File.ReadLines(ini))
            {
                var line = raw.Trim();
                if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1]; continue; }
                var eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
                var key = line[..eq].Trim();
                if (!key.Contains("save", StringComparison.OrdinalIgnoreCase) && !section.Contains("save", StringComparison.OrdinalIgnoreCase)) continue;
                entry.Values[$"{section}:{key}"] = line[(eq + 1)..].Trim();
            }
            entry.Files.Add(ini);
        }
    }
}
