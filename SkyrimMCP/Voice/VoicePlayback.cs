using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SkyrimMCP.Voice;

/// <summary>
/// FEAT-293: where an audition is heard. In the game: the take is written over one of SkyLink's stand-in files
/// (Data\Sound\FX\SkyLinkAI\Audition\auditionNN.wav, silent until used) and the plugin plays it through the game's sound system at the
/// speaker (play_voice_file). The game only sees loose files that were there when it started, but reads a file it knows again when it
/// changes (seen with slot faces, FEAT-305), so the stand-ins have to exist before the game starts: the first audition writes them,
/// and from the next start lines play in the game. Until then, and with no game running, the take plays on the PC's speakers.
/// </summary>
internal static class VoicePlayback
{
    public const int StandInCount = 8;
    public const string StandInFolder = @"Sound\FX\SkyLinkAI\Audition";

    private static readonly object Gate = new();
    private static int _next;
    private static readonly DateTime[] BusyUntil = new DateTime[StandInCount];

    public static string StandInRel(int i) => $@"{StandInFolder}\audition{i:00}.wav";

    /// <summary>Where the game reads stand-in i from: the highest-priority folder that has it (MO2's overwrite or a mod, else Data).</summary>
    private static string? Locate(int i, List<string> folders)
    {
        foreach (var folder in folders.AsEnumerable().Reverse())
        {
            var path = Path.Combine(folder, StandInRel(i));
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>
    /// Writes the stand-ins that don't exist yet (half a second of silence each) where SkyLink puts its game files (MO2's overwrite,
    /// else Data). Returns how many were written, or why none could be.
    /// </summary>
    public static (int Written, string? Problem) PrepareStandIns()
    {
        if (SkyLinkSettings.WritableDataFolder() is not string root) return (0, "the game's Data folder wasn't found");
        var written = 0;
        var folders = SkyLinkSettings.GameFileFolders();
        try
        {
            for (var i = 0; i < StandInCount; i++)
            {
                if (Locate(i, folders) != null) continue;
                var path = Path.Combine(root, StandInRel(i));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, WavPcm.Silence(0.5));
                written++;
            }
            return (written, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (written, ex.Message); }
    }

    private static DateTime? GameStarted()
    {
        try
        {
            using var game = Process.GetProcessesByName("SkyrimSE").FirstOrDefault();
            return game?.StartTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>
    /// Writes the take over a stand-in the running game knows (there before it started) and not playing now. Returns its Data-relative
    /// path, or null and why (no game, no stand-ins yet, or all busy).
    /// </summary>
    public static (string? Rel, string? Why) StageForGame(byte[] wav, double seconds)
    {
        if (GameStarted() is not DateTime started) return (null, "the game isn't running");
        var folders = SkyLinkSettings.GameFileFolders();
        lock (Gate)
        {
            int missing = 0, tooNew = 0;
            for (var tried = 0; tried < StandInCount; tried++)
            {
                var i = (_next + tried) % StandInCount;
                var path = Locate(i, folders);
                if (path == null) { missing++; continue; }
                if (File.GetCreationTime(path) >= started) { tooNew++; continue; }
                if (DateTime.Now < BusyUntil[i]) continue;
                try
                {
                    // Rewriting in place keeps the file the game listed at start (and its creation time).
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
                    {
                        stream.SetLength(0);
                        stream.Write(wav);
                    }
                    _next = (i + 1) % StandInCount;
                    BusyUntil[i] = DateTime.Now.AddSeconds(seconds + 1);
                    return (StandInRel(i), null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use by the game: try the next */ }
            }
            // Missing ones are made now (the caller does), for the next start.
            if (missing > 0 && missing + tooNew == StandInCount) return (null, "SkyLink's stand-in sound files don't exist yet");
            if (missing + tooNew == StandInCount)
                return (null, "the stand-in sound files were made after this game started, so it doesn't see them until the next start");
            return (null, "every stand-in sound file is playing or in use; try again in a moment");
        }
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PlaySound(string? sound, IntPtr module, uint flags);

    private const uint SndAsync = 0x0001, SndNoDefault = 0x0002, SndFilename = 0x00020000;

    /// <summary>Plays a .wav on the PC's default speakers (the server's process), stopping the one before. Null when started, else why not.</summary>
    public static string? PlayOnPc(string wavPath)
    {
        if (!OperatingSystem.IsWindows()) return "playing on the PC needs Windows";
        if (!File.Exists(wavPath)) return "the line's file is missing: " + wavPath;
        try
        {
            PlaySound(null, IntPtr.Zero, 0);   // stops the line before
            return PlaySound(wavPath, IntPtr.Zero, SndFilename | SndAsync | SndNoDefault) ? null : "Windows couldn't play it (no sound device?)";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return "Windows' sound player isn't available: " + ex.Message; }
    }
}
