using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SkyrimMCP.Voice;

namespace SkyrimMCP.Dialogue;

/// <summary>
/// FEAT-294: the voice side of a character's own lines. Speech comes from FEAT-293's text to speech through <see cref="IVoiceSynth"/>
/// when it is connected (Program.cs sets <see cref="Synth"/>); without it every line is written with a silent voice file the length of
/// its text, which is how the game shows a line's subtitle for long enough to read.
/// </summary>
public static class DialogueVoice
{
    /// <summary>FEAT-293's text to speech, or null (lines are then text with silent voice files). Set once at start-up.</summary>
    public static IVoiceSynth? Synth { get; set; }

    /// <summary>Whether lines can be spoken now, with the reason when not.</summary>
    public static (bool Ready, string? Why) Check()
    {
        if (Synth == null) return (false, "SkyLink's text to speech isn't set up in this build, so lines show as subtitles only");
        try { return Synth.Check(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { return (false, ex.Message); }
    }

    /// <summary>
    /// How long a silent line lasts: about 15 characters a second plus a moment to start reading, at least 2 seconds. Close to how long
    /// the game's own voiced lines of that length take.
    /// </summary>
    public static double SecondsFor(string text) => Math.Round(Math.Clamp(0.6 + text.Trim().Length / 15.0, 2.0, 20.0), 2);

    /// <summary>A silent 16-bit mono PCM .wav at 44,100 Hz (the rate of the game's own voice files) of the given length.</summary>
    public static byte[] SilentWav(double seconds)
    {
        const int Rate = 44100;
        var samples = (int)Math.Round(seconds * Rate);
        var dataBytes = samples * 2;
        var b = new byte[44 + dataBytes];
        void Tag(int at, string s) { for (var i = 0; i < 4; i++) b[at + i] = (byte)s[i]; }
        Tag(0, "RIFF");
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 36 + dataBytes);
        Tag(8, "WAVE");
        Tag(12, "fmt ");
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(20), 1);        // PCM
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(22), 1);        // mono
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), Rate);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), Rate * 2); // bytes a second
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(32), 2);        // block align
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(34), 16);       // bits a sample
        Tag(36, "data");
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(40), dataBytes);
        return b;
    }

    /// <summary>
    /// A reply as the game's responses: each at most maxLength characters, broken at sentence ends (then commas, then spaces), at most
    /// nine. Each response is its own voice file and subtitle, as the game's long lines are. Throws ArgumentException when too long.
    /// </summary>
    public static List<string> SplitResponses(string text, int maxLength = 150)
    {
        text = System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");
        if (text.Length == 0) throw new ArgumentException("The line is empty.");
        var sentences = System.Text.RegularExpressions.Regex.Split(text, @"(?<=[.!?])\s+").Where(s => s.Length > 0).ToList();
        var pieces = new List<string>();
        foreach (var sentence in sentences)
        {
            var rest = sentence;
            while (rest.Length > maxLength)
            {
                int take, skip;
                var comma = rest.LastIndexOf(", ", maxLength - 2, StringComparison.Ordinal);
                var space = rest.LastIndexOf(' ', maxLength);
                if (comma >= maxLength / 3) (take, skip) = (comma + 1, comma + 2);
                else if (space > 0) (take, skip) = (space, space + 1);
                else (take, skip) = (maxLength, maxLength);
                pieces.Add(rest[..take].Trim());
                rest = rest[skip..].Trim();
            }
            if (rest.Length > 0) pieces.Add(rest);
        }
        // Short sentences together, as one response, while they fit.
        var responses = new List<string>();
        foreach (var p in pieces)
        {
            if (responses.Count > 0 && responses[^1].Length + 1 + p.Length <= maxLength) responses[^1] += " " + p;
            else responses.Add(p);
        }
        if (responses.Count > 9) throw new ArgumentException($"The line is too long for one reply (about {9 * maxLength} characters at most). Split it into two lines.");
        return responses;
    }
}

/// <summary>Plays a .wav on the PC's speakers (Windows), for auditioning a line before it goes into the game.</summary>
public static class PcAudio
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PlaySound(string? sound, IntPtr module, uint flags);

    private const uint SndSync = 0x0000, SndNoDefault = 0x0002, SndFilename = 0x00020000;
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    /// <summary>Plays the files one after another in the background. Null when started, else why not.</summary>
    public static string? PlayInTurn(IReadOnlyList<string> wavs)
    {
        if (!OperatingSystem.IsWindows()) return "audio plays on Windows only";
        var missing = wavs.FirstOrDefault(w => !File.Exists(w));
        if (missing != null) return $"{missing} isn't there";
        _ = Task.Run(async () =>
        {
            await OneAtATime.WaitAsync();
            try
            {
                foreach (var w in wavs)
                    if (!PlaySound(w, IntPtr.Zero, SndSync | SndFilename | SndNoDefault))
                        Console.Error.WriteLine($"FEAT-294: couldn't play {w} (error {Marshal.GetLastWin32Error()})");
            }
            finally { OneAtATime.Release(); }
        });
        return null;
    }
}
