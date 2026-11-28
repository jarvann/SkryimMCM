using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace SkyrimMCP.Tools;

/// <summary>
/// MCP Tools for Papyrus VM interaction — discover and call any Papyrus function from any installed mod
/// </summary>
[McpServerToolType]
public class PapyrusTools : ToolBase
{
    public PapyrusTools(IPipeClient pipe) : base(pipe) { }

    [McpServerTool]
    [Description("Get the full Papyrus function catalog — all native functions from all installed mods. " +
        "Scans .psc source files on first call (takes 2-3 seconds), caches for subsequent calls. " +
        "Returns scripts organized with function names, parameter types, return types, and global flags. " +
        "Use this to discover what functions are available from installed mods.")]
    public async Task<object> GetPapyrusCatalog()
    {
        var data = await _pipe.SendRequestAsync("get_papyrus_catalog");
        return DeserializeResponse(data);
    }

    [McpServerTool]
    [Description("Force rescan of Papyrus source files. Use after installing new mods to update the catalog.")]
    public async Task<object> ScanPapyrusSources()
    {
        var data = await _pipe.SendRequestAsync("scan_papyrus_sources");
        await NotifyInGame("Papyrus catalog updated");
        return DeserializeResponse(data);
    }

    [McpServerTool]
    [Description("Get all available functions for a specific Papyrus script class (e.g., 'ConsoleUtil', 'PapyrusUtil', 'JArray'). " +
        "Shows function names, parameter types, return types. Use GetPapyrusCatalog first to see available script classes. " +
        "Classes missing from the catalog (scripts packed in a BSA, such as RaceMenu's NiOverride and CharGen) are read " +
        "from the Papyrus VM instead (source 'vm'), which works for any class the game can load.")]
    public async Task<object> GetScriptFunctions(string className)
    {
        var data = await _pipe.SendRequestAsync("get_script_functions", new JsonObject { ["className"] = className });
        return DeserializeResponse(data);
    }

    [McpServerTool]
    [Description("Call any Papyrus function from any installed mod via the Papyrus VM. " +
        "Pass className (script class), functionName, and args (JSON array of values). " +
        "Supports string, int, float and bool arguments, and (1.3+) forms and references: pass a FormID string, \"player\", " +
        "or null for None to an Actor, ObjectReference, Form or other object parameter. Arrays can't be passed. " +
        "Returns the function's return value: arrays come back as lists and forms as FormIDs (1.3+). " +
        "Example: SKSE's WornObject.SetDisplayName(akActor, handSlot, slotMask, name, force) renames a worn item, " +
        "WornObject.SetItemHealthPercent sets tempering (1.0 = none, 1.6 = legendary). " +
        "Only GLOBAL functions can be called. Before sending, the plugin checks the installed script: an unknown class, " +
        "a missing function, a member function, or a wrong argument count or type is rejected with an error and the " +
        "function's real signature, so read the error instead of guessing other names. " +
        "WORKFLOW: Use GetScriptFunctions(className) first to see available functions and parameter types. " +
        "The catalog comes from .psc source files, which can be newer or older than the installed script; the plugin's check is authoritative. " +
        "KEY PLUGINS AVAILABLE: " +
        "ConsoleUtil (6 funcs): ExecuteCommand, ReadMessage, GetVersion, SetSelectedReference. " +
        "PapyrusUtil (21 funcs): MorphManager for face/body morphs, array utilities, file I/O. " +
        "StorageUtil (171 funcs): Persistent key-value storage per form — SetIntValue, GetStringValue, etc. " +
        "JsonUtil (123 funcs): Read/write JSON files — Load, Save, SetStringValue, GetIntValue. " +
        "JContainers (431 funcs): Advanced data structures — JArray, JMap, JValue, JDB for persistent databases. " +
        "Experience (13 funcs): AddExperience, GetSkillCap, ShowNotification for XP-based leveling. " +
        "OActor (40 funcs): PlayExpression, Undress/Redress, EquipObject for character interaction. " +
        "IED (112 funcs): Equipment display management — show weapons/shields on character model. " +
        "DbSkseFunctions (159 funcs): Extended utilities — clipboard, save management, form queries. " +
        "Input (8 funcs): IsKeyPressed, TapKey, HoldKey for input simulation. " +
        "Camera (6 funcs): GetCameraState, SetWorldFieldOfView for camera control. " +
        "EXAMPLES: " +
        "Get ConsoleUtil version: className='ConsoleUtil', functionName='GetVersion', args=[] " +
        "Execute console command: className='ConsoleUtil', functionName='ExecuteCommand', args=['tgm'] " +
        "Add experience: className='Experience', functionName='AddExperience', args=[100, true] " +
        "LIMITATION: Functions taking Form, Actor or array arguments cannot be called yet (they are rejected, not sent). " +
        "target: to call a member (non-global) function on the script attached to a form, the form's ID or editor ID, e.g. " +
        "className='RaceMenu', functionName='SaveTints', target='RaceMenu' (RaceMenu's quest).")]
    public async Task<object> CallPapyrusFunction(string className, string functionName, string? args = null, string? target = null)
    {
        var parms = new JsonObject
        {
            ["className"] = className,
            ["functionName"] = functionName
        };
        if (!string.IsNullOrWhiteSpace(target)) parms["target"] = target.Trim();

        if (!string.IsNullOrEmpty(args))
        {
            try
            {
                parms["args"] = JsonNode.Parse(args);
            }
            catch
            {
                // Treat as single string argument
                var arr = new JsonArray();
                arr.Add(args);
                parms["args"] = arr;
            }
        }
        else
        {
            parms["args"] = new JsonArray();
        }

        var data = await _pipe.SendRequestAsync("call_papyrus_function", parms);
        return DeserializeResponse(data);
    }

    [McpServerTool]
    [Description("Find runaway Papyrus script stacks, the usual cause of script lag and FPS loss in a heavy load order (FEAT-268). " +
        "Samples the live script engine several times (samples, default 6, intervalMs apart, default 1000) and reports, per " +
        "entry point (the mod's event handler where each stack started): how many stacks, whether the count is growing, and the " +
        "plugins that own the objects it runs on. Each pile-up is classed: burst (one peak of 20+ that drains, e.g. after a load), " +
        "periodic (rises to 20+ again and again: usually a mod sweeping nearby NPCs) or runaway (stays high or keeps growing: " +
        "a loop that never finishes). It also remembers the last calls (30 minutes) and flags handlers creeping up call after call " +
        "(a leak) or spiking again and again: call it a few times over several minutes to catch those; a handler flagged earlier that " +
        "has gone quiet is reported once as cleared. Samples during a loading screen are skipped, not fatal. Overstress and waiting function " +
        "messages are shown beside them. Plugins read 'defined in X, last changed by Y' " +
        "when another mod overrides the object (the overriding mod is often the cause). Read-only: nothing in the game changes. " +
        "For a runaway, StopRunaway stops the loop for this session; CleanAndReload clears stacks stored in the save; the " +
        "lasting fix is the mod itself (update, configure, or a script patch with CompileScript and PackageOverrideMod).")]
    public async Task<object> StackReport(int samples = 6, int intervalMs = 1000, int top = 12)
    {
        samples = Math.Clamp(samples, 2, 20);
        var askedInterval = intervalMs;
        intervalMs = Math.Clamp(intervalMs, 200, 5000);
        var intervalNote = askedInterval != intervalMs ? $"intervalMs {askedInterval} was set to {intervalMs} (allowed: 200-5000)." : null;
        var perEntry = new Dictionary<string, List<int>>();
        var owners = new Dictionary<string, JsonNode?>();
        var running = new List<int>();
        var waitingMessages = new List<int>();
        var overstressed = 0;
        var skipped = 0;
        var taken = 0;
        var queuedLast = 0;
        JsonNode? queuedDiagnostics = null;
        // FEAT-268: a paused game (console, map, a menu) runs no scripts, so frozen counts look like a calm game.
        string? paused = null;
        try
        {
            var menus = await _pipe.SendRequestAsync("get_menu_state");
            if (menus?["gameIsPaused"]?.GetValue<bool>() == true)
                paused = "The game is paused (" + string.Join(", ", (menus["openMenus"] as JsonArray ?? new JsonArray()).Select(m => m?.ToString())) +
                         " open): scripts aren't running, so these counts are frozen. Close the menu and sample again.";
        }
        catch (Exception) { }
        // A save load (or a new game) starts the history over: game time going backwards or jumping marks it.
        double? gameDays = null;
        try { gameDays = (await _pipe.SendRequestAsync("get_game_time"))?["daysPassed"]?.GetValue<double>(); } catch (Exception) { }
        // The host counts save loads and new games (from this build): a change means a different game state.
        int? gameLoads = null;
        try { gameLoads = (await _pipe.SendRequestAsync("ping"))?["gameLoads"]?.GetValue<int>(); } catch (Exception) { }
        for (var i = 0; i < samples; i++)
        {
            if (i > 0) await Task.Delay(intervalMs);
            JsonNode? data;
            // FEAT-268: during a loading screen the game thread doesn't answer; skip that sample and keep going (the load is
            // exactly the window worth catching).
            try { data = await _pipe.SendRequestAsync("get_script_stats", new JsonObject { ["top"] = 200 }); }
            catch (Exception) { skipped++; continue; }
            if (data?["error"] != null) { skipped++; continue; }
            taken++;
            queuedLast = data?["queuedStacks"]?.GetValue<int>() ?? queuedLast;
            queuedDiagnostics = data?["queuedDiagnostics"]?.DeepClone() ?? queuedDiagnostics;
            running.Add(data?["runningStacks"]?.GetValue<int>() ?? 0);
            waitingMessages.Add(data?["waitingFunctionMessages"]?.GetValue<int>() ?? 0);
            if (data?["overstressed"]?.GetValue<bool>() == true) overstressed++;
            var seen = new HashSet<string>();
            foreach (var e in (data?["topEntryPoints"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var name = e["name"]?.ToString() ?? "?";
                if (!perEntry.TryGetValue(name, out var counts)) perEntry[name] = counts = Enumerable.Repeat(0, taken - 1).ToList();
                counts.Add(e["stacks"]?.GetValue<int>() ?? 0);
                seen.Add(name);
            }
            foreach (var (name, counts) in perEntry) if (!seen.Contains(name)) counts.Add(0);
            if (data?["entryPointOwners"] is JsonObject o)
                foreach (var (name, list) in o)
                {
                    // Keep the owners from the sample with the most stacks for that handler.
                    var total = (list as JsonArray ?? new JsonArray()).Sum(x => x?["stacks"]?.GetValue<int>() ?? 0);
                    if (!owners.TryGetValue(name, out var prev) || total > (prev as JsonArray ?? new JsonArray()).Sum(x => x?["stacks"]?.GetValue<int>() ?? 0))
                        owners[name] = list?.DeepClone();
                }
        }
        if (taken == 0)
            return new { error = "No sample could be taken: the game didn't answer (a loading screen the whole time, or paused). Try again once it has loaded." };

        var rows = perEntry.Select(kv =>
        {
            var c = kv.Value;
            var first = c.First();
            var last = c.Last();
            var max = c.Max();
            var rising = c.Zip(c.Skip(1), (a, b) => b - a).Count(d => d > 0);
            var falling = c.Zip(c.Skip(1), (a, b) => b - a).Count(d => d < 0);
            // Growing: up by at least 2 and rising in most intervals (3 -> 4 over six samples is jitter).
            var steps = Math.Max(1, c.Count - 1);
            var growing = last - first >= 2 && rising >= Math.Ceiling(steps * 0.6) && rising > falling;
            // FEAT-268: what kind of pile-up. runaway: stays high or keeps growing. periodic: rises to 20+ more than once, draining
            // in between. burst: one big peak that drains.
            var peaks = 0;
            var armed = true;
            foreach (var v in c)
            {
                if (armed && v >= 20) { peaks++; armed = false; }
                else if (!armed && v < 10) armed = true;
            }
            string? kind = (growing && last - first >= 5) || (last >= 20 && last >= 0.75 * max) ? "runaway"
                : peaks >= 2 ? "periodic"
                : max >= 20 ? "burst"
                : null;
            // "flagged" = worth reporting (any kind); "runaway" only for that kind (a burst read runaway: true, 2026-11-20).
            var flagged = kind != null;
            var runaway = kind == "runaway";
            // Headline: every real plugin among the owners; "(created in game)" only when there is nothing else.
            var ownerList = (owners.TryGetValue(kv.Key, out var ow) ? ow as JsonArray : null) ?? new JsonArray();
            // "31 more plugins" is the owners list's remainder, not a plugin (round A: RaceMenuLoad's headline read it).
            var named = ownerList.Select(x => x?["plugin"]?.ToString()).Where(n => !string.IsNullOrEmpty(n) && !System.Text.RegularExpressions.Regex.IsMatch(n!, @"^\d+ more plugins$")).Cast<string>().ToList();
            var real = named.Where(n => !n.StartsWith("(")).ToList();
            var plugin = real.Count > 0 ? string.Join(", ", real) : named.FirstOrDefault();
            return new { entry = kv.Key, last, max, first, growing, kind, flagged, runaway, plugin, owners = owners.TryGetValue(kv.Key, out var ow2) ? ow2 : null };
        }).OrderByDescending(r => r.flagged).ThenByDescending(r => r.max).Take(Math.Clamp(top, 1, 50)).ToList();

        // FEAT-268: a short history across calls (per game folder), so slow patterns show: a handler creeping up call after call
        // (a leak: mihail_wendigo 2 -> 10 -> 12 -> 14 -> 24 -> 31) or spiking again and again over minutes (Exalted Enemies
        // 132, 53, 54, 47). One call's window is only ~10-25 s.
        var historyFile = Path.Combine(SkyLinkSettings.Folder, "stack_history.json");
        JsonArray history;
        try { history = File.Exists(historyFile) ? JsonNode.Parse(await File.ReadAllTextAsync(historyFile)) as JsonArray ?? new JsonArray() : new JsonArray(); }
        catch (Exception) { history = new JsonArray(); }
        // Only runs from the last 30 minutes count (a new session or a save load starts over).
        var cutoff = DateTime.Now.AddMinutes(-30);
        var recent = history.OfType<JsonObject>().Where(h => DateTime.TryParse(h["at"]?.ToString(), out var t) && t >= cutoff).ToList();
        string? historyBreak = null;
        if (recent.Count > 0 && gameLoads.HasValue && recent.Last()["gameLoads"] is JsonValue lastLoads && lastLoads.GetValue<int>() != gameLoads.Value)
        {
            historyBreak = "The game was restarted or a save was loaded since the last call: the history starts over from here.";
            recent.Clear();
        }
        if (recent.Count > 0 && gameDays.HasValue && recent.Last()["gameDays"] is JsonValue lastDays)
        {
            var prevDays = lastDays.GetValue<double>();
            // Back in time, or more than half a game day ahead in under 30 real minutes (a wait or a load): a different state.
            if (gameDays.Value < prevDays - 0.0001 || gameDays.Value - prevDays > 0.5)
            {
                historyBreak = "The game was restarted, a save was loaded, or time jumped since the last call: the history starts over from here.";
                recent.Clear();
            }
        }
        var thisRun = new JsonObject { ["at"] = DateTime.Now.ToString("s"), ["gameDays"] = gameDays, ["gameLoads"] = gameLoads, ["entries"] = new JsonObject() };
        foreach (var r in perEntry)
            if (r.Value.Max() >= 5)
                ((JsonObject)thisRun["entries"]!)[r.Key] = new JsonObject
                {
                    ["peak"] = r.Value.Max(), ["last"] = r.Value.Last(),
                    ["plugin"] = rows.FirstOrDefault(x => x.entry == r.Key)?.plugin,
                };
        var crossCall = new List<object>();
        var crossNames = new HashSet<string>();
        var drainingEntries = new HashSet<string>();
        var crossSummary = new List<string>();
        foreach (var name in perEntry.Keys)
        {
            var withTimes = recent.Where(h => h["entries"]?[name] != null)
                .Select(h => (at: DateTime.TryParse(h["at"]?.ToString(), out var t) ? t : DateTime.Now, e: h["entries"]![name]!)).ToList();
            var series = withTimes.Select(x => (peak: x.e["peak"]!.GetValue<int>(), last: x.e["last"]!.GetValue<int>())).ToList();
            var cur = (peak: perEntry[name].Max(), last: perEntry[name].Last());
            series.Add(cur);
            var firstAt = withTimes.Count > 0 ? withTimes[0].at : DateTime.Now;
            if (series.Count < 3) continue;
            var lasts = series.Select(x => x.last).ToList();
            // Creeping wins over spiking when the counts rise most of the time (68 -> 71 -> 75 with the odd dip); stuck high
            // when every call stays at 20+ and never drains (Aniya flat at ~390); spiking when it reaches 20+ and drains between.
            var stepsUp = lasts.Zip(lasts.Skip(1), (a, b) => b >= a).Count(x => x);
            // Rising overall with the odd dip (182 -> 180 -> 184 -> 196 read "stuck high" in round B): half the steps up is enough
            // when the rise is clear.
            var rise = lasts.Last() - lasts.First();
            // One jump isn't a leak (round B: critterspawn 2 -> 1 -> 3 -> 46 -> 47 read "creeping"): no single step may carry most
            // of the rise.
            var biggestStep = lasts.Zip(lasts.Skip(1), (a, b) => b - a).DefaultIfEmpty(0).Max();
            // ...unless that step is small next to the count itself (182 -> 180 -> 184 -> 196 is a climb, not a jump).
            // ...or every step is up (round C: running copies 340 -> 495 -> 583 read "stuck high" because one step was the
            // bigger of two).
            var allUp = stepsUp == lasts.Count - 1 && lasts.Zip(lasts.Skip(1), (a, b) => b > a).All(x => x) && rise >= 10;
            var steady = rise > 0 && (allUp || biggestStep < 0.6 * rise || biggestStep < 0.15 * lasts.Average());
            // The last three calls going down by 10+ is draining now, whatever came before (round B: 238 -> 213 -> 194 after
            // StopRunaway read "stuck high, never draining" because the older calls had risen).
            var fallingNow = lasts.Count >= 3 && lasts[^3] > lasts[^2] && lasts[^2] > lasts[^1] && lasts[^3] - lasts[^1] >= 10;
            var creeping = !fallingNow && steady &&
                           ((stepsUp >= Math.Ceiling((lasts.Count - 1) * 0.75) && rise >= 5) ||
                            (stepsUp >= Math.Ceiling((lasts.Count - 1) * 0.5) && rise >= 10));
            var stuckHigh = series.All(x => x.last >= 20);
            // High but falling call after call (round A: 180 -> 170 -> 160 read "never draining"): it is draining, slowly.
            var stepsDown = lasts.Zip(lasts.Skip(1), (a, b) => b < a).Count(x => x);
            var draining = stuckHigh && (fallingNow || (stepsDown >= Math.Ceiling((lasts.Count - 1) * 0.75) && lasts.First() - lasts.Last() >= 5));
            var spikes = series.Count(x => x.peak >= 20);
            // Round C: Aniya's flood (+1,700-2,000 a call, ~60 a second) read "creeping", and "registers again" is only true of
            // an update loop: an event handler is being triggered faster than its copies finish.
            var minutes = Math.Max((DateTime.Now - firstAt).TotalMinutes, 0.1);
            var perMinute = (int)Math.Round(rise / minutes);
            var bare = name.EndsWith(" (queued)") ? name[..^9] : name;
            var function = bare.Contains('.') ? bare[(bare.LastIndexOf('.') + 1)..] : "";
            var why = function.StartsWith("OnUpdate", StringComparison.OrdinalIgnoreCase)
                ? "a leak: it registers for another update without finishing"
                : function.StartsWith("On", StringComparison.Ordinal)
                    ? "the event keeps firing faster than its copies finish"
                    : "copies start faster than they finish";
            string? pattern = creeping && perMinute >= 100 ? $"climbing fast across calls (about {perMinute:N0} more a minute; {why})"
                : creeping ? $"creeping up across calls ({why})"
                : draining ? $"high but falling ({string.Join(" -> ", lasts)}): the loop has stopped growing; old stacks are finishing"
                : stuckHigh ? $"stuck high ({lasts.Min()}+ in every one of the last {series.Count} calls, never draining)"
                : spikes >= 3 ? $"spiking again and again ({spikes} of the last {series.Count} calls reached 20+, draining between)"
                : null;
            if (pattern == null) continue;
            if (draining && !creeping) drainingEntries.Add(name);
            var plugin = rows.FirstOrDefault(r => r.entry == name)?.plugin
                ?? recent.Select(h => h["entries"]?[name]?["plugin"]?.ToString()).LastOrDefault(p => !string.IsNullOrEmpty(p));
            crossCall.Add(new { entry = name, plugin, pattern, lastCounts = lasts, peaks = series.Select(x => x.peak).ToList() });
            crossNames.Add(name);
            crossSummary.Add($"{name}{(plugin == null ? "" : plugin.StartsWith("(") ? " " + plugin : $" ({plugin})")} is {pattern}: " +
                             (creeping ? string.Join(" -> ", lasts) : "peaks " + string.Join(", ", series.Select(x => x.peak))) + ".");
        }
        // FEAT-291: a handler flagged in an earlier call (same game state, last 30 minutes) that has gone quiet since: said once,
        // so the player hears the pile-up is over instead of it just dropping out of the list.
        var flaggedNow = rows.Where(r => r.flagged).Select(r => r.entry).Concat(crossNames).ToHashSet();
        thisRun["flagged"] = new JsonArray(flaggedNow.Select(n => (JsonNode?)n).ToArray());
        var cleared = new List<object>();
        var clearedLines = new List<string>();
        if (paused == null)
        {
            static bool Lists(JsonObject h, string key, string name) => (h[key] as JsonArray)?.Any(x => x?.ToString() == name) == true;
            var earlierFlagged = recent.SelectMany(h => (h["flagged"] as JsonArray ?? []).Select(x => x?.ToString() ?? "")).Where(n => n.Length > 0).Distinct();
            var clearedNames = new JsonArray();
            foreach (var name in earlierFlagged)
            {
                if (flaggedNow.Contains(name)) continue;
                var left = perEntry.TryGetValue(name, out var counts) ? counts.Last() : 0;
                if (left >= 5) continue;
                var lastFlag = recent.FindLastIndex(h => Lists(h, "flagged", name));
                if (recent.Skip(lastFlag + 1).Any(h => Lists(h, "cleared", name))) continue;
                var plugin = recent.Select(h => h["entries"]?[name]?["plugin"]?.ToString()).LastOrDefault(x => !string.IsNullOrEmpty(x));
                cleared.Add(new { entry = name, plugin, left });
                clearedLines.Add($"{name}{Who(plugin)}: cleared, {left} left.");
                clearedNames.Add(name);
            }
            thisRun["cleared"] = clearedNames;
        }
        // A paused game's counts are frozen: don't let them into the history.
        if (paused == null) recent.Add(thisRun);
        try
        {
            Directory.CreateDirectory(SkyLinkSettings.Folder);
            await File.WriteAllTextAsync(historyFile, new JsonArray(recent.TakeLast(20).Select(x => (JsonNode?)x.DeepClone()).ToArray()).ToJsonString());
        }
        catch (Exception) { }

        var runaways = rows.Where(r => r.flagged).ToList();
        static string Who(string? plugin) => plugin == null ? "" : plugin.StartsWith("(") ? " " + plugin : $" ({plugin})";
        // A handler appears twice when its copies are both waiting to start ("X (queued)") and running ("X"): one headline with
        // the total, or a reader takes the running 352 for the size of an 11,364-copy flood.
        const string QueuedTag = " (queued)";
        string Base(string e) => e.EndsWith(QueuedTag) ? e[..^QueuedTag.Length] : e;
        var combined = new List<string>();
        var combinedBases = new HashSet<string>();
        foreach (var g in runaways.GroupBy(r => Base(r.entry)).Where(g => g.Any(r => r.entry.EndsWith(QueuedTag))))
        {
            var queuedRow = rows.FirstOrDefault(r => r.entry == g.Key + QueuedTag);
            var startedRow = rows.FirstOrDefault(r => r.entry == g.Key);
            var q = queuedRow?.last ?? 0;
            var st = startedRow?.last ?? 0;
            var firstTotal = (queuedRow?.first ?? 0) + (startedRow?.first ?? 0);
            var plugin = queuedRow?.plugin ?? startedRow?.plugin;
            var grew = (queuedRow?.growing ?? false) || (startedRow?.growing ?? false);
            // Round C: a pile already draining (the across-calls trend says falling) isn't called a runaway any more.
            var drainingNow = drainingEntries.Contains(g.Key) || drainingEntries.Contains(g.Key + QueuedTag);
            combined.Add(drainingNow
                ? $"{g.Key}{Who(plugin)} is draining: about {q + st} copies left ({q} waiting to start, {st} running), no longer growing."
                : $"{g.Key}{Who(plugin)} is a runaway: about {q + st} copies ({q} waiting to start, {st} running)" +
                  (grew && q + st > firstTotal ? $", up from {firstTotal}." : "."));
            combinedBases.Add(g.Key);
        }
        var singles = runaways.Where(r => !combinedBases.Contains(Base(r.entry))).ToList();
        var summary = runaways.Count == 0
            ? "No pile-ups: no handler reached 20 copies or kept growing."
            : string.Join(" ", combined.Concat(singles.OrderBy(r => r.kind == "runaway" ? 0 : r.kind == "periodic" ? 1 : 2).Select(r => r.kind switch
            {
                "runaway" when drainingEntries.Contains(r.entry) => $"{r.entry}{Who(r.plugin)} is draining: {r.last} copies running now, no longer growing (peak {r.max}).",
                "runaway" => $"{r.entry}{Who(r.plugin)} is a runaway: {r.last} copies running now{(r.growing ? $", up from {r.first}" : "")} (peak {r.max}).",
                "periodic" => $"{r.entry}{Who(r.plugin)} rises to {r.max} copies repeatedly and drains in between (periodic: a sweep over nearby objects?).",
                _ => $"{r.entry}{Who(r.plugin)} peaked at {r.max} copies and drained back to {r.last} (a one-time burst).",
            })));
        if (clearedLines.Count > 0) summary += " Flagged in an earlier call and gone now: " + string.Join(" ", clearedLines);
        if (crossSummary.Count > 0) summary += " Across recent calls: " + string.Join(" ", crossSummary);
        // Round C: the first trend label appeared on the third call with nothing saying one was coming.
        else if (recent.Count < 3) summary += $" Trends across calls (creeping, climbing, falling) need 3 calls in a row; this is call {recent.Count} since the last load.";
        if (paused != null) summary = paused + " " + summary;
        // Stacks the listed handlers don't account for (before queued stacks were named, ~14,000 of 14,500 were missing).
        var listedTotal = perEntry.Values.Sum(v => v.Last());
        var unattributed = Math.Max(0, running.Last() - listedTotal);
        return new
        {
            summary,
            acrossCalls = crossCall.Count > 0 ? crossCall : null,
            cleared = cleared.Count > 0 ? cleared : null,
            paused,
            historyBreak,
            intervalNote,
            queuedStacks = queuedLast,
            queuedDiagnostics,
            historyCalls = recent.Count,
            runningStacks = new { first = running.First(), last = running.Last(), max = running.Max(), listedInEntryPoints = listedTotal, unattributed },
            waitingFunctionMessages = new { last = waitingMessages.Last(), max = waitingMessages.Max() },
            overstressedSamples = $"{overstressed} of {samples}",
            entryPoints = rows,
            sampled = $"{taken} samples, {intervalMs} ms apart" + (skipped > 0 ? $"; {skipped} skipped (loading screen or no answer)" : ""),
            note = "Some waiting stacks are normal (Utility.Wait, update loops). A handler with dozens or hundreds of copies, or one " +
                   "that keeps growing, is a mod looping faster than it finishes: that eats script time every frame. Clearing them " +
                   "needs a save edit and reload; fixing the mod (update, its MCM settings, or disabling the feature) stops it coming back.",
        };
    }

    [McpServerTool]
    [Description("Stop a runaway script loop for this session (FEAT-280). For an entry point StackReport flags (\"Script.Function\", " +
        "or \"Script\" for all its handlers), finds the objects whose scripts keep piling up and removes their OnUpdate registrations " +
        "straight from the script engine's table, as UnregisterForUpdate does but without queueing behind the pile-up (gameTime: true " +
        "also the game-time ones), repeating for about 10 seconds while queued updates re-register. " +
        "Stacks already queued still run once, so the count falls over a minute or two rather than at once. Temporary: the loop " +
        "can come back on the next load if the mod registers again; the lasting fix is the mod (update or configure it) or a " +
        "script patch (CompileScript, PackageOverrideMod). Can stop a mod feature that relied on that update, so ask the player " +
        "first and name the mod. dryRun (default true) lists the objects only.")]
    public async Task<object> StopRunaway(string entry, bool dryRun = true, bool gameTime = false, int limit = 50, bool release = false)
    {
        if (release)
        {
            var r = await _pipe.SendRequestAsync("block_updates", new JsonObject { ["clear"] = true });
            return new { released = true, block = DeserializeResponse(r), note = "Those objects can register for updates again (the mod's feature works again)." };
        }
        if (string.IsNullOrWhiteSpace(entry)) return new { error = "entry is empty: pass a handler from StackReport, e.g. MyScript.OnUpdate" };
        var found = await _pipe.SendRequestAsync("find_stack_objects", new JsonObject { ["entry"] = entry.Trim(), ["limit"] = Math.Clamp(limit, 1, 200) });
        if (found?["error"] != null) return DeserializeResponse(found);
        var objects = (found?["objects"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        int Total(IEnumerable<JsonObject> list) => list.Sum(o => (o["running"]?.GetValue<int>() ?? 0) + (o["queued"]?.GetValue<int>() ?? 0));
        if (objects.Count == 0)
            return new { entry, objects = 0, note = "No stacks from that handler right now. Run StackReport and pass an entry exactly as it shows it." };
        // Round C: the entry name already says whether this is an update loop (OnUpdate...) or an event handler (On...).
        var fn = entry.Trim();
        fn = fn.Contains('.') ? fn[(fn.LastIndexOf('.') + 1)..] : "";
        var eventHandler = fn.StartsWith("On", StringComparison.Ordinal) && !fn.StartsWith("OnUpdate", StringComparison.OrdinalIgnoreCase);
        if (dryRun)
            return new
            {
                // Round C: "stacks" covered only the listed objects (limit) next to a larger objectCount.
                dryRun = true, entry, stacksListed = Total(objects), objectsListed = objects.Count, objectCount = found?["objectCount"], objects,
                limitNote = found?["objectCount"] is JsonValue oc && oc.TryGetValue<int>(out var all) && all > objects.Count
                    ? $"Only the first {objects.Count} of {all} objects are listed and counted (limit); StackReport has the full total." : null,
                warning = eventHandler
                    ? $"{fn} is an event handler, not an update loop: StopRunaway removes update registrations, so it most likely can't stop this. " +
                      "The fix is in the mod (its settings, an update, or a script patch)."
                    : null,
            };

        // Straight from the VM's registration table (a Papyrus UnregisterForUpdate call queued behind the pile-up and timed out).
        var handles = new JsonArray(objects.Select(o => (JsonNode)(o["handle"]?.ToString() ?? "")).ToArray());
        // A single-update loop re-registers from every queued OnUpdate that still runs, so repeat the removal while they drain.
        var passes = new List<int>();
        JsonNode? first = null;
        for (var pass = 0; pass < 8; pass++)
        {
            if (pass > 0) await Task.Delay(1250);
            var unreg = await _pipe.SendRequestAsync("unregister_updates", new JsonObject { ["handles"] = handles.DeepClone(), ["gameTime"] = gameTime });
            if (unreg?["error"] != null) return DeserializeResponse(unreg);
            first ??= unreg;
            passes.Add((unreg?["removed"]?.GetValue<int>() ?? 0) + (unreg?["removedGameTime"]?.GetValue<int>() ?? 0));
        }
        var removed = passes.Sum();
        var stillComing = passes.Skip(4).Sum();

        // Round B: copies still running re-register as they finish (the wendigo loop one second later), long after any short
        // watch. Block these objects' update registrations for the rest of the session (until a save loads or release=true).
        // No registration at all in 10 s: not an update loop (an event handler such as OnMagicEffectApply, or a Wait loop).
        // Blocking updates wouldn't touch it, so don't, and say so.
        JsonNode? block = null;
        string? blockError = null;
        if (removed > 0)
        {
            try { block = await _pipe.SendRequestAsync("block_updates", new JsonObject { ["handles"] = handles.DeepClone() }); }
            catch (ModelContextProtocol.McpException ex) { blockError = ex.Message; }
        }
        int? after = null;
        try
        {
            var again = await _pipe.SendRequestAsync("find_stack_objects", new JsonObject { ["entry"] = entry.Trim(), ["limit"] = 200 });
            after = Total((again?["objects"] as JsonArray ?? new JsonArray()).OfType<JsonObject>());
        }
        catch (Exception) { }
        return new
        {
            entry,
            stacksBefore = Total(objects),
            stacksAfter5s = after,
            objects = objects.Count,
            registrationsRemoved = removed,
            perPass = passes,
            // The VM's whole update table, not these objects' share (round A: 176 next to 2 objects looked wrong).
            vmUpdateRegistrationsTotal = first?["registrationsBefore"],
            blockedUntilNextLoad = block != null,
            block = block != null ? DeserializeResponse(block) : blockError != null ? "the plugin can't block yet (it needs the newer plugin DLL and a game restart): " + blockError : null,
            reading = block != null
                ? $"Removed {removed} registration(s) and blocked these {objects.Count} object(s) from registering again until the next save load " +
                  "(StopRunaway with release: true lifts it sooner). Copies still running finish without starting new ones, so the count should stop " +
                  "rising and fall over the next minutes: check with StackReport. The mod's feature on these objects is off meanwhile."
                : removed == 0
                    ? "None of these objects had an update registration in the 10 s watched, so this isn't an OnUpdate loop: it is an event " +
                      "handler being triggered over and over (OnMagicEffectApply, OnHit...) or a Wait loop, which StopRunaway can't stop. Nothing was " +
                      "blocked. The fix is in the mod: its settings (MCM), an update, or a script patch (CompileScript, PackageOverrideMod)."
                    : $"Removed {removed} registration(s) in 10 s ({(stillComing > 0 ? "some were still coming back" : "none came back in that time")}), but copies still running re-register as they finish: without the block (newer plugin DLL) this can't hold. Check with StackReport.",
            // Round C: with nothing removed, this note contradicted the reading.
            note = removed == 0 ? null
                : "This stops new OnUpdate calls; it doesn't end stacks already running. Those finish at their own pace (often minutes for " +
                  "a long loop), so stacksAfter5s barely moves: judge it with StackReport over the next minutes (falling = stopped). " +
                  "If the count climbs back, the mod re-registers from another event: the lasting fix is the mod itself or a script patch.",
        };
    }
    [McpServerTool]
    [Description("Papyrus script engine diagnostics, to find the mod behind script lag or a save that bloats. " +
        "Reports runningStacks (scripts active right now), how many wait on latent functions, waitingFunctionMessages, " +
        "overstressed, objectsWithScripts (game objects with scripts attached) and arrays, and the busiest scripts: topScripts (scripts on any running stack), " +
        "topEntryPoints (where each call started, usually a mod's event handler) and topCurrentFunctions. " +
        "samples (default 1, max 20) takes several snapshots intervalMs apart (default 500) and adds them up, " +
        "which shows steady load better than one snapshot. top (default 15) is how many scripts to list. " +
        "Map script names to mods with SearchForms or the player's knowledge; a script prefix usually names the mod.")]
    public async Task<object> GetScriptStats(int samples = 1, int intervalMs = 500, int top = 15)
    {
        samples = Math.Clamp(samples, 1, 20);
        intervalMs = Math.Clamp(intervalMs, 100, 5000);
        if (samples == 1)
            return DeserializeResponse(await _pipe.SendRequestAsync("get_script_stats", new JsonObject { ["top"] = top }));

        // Several snapshots: sum the per-script counts and keep min/max of the totals.
        var sums = new Dictionary<string, Dictionary<string, int>>
        {
            ["topScripts"] = new(), ["topEntryPoints"] = new(), ["topCurrentFunctions"] = new(),
        };
        var running = new List<int>();
        var waiting = new List<int>();
        var overstressed = 0;
        JsonNode? last = null;
        for (var i = 0; i < samples; i++)
        {
            if (i > 0) await Task.Delay(intervalMs);
            var data = await _pipe.SendRequestAsync("get_script_stats", new JsonObject { ["top"] = 100 });
            if (data?["error"] != null) return DeserializeResponse(data);
            last = data;
            running.Add(data?["runningStacks"]?.GetValue<int>() ?? 0);
            waiting.Add(data?["waitingFunctionMessages"]?.GetValue<int>() ?? 0);
            if (data?["overstressed"]?.GetValue<bool>() == true) overstressed++;
            foreach (var (key, sum) in sums)
            {
                if (data?[key] is not JsonArray list) continue;
                foreach (var item in list)
                {
                    var name = item?["name"]?.GetValue<string>() ?? "?";
                    sum[name] = sum.GetValueOrDefault(name) + (item?["stacks"]?.GetValue<int>() ?? 0);
                }
            }
        }

        JsonArray Top(Dictionary<string, int> sum) => new(sum.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(Math.Clamp(top, 1, 100))
            .Select(p => (JsonNode)new JsonObject { ["name"] = p.Key, ["stacksSummed"] = p.Value, ["average"] = Math.Round((double)p.Value / samples, 1) })
            .ToArray());

        return DeserializeResponse(new JsonObject
        {
            ["samples"] = samples,
            ["intervalMs"] = intervalMs,
            ["runningStacks"] = new JsonObject { ["min"] = running.Min(), ["max"] = running.Max(), ["average"] = Math.Round(running.Average(), 1) },
            ["waitingFunctionMessages"] = new JsonObject { ["min"] = waiting.Min(), ["max"] = waiting.Max() },
            ["overstressedSamples"] = overstressed,
            ["objectsWithScripts"] = last?["objectsWithScripts"]?.DeepClone(),
            ["arrays"] = last?["arrays"]?.DeepClone(),
            ["topScripts"] = Top(sums["topScripts"]),
            ["topEntryPoints"] = Top(sums["topEntryPoints"]),
            ["topCurrentFunctions"] = Top(sums["topCurrentFunctions"]),
            ["note"] = last?["note"]?.DeepClone(),
        });
    }
}
