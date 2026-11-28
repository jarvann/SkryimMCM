using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SkyLinkLauncher;

// FEAT-299: connect AI clients to SkyLink.
//
//   dotnet SkyLinkLauncher.dll --setup  [--client <id>] [--name <entry>] [--tools <set>] [--launcher <path>] [--yes] [--dry-run]
//   dotnet SkyLinkLauncher.dll --check  [--client <id>]
//   dotnet SkyLinkLauncher.dll --remove [--client <id>] [--yes] [--dry-run]
//
// Finds the AI clients installed (by their folders), shows exactly what it will add to each one's MCP config, asks, backs the file
// up and writes only SkyLink's entry: every other entry and key stays as it was, in its order, with the file's indentation, line
// endings and byte-order mark. A file with comments isn't rewritten (a rewrite would drop them): the entry is printed to add by
// hand. The entry points at this copy of the launcher, wherever it is installed (an MO2 mod folder too). Never prints a key: SkyLink
// needs none.
internal static class Setup
{
    private const string DefaultName = "skylink";
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    internal enum Format { McpServers, VsCodeServers, CodexToml, PrintOnly }

    internal sealed record Client(string Id, string Name, string ConfigPath, Format Format, bool Installed, string Restart,
        Func<string, string[], JsonObject>? Entry = null, string? Note = null);

    // ------------------------------------------------------------------ folders (SKYLINK_SETUP_ROOT fakes them, for tests)

    private static string? FakeRoot => Environment.GetEnvironmentVariable("SKYLINK_SETUP_ROOT") is { Length: > 0 } r ? r : null;
    private static string Home => FakeRoot is { } r ? Path.Combine(r, "home") : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string AppData => FakeRoot is { } r ? Path.Combine(r, "AppData", "Roaming") : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string LocalAppData => FakeRoot is { } r ? Path.Combine(r, "AppData", "Local") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>The clients SkyLink knows the MCP config of, installed or not.</summary>
    internal static List<Client> KnownClients()
    {
        var list = new List<Client>();
        // Claude Desktop: the classic install reads %APPDATA%\Claude; the Microsoft Store (MSIX) install reads a copy inside its
        // package folder (LocalCache\Roaming\Claude), not %APPDATA%. Each one present is offered.
        var claudeClassic = Path.Combine(AppData, "Claude");
        list.Add(new Client("claude-desktop", "Claude Desktop", Path.Combine(claudeClassic, "claude_desktop_config.json"), Format.McpServers,
            Directory.Exists(claudeClassic) || Directory.Exists(Path.Combine(LocalAppData, "AnthropicClaude")),
            "Quit Claude Desktop from the tray icon (closing the window isn't enough) and start it again.",
            Note: "Claude Desktop rewrites this file while it runs: quit it first."));
        var packages = Path.Combine(LocalAppData, "Packages");
        if (Directory.Exists(packages))
            foreach (var pkg in Directory.EnumerateDirectories(packages, "Claude_*"))
            {
                var store = Path.Combine(pkg, "LocalCache", "Roaming", "Claude");
                if (Directory.Exists(store))
                    list.Add(new Client("claude-desktop-store", "Claude Desktop (Microsoft Store install)", Path.Combine(store, "claude_desktop_config.json"),
                        Format.McpServers, true, "Quit Claude Desktop from the tray icon and start it again.",
                        Note: "The Store install reads this copy, not the one in %APPDATA%\\Claude. Quit Claude Desktop first."));
            }
        var gemini = Path.Combine(Home, ".gemini");
        list.Add(new Client("gemini-cli", "Gemini CLI", Path.Combine(gemini, "settings.json"), Format.McpServers,
            File.Exists(Path.Combine(gemini, "settings.json")) || File.Exists(Path.Combine(AppData, "npm", "gemini.cmd")) || OnPath("gemini"),
            "Start a new gemini session (/mcp lists SkyLink's tools).",
            // Gemini CLI's timeout is in milliseconds; WaitForSkyrim can wait up to 10 minutes.
            Entry: (cmd, args) => StdioEntry(cmd, args, ("timeout", 600000))));
        list.Add(new Client("antigravity", "Google Antigravity (IDE and CLI)", Path.Combine(gemini, "config", "mcp_config.json"), Format.McpServers,
            Directory.Exists(Path.Combine(gemini, "antigravity")) || Directory.Exists(Path.Combine(gemini, "antigravity-cli")) ||
            Directory.Exists(Path.Combine(LocalAppData, "Programs", "antigravity")),
            "Restart Antigravity, or reload its MCP servers (Manage MCP Servers, or /mcp in the CLI).",
            // Antigravity gives a tool call 180 s by default; WaitForSkyrim can wait up to 10 minutes.
            Entry: (cmd, args) => StdioEntry(cmd, args, ("timeoutSeconds", 600))));
        list.Add(new Client("cursor", "Cursor", Path.Combine(Home, ".cursor", "mcp.json"), Format.McpServers,
            Directory.Exists(Path.Combine(Home, ".cursor")), "Restart Cursor (or turn SkyLink on under Settings > MCP)."));
        list.Add(new Client("windsurf", "Windsurf", Path.Combine(Home, ".codeium", "windsurf", "mcp_config.json"), Format.McpServers,
            Directory.Exists(Path.Combine(Home, ".codeium", "windsurf")), "Refresh the MCP servers in Windsurf's Cascade panel, or restart it."));
        list.Add(new Client("lm-studio", "LM Studio", Path.Combine(Home, ".lmstudio", "mcp.json"), Format.McpServers,
            Directory.Exists(Path.Combine(Home, ".lmstudio")), "Restart LM Studio, then turn SkyLink on in the chat's Program (MCP) menu.",
            Note: "A local model needs a large context for SkyLink's tools: consider --tools core."));
        list.Add(new Client("vscode", "VS Code (Copilot agent mode)", Path.Combine(AppData, "Code", "User", "mcp.json"), Format.VsCodeServers,
            Directory.Exists(Path.Combine(AppData, "Code", "User")), "In VS Code: MCP: List Servers, then start SkyLink."));
        list.Add(new Client("codex", "OpenAI Codex CLI", Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } ch && FakeRoot == null ? ch : Path.Combine(Home, ".codex"), "config.toml"),
            Format.CodexToml, Directory.Exists(Path.Combine(Home, ".codex")) || OnPath("codex"), "Start a new codex session (/mcp lists SkyLink)."));
        list.Add(new Client("claude-code", "Claude Code", Path.Combine(Home, ".claude.json"), Format.PrintOnly,
            File.Exists(Path.Combine(Home, ".claude.json")) || OnPath("claude"), "Start a new claude session (/mcp shows SkyLink).",
            Note: "Claude Code keeps this file busy while it runs, so SkyLink doesn't edit it: run the command shown."));
        return list;
    }

    private static JsonObject StdioEntry(string command, string[] args, params (string Key, JsonNode Value)[] extra)
    {
        var entry = new JsonObject { ["command"] = command, ["args"] = new JsonArray(args.Select(a => (JsonNode)a).ToArray()) };
        foreach (var (k, v) in extra) entry[k] = v;
        return entry;
    }

    private static JsonObject EntryFor(Client client, string command, string[] args) => client.Format == Format.VsCodeServers
        ? new JsonObject { ["type"] = "stdio", ["command"] = command, ["args"] = new JsonArray(args.Select(a => (JsonNode)a).ToArray()) }
        : client.Entry?.Invoke(command, args) ?? StdioEntry(command, args);

    // ------------------------------------------------------------------ entry point

    public static int Run(string[] args)
    {
        string mode = args[0];
        string? only = null, name = null, tools = null, launcher = null;
        bool yes = false, dryRun = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--client" when i + 1 < args.Length: only = args[++i]; break;
                case "--name" when i + 1 < args.Length: name = args[++i]; break;
                case "--tools" when i + 1 < args.Length: tools = args[++i]; break;
                case "--launcher" when i + 1 < args.Length: launcher = args[++i]; break;
                case "--yes": yes = true; break;
                case "--dry-run": dryRun = true; break;
                default:
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        var clients = KnownClients();
        if (only != null && clients.All(c => !c.Id.Equals(only, StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine($"No client called '{only}'. Known: {string.Join(", ", clients.Select(c => c.Id).Distinct())}.");
            return 2;
        }
        var chosen = clients.Where(c => only == null ? c.Installed || File.Exists(c.ConfigPath) : c.Id.Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();

        var self = Path.GetFullPath(launcher ?? typeof(Setup).Assembly.Location);
        var (command, dotnetNote) = DotnetCommand();
        var entryArgs = new List<string> { self };
        if (!string.IsNullOrWhiteSpace(tools)) { entryArgs.Add("--tools"); entryArgs.Add(tools.Trim()); }

        Console.WriteLine($"SkyLink AI setup ({mode[2..]})");
        Console.WriteLine($"This launcher: {self}");
        if (mode != "--remove")
        {
            foreach (var warning in LauncherWarnings(self)) Console.WriteLine("  ! " + warning);
            if (dotnetNote != null) Console.WriteLine("  ! " + dotnetNote);
        }
        if (chosen.Count == 0)
        {
            Console.WriteLine("No AI client with a known config file was found. Known: " + string.Join(", ", clients.Select(c => $"{c.Name} ({c.ConfigPath})")) + ".");
            Console.WriteLine("For another client, add an MCP server that runs:  " + command + " " + string.Join(" ", entryArgs.Select(Quote)));
            return 1;
        }

        return mode switch
        {
            "--check" => Check(chosen, self),
            "--remove" => Remove(chosen, name, yes, dryRun),
            _ => Add(chosen, name ?? DefaultName, command, entryArgs.ToArray(), yes, dryRun),
        };
    }

    public static void PrintUsage()
    {
        Console.WriteLine("dotnet SkyLinkLauncher.dll --setup  [--client <id>] [--name skylink] [--tools core] [--launcher <path>] [--yes] [--dry-run]");
        Console.WriteLine("dotnet SkyLinkLauncher.dll --check  [--client <id>]");
        Console.WriteLine("dotnet SkyLinkLauncher.dll --remove [--client <id>] [--name <entry>] [--yes] [--dry-run]");
        Console.WriteLine("Clients: " + string.Join(", ", KnownClients().Select(c => c.Id).Distinct()));
    }

    // ------------------------------------------------------------------ --setup

    private static int Add(List<Client> clients, string name, string command, string[] args, bool yes, bool dryRun)
    {
        var failures = 0;
        foreach (var client in clients)
        {
            Console.WriteLine();
            Console.WriteLine($"{client.Name}: {client.ConfigPath}");
            if (client.Note != null) Console.WriteLine("  " + client.Note);
            try
            {
                switch (client.Format)
                {
                    case Format.PrintOnly:
                        Console.WriteLine("  Run this once in a terminal (user scope: every project):");
                        Console.WriteLine($"    claude mcp add --scope user {name} -- {Quote(command)} {string.Join(" ", args.Select(Quote))}");
                        break;
                    case Format.CodexToml:
                        if (!AddToml(client, name, command, args, yes, dryRun)) failures++;
                        break;
                    default:
                        if (!AddJson(client, name, command, args, yes, dryRun)) failures++;
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                Console.WriteLine($"  Not changed: {ex.Message}");
                failures++;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static bool AddJson(Client client, string name, string command, string[] args, bool yes, bool dryRun)
    {
        var file = ConfigFile.Read(client.ConfigPath);
        var key = client.Format == Format.VsCodeServers ? "servers" : "mcpServers";
        var entry = EntryFor(client, command, args);
        var existing = FindSkyLink(file.Root, key);
        var target = existing.FirstOrDefault() ?? name;
        var current = file.Root?[key]?[target] as JsonObject;
        if (existing.Count > 1) Console.WriteLine($"  Note: more than one SkyLink entry ({string.Join(", ", existing)}); only '{target}' is updated.");
        if (current == null && file.Root?[key]?[name] != null)
        {
            Console.WriteLine($"  Not changed: '{name}' is already an entry for something else. Run again with --name <another name>.");
            return false;
        }

        // Only what SkyLink sets is compared and written; keys the player added to the entry (env, disabled...) stay.
        var merged = current?.DeepClone().AsObject() ?? new JsonObject();
        foreach (var (k, v) in entry) merged[k] = v?.DeepClone();
        // Steam test 2026-11-28: an entry naming "...\Data\SKSE\Plugins\..." was reported as a change to "...\Data\skse\plugins\...":
        // Windows paths are the same whatever the letter case, so text is compared without regard to it (as --check does).
        if (current != null && SameIgnoringCase(current, merged))
        {
            Console.WriteLine($"  Already set up (entry '{target}'), pointing at this launcher. Nothing to do.");
            return true;
        }

        var shown = new JsonObject { [target] = merged.DeepClone() }.ToJsonString(ConfigFile.Pretty(2, ' '));
        Console.WriteLine(current == null ? $"  Will add under \"{key}\":" : $"  Will change the entry '{target}' under \"{key}\" to:");
        // The entry without the braces of the object it was printed in.
        var shownLines = shown.Replace("\r", "").Split('\n');
        foreach (var line in shownLines.Skip(1).Take(shownLines.Length - 2)) Console.WriteLine("  " + line);
        if (current != null) Console.WriteLine("  (it was: " + current.ToJsonString() + ")");
        if (file.HasComments)
        {
            Console.WriteLine("  This file has comments, which a rewrite would drop, so SkyLink doesn't change it: add the lines above by hand.");
            return false;
        }
        Console.WriteLine(file.Exists ? "  Every other entry stays as it is; a backup is made first." : "  The file doesn't exist yet: it will be created.");
        if (Running(client) is string running) Console.WriteLine($"  ! {running} is running: quit it first, or it may write over the change.");
        if (dryRun) { Console.WriteLine("  Dry run: nothing written."); return true; }
        if (!Confirm(current == null ? "Add SkyLink?" : "Change it?", yes)) { Console.WriteLine("  Skipped."); return true; }

        var root = file.Root ?? new JsonObject();
        if (root[key] is not JsonObject servers)
        {
            if (root[key] != null) throw new InvalidOperationException($"\"{key}\" in this file isn't an object; fix the file first.");
            root[key] = servers = new JsonObject();
        }
        servers[target] = merged;
        var backup = file.Write(root);
        Console.WriteLine($"  Done.{(backup != null ? $" Backup: {backup}" : "")}");
        Console.WriteLine("  Next: " + client.Restart);
        return true;
    }

    /// <summary>Names of the entries under key that run SkyLink (the launcher, or the server itself).</summary>
    internal static List<string> FindSkyLink(JsonObject? root, string key) =>
        (root?[key] as JsonObject)?.Where(kv => IsSkyLink(kv.Value)).Select(kv => kv.Key).ToList() ?? [];

    internal static bool IsSkyLink(JsonNode? entry)
    {
        if (entry is not JsonObject o) return false;
        var args = (o["args"] as JsonArray)?.Select(a => a?.ToString() ?? "") ?? [];
        return args.Append(o["command"]?.ToString() ?? "").Any(a =>
            a.EndsWith("SkyLinkLauncher.dll", StringComparison.OrdinalIgnoreCase) || a.EndsWith("SkyrimMCP.dll", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ Codex (TOML)

    private static bool AddToml(Client client, string name, string command, string[] args, bool yes, bool dryRun)
    {
        var exists = File.Exists(client.ConfigPath);
        var text = exists ? File.ReadAllText(client.ConfigPath) : "";
        var section = Toml.SkyLinkSections(text).FirstOrDefault();
        var block = Toml.Section(section?.Name ?? name, command, args);
        if (section?.Name != null && Toml.Normalise(text.Substring(section!.Start, section.Length)) == Toml.Normalise(block))
        {
            Console.WriteLine($"  Already set up ([mcp_servers.{section?.Name}]), pointing at this launcher. Nothing to do.");
            return true;
        }
        if (section?.Name == null && Toml.HasSection(text, name))
        {
            Console.WriteLine($"  Not changed: [mcp_servers.{name}] is already there for something else. Run again with --name <another name>.");
            return false;
        }
        Console.WriteLine(section?.Name == null ? "  Will add:" : $"  Will replace [mcp_servers.{section?.Name}] with:");
        foreach (var line in block.TrimEnd().Split('\n')) Console.WriteLine("    " + line);
        Console.WriteLine(exists ? "  The rest of the file stays as it is; a backup is made first." : "  The file doesn't exist yet: it will be created.");
        if (dryRun) { Console.WriteLine("  Dry run: nothing written."); return true; }
        if (!Confirm(section?.Name == null ? "Add SkyLink?" : "Replace it?", yes)) { Console.WriteLine("  Skipped."); return true; }
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var updated = section?.Name == null
            ? text + (text.Length == 0 || text.EndsWith('\n') ? "" : newline) + (text.Trim().Length > 0 ? newline : "") + block.Replace("\n", newline)
            : text[..section!.Start] + block.Replace("\n", newline) + text[(section.Start + section.Length)..];
        var backup = ConfigFile.WriteText(client.ConfigPath, updated, exists);
        Console.WriteLine($"  Done.{(backup != null ? $" Backup: {backup}" : "")}");
        Console.WriteLine("  Next: " + client.Restart);
        return true;
    }

    // ------------------------------------------------------------------ --check

    private static int Check(List<Client> clients, string self)
    {
        var problems = 0;
        var serverDll = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", "SkyLinkAI_Server", "SkyrimMCP.dll"));
        Console.WriteLine($"Server next to it: {(File.Exists(serverDll) ? serverDll : "MISSING (" + serverDll + ")")}");
        if (!File.Exists(serverDll)) problems++;
        var runtime = DotnetRuntime();
        Console.WriteLine($".NET runtime: {runtime ?? "not found (install the .NET 10 Runtime: SkyLink runs with 'dotnet')"}");
        if (runtime == null || !runtime.Contains("10.")) problems++;
        foreach (var client in clients)
        {
            Console.WriteLine();
            Console.WriteLine($"{client.Name}: {client.ConfigPath}{(client.Installed ? "" : " (client not found)")}");
            if (client.Format == Format.PrintOnly)
            {
                Console.WriteLine("  Not read by SkyLink (Claude Code's own file): run 'claude mcp list' to see whether SkyLink is there.");
                continue;
            }
            if (!File.Exists(client.ConfigPath)) { Console.WriteLine("  No config file: SkyLink isn't set up here (--setup adds it)."); continue; }
            List<(string Name, string Command, List<string> Args)> found;
            try
            {
                found = client.Format == Format.CodexToml
                    ? Toml.SkyLinkSections(File.ReadAllText(client.ConfigPath)).Select(s => (s.Name!, s.Command, s.Args)).ToList()
                    : FindEntries(ConfigFile.Read(client.ConfigPath).Root, client.Format == Format.VsCodeServers ? "servers" : "mcpServers");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Console.WriteLine($"  Can't read it: {ex.Message}");
                problems++;
                continue;
            }
            if (found.Count == 0) { Console.WriteLine("  SkyLink isn't set up here (--setup adds it)."); continue; }
            foreach (var (entryName, command, args) in found)
            {
                var dll = args.Concat([command]).FirstOrDefault(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) ?? "";
                var ok = File.Exists(dll);
                var same = ok && string.Equals(Path.GetFullPath(dll), self, StringComparison.OrdinalIgnoreCase);
                Console.WriteLine($"  Entry '{entryName}': {command} {string.Join(" ", args.Select(Quote))}");
                if (!ok) { Console.WriteLine("  ! That file doesn't exist: SkyLink can't start. Run --setup from the installed copy to fix the path."); problems++; }
                else if (dll.EndsWith("SkyrimMCP.dll", StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine("  Runs the server directly: works, but the launcher (this file) lets SkyLink update without restarting the client. --setup switches it.");
                else if (!same) Console.WriteLine("  Points at another copy of the launcher than this one (fine if that's the copy you use).");
                else Console.WriteLine("  OK: points at this launcher.");
                if (command.Equals("dotnet", StringComparison.OrdinalIgnoreCase) && !OnPath("dotnet"))
                { Console.WriteLine("  ! 'dotnet' isn't on PATH for this window: the client may not find it either. --setup writes its full path."); problems++; }
            }
        }
        Console.WriteLine();
        Console.WriteLine(problems == 0 ? "No problems found." : $"{problems} problem(s) found.");
        return problems == 0 ? 0 : 1;
    }

    private static List<(string, string, List<string>)> FindEntries(JsonObject? root, string key) =>
        (root?[key] as JsonObject)?.Where(kv => IsSkyLink(kv.Value)).Select(kv => (kv.Key, kv.Value!["command"]?.ToString() ?? "",
            (kv.Value["args"] as JsonArray)?.Select(a => a?.ToString() ?? "").ToList() ?? new List<string>())).ToList() ?? [];

    // ------------------------------------------------------------------ --remove

    private static int Remove(List<Client> clients, string? name, bool yes, bool dryRun)
    {
        var failures = 0;
        foreach (var client in clients)
        {
            Console.WriteLine();
            Console.WriteLine($"{client.Name}: {client.ConfigPath}");
            try
            {
                if (client.Format == Format.PrintOnly)
                {
                    Console.WriteLine($"  Run: claude mcp remove --scope user {name ?? DefaultName}");
                    continue;
                }
                if (!File.Exists(client.ConfigPath)) { Console.WriteLine("  No config file: nothing to remove."); continue; }
                if (client.Format == Format.CodexToml)
                {
                    var text = File.ReadAllText(client.ConfigPath);
                    var sections = Toml.SkyLinkSections(text).Where(s => name == null || s.Name == name).ToList();
                    if (sections.Count == 0) { Console.WriteLine("  SkyLink isn't set up here."); continue; }
                    Console.WriteLine("  Will remove: " + string.Join(", ", sections.Select(s => $"[mcp_servers.{s.Name}]")) + ". The rest stays; a backup is made first.");
                    if (dryRun) { Console.WriteLine("  Dry run: nothing written."); continue; }
                    if (!Confirm("Remove it?", yes)) { Console.WriteLine("  Skipped."); continue; }
                    foreach (var s in sections.OrderByDescending(s => s.Start)) text = text.Remove(s.Start, s.Length);
                    var b = ConfigFile.WriteText(client.ConfigPath, text, true);
                    Console.WriteLine($"  Removed. Backup: {b}");
                    continue;
                }
                var file = ConfigFile.Read(client.ConfigPath);
                var key = client.Format == Format.VsCodeServers ? "servers" : "mcpServers";
                var names = FindSkyLink(file.Root, key).Where(n => name == null || n == name).ToList();
                if (names.Count == 0) { Console.WriteLine("  SkyLink isn't set up here" + (name != null ? $" under '{name}'" : "") + "."); continue; }
                Console.WriteLine($"  Will remove the entr{(names.Count == 1 ? "y" : "ies")} {string.Join(", ", names.Select(n => $"'{n}'"))} under \"{key}\". Every other entry stays; a backup is made first.");
                if (file.HasComments) { Console.WriteLine("  This file has comments, which a rewrite would drop: remove the entry by hand."); failures++; continue; }
                if (Running(client) is string running) Console.WriteLine($"  ! {running} is running: quit it first, or it may write the entry back.");
                if (dryRun) { Console.WriteLine("  Dry run: nothing written."); continue; }
                if (!Confirm("Remove it?", yes)) { Console.WriteLine("  Skipped."); continue; }
                var servers = (JsonObject)file.Root![key]!;
                foreach (var n in names) servers.Remove(n);
                var backup = file.Write(file.Root);
                Console.WriteLine($"  Removed. Backup: {backup}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Console.WriteLine($"  Not changed: {ex.Message}");
                failures++;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ helpers

    private static bool Confirm(string question, bool yes)
    {
        if (yes) return true;
        if (Console.IsInputRedirected)
        {
            Console.WriteLine($"  {question} (no answer possible here: run in a terminal, or add --yes)");
            return false;
        }
        Console.Write($"  {question} [y/N] ");
        var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        return answer is "y" or "yes";
    }

    private static string Quote(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    internal static bool OnPath(string program)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { "" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var ext in exts)
            {
                try { if (File.Exists(Path.Combine(dir.Trim('"'), program + ext))) return true; }
                catch (ArgumentException) { /* a malformed PATH entry */ }
            }
        return false;
    }

    /// <summary>"dotnet" when it's on PATH, else its full path in Program Files (clients started from the Start menu may not have PATH).</summary>
    private static (string Command, string? Note) DotnetCommand()
    {
        if (OnPath("dotnet")) return ("dotnet", null);
        var programFiles = Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files";
        var full = Path.Combine(programFiles, "dotnet", "dotnet.exe");
        if (File.Exists(full)) return (full, $"'dotnet' isn't on PATH; the entry uses {full}.");
        return ("dotnet", "'dotnet' wasn't found: install the .NET 10 Runtime (https://dotnet.microsoft.com/download/dotnet/10.0) before starting the client.");
    }

    private static string? DotnetRuntime()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(DotnetCommand().Command, "--list-runtimes") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (p == null) return null;
            var lines = p.StandardOutput.ReadToEnd().Split('\n').Where(l => l.StartsWith("Microsoft.NETCore.App ")).Select(l => l.Split(' ')[1]).ToList();
            p.WaitForExit(5000);
            return lines.Count == 0 ? null : "Microsoft.NETCore.App " + string.Join(", ", lines);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>Problems with where this launcher is run from, as the client would see it.</summary>
    private static IEnumerable<string> LauncherWarnings(string self)
    {
        if (!File.Exists(self)) yield return $"{self} doesn't exist: pass --launcher <path to SkyLinkLauncher.dll>.";
        // Run from MO2 (its virtual Data folder), the path seen here exists only inside MO2; the AI client runs outside it.
        var underMo2 = false;
        try { underMo2 = Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Any(m => m.ModuleName.StartsWith("usvfs", StringComparison.OrdinalIgnoreCase)); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
        if (underMo2)
        {
            var real = Mo2Copies().FirstOrDefault();
            yield return "This was started through MO2, so the path above only exists inside MO2 and the AI client couldn't start it. " +
                (real != null ? $"Run it again outside MO2, or pass --launcher \"{real}\" (found in your MO2 mods)." : "Run it again from the mod's own folder (MO2: right-click the mod > Open in Explorer).");
        }
    }

    /// <summary>SkyLink launchers inside MO2 mod folders (global instances).</summary>
    private static IEnumerable<string> Mo2Copies()
    {
        var root = Path.Combine(LocalAppData, "ModOrganizer");
        if (!Directory.Exists(root)) yield break;
        foreach (var instance in Directory.EnumerateDirectories(root))
        {
            var mods = Path.Combine(instance, "mods");
            if (!Directory.Exists(mods)) continue;
            foreach (var mod in Directory.EnumerateDirectories(mods))
            {
                var dll = Path.Combine(mod, "SKSE", "Plugins", "SkyLinkAI_Launcher", "SkyLinkLauncher.dll");
                if (File.Exists(dll)) yield return dll;
            }
        }
    }

    /// <summary>The client's process name when it runs (for clients that rewrite their config while running).</summary>
    private static string? Running(Client client)
    {
        string[] names = client.Id switch
        {
            "claude-desktop" or "claude-desktop-store" => ["claude"],
            "cursor" => ["Cursor"],
            "windsurf" => ["Windsurf"],
            "lm-studio" => ["LM Studio"],
            "antigravity" => ["Antigravity"],
            "vscode" => ["Code"],
            _ => [],
        };
        try
        {
            foreach (var p in names.SelectMany(Process.GetProcessesByName))
            {
                // Claude Code's command-line program is also claude.exe: count only the desktop app (its install or Store package).
                if (names[0] == "claude")
                {
                    string? file = null;
                    try { file = p.MainModule?.FileName; }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                    if (file == null || !(file.Contains("AnthropicClaude", StringComparison.OrdinalIgnoreCase) || file.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                return client.Name;
            }
            return null;
        }
        catch (InvalidOperationException) { return null; }
    }
    /// <summary>JSON equality where text is compared without regard to letter case (Windows paths).</summary>
    static bool SameIgnoringCase(JsonNode? a, JsonNode? b) => (a, b) switch
    {
        (null, null) => true,
        (JsonObject x, JsonObject y) => x.Count == y.Count && x.All(kv => y.ContainsKey(kv.Key) && SameIgnoringCase(kv.Value, y[kv.Key])),
        (JsonArray x, JsonArray y) => x.Count == y.Count && x.Zip(y).All(p => SameIgnoringCase(p.First, p.Second)),
        (JsonValue x, JsonValue y) when x.TryGetValue<string>(out var sx) && y.TryGetValue<string>(out var sy) => string.Equals(sx, sy, StringComparison.OrdinalIgnoreCase),
        _ => a != null && b != null && JsonNode.DeepEquals(a, b),
    };
}

/// <summary>A JSON config file read so it can be written back the way it was: indentation, line endings, BOM, final newline.</summary>
internal sealed class ConfigFile
{
    public string Path { get; private init; } = "";
    public bool Exists { get; private init; }
    public JsonObject? Root { get; private init; }
    public bool HasComments { get; private init; }
    private string _newline = Environment.NewLine;
    private bool _bom;
    private bool _finalNewline = true;
    private int _indentSize = 2;
    private char _indentChar = ' ';

    public static ConfigFile Read(string path)
    {
        if (!File.Exists(path)) return new ConfigFile { Path = path, Exists = false, _newline = OperatingSystem.IsWindows() ? "\r\n" : "\n" };
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        JsonObject? root = null;
        if (text.Trim().Length > 0)
        {
            var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                ?? throw new JsonException("the file is empty JSON (null)");
            root = node as JsonObject ?? throw new JsonException("the file's top level isn't a JSON object");
        }
        var (size, ch) = Indent(text);
        return new ConfigFile
        {
            Path = path, Exists = true, Root = root, HasComments = HasCommentTokens(text),
            _newline = text.Contains("\r\n") ? "\r\n" : text.Contains('\n') ? "\n" : (OperatingSystem.IsWindows() ? "\r\n" : "\n"),
            _bom = bom, _finalNewline = text.Length == 0 || text.EndsWith('\n'), _indentSize = size, _indentChar = ch,
        };
    }

    public static JsonSerializerOptions Pretty(int size, char ch) => new()
    {
        WriteIndented = true, IndentSize = size, IndentCharacter = ch, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Writes the new content (backing up the old file first). Returns the backup's path, or null for a new file.</summary>
    public string? Write(JsonObject root)
    {
        var text = root.ToJsonString(Pretty(_indentSize, _indentChar)).Replace("\n", _newline);
        if (_finalNewline) text += _newline;
        return WriteText(Path, text, Exists, _bom);
    }

    public static string? WriteText(string path, string text, bool backupFirst, bool bom = false)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        string? backup = null;
        if (backupFirst && File.Exists(path))
        {
            backup = $"{path}.skylink-backup-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, backup, overwrite: true);
        }
        var temp = path + ".skylink-tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(bom));
        File.Move(temp, path, overwrite: true);
        return backup;
    }

    /// <summary>The indentation of the first indented line (2 spaces when none).</summary>
    private static (int Size, char Char) Indent(string text)
    {
        foreach (var line in text.Split('\n').Skip(1))
        {
            if (line.Length == 0 || !char.IsWhiteSpace(line[0])) continue;
            if (line[0] == '\t') return (1, '\t');
            var n = line.TakeWhile(c => c == ' ').Count();
            if (n > 0) return (Math.Min(n, 8), ' ');
        }
        return (2, ' ');
    }

    private static bool HasCommentTokens(string text)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
        try
        {
            while (reader.Read()) if (reader.TokenType == JsonTokenType.Comment) return true;
        }
        catch (JsonException) { }
        return false;
    }
}

/// <summary>Just enough TOML for Codex's [mcp_servers.name] tables: find, write and cut SkyLink's.</summary>
internal static class Toml
{
    public sealed record Found(string? Name, int Start, int Length, string Command, List<string> Args);

    /// <summary>The [mcp_servers.x] tables (with their [mcp_servers.x.*] sub-tables) whose command or args run SkyLink.</summary>
    public static List<Found> SkyLinkSections(string text)
    {
        var found = new List<Found>();
        var lines = SplitKeepEnds(text);
        var at = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var header = lines[i].Trim();
            if (header.StartsWith("[mcp_servers.", StringComparison.Ordinal) && header.EndsWith(']') && !header.StartsWith("[["))
            {
                var name = header[13..^1].Trim().Trim('"', '\'');
                if (!name.Contains('.'))
                {
                    var start = at;
                    var length = lines[i].Length;
                    var j = i + 1;
                    for (; j < lines.Count; j++)
                    {
                        var t = lines[j].Trim();
                        if (t.StartsWith('[') && !t.StartsWith($"[mcp_servers.{name}.", StringComparison.Ordinal)) break;
                        length += lines[j].Length;
                    }
                    var body = text.Substring(start, length);
                    var command = Value(body, "command") ?? "";
                    var args = Array(body, "args");
                    if (args.Append(command).Any(a => a.EndsWith("SkyLinkLauncher.dll", StringComparison.OrdinalIgnoreCase) || a.EndsWith("SkyrimMCP.dll", StringComparison.OrdinalIgnoreCase)))
                        found.Add(new Found(name, start, length, command, args));
                    for (var k = i; k < j; k++) at += lines[k].Length;
                    i = j - 1;
                    continue;
                }
            }
            at += lines[i].Length;
        }
        return found;
    }

    public static bool HasSection(string text, string name) =>
        SplitKeepEnds(text).Any(l => l.Trim() == $"[mcp_servers.{name}]" || l.Trim() == $"[mcp_servers.\"{name}\"]");

    public static string Section(string name, string command, string[] args) =>
        $"[mcp_servers.{name}]\ncommand = {Str(command)}\nargs = [{string.Join(", ", args.Select(Str))}]\n" +
        // Codex gives a server 10 s to start and a tool call 60 s by default; WaitForSkyrim can wait up to 10 minutes.
        "startup_timeout_sec = 30\ntool_timeout_sec = 600\n";

    /// <summary>A TOML string: a literal string ('...', no escapes: Windows paths as they are) unless it holds a quote.</summary>
    private static string Str(string s) => !s.Contains('\'') && !s.Contains('\n') ? $"'{s}'" : "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string Normalise(string s) => string.Join("\n", s.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));

    private static string? Value(string body, string key)
    {
        foreach (var line in body.Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith(key, StringComparison.Ordinal)) continue;
            var rest = t[key.Length..].TrimStart();
            if (!rest.StartsWith('=')) continue;
            return Unquote(rest[1..].Trim());
        }
        return null;
    }

    private static List<string> Array(string body, string key)
    {
        var at = body.IndexOf(key, StringComparison.Ordinal);
        while (at >= 0)
        {
            var eq = body.IndexOf('=', at);
            var open = eq < 0 ? -1 : body.IndexOf('[', eq);
            var close = open < 0 ? -1 : body.IndexOf(']', open);
            if (eq > 0 && open > 0 && close > open && body[(at + key.Length)..eq].Trim().Length == 0)
            {
                var items = new List<string>();
                var inner = body[(open + 1)..close];
                var i = 0;
                while (i < inner.Length)
                {
                    var c = inner[i];
                    if (c is '\'' or '"')
                    {
                        var end = inner.IndexOf(c, i + 1);
                        while (c == '"' && end > 0 && inner[end - 1] == '\\') end = inner.IndexOf(c, end + 1);
                        if (end < 0) break;
                        items.Add(Unquote(inner[i..(end + 1)]));
                        i = end + 1;
                    }
                    else i++;
                }
                return items;
            }
            at = body.IndexOf(key, at + 1, StringComparison.Ordinal);
        }
        return [];
    }

    private static string Unquote(string v)
    {
        if (v.Length >= 2 && v[0] == '\'' && v.IndexOf('\'', 1) > 0) return v[1..v.IndexOf('\'', 1)];
        if (v.Length >= 2 && v[0] == '"')
        {
            var sb = new StringBuilder();
            for (var i = 1; i < v.Length && v[i] != '"'; i++)
            {
                if (v[i] == '\\' && i + 1 < v.Length) { i++; sb.Append(v[i] switch { 'n' => '\n', 't' => '\t', _ => v[i] }); }
                else sb.Append(v[i]);
            }
            return sb.ToString();
        }
        return v;
    }

    private static List<string> SplitKeepEnds(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') { lines.Add(text[start..(i + 1)]); start = i + 1; }
        if (start < text.Length) lines.Add(text[start..]);
        return lines;
    }
}
