using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SkyrimMCP.Saves;

/// <summary>
/// FEAT-292: ReSaver Plus Plus (ReSaver++, tonycubed2, Apache-2.0; Nexus SSE mod 196293, github.com/Tonycubed2/ResaverPP), a C++
/// port of ReSaver that needs no Java. SkyLink runs its command line, resaverpp-cli.exe, as a separate program: nothing of it is
/// shipped. It updates often, so the options below are pinned to the version they were read from: version 89 (source at commit
/// 05dc463, 2026-11-25, src/cli/main.cpp and src/core/CliHelp.h).
///
/// What SkyLink uses (Skyrim SE/AE saves; every edit needs -o and writes a new save, the co-save beside it):
///   --terminate-undefined     terminate threads running scripts whose files are gone   (ReSaver: Terminate undefined threads)
///   --remove-undefined        remove script data of scripts whose files are gone        (ReSaver: Remove undefined elements)
///   --remove-unattached       remove script instances bound to no object                (ReSaver: Remove unattached instances)
///   --clear-floods S.E        drop the queued calls of S.E that never started, with their threads, when S.E has over 100
///                             queued (its flood rule); threads already running stay
///   --purge-script S --keep-instances   every thread, suspended stack and queued call of script S (all its events, and threads
///                             with S anywhere in their frames); its instances and data stay
/// It prints one line per action and "written &lt;file&gt; and verified (re-read OK: ...)" when done; errors go to stderr with exit
/// code 1 or 2.
/// </summary>
public static class ResaverPlusPlus
{
    /// <summary>The version the options were checked against.</summary>
    public const int VerifiedVersion = 89;

    /// <summary>ReSaver++'s flood rule (ScriptFlood.h kOver): a Script.Event with more queued calls than this is a flood.</summary>
    public const int FloodOver = 100;

    public const string ExeName = "resaverpp-cli.exe";
    const int NexusId = 196293;

    public sealed record Found(string Exe, string? Version, string From)
    {
        /// <summary>The whole-number part of the version (89 of "89" or "89.1"), or null when unknown.</summary>
        public int? Major => Version != null && Regex.Match(Version, @"^\s*(\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;

        /// <summary>A line about the version against the one checked, or null when they match.</summary>
        public string? VersionNote => Major switch
        {
            null => $"ReSaver++'s version couldn't be read; SkyLink's options are those of version {VerifiedVersion}.",
            < VerifiedVersion => $"ReSaver++ {Version} is older than version {VerifiedVersion}, the one SkyLink's options were checked against: update it if a clean fails.",
            > VerifiedVersion => $"ReSaver++ {Version} is newer than version {VerifiedVersion}, the one SkyLink's options were checked against; they are expected to still work.",
            _ => null,
        };

        public string Label => $"ReSaver++ {Version ?? "(version unknown)"} ({Exe})";
    }

    /// <summary>
    /// Finds resaverpp-cli.exe: settings resaverppPath (the folder or the exe), the RESAVERPP_DIR variable, the usual folders a
    /// Nexus download is unpacked into, the game folder, MO2's mods and tools folders, and Vortex's staging folder (mods named
    /// like ReSaver or carrying its Nexus ID). Null when none is found.
    /// </summary>
    public static Found? Find()
    {
        foreach (var (folder, from, deep) in Candidates())
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                if (folder.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(folder)) return new Found(folder, ReadVersion(folder), from);
                    continue;
                }
                if (!Directory.Exists(folder)) continue;
                var direct = Path.Combine(folder, ExeName);
                if (File.Exists(direct)) return new Found(direct, ReadVersion(direct), from);
                if (!deep) continue;
                // A mod folder or an unpacked download keeps it a level or two down (ReSaverPP\resaverpp-cli.exe).
                var deeper = Directory.EnumerateFiles(folder, ExeName, new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive,
                }).FirstOrDefault();
                if (deeper != null) return new Found(deeper, ReadVersion(deeper), from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    static IEnumerable<(string? Folder, string From, bool Deep)> Candidates()
    {
        var settings = SkyLinkSettings.Load();
        yield return (settings["resaverppPath"]?.ToString(), "settings resaverppPath", true);
        yield return (Environment.GetEnvironmentVariable("RESAVERPP_DIR"), "RESAVERPP_DIR variable", true);
        string[] names = ["ReSaverPP", "ReSaver++", "ReSaver Plus Plus", "ResaverPlusPlus", "resaverpp", "ReSaver"];
        var roots = new List<string> { @"C:\Games\Modding", @"C:\Modding", @"C:\Games", @"C:\Tools", @"C:\" };
        foreach (var special in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.Desktop })
            if (Environment.GetFolderPath(special) is { Length: > 0 } p) roots.Add(p);
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        roots.Add(downloads);
        foreach (var root in roots)
            foreach (var name in names) yield return (Path.Combine(root, name), $"{root}\\{name}", true);
        if (SkyLinkSettings.SkyrimPath().Path is string game)
        {
            yield return (game, "the game folder", false);
            foreach (var name in names) yield return (Path.Combine(game, "Tools", name), "the game's Tools folder", true);
            foreach (var name in names) yield return (Path.Combine(game, name), "the game folder", true);
        }
        // Next to an installed ReSaver (Java): players who have both often keep them together.
        if (Tools.SaveTools.ResaverFolder() is string resaver && Path.GetDirectoryName(resaver) is string parent)
            foreach (var name in names) yield return (Path.Combine(parent, name), "next to ReSaver", true);
        var (mo2, _) = SkyLinkSettings.Mo2Instance();
        if (mo2 != null)
        {
            foreach (var mod in ModFolders(Path.Combine(mo2, "mods"), mo2: true)) yield return (mod, "MO2's mods folder", true);
            yield return (Path.Combine(mo2, "tools"), "MO2's tools folder", true);
        }
        if (VortexStaging() is string staging)
            foreach (var mod in ModFolders(staging, mo2: false)) yield return (mod, "Vortex's staging folder", true);
        // A tool installed by Vortex as a mod is deployed into Data.
        if (SkyLinkSettings.DataPath() is string data)
            {
            yield return (data, "the Data folder", false);
            foreach (var name in names) yield return (Path.Combine(data, name), "the Data folder", true);
        }
    }

    /// <summary>Mod folders that look like ReSaver++: the name says ReSaver, or carries its Nexus ID (Vortex), or meta.ini does (MO2).</summary>
    static IEnumerable<string> ModFolders(string root, bool mo2)
    {
        List<string> dirs;
        try { dirs = Directory.Exists(root) ? Directory.EnumerateDirectories(root).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var d in dirs)
        {
            var name = Path.GetFileName(d);
            var match = name.Contains("resaver", StringComparison.OrdinalIgnoreCase) || name.Contains($"-{NexusId}-", StringComparison.Ordinal);
            if (!match && mo2 && name.Contains("saver", StringComparison.OrdinalIgnoreCase))
                match = GameEnvironment.ReadValue(Path.Combine(d, "meta.ini"), "General", "modid") == NexusId.ToString();
            if (match) yield return d;
        }
    }

    /// <summary>Vortex's staging folder for this game, from vortex.deployment.json's stagingPath (near the top of the file).</summary>
    static string? VortexStaging()
    {
        if (SkyLinkSettings.DataPath() is not string data) return null;
        var manifest = Path.Combine(data, "vortex.deployment.json");
        if (!File.Exists(manifest)) return null;
        try
        {
            using var reader = new StreamReader(new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var head = new char[16384];
            var n = reader.Read(head, 0, head.Length);
            var m = Regex.Match(new string(head, 0, n), "\"stagingPath\"\\s*:\\s*(\"(?:[^\"\\\\]|\\\\.)*\")");
            return m.Success ? System.Text.Json.JsonSerializer.Deserialize<string>(m.Groups[1].Value) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The exe's product version ("89"), from its version resource (ReSaver++ writes its version there).</summary>
    public static string? ReadVersion(string exe)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            var v = info.ProductVersion ?? info.FileVersion;
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }
        catch (Exception ex) when (ex is IOException or FileNotFoundException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The version from the first line of resaverpp-cli's help ("ReSaver++ version 89 command line ..."), or null.</summary>
    public static string? VersionFromHelp(string helpText) =>
        Regex.Match(helpText, @"ReSaver\+\+ version (\S+)") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>One requested stack clean: a handler (Script.Event) with its queued calls and running threads in the save.</summary>
    public sealed record StackRequest(string Name, int Queued, int Running);

    /// <summary>The command line for a clean, what it does differently from ReSaver (Java), and what it can't do at all.</summary>
    public sealed record CliPlan(List<string> Args, List<string> Notes, List<string> CannotDo);

    /// <summary>
    /// Maps a clean to resaverpp-cli options. undefined: scripts whose files are gone (their data, and the threads running them).
    /// unattached: instances bound to no object. stacks: handlers to clear. wholeScripts: clear stacks by whole script
    /// (--purge-script --keep-instances) instead of by handler (--clear-floods). The input and -o are added by the caller.
    /// </summary>
    public static CliPlan Map(bool undefined, bool unattached, IReadOnlyList<StackRequest> stacks, bool wholeScripts)
    {
        var args = new List<string>();
        var notes = new List<string>();
        var cannot = new List<string>();
        if (undefined) args.AddRange(["--terminate-undefined", "--remove-undefined"]);
        if (unattached) args.Add("--remove-unattached");
        if (wholeScripts)
        {
            var scripts = stacks.Select(s => ScriptOf(s.Name)).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var s in scripts) args.AddRange(["--purge-script", s]);
            if (scripts.Count > 0)
            {
                args.Add("--keep-instances");
                notes.Add($"By whole script: every thread, queued call and suspended stack of {string.Join(", ", scripts)} goes, from all of its events " +
                          "(not only the named handlers) and threads that are inside it; its instances and data stay.");
            }
            foreach (var s in stacks.Where(s => ScriptOf(s.Name).Length == 0))
                cannot.Add($"{s.Name}: not a Script.Function name, so its script can't be told.");
            return new CliPlan(args, notes, cannot);
        }
        foreach (var s in stacks)
        {
            if (s.Queued > FloodOver)
            {
                args.AddRange(["--clear-floods", s.Name]);
                notes.Add(s.Running > 0
                    ? $"{s.Name}: its queued calls that never started are dropped (up to {s.Queued}); its {s.Running} threads already running stay (ReSaver++ leaves running threads alone)."
                    : $"{s.Name}: its {s.Queued} queued calls that never started are dropped.");
            }
            else
                cannot.Add($"{s.Name}: {s.Queued} queued calls and {s.Running} running threads. ReSaver++'s command line clears one handler " +
                           $"only when it has over {FloodOver} queued calls (its flood rule), and never running threads; " +
                           "it can only clear the whole script (wholeScript: true).");
        }
        return new CliPlan(args, notes, cannot);
    }

    static string ScriptOf(string handler) => handler.Contains('.') ? handler[..handler.LastIndexOf('.')] : "";

    /// <summary>What resaverpp-cli reported, from its output lines.</summary>
    public sealed record Report(bool Written, Dictionary<string, int> Counts, List<string> Floods, List<string> NoFlood, List<string> Lines);

    /// <summary>Reads resaverpp-cli's output (version 89 wording).</summary>
    public static Report Parse(string stdout)
    {
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var floods = new List<string>();
        var none = new List<string>();
        var written = false;
        void Add(string key, string value) { if (int.TryParse(value, out var v)) counts[key] = counts.GetValueOrDefault(key) + v; }
        foreach (var l in lines)
        {
            Match m;
            if ((m = Regex.Match(l, @"^terminated undefined threads: (\d+)")).Success) Add("undefinedThreadsTerminated", m.Groups[1].Value);
            else if ((m = Regex.Match(l, @"^removed undefined elements: (\d+)")).Success) Add("undefinedElementsRemoved", m.Groups[1].Value);
            else if ((m = Regex.Match(l, @"^removed unattached instances: (\d+)")).Success) Add("unattachedRemoved", m.Groups[1].Value);
            else if ((m = Regex.Match(l, @"^purge .+?: (\d+) threads, (\d+) suspended stacks, (\d+) messages")).Success)
            {
                Add("threadsRemoved", m.Groups[1].Value); Add("queuedRemoved", m.Groups[2].Value); Add("messagesRemoved", m.Groups[3].Value);
            }
            else if ((m = Regex.Match(l, @"^cleared queued calls that never started: (\d+) \(threads (\d+), queued messages (\d+)\); left alone: (\d+) already running, (\d+)")).Success)
            {
                Add("queuedRemoved", m.Groups[1].Value); Add("threadsRemoved", m.Groups[2].Value); Add("messagesRemoved", m.Groups[3].Value);
                Add("leftRunning", m.Groups[4].Value); Add("leftOther", m.Groups[5].Value);
            }
            else if ((m = Regex.Match(l, @"^flood: (.+)$")).Success) floods.Add(m.Groups[1].Value.Trim());
            else if (l.StartsWith("clear floods: no", StringComparison.Ordinal)) none.Add(l);
            else if (l.StartsWith("written ", StringComparison.Ordinal) && l.Contains(" and verified", StringComparison.Ordinal)) written = true;
        }
        return new Report(written, counts, floods, none, lines);
    }

    public sealed record RunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

    /// <summary>Runs resaverpp-cli with these arguments (no window), waiting at most timeout.</summary>
    public static async Task<RunResult> Run(string exe, IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"{exe} didn't start");
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try { await proc.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return new RunResult(-1, await stdout, await stderr, true);
        }
        return new RunResult(proc.ExitCode, await stdout, await stderr, false);
    }
}
