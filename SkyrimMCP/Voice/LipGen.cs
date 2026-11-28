using System.ComponentModel;
using System.Diagnostics;
using SkyrimMCP.Tools;

namespace SkyrimMCP.Voice;

/// <summary>
/// FEAT-293: .lip files (Skyrim's lip sync for a line of dialogue) without opening the Creation Kit. FaceFXWrapper (Nukem9, MIT,
/// github.com/Nukem9/FaceFXWrapper) runs the Creation Kit's own lip generator from the command line; it needs FonixData.cdf, which the
/// Creation Kit installs in Data\Sound\Voice\Processing (or a Nexus mod supplies). Neither is shipped with SkyLink: the player installs
/// them, and without them lines still play, with no lip movement. A line auditioned through the game's sound system never moves the
/// lips either way: lip sync belongs to a dialogue line (FEAT-294's export).
/// </summary>
public static class LipGen
{
    public const string WrapperDownload = "https://github.com/Nukem9/FaceFXWrapper/releases";

    /// <summary>FaceFXWrapper.exe and FonixData.cdf, or what is missing and how to get it.</summary>
    public static (string? Exe, string? Fonix, string? Why) Find()
    {
        var exeFolders = new List<string>();
        if (SkyLinkSettings.Load()["faceFxWrapperPath"]?.ToString() is { Length: > 0 } configured) exeFolders.Add(configured);
        exeFolders.Add(Path.Combine(SkyLinkSettings.Folder, "Tools", "FaceFXWrapper"));
        var exe = exeFolders.Select(f => Path.Combine(f, "FaceFXWrapper.exe")).FirstOrDefault(File.Exists);

        var fonixFolders = new List<string>();
        if (exe != null) fonixFolders.Add(Path.GetDirectoryName(exe)!);
        // Where the Creation Kit installs it, then any mod that carries it (MO2: highest priority first).
        if (ModBuildTools.FindCreationKit(out _) is { } ck) fonixFolders.Add(Path.Combine(ck.Folder, "Data", "Sound", "Voice", "Processing"));
        if (SkyLinkSettings.DataPath() is string data) fonixFolders.Add(Path.Combine(data, "Sound", "Voice", "Processing"));
        try { fonixFolders.AddRange(SkyLinkSettings.GameFileFolders().AsEnumerable().Reverse().Select(f => Path.Combine(f, "Sound", "Voice", "Processing"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var fonix = fonixFolders.Select(f => Path.Combine(f, "FonixData.cdf")).FirstOrDefault(File.Exists);

        string? why = (exe, fonix) switch
        {
            (null, null) => $"No lip files: FaceFXWrapper.exe ({WrapperDownload}) and FonixData.cdf (installed with the Creation Kit, " +
                @"in Data\Sound\Voice\Processing) weren't found.",
            (null, _) => $"No lip files: FaceFXWrapper.exe wasn't found ({WrapperDownload}).",
            (_, null) => @"No lip files: FonixData.cdf wasn't found (the Creation Kit installs it in Data\Sound\Voice\Processing; it's free for Skyrim SE owners on Steam).",
            _ => null,
        };
        if (why != null)
            why += $" Put FaceFXWrapper.exe in {Path.Combine(SkyLinkSettings.Folder, "Tools", "FaceFXWrapper")} or set faceFxWrapperPath with SetSkyLinkSetting. " +
                   "Lines play without them, with no lip movement.";
        return (exe, fonix, why);
    }

    /// <summary>
    /// Makes wavPath's .lip beside it (same name). text: the words spoken, which make the mouth shapes match better. Returns the
    /// .lip's path, or null and why. English phonemes only (FaceFXWrapper's USEnglish).
    /// </summary>
    public static async Task<(string? Lip, string? Why)> MakeAsync(string wavPath, string text, CancellationToken ct)
    {
        var (exe, fonix, why) = Find();
        if (exe == null || fonix == null) return (null, why);
        var lip = Path.ChangeExtension(wavPath, ".lip");
        var resampled = Path.Combine(Path.GetTempPath(), $"SkyLinkAI_lip_{Guid.NewGuid():N}.wav");
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        // FaceFXWrapper [Type] [Lang] [FonixDataPath] [WavPath] [ResampledWavPath] [LipPath] [Text]: it resamples to 16 kHz itself.
        foreach (var a in new[] { "Skyrim", "USEnglish", fonix, wavPath, resampled, lip, text.Replace('\r', ' ').Replace('\n', ' ') }) info.ArgumentList.Add(a);
        try
        {
            if (File.Exists(lip)) File.Delete(lip);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("FaceFXWrapper didn't start");
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (null, "FaceFXWrapper took over a minute and was stopped; the line has no lip file.");
            }
            if (File.Exists(lip) && new FileInfo(lip).Length > 24) return (lip, null);
            var said = ((await errors) + " " + (await output)).Trim();
            if (said.Length > 300) said = said[..300];
            return (null, $"FaceFXWrapper made no lip file (exit code {process.ExitCode}{(said.Length > 0 ? ": " + said : "")}).");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (null, "FaceFXWrapper couldn't run: " + ex.Message);
        }
        finally
        {
            try { if (File.Exists(resampled)) File.Delete(resampled); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
