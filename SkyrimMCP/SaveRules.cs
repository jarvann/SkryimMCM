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
/// - Known mods' settings, to say why: Save Restrictions (saveRestrictions.toml and saveRestrictions_custom.toml) and Safer Saving
///   (SaferSaving.ini and SaferSaving_custom.ini), which refuses at the moment of saving rather than through the switch.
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
        // Steam test 2026-11-28: Save Restrictions sets the switch again many times a second, and one reading said off moments
        // before a save went through. Off counts only when it stays off for three readings 150 ms apart.
        for (var look = 0; blocked && look < 2; look++)
        {
            await Task.Delay(150);
            try
            {
                var again = await pipe.SendRequestAsync("get_game_safety");
                if (again?["savingDisabledByScript"] is JsonValue b2 && b2.TryGetValue<bool>(out var off2) && !off2) { blocked = false; safety = again; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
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
        var saveRestrictions = dlls.Any(d => d.Contains("save-restrictions", StringComparison.OrdinalIgnoreCase) || d.Contains("saverestrictions", StringComparison.OrdinalIgnoreCase));
        var saferSaving = dlls.Any(d => d.Contains("safersaving", StringComparison.OrdinalIgnoreCase) || d.Contains("safer saving", StringComparison.OrdinalIgnoreCase));
        if (saveRestrictions) rules.AddRange(SaveRestrictionsRules());
        if (saferSaving) rules.AddRange(SaferSavingRules());
        // Steam 2026-11-28: Save Restrictions with "saving requires sitting" and Safer Saving with bAnimationDriven (which counts
        // sitting as an animation) left no moment at which a save could succeed. Say so plainly.
        if (saveRestrictions && saferSaving && SaveRestrictionsRequiresSitting() && SaferSavingValue("State.bAnimationDriven", "true").Equals("true", StringComparison.OrdinalIgnoreCase))
            rules.Insert(0, new Rule("Save Restrictions + Safer Saving",
                "these two contradict each other: Save Restrictions only allows saving while sitting, and Safer Saving refuses saves while " +
                "seated (bAnimationDriven = true), so no save can succeed. Fix one: bAnimationDriven = false under [State] in " +
                "SaferSaving_custom.ini, or bOnlyWhileSitting = false in saveRestrictions.toml (the player's choice)", null));
        var settings = await Task.Run(() => McmSaveSettings(saveMods));

        string? refusal = null;
        if (blocked)
        {
            var who = rules.Count > 0 ? "the game's save switch is off; the save-limiting rules here are: " + string.Join("; ", rules.Select(r => $"{r.Mod}: {r.Text}"))
                : saveMods.Count > 0 ? $"a mod limiting saves has switched saving off (save-related mods here: {string.Join(", ", saveMods.Take(6))})"
                : "a script has switched saving off (no save-limiting mod recognised; the game's opening and some quests do this too)";
            refusal = $"Saving isn't allowed here right now: {who}. SkyLink didn't save around it. The game's own save menu is refused the same way. " +
                      "To save anyway, the player has to ask for it; then call again with ignoreSaveRules: true.";
        }
        return new Result(asked, blocked, refusal, rules, saveMods, settings, waiting);
    }

    // Plugin or SKSE DLL names that point at save handling (save, saving, autosave, quicksave, Sleep to Save, SaveGuard, Safer Saving...). SkyLink's own
    // files and "ReSaver" helpers aren't save rules.
    static bool IsSaveRelated(string name) =>
        SaveName().IsMatch(name) && !name.Contains("ReSaver", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("SkyLink", StringComparison.OrdinalIgnoreCase)
        && !name.StartsWith("SkyrimMCP", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"sav(e|ing)|ironman|hardcore|rest.?and.?remember|diehard", RegexOptions.IgnoreCase)]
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
            rules.Add(new Rule(Mod, "you must be sitting (a chair or bench) to save, as well as being in an allowed place (its menu: \"When enabled, you must be sitting to save\")", src));
        if (!values.TryGetValue("Saving.Toggles.bDisableSavesInCombat", out var combat) || combat.Equals("true", StringComparison.OrdinalIgnoreCase))
            rules.Add(new Rule(Mod, "no saving in combat", src));
        return rules;
    }

    static bool SaveRestrictionsRequiresSitting()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new[] { "saveRestrictions.toml", "saveRestrictions_custom.toml" })
        {
            if (SkyLinkSettings.FindConfigFile(file).FirstOrDefault() is not string path) continue;
            try { foreach (var (k, v) in ReadToml(File.ReadAllLines(path))) values[k] = v; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return !values.TryGetValue("Saving.Toggles.bOnlyWhileSitting", out var sit) || sit.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Safer Saving's settings: SaferSaving.ini, then SaferSaving_custom.ini over it (its own rule: change only the custom file).</summary>
    static (Dictionary<string, string> Values, List<string> Sources) SaferSavingSettings()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<string>();
        foreach (var file in new[] { "SaferSaving.ini", "SaferSaving_custom.ini" })
        {
            if (SkyLinkSettings.FindConfigFile(file).FirstOrDefault() is not string path) continue;
            try
            {
                foreach (var (k, v) in ReadToml(File.ReadAllLines(path).Where(l => !l.TrimStart().StartsWith(';')))) values[k] = v;
                sources.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return (values, sources);
    }

    static string SaferSavingValue(string key, string fallback) =>
        SaferSavingSettings().Values.TryGetValue(key, out var v) ? v : fallback;

    /// <summary>
    /// Safer Saving (SKSE): refuses a save at the moment it is asked for, while the player is in a state it lists (its own notification:
    /// "Cannot save: &lt;reason&gt;"), waits after loads, and can replace the game's autosaves with timed ones. Its rules in plain words.
    /// </summary>
    public static List<Rule> SaferSavingRules()
    {
        const string Mod = "Safer Saving";
        var (values, sources) = SaferSavingSettings();
        if (sources.Count == 0) return [new Rule(Mod, "its settings file (SaferSaving.ini) wasn't found, so its rules can't be read", null)];
        var src = string.Join("; ", sources);
        bool On(string key) => !values.TryGetValue(key, out var v) || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        var rules = new List<Rule>();
        if (values.TryGetValue("Load.iSettleSeconds", out var settle) && int.TryParse(settle, out var secs) && secs > 0)
            rules.Add(new Rule(Mod, $"no saving for {secs} seconds after a load, a loading screen or a new game", src));
        var states = new (string Key, string Text)[]
        {
            ("Combat.bInCombat", "in combat"), ("Combat.bAttacking", "attacking or casting"), ("Combat.bWeaponDrawn", "with a weapon or spell out"),
            ("Combat.bKillmove", "in a kill move"), ("Combat.bEnemiesNearby", "with enemies nearby"),
            ("Movement.bMoving", "moving"), ("Movement.bSprinting", "sprinting"), ("Movement.bSneaking", "sneaking"), ("Movement.bSwimming", "swimming"),
            ("Movement.bFlying", "flying"), ("Movement.bMidair", "jumping or falling"), ("Movement.bMounted", "on a horse"),
            ("State.bNotAlive", "dead or dying"), ("State.bBleedingOut", "bleeding out"), ("State.bKnockedDown", "knocked down"), ("State.bStaggered", "staggered"),
            ("State.bSitSleepTransition", "sitting down, standing up or getting in or out of bed"),
            ("State.bAnimationDriven", "in a paired or scripted animation, which includes sitting in a chair"),
            ("State.bGrabbing", "holding something with grab or telekinesis"), ("State.bControlsDisabled", "in a scene or with controls taken away"),
        };
        var blocked = states.Where(st => On(st.Key)).Select(st => st.Text).ToList();
        if (blocked.Count > 0) rules.Add(new Rule(Mod, "no saving while " + string.Join(", ", blocked) + " (it refuses at the moment of saving: \"Cannot save: ...\")", src));
        if (On("Autosave.bDisableVanilla"))
        {
            var minutes = values.TryGetValue("Autosave.iIntervalMinutes", out var m) && int.TryParse(m, out var mins) ? mins : 15;
            rules.Add(new Rule(Mod, minutes > 0
                ? $"the game's own autosaves are off and replaced by a timed save every {minutes} minutes of play (autosave slots from 101)"
                : "the game's own autosaves are off and its timed save is off too: nothing saves by itself", src));
        }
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
