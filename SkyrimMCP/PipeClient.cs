using SkyrimMCP.Characters;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace SkyrimMCP;

/// <summary>
/// Named pipe client that communicates with the SKSE plugin running inside Skyrim
/// </summary>
public class PipeClient : IPipeClient
{
    private const string PipeName = "SkyrimMCP";
    private const int ConnectTimeoutMs = 3000;
    private const int ResponseTimeoutMs = 10000;

    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool IsConnected => _pipe?.IsConnected ?? false;

    /// <summary>
    /// Try to connect to the SKSE plugin's named pipe
    /// </summary>
    public async Task<bool> TryConnectAsync()
    {
        try
        {
            Disconnect();

            _pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            await _pipe.ConnectAsync(ConnectTimeoutMs);

            _reader = new StreamReader(_pipe);
            _writer = new StreamWriter(_pipe) { AutoFlush = true };

            _refusedAt = null;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // BUG-150: the pipe exists but Windows refused this process. A game started as administrator (or by a mod manager
            // running as administrator) makes a pipe a normal process can't open: not the plugin failing to answer.
            Disconnect();
            _refusedAt = DateTime.UtcNow;
            Console.Error.WriteLine("[SkyLink] Connection to the game's pipe refused (access denied): elevation mismatch.");
            return false;
        }
        catch (TimeoutException)
        {
            Disconnect();
            _refusedAt = null;
            return false;
        }
        catch (Exception ex)
        {
            Disconnect();
            _refusedAt = null;
            Console.Error.WriteLine($"[SkyLink] Connecting to the game's pipe failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // BUG-150: when Windows last refused the connection (access denied); cleared by any other outcome.
    private static DateTime? _refusedAt;

    /// <summary>True when the last connection attempt, within the last minute, was refused by Windows (access denied).</summary>
    internal static bool AccessRefused => _refusedAt is DateTime at && DateTime.UtcNow - at < TimeSpan.FromMinutes(1);

    /// <summary>Whether this process runs elevated (as administrator). Null when it can't be told (not Windows).</summary>
    internal static bool? ClientElevated()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(me).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// BUG-150: the message for a refused connection. A pipe made by an elevated game carries a high-integrity label and gives write
    /// access only to administrators, so a normal client can't open it; an elevated client reaching a normal game works, so a refusal
    /// while elevated means the game runs under another account. SkyLink doesn't lower the pipe's security: that would let any
    /// program drive an elevated game.
    /// </summary>
    internal static string ElevationMismatchNote()
    {
        const string fix = "Run both normally (recommended), or both as administrator, then try again. Look for 'Run this program as an " +
            "administrator' (Properties > Compatibility) on the AI client, the mod manager (Vortex, MO2), SkyrimSE.exe and skse64_loader.exe.";
        return ClientElevated() switch
        {
            true => "Windows refused SkyLink's connection to Skyrim: this AI client runs as administrator and Skyrim doesn't, or Skyrim " +
                    "runs under another Windows account. " + fix,
            false => "Windows refused SkyLink's connection to Skyrim: Skyrim (or the mod manager or launcher that started it) runs as " +
                     "administrator, and this AI client doesn't. " + fix,
            null => "Windows refused SkyLink's connection to Skyrim: the game and this AI client run with different rights (one as " +
                    "administrator, the other not). " + fix,
        };
    }

    // BUG-088: ask the newly connected game which documents folder it uses (Steam and GOG differ). Runs inside the send lock,
    // right after connecting. Older plugins don't know the action: the default folder stays.
    private async Task LearnGameFolderAsync()
    {
        try
        {
            var request = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["action"] = "get_game_folder", ["params"] = new JsonObject() };
            await _writer!.WriteLineAsync(request.ToJsonString());
            await _writer.FlushAsync();
            using var cts = new CancellationTokenSource(5000);
            var reply = await ReadReplyAsync(request["id"]!.ToString(), cts.Token);
            var data = reply?["data"];
            var folder = data?["folder"]?.GetValue<string>();
            var game = data?["gameFolder"]?.GetValue<string>();
            SkyLinkSettings.GameDocumentsFolder = string.IsNullOrWhiteSpace(folder) ? null : folder;
            SkyLinkSettings.GameInstallFolder = string.IsNullOrWhiteSpace(game) ? null : game;
        }
        catch (Exception) { /* keep the default folder */ }
    }

    /// <summary>
    /// Send a request to the SKSE plugin and wait for a response
    /// </summary>
    public async Task<JsonNode?> SendRequestAsync(string action, JsonObject? parameters = null)
    {
        // BUG-118: script calls on one character went unanswered (another stack held it); each timed-out call stays queued in the game's
        // script engine for good. Another call on the same target soon after would only queue behind it, so it is refused at once.
        string? scriptTarget = null;
        if (action == "call_papyrus_function" && parameters?["target"]?.ToString() is { Length: > 0 } target &&
            (parameters["wait"] is not JsonValue w || !w.TryGetValue<bool>(out var waits) || waits))
            scriptTarget = target.Trim().ToUpperInvariant();
        if (scriptTarget != null && StuckScriptTarget(scriptTarget) is string stuck) throw new McpException(stuck);
        await _sendLock.WaitAsync();
        try
        {
            var request = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["action"] = action,
                ["params"] = parameters ?? new JsonObject()
            };
            var requestLine = request.ToJsonString();

            // A pipe left over from a previous game session still reports itself as
            // connected until we write to it. If the write fails, the request never
            // reached the plugin, so it is safe to reconnect and send it once more.
            // A failure after the write is not retried: the action may have run.
            for (int attempt = 0; ; attempt++)
            {
                if (!IsConnected)
                {
                    bool connected = await TryConnectAsync();
                    if (!connected)
                    {
                        throw new McpException(DescribeConnectFailure());
                    }
                    await LearnGameFolderAsync();
                    AlwaysActiveSetting();
                    // FEAT-305: stand-in face files for the next free slots, listed by the game from its next start.
                    _ = Task.Run(() => SlotRegistry.PrepareFaces());
                }

                try
                {
                    await _writer!.WriteLineAsync(requestLine);
                    await _writer.FlushAsync();
                    break;
                }
                catch (IOException) when (attempt == 0)
                {
                    Disconnect();
                }
            }

            // Read response with timeout
            using var cts = new CancellationTokenSource(ResponseTimeoutMs);
            var response = await ReadReplyAsync(request["id"]!.ToString(), cts.Token);
            if (response == null)
            {
                Disconnect();
                throw new McpException("Empty response from SKSE plugin - connection may have been lost");
            }

            // Errors are thrown as McpException because the MCP SDK passes only that
            // exception's message back to the caller. Any other exception type
            // reaches the AI as a bare "An error occurred invoking '<tool>'".
            var success = response["success"]?.GetValue<bool>() ?? false;
            if (!success)
            {
                var error = response["error"]?.GetValue<string>() ?? "Unknown error from SKSE plugin";
                if (scriptTarget != null && error.StartsWith("Papyrus call timed out", StringComparison.Ordinal)) NoteStuckScriptTarget(scriptTarget);
                if (error.Contains("timed out", StringComparison.OrdinalIgnoreCase))
                {
                    if (GameDownNote() is string down) error = down + " (" + error + ")";
                    else if (FocusNote() is string focus) error = focus;
                }
                throw new McpException(error);
            }

            var data = response["data"];
            if (scriptTarget != null) lock (StuckTargets) StuckTargets.Remove(scriptTarget);
            // BUG-149: notice the race menu giving the player a new character ID (needs the load count: asked after this
            // request has let go of the pipe).
            if (action == "get_appearance" && data?["characterId"] != null)
            {
                var seen = data.DeepClone();
                _ = Task.Run(async () =>
                {
                    try { CharacterIds.Observe(seen, (await SendRequestAsync("ping"))?["gameLoads"]?.GetValue<long>()); }
                    catch (Exception) { /* no answer: nothing learned */ }
                });
            }
            return data;
        }
        catch (OperationCanceledException)
        {
            Disconnect();
            throw new McpException(GameDownNote() ?? FocusNote() ?? "Timed out waiting for response from SKSE plugin - game may be loading or paused");
        }
        catch (IOException)
        {
            Disconnect();
            throw new McpException(GameDownNote() ?? "Lost connection to Skyrim - the game may have been closed");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // BUG-118: script call targets whose last call timed out, and when.
    private static readonly Dictionary<string, DateTime> StuckTargets = [];
    private static readonly TimeSpan StuckFor = TimeSpan.FromSeconds(30);

    private static void NoteStuckScriptTarget(string target)
    {
        lock (StuckTargets) StuckTargets[target] = DateTime.UtcNow;
    }

    /// <summary>Why a script call on this target isn't sent now, or null when it can be.</summary>
    private static string? StuckScriptTarget(string target)
    {
        DateTime when;
        lock (StuckTargets)
        {
            if (!StuckTargets.TryGetValue(target, out when)) return null;
            if (DateTime.UtcNow - when > StuckFor) { StuckTargets.Remove(target); return null; }
        }
        var ago = (int)(DateTime.UtcNow - when).TotalSeconds;
        var wait = Math.Max(1, (int)(StuckFor.TotalSeconds - ago));
        return $"Script calls on {target} aren't being answered: one {ago} s ago waited 5 s and is still queued in the game's script engine, so " +
               $"another would only queue behind it (BUG-118). Not sent; it can be tried again in {wait} s. Usually another script holds that " +
               "object (the Papyrus log's stack dump says 'Waiting on other stack for call'); StackReport shows what the script engine is busy with. " +
               "SkyLink's tools that don't use scripts still work on it.";
    }

    /// <summary>
    /// The reply to one request. Replies carry the request's id: a reply with another id is a late answer to an earlier request
    /// whose wait ran out (round A: after a relaunch the folder query timed out, its reply arrived later and every call after it
    /// got the previous call's answer). Those are discarded. Null when the connection closed.
    /// </summary>
    private async Task<JsonNode?> ReadReplyAsync(string id, CancellationToken token)
    {
        for (var skipped = 0; skipped < 50; skipped++)
        {
            var line = await _reader!.ReadLineAsync(token);
            if (line == null) return null;
            if (line.Length == 0) continue;
            JsonNode? reply;
            try { reply = JsonNode.Parse(line); }
            catch (System.Text.Json.JsonException) { continue; }
            var replyId = reply?["id"]?.ToString();
            // An empty id is a reply the plugin couldn't tie to a request (unparseable request): treat it as ours.
            if (string.IsNullOrEmpty(replyId) || replyId == id) return reply;
            Console.Error.WriteLine($"[SkyLink] Discarded a late reply ({replyId}) while waiting for {id}");
        }
        throw new McpException("Too many stray replies from the SKSE plugin; reconnecting on the next call.");
    }

    /// <summary>
    /// Why the pipe didn't answer, as far as the server can tell from outside the game (FEAT-210).
    /// </summary>
    /// <summary>
    /// Why the game stopped answering, if it's the game itself: gone (closed or crashed) or not responding (frozen, or writing a
    /// crash report). Null when Skyrim is running normally. After a crash the plugin's pipe can still answer for a while and
    /// report game-thread timeouts, which read like a slow load (seen 2026-11-19).
    /// </summary>
    /// <summary>True when no Skyrim process exists (closed or crashed): the only state that ends a wait for certain.</summary>
    internal static bool GameGone()
    {
        try { return System.Diagnostics.Process.GetProcessesByName("SkyrimSE").Length == 0; }
        catch (Exception) { return false; }
    }

    internal static string? GameDownNote()
    {
        try
        {
            var procs = System.Diagnostics.Process.GetProcessesByName("SkyrimSE");
            if (procs.Length == 0) return "Skyrim isn't running any more: it closed or crashed (Crash Logger writes its report to Documents\\My Games\\<game>\\SKSE; GetCrashLog reads it).";
            foreach (var p in procs)
            {
                p.Refresh();
                if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero && !p.Responding)
                    return "Skyrim isn't responding (frozen, or crashed and writing a crash report). If it doesn't recover within a minute, it has crashed: GetCrashLog reads the report.";
            }
        }
        catch (Exception) { }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>
    /// BUG-087 (round A): instead of listing possibilities, check them: is Skyrim's window in front, and does Skyrim.ini keep
    /// the game running in the background (bAlwaysActive)? Null when the window isn't the reason.
    /// </summary>
    internal static string? FocusNote()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return null;
            var skyrim = System.Diagnostics.Process.GetProcessesByName("SkyrimSE").Select(p => (uint)p.Id).ToHashSet();
            if (skyrim.Count == 0) return null;
            GetWindowThreadProcessId(GetForegroundWindow(), out var front);
            if (skyrim.Contains(front)) return null;
            var alwaysActive = AlwaysActiveSetting();
            if (alwaysActive == true) return null;
            string other;
            try { other = System.Diagnostics.Process.GetProcessById((int)front).ProcessName; } catch (Exception) { other = "another program"; }
            // The game read the INI at start; the file may say something else now (round B: set back to 1 mid-session).
            var fileNow = ReadAlwaysActiveFromIni();
            var setting = fileNow == true
                ? "this launch started with bAlwaysActive " + (alwaysActive == false ? "=0" : "unset") + " (Skyrim.ini now says 1: it takes effect at the next start)"
                : "Skyrim.ini " + (fileNow == false ? "sets bAlwaysActive=0" : "doesn't set bAlwaysActive");
            var fix = fileNow == true
                ? "Click into the game, or restart it to pick up bAlwaysActive=1."
                : "Click into the game, or set bAlwaysActive=1 under [General] in Skyrim.ini (takes effect at the next start).";
            return $"Skyrim's window is in the background ({other} has focus) and {setting}, so the game is paused and SkyLink's calls can't run. {fix}";
        }
        catch (Exception) { return null; }
    }

    static (int pid, bool? value)? _alwaysActiveAtStart;

    /// <summary>
    /// bAlwaysActive as the running game read it: Skyrim.ini is read once per game process (the game reads it at start; round A:
    /// setting the file back to 1 mid-session made the check fall back to the generic message).
    /// </summary>
    internal static bool? AlwaysActiveSetting()
    {
        var pid = System.Diagnostics.Process.GetProcessesByName("SkyrimSE").Select(p => p.Id).DefaultIfEmpty(0).First();
        if (_alwaysActiveAtStart is { } cached && cached.pid == pid) return cached.value;
        var value = ReadAlwaysActiveFromIni();
        _alwaysActiveAtStart = (pid, value);
        return value;
    }

    static bool? ReadAlwaysActiveFromIni() =>
        GameEnvironment.ReadValue(GameEnvironment.Ini("Skyrim.ini").Path, "General", "bAlwaysActive") is string v ? v == "1" : null;

    internal static string DescribeConnectFailure()
    {
        // BUG-150: refused, not unanswered (checked first: the refusal is certain, the rest is a guess).
        if (AccessRefused) return ElevationMismatchNote();

        bool running;
        try
        {
            running = System.Diagnostics.Process.GetProcessesByName("SkyrimSE").Length > 0
                   || System.Diagnostics.Process.GetProcessesByName("SkyrimVR").Length > 0;
        }
        catch
        {
            return "Cannot connect to Skyrim. Make sure the game is running with SKSE and the SkyrimMCPPlugin is loaded. " +
                   "Call WaitForSkyrim to wait for it.";
        }

        if (!running)
        {
            return "Skyrim is not running. Start it through SKSE (skse64_loader.exe or your mod manager); SkyLink connects " +
                   "once the game reaches the main menu. Call WaitForSkyrim to wait for it instead of retrying.";
        }

        return "Skyrim is running but SkyLink's plugin isn't answering. Usually the game is still starting: the plugin " +
               "opens its connection when the main menu appears, so call WaitForSkyrim. If it never connects, check that " +
               "SkyrimMCPPlugin.dll is in Data\\SKSE\\Plugins and listed as loaded in skse64.log, and that no other " +
               "SkyLink client (another Claude Desktop window or a fork's in-game chat) is holding the connection.";
    }

    /// <summary>
    /// Check if the SKSE plugin is reachable
    /// </summary>
    public async Task<bool> PingAsync()
    {
        try
        {
            await SendRequestAsync("ping");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Disconnect()
    {
        // Disposing a writer on a broken pipe tries to flush and throws; that must
        // not replace the error we are already reporting.
        try { _writer?.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        try { _reader?.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        try { _pipe?.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        _writer = null;
        _reader = null;
        _pipe = null;
    }

    public void Dispose()
    {
        Disconnect();
        _sendLock.Dispose();
    }
}
