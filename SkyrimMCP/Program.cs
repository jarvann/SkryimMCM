using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace SkyrimMCP;

class Program
{
    static async Task Main(string[] args)
    {
        // FEAT-265: `dotnet SkyrimMCP.dll --scan-save <file.ess> [...]` prints the native save scan as JSON and exits (used to
        // check the scanner against ReSaver on real saves without the game).
        // FEAT-269: `--migrate <Plugins.txt> <game folder> <baseline.ess|-> <file.ess> [...]`: each save against that load order;
        // the baseline is a save made with it (its script differences are treated as noise).
        if (args.Length >= 5 && args[0] == "--migrate")
        {
            var current = Saves.MigrationReport.FromPluginsTxt(args[1], args[2]);
            var baseline = args[3] == "-" ? null : Saves.EssScanner.Scan(args[3], scriptMembers: true);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // With SKYRIM_PATH set to the game folder, MO2 mod folders are searched too (found from MO2's settings).
            var index = Environment.GetEnvironmentVariable("SKYRIM_PATH") is { Length: > 0 }
                ? Saves.ScriptFiles.Build(SkyLinkSettings.GameFileFolders(), Saves.MigrationReport.ArchiveOrder(current))
                : Saves.ScriptFiles.Build(Path.Combine(args[2], "Data"), Saves.MigrationReport.ArchiveOrder(current));
            Console.Error.WriteLine($"script index: {index.Loose.Count} loose, {index.Archived.Count} in {index.Archives} archives, {index.Errors.Count} errors, {sw.ElapsedMilliseconds} ms");
            foreach (var path in args.Skip(4))
            {
                try
                {
                    sw.Restart();
                    var scan = Saves.EssScanner.Scan(path, scriptMembers: true);
                    var report = Saves.MigrationReport.Build(scan, current, args[1], Saves.MigrationReport.CompareScripts(scan, index, baseline));
                    Console.Error.WriteLine($"{Path.GetFileName(path)}: {sw.ElapsedMilliseconds} ms");
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception ex) { Console.WriteLine($"{{\"file\": \"{Path.GetFileName(path)}\", \"error\": \"{ex.GetType().Name}: {ex.Message}\"}}"); }
            }
            return;
        }
        // FEAT-293 / INFRA-026: `dotnet SkyrimMCP.dll --check-voice` checks the WAV conversion and the key page (no game, no key).
        if (args.Length >= 1 && args[0] == "--check-voice")
        {
            var failures = Voice.WavPcm.SelfCheck().Select(f => "wav: " + f).ToList();
            failures.AddRange(Voice.VoiceStoreCheck.Run().Select(f => "store: " + f));
            failures.AddRange((await Secrets.KeyPageCheck.Run()).Select(f => "key page: " + f));
            Console.WriteLine(failures.Count == 0 ? "voice checks: all passed" : "voice checks failed:\n  " + string.Join("\n  ", failures));
            Environment.ExitCode = failures.Count == 0 ? 0 : 1;
            return;
        }
        // FEAT-294/295: `dotnet SkyrimMCP.dll --check-records <game Data folder> <output folder> [slot records .json] [slot plugin args .json, released SkyLinkAI.esp]` writes test plugins with dialogue and
        // packages, reads them back and prints the checks (run from WSL; no game needed, only Skyrim.esm for the package copies).
        if (args.Length >= 3 && args[0] == "--check-records")
        {
            Environment.ExitCode = Checks.RecordChecks.Run(args[1], args[2], args.Length > 3 ? args[3] : null, args.Length > 5 ? args[4] : null, args.Length > 5 ? args[5] : null);
            return;
        }
        // FEAT-310: `--face-check <face.nif> [...]` checks the face file tools on a real face file without the game (Face/FaceCheck.cs).
        if (args.Length >= 2 && args[0] == "--face-check")
        {
            Environment.ExitCode = Face.FaceCheck.Run(args);
            return;
        }
        // FEAT-298/312: `--self-check` runs the game-free checks of token estimates, tool sets and question cards.
        if (args.Length >= 1 && args[0] == "--self-check")
        {
            Environment.ExitCode = SelfCheck.Run();
            return;
        }
        if (args.Length >= 2 && args[0] == "--scan-save")
        {
            foreach (var path in args.Skip(1))
            {
                try
                {
                    var scan = Saves.EssScanner.Scan(path, questStages: Environment.GetEnvironmentVariable("SKYLINK_SCAN_STAGES") == "1");
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(scan, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception ex) { Console.WriteLine($"{{\"file\": \"{Path.GetFileName(path)}\", \"error\": \"{ex.GetType().Name}: {ex.Message}\"}}"); }
            }
            return;
        }

        var builder = Host.CreateApplicationBuilder(args);

        // Configure logging to stderr (stdout is for MCP protocol)
        builder.Logging.AddConsole(consoleLogOptions =>
        {
            consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        // Register pipe client as singleton (concrete + interface)
        builder.Services.AddSingleton<PipeClient>();
        builder.Services.AddSingleton<IPipeClient>(sp => sp.GetRequiredService<PipeClient>());

        // Configure MCP server with stdio transport and auto-discover tools
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "SkyLink AI",
                    Version = typeof(Program).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown"
                };
                // Tells the AI to check the guidebook (UESP) before answering game help questions (FEAT-221).
                options.ServerInstructions = Tools.GuidebookTools.ServerInstructions;
            })
            .AddCallToolFilter(ToolProfiles.Filter)         // FEAT-298: a tool left out of the chosen set says so
            .AddCallToolFilter(ToolParameterCheck.Filter)   // BUG-023
            .AddCallToolFilter(Notifications.Filter)        // FEAT-291
            .AddCallToolFilter(TokenCare.Filter)            // FEAT-298: reply sizes counted, large ones noted or held
            .AddListToolsFilter(TokenCare.ListFilter)
            .WithStdioServerTransport()
            // FEAT-298: replies written without escaping apostrophes and accents (fewer tokens for the same text).
            .WithToolsFromAssembly(serializerOptions: TokenCare.Json);
        // FEAT-298: after the tools are collected, measure their schemas and keep only the chosen set (SKYLINK_TOOLS or toolSet).
        builder.Services.PostConfigure<McpServerOptions>(ToolProfiles.Apply);

        var app = builder.Build();
        // FEAT-294 hook (FEAT-293 connects here): character lines are spoken with the IVoiceSynth registered above; null (none
        // registered) leaves them as subtitles with silent voice files.
        Dialogue.DialogueVoice.Synth = Voice.CharacterVoices.Synth;   // FEAT-293 ElevenLabs on the player's key
        // FEAT-316: live lines' words that a running game kept out of SkyLinkAI.esp before this server started are tried again.
        try { Dialogue.LiveDialogue.TopicsOnly(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        Dialogue.LiveDialogue.WordsWaiting();
        await app.RunAsync();
    }
}
