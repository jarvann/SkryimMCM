namespace SkyrimMCP.Voice;

/// <summary>
/// The per-character store's checks behind `dotnet SkyrimMCP.dll --check-voice` (FEAT-293), in a temporary documents folder: takes kept
/// and trimmed, a take approved into a line with its files, the public ApprovedLines API, removal. Returns the failures.
/// </summary>
internal static class VoiceStoreCheck
{
    public static List<string> Run()
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        var before = SkyLinkSettings.GameDocumentsFolder;
        var temp = Path.Combine(Path.GetTempPath(), "skylink-voice-check-" + Guid.NewGuid().ToString("N"));
        SkyLinkSettings.GameDocumentsFolder = temp;
        try
        {
            Expect(CharacterVoices.NormalRef("a2c94") == "000A2C94" && CharacterVoices.NormalRef("0xFF00ABCD") == "FF00ABCD" && CharacterVoices.NormalRef("player") == "00000014", "refId normalising");
            const string who = "000A2C94";
            Expect(CharacterVoices.KeyFor(who).Key == "ref-000A2C94", "key of an NPC outside SkyLink's slots");
            CharacterVoices.SetVoice(who, "Lydia", new ElevenLabsVoice.VoiceInfo("abc123", "Test Voice", "premade", null, new Dictionary<string, string>(), null));
            Expect(CharacterVoices.VoiceOf(who) == "abc123", "chosen voice not kept");
            var wav = WavPcm.Silence(1.25);
            var first = CharacterVoices.AddTake(who, "Lydia", "I am sworn to carry your burdens.", wav, "abc123", "Test Voice", ElevenLabsVoice.DefaultModel, 33);
            Expect(first.Id == "take-001" && File.Exists(first.WavPath) && Math.Abs(first.Seconds - 1.25) < 0.01, "first take");
            for (var i = 0; i < CharacterVoices.TakesKept + 2; i++)
                CharacterVoices.AddTake(who, null, $"Line {i}", wav, "abc123", "Test Voice", ElevenLabsVoice.DefaultModel, null);
            var takes = CharacterVoices.Takes(who);
            Expect(takes.Count == CharacterVoices.TakesKept, $"takes kept: {takes.Count}");
            Expect(!File.Exists(first.WavPath), "an old take's file wasn't deleted");
            var keep = takes[^1];
            var line = CharacterVoices.Approve(who, keep.Id, "greeting");
            Expect(line is { Id: "line-001", Note: "greeting" } && File.Exists(line.Clip.WavPath) && !File.Exists(keep.WavPath), "approving a take");
            Expect(CharacterVoices.Approve(who, "take-999", null) == null, "approving a missing take");
            var lip = Path.ChangeExtension(line!.Clip.WavPath, ".lip");
            File.WriteAllBytes(lip, new byte[64]);
            CharacterVoices.SetLip(who, line.Id, lip);
            var approved = CharacterVoices.ApprovedLines("a2c94");
            Expect(approved.Count == 1 && approved[0].Text == keep.Text && approved[0].Clip.LipPath == lip && approved[0].VoiceId == "abc123", "ApprovedLines");
            Expect(CharacterVoices.Takes(who).Count == CharacterVoices.TakesKept - 1, "the approved take is still listed as a take");
            Expect(CharacterVoices.All().Any(c => c.Key == "ref-000A2C94" && c.Name == "Lydia" && c.Lines == 1), "All()");
            Expect(CharacterVoices.Remove(who, "line-001") && !File.Exists(line.Clip.WavPath) && !File.Exists(lip), "removing a line");
            Expect(!CharacterVoices.Remove(who, "line-001"), "removing it twice");
            Expect(CharacterVoices.ApprovedLines(who).Count == 0, "ApprovedLines after removal");
        }
        finally
        {
            SkyLinkSettings.GameDocumentsFolder = before;
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
        // Search by words (Steam test 2026-11-28: "old woman" found nothing).
        var oldMan = new ElevenLabsVoice.VoiceInfo("a1", "Bill", "premade", "Wise and gravelly", new Dictionary<string, string> { ["gender"] = "male", ["age"] = "old" }, null);
        var oldWoman = new ElevenLabsVoice.VoiceInfo("a2", "Ruth", "premade", null, new Dictionary<string, string> { ["gender"] = "female", ["age"] = "old" }, null);
        var youngWoman = new ElevenLabsVoice.VoiceInfo("a3", "Jessica", "premade", null, new Dictionary<string, string> { ["gender"] = "female", ["age"] = "young" }, null);
        List<ElevenLabsVoice.VoiceInfo> pool = [oldMan, oldWoman, youngWoman];
        string Found(string q) => string.Join(",", ElevenLabsVoice.Matching(pool, ElevenLabsVoice.SearchWords(q)).Select(v => v.Name));
        Expect(Found("old woman") == "Ruth", "'old woman' didn't find only the old female voice: " + Found("old woman"));
        Expect(Found("old man") == "Bill", "'old man' didn't find only the old male voice ('male' must not match 'female'): " + Found("old man"));
        Expect(Found("female") == "Ruth,Jessica", "'female' didn't find both female voices: " + Found("female"));
        Expect(Found("gravelly elderly man") == "Bill", "a description word with a synonym didn't match: " + Found("gravelly elderly man"));
        return failures;
    }
}
