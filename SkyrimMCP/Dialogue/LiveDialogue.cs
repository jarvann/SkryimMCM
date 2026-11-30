using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SkyrimMCP.Characters;
using SkyrimMCP.Plugins;
using SkyrimMCP.Voice;

namespace SkyrimMCP.Dialogue;

/// <summary>
/// FEAT-316: a made character's approved lines as real dialogue in the running game, without exporting. SkyLinkAI.esp holds a pool of
/// 16 dialogue slots (it is a light plugin: one per NPC slot wouldn't fit). A slot has two greetings, four player topics, two idle
/// lines and one audition line, each an INFO that only plays for a character in that slot's factions (GetFactionRank conditions).
/// How the words get in without a hook:
/// <list type="bullet">
/// <item>A player topic's text (DIAL FULL) is kept in memory: the plugin sets it after every load (ReapplySlots).</item>
/// <item>A response's text isn't kept in memory: the game reads it from the plugin file each time it's said (the INFO keeps only its
/// file offset). Each pool response is a 512-byte field of zeros, and SkyLink writes the words over it in place in the installed
/// SkyLinkAI.esp, same size, so nothing else in the file moves.</item>
/// <item>The voice files are at the game's own path for the INFO, for the character's voice type. The game only sees loose files that
/// existed when it started, so silent stand-ins are written the first time and the clip is written over them (heard from then on).</item>
/// </list>
/// Kept in step with scripts/build-slot-plugin.py and LiveDialogueManager.cpp; the IDs are fixed once released.
/// </summary>
public static class LiveDialogue
{
    public const string Plugin = "SkyLinkAI.esp";
    public const uint Quest = 0xB90, HelloTopic = 0xB91, IdleTopic = 0xB92, FactionBase = 0xBA0, SlotBase = 0xBD0, SlotStride = 20;
    public const int Slots = 16, Greetings = 2, Topics = 4, Idles = 2, Capacity = 512;
    public const string QuestEditorId = "SkyLinkTalk", HelloEditorId = "SkyLinkHello", IdleEditorId = "SkyLinkIdle";
    public const string Placeholder = "...";
    private const ushort GetInFaction = 71, GetFactionRank = 73;

    // Within a dialogue slot: greetings +0..1, idles +2..3, topic j: branch +4+3j, topic +5+3j, response +6+3j; audition topic +16, response +17.
    public static uint Base(int slot) => SlotBase + (uint)slot * SlotStride;
    public static uint GreetingInfo(int slot, int n) => Base(slot) + (uint)n;
    public static uint IdleInfo(int slot, int n) => Base(slot) + 2 + (uint)n;
    public static uint TopicBranch(int slot, int j) => Base(slot) + 4 + 3 * (uint)j;
    public static uint TopicDial(int slot, int j) => Base(slot) + 5 + 3 * (uint)j;
    public static uint TopicInfo(int slot, int j) => Base(slot) + 6 + 3 * (uint)j;
    public static uint AuditionDial(int slot) => Base(slot) + 16;
    public static uint AuditionInfo(int slot) => Base(slot) + 17;
    public static uint Faction(int slot, int kind) => FactionBase + 3 * (uint)slot + (uint)kind;   // kind 0 greetings, 1 topics, 2 idles
    public static string Tag(int slot) => $"SkyLinkK{slot:00}";
    public static string TopicEditorId(int slot, int j) => $"{Tag(slot)}Topic{j + 1}";
    public static string AuditionEditorId(int slot) => $"{Tag(slot)}Audition";
    private static readonly string[] KindNames = ["Greet", "Topics", "Idle"];
    public static string FactionEditorId(int slot, int kind) => $"SkyLinkTalk{slot:00}{KindNames[kind]}";

    /// <summary>SkyLinkAI.esp's live dialogue records (from 0xB90), as build-slot-plugin.py asks the server for them.</summary>
    public static List<NewRecord> SlotPluginRecords()
    {
        var records = new List<NewRecord>
        {
            // Started with the game, as the game's own dialogue quests (flags 0x0011), above their greetings (priority 60).
            new NewQuest { EditorId = QuestEditorId, ObjectId = Quest, StartGameEnabled = true, ExtraFlags = 0x0010, Priority = 60 },
        };
        for (var k = 0; k < Slots; k++)
            for (var kind = 0; kind < 3; kind++)
                records.Add(new NewFaction { EditorId = FactionEditorId(k, kind), ObjectId = Faction(k, kind) });
        NewInfo Info(int slot, string key, uint id, int kind, int need, ushort flags) => new()
        {
            EditorId = key, ObjectId = id, Responses = [Placeholder], Capacity = Capacity, Flags = flags,
            Conditions = [need > 0 ? new NewCondition(GetFactionRank, need, FactionEditorId(slot, kind), Operator: 3) : new NewCondition(GetInFaction, 1, FactionEditorId(slot, kind))],
        };
        var hello = NewTopic.Hello(HelloEditorId, QuestEditorId);
        var idle = NewTopic.Idle(IdleEditorId, QuestEditorId);
        records.Add(new NewTopic { EditorId = hello.EditorId, ObjectId = HelloTopic, Quest = hello.Quest, Category = hello.Category, Subtype = hello.Subtype, SubtypeName = hello.SubtypeName });
        records.Add(new NewTopic { EditorId = idle.EditorId, ObjectId = IdleTopic, Quest = idle.Quest, Category = idle.Category, Subtype = idle.Subtype, SubtypeName = idle.SubtypeName });
        var helloTopic = (NewTopic)records[^2];
        var idleTopic = (NewTopic)records[^1];
        for (var k = 0; k < Slots; k++)
        {
            for (var n = 0; n < Greetings; n++) helloTopic.Infos.Add(Info(k, $"{Tag(k)}Greet{n + 1}", GreetingInfo(k, n), 0, n + 1, 0x0002));
            for (var n = 0; n < Idles; n++) idleTopic.Infos.Add(Info(k, $"{Tag(k)}Idle{n + 1}", IdleInfo(k, n), 2, n + 1, 0x0002));
            for (var j = 0; j < Topics; j++)
            {
                records.Add(new NewBranch { EditorId = $"{Tag(k)}Branch{j + 1}", ObjectId = TopicBranch(k, j), Quest = QuestEditorId, StartTopic = TopicEditorId(k, j) });
                var t = NewTopic.PlayerTopic(TopicEditorId(k, j), QuestEditorId, $"{Tag(k)}Branch{j + 1}", Placeholder);
                records.Add(new NewTopic
                {
                    EditorId = t.EditorId, ObjectId = TopicDial(k, j), Quest = t.Quest, Branch = t.Branch, Prompt = t.Prompt, Priority = t.Priority,
                    Category = t.Category, Subtype = t.Subtype, SubtypeName = t.SubtypeName, Infos = [Info(k, $"{Tag(k)}Reply{j + 1}", TopicInfo(k, j), 1, j + 1, 0)],
                });
            }
            // What SkyLink has the character say at once (auditions): a topic in no branch, said with Say.
            records.Add(new NewTopic
            {
                EditorId = AuditionEditorId(k), ObjectId = AuditionDial(k), Quest = QuestEditorId, Category = 0, Subtype = 0, SubtypeName = "CUST",
                Infos = [Info(k, $"{Tag(k)}Heard", AuditionInfo(k), 0, 0, 0)],
            });
        }
        return records;
    }

    /// <summary>A pool response's voice file (no extension) for a voice type, by the rule ExportCharacter uses.</summary>
    public static string VoiceRel(string voiceType, string topicEditorId, uint infoObjectId) =>
        PluginWriter.VoicePath(Plugin, voiceType, QuestEditorId, topicEditorId, infoObjectId, 1);

    /// <summary>Every pool response of a slot with its topic: greetings, idles, topics, audition.</summary>
    public static IEnumerable<(string Kind, int Index, string Topic, uint Info)> Responses(int slot)
    {
        for (var n = 0; n < Greetings; n++) yield return ("greeting", n, HelloEditorId, GreetingInfo(slot, n));
        for (var n = 0; n < Idles; n++) yield return ("idle", n, IdleEditorId, IdleInfo(slot, n));
        for (var j = 0; j < Topics; j++) yield return ("topic", j, TopicEditorId(slot, j), TopicInfo(slot, j));
        yield return ("audition", 0, AuditionEditorId(slot), AuditionInfo(slot));
    }

    /// <summary>A free dialogue slot among the characters in slots.json (keep: the one this character already has).</summary>
    public static int? FreeSlot(JsonObject registry, int? keep)
    {
        if (keep is int k) return k;
        var used = registry.Select(kv => kv.Value?["talk"]?["slot"]?.GetValue<int>()).OfType<int>().ToHashSet();
        for (var i = 0; i < Slots; i++) if (!used.Contains(i)) return i;
        return null;
    }

    /// <summary>Words as SkyLinkAI.esp stores them (Latin-1): curly quotes and dashes plain, anything else outside it as '?'.</summary>
    public static string Plain(string text) => new(text.Replace('‘', '\'').Replace('’', '\'').Replace('“', '"').Replace('”', '"')
        .Replace("—", " - ").Replace('–', '-').Replace("…", "...").Select(c => c <= 'ÿ' ? c : '?').ToArray());

    // ---- The installed SkyLinkAI.esp ----

    /// <summary>The SkyLinkAI.esp the game reads (the highest-priority folder that has it), or null.</summary>
    public static string? InstalledPlugin() =>
        SkyLinkSettings.GameFileFolders().AsEnumerable().Reverse().Select(f => Path.Combine(f, Plugin)).FirstOrDefault(File.Exists);

    // ---- Words the game wouldn't let in yet ----
    // Steam test 2026-11-29: the game opens SkyLinkAI.esp to read a live line's words (greetings and idle lines of characters nearby
    // included) and keeps it open, so a write usually fails while it runs near them. Every live line's words are kept in slots.json
    // (talk.live[].text) and written again whenever SkyLink can: a timer while words are waiting, RestartGame between quit and launch,
    // and once at server start.
    private static int s_waiting = 1;   // 1: try (set at start and after a refused write)
    private static Timer? s_timer;

    /// <summary>
    /// BUG-155: greetings and idle lines aren't live in 1.7. A character made live before that (Steam test 2026-11-29) has them taken
    /// out of its plan, so the plugin puts its greeting and idle faction ranks to 0 at the next load. Run once at server start.
    /// </summary>
    public static void TopicsOnly()
    {
        foreach (var (key, node) in SlotRegistry.Load())
        {
            if (node is not JsonObject entry || entry["talk"]?["plan"] is not JsonObject plan || !int.TryParse(key, out var slot)) continue;
            if ((plan["greetings"]?.GetValue<int>() ?? 0) == 0 && (plan["idles"]?.GetValue<int>() ?? 0) == 0) continue;
            var copy = entry.DeepClone().AsObject();
            var talk = copy["talk"]!.AsObject();
            talk["plan"]!["greetings"] = 0;
            talk["plan"]!["idles"] = 0;
            if (talk["live"] is JsonArray live)
                foreach (var l in live.OfType<JsonObject>().Where(l => l["kind"]?.ToString() is "greeting" or "idle").ToList()) live.Remove(l);
            SlotRegistry.Reserve(slot, copy);
        }
    }

    /// <summary>Writes every live line's words from slots.json. Null when all are in (or none); else why not.</summary>
    public static string? WriteLiveWords()
    {
        if (InstalledPlugin() is not string plugin) return null;
        var texts = new Dictionary<uint, string>();
        foreach (var (_, node) in SlotRegistry.Load())
            if (node?["talk"]?["live"] is JsonArray live)
                foreach (var l in live.OfType<JsonObject>())
                    if (l["text"]?.ToString() is string text && uint.TryParse(l["info"]?.ToString(), System.Globalization.NumberStyles.HexNumber, null, out var info))
                        texts[info] = text;
        if (texts.Count == 0) { Interlocked.Exchange(ref s_waiting, 0); return null; }
        var why = WriteResponses(plugin, texts).Values.FirstOrDefault(v => v != null);
        Interlocked.Exchange(ref s_waiting, why == null ? 0 : 1);
        return why;
    }

    /// <summary>Some words are waiting: try again every 15 seconds until they're in.</summary>
    public static void WordsWaiting()
    {
        Interlocked.Exchange(ref s_waiting, 1);
        lock (typeof(LiveDialogue))
            s_timer ??= new Timer(_ =>
            {
                if (Volatile.Read(ref s_waiting) == 0) return;
                try { WriteLiveWords(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// Writes each response's words over its field in the installed plugin, in place and the same size. Checks first that the record
    /// is the pool's (an uncompressed INFO with one 512-byte text field), so a different or older plugin is never written to.
    /// Returns per object ID null (written or already so) or why not.
    /// </summary>
    public static Dictionary<uint, string?> WriteResponses(string pluginPath, IReadOnlyDictionary<uint, string> texts)
    {
        var result = new Dictionary<uint, string?>();
        byte[] bytes;
        try { bytes = File.ReadAllBytes(pluginPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var id in texts.Keys) result[id] = "the plugin couldn't be read: " + ex.Message;
            return result;
        }
        var offsets = FindTextFields(bytes, texts.Keys.ToHashSet(), out var problem);
        var writes = new List<(long At, byte[] Data, uint Id)>();
        foreach (var (id, text) in texts)
        {
            if (!offsets.TryGetValue(id, out var at)) { result[id] = problem ?? $"SkyLinkAI.esp has no live dialogue response 0x{id:X3} (install SkyLink AI 1.7's plugin)"; continue; }
            var data = new byte[Capacity];
            var encoded = Encoding.Latin1.GetBytes(Plain(text));
            if (encoded.Length + 1 > Capacity) { result[id] = $"longer than {Capacity - 1} characters"; continue; }
            encoded.CopyTo(data, 0);
            if (bytes.AsSpan((int)at, Capacity).SequenceEqual(data)) { result[id] = null; continue; }
            writes.Add((at, data, id));
        }
        if (writes.Count == 0) return result;
        try
        {
            using var file = new FileStream(pluginPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            if (file.Length != bytes.Length) throw new IOException("the plugin changed while SkyLink read it");
            foreach (var (at, data, id) in writes)
            {
                file.Seek(at, SeekOrigin.Begin);
                file.Write(data);
                result[id] = null;
            }
            file.Flush(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (_, _, id) in writes) result[id] = SharingViolation(ex)
                ? "the game has SkyLinkAI.esp open (it reads live lines' words from it and keeps it open), so new words go in as soon as it lets go: SkyLink keeps trying, and at the latest they're in when the game closes or RestartGame restarts it"
                : "the plugin couldn't be written (" + ex.Message + "); it's tried again on the next change";
        }
        return result;
    }

    /// <summary>The words a pool response holds in the plugin now (null when it can't be read or has no such field).</summary>
    public static string? WordsIn(string pluginPath, uint info)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(pluginPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (!FindTextFields(bytes, [info], out _).TryGetValue(info, out var at)) return null;
        var field = bytes.AsSpan((int)at, Capacity);
        var len = field.IndexOf((byte)0);
        return Encoding.Latin1.GetString(field[..(len < 0 ? Capacity : len)]);
    }

    // ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33): another process (the game) has the file open.
    private static bool SharingViolation(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>Where each wanted INFO's text field starts, after checking the record layout.</summary>
    public static Dictionary<uint, long> FindTextFields(byte[] plugin, HashSet<uint> objectIds, out string? problem)
    {
        problem = null;
        var found = new Dictionary<uint, long>();
        if (plugin.Length < 24 || Encoding.ASCII.GetString(plugin, 0, 4) != "TES4") { problem = "SkyLinkAI.esp isn't a plugin"; return found; }
        var headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(plugin.AsSpan(4));
        var masters = PluginFile.Fields(new ReadOnlyMemory<byte>(plugin, 24, headerSize)).Count(f => f.Type == "MAST");
        var own = (uint)masters << 24;
        long p = 24 + headerSize;
        while (p + 24 <= plugin.Length)
        {
            var type = Encoding.ASCII.GetString(plugin, (int)p, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(plugin.AsSpan((int)p + 4));
            if (type == "GRUP") { p += 24; continue; }
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(plugin.AsSpan((int)p + 8));
            var formId = BinaryPrimitives.ReadUInt32LittleEndian(plugin.AsSpan((int)p + 12));
            var id = formId & 0xFFFFFF;
            if (type == "INFO" && formId >> 24 == own >> 24 && objectIds.Contains(id))
            {
                if ((flags & 0x40000) != 0) { problem = "SkyLinkAI.esp's dialogue records are compressed (rebuilt by another tool?)"; return found; }
                long q = p + 24, end = p + 24 + size;
                long? text = null;
                var count = 0;
                while (q + 6 <= end)
                {
                    var ft = Encoding.ASCII.GetString(plugin, (int)q, 4);
                    var fs = BinaryPrimitives.ReadUInt16LittleEndian(plugin.AsSpan((int)q + 4));
                    if (ft == "NAM1") { count++; if (fs == Capacity) text = q + 6; }
                    q += 6 + fs;
                }
                if (count == 1 && text is long at) found[id] = at;
            }
            p += 24 + size;
        }
        return found;
    }

    // ---- Voice files ----

    private static DateTime? GameStarted()
    {
        try
        {
            using var game = Process.GetProcessesByName("SkyrimSE").FirstOrDefault();
            return game?.StartTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static string? Locate(string rel) =>
        SkyLinkSettings.GameFileFolders().AsEnumerable().Reverse().Select(f => Path.Combine(f, rel)).FirstOrDefault(File.Exists);

    /// <summary>Whether the running game listed this loose file when it started (so a file written over it is heard).</summary>
    public static bool KnownToGame(string rel)
    {
        var path = Locate(rel);
        return path != null && GameStarted() is DateTime started && File.GetCreationTime(path) < started;
    }

    /// <summary>
    /// Makes sure a slot's voice files exist for a voice type: half a second of silence, and a .lip when SkyLink can make lip files.
    /// Returns how many files were written (they're heard from the next game start).
    /// </summary>
    public static async Task<(int Written, string? Problem)> PrepareStandIns(int slot, string voiceType)
    {
        if (SkyLinkSettings.WritableDataFolder() is not string root) return (0, "the game's Data folder wasn't found");
        var written = 0;
        string? lipWhy = null;
        try
        {
            foreach (var (_, _, topic, info) in Responses(slot))
            {
                var rel = VoiceRel(voiceType, topic, info);
                if (Locate(rel + ".wav") == null)
                {
                    var wav = Path.Combine(root, rel + ".wav");
                    Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
                    await File.WriteAllBytesAsync(wav, WavPcm.Silence(0.5));
                    written++;
                }
                if (Locate(rel + ".lip") == null && lipWhy == null)
                {
                    // A lip file must exist at the start too, or a real one written later isn't used until the next start.
                    var wav = Locate(rel + ".wav")!;
                    var temp = Path.Combine(Path.GetTempPath(), $"SkyLinkAI_standin_{Guid.NewGuid():N}.wav");
                    File.Copy(wav, temp);
                    var (lip, why) = await LipGen.MakeAsync(temp, "Hmm.", CancellationToken.None);
                    if (lip != null)
                    {
                        var target = Path.Combine(root, rel + ".lip");
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Move(lip, target, true);
                        written++;
                    }
                    else lipWhy = why;
                    try { File.Delete(temp); } catch (IOException) { }
                }
            }
            return (written, lipWhy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (written, ex.Message); }
    }

    /// <summary>
    /// Writes a clip (and its .lip) over a response's stand-ins, keeping the files the game listed. Null when heard now; else why
    /// (written, but heard from the next start; or not written).
    /// </summary>
    public static string? WriteVoice(string rel, byte[] wav, byte[]? lip)
    {
        string? note = null;
        foreach (var (ext, data) in new[] { (".wav", wav), (".lip", lip) })
        {
            if (data == null) continue;
            var path = Locate(rel + ext);
            try
            {
                if (path == null)
                {
                    if (SkyLinkSettings.WritableDataFolder() is not string root) return "the game's Data folder wasn't found";
                    path = Path.Combine(root, rel + ext);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, data);
                    note = "heard from the next game start (new voice file)";
                    continue;
                }
                if (File.Exists(path) && new FileInfo(path).Length == data.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) continue;
                // In place: the game keeps the file it listed at start (and its creation time).
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                stream.SetLength(0);
                stream.Write(data);
                if (!KnownToGame(rel + ext)) note = "heard from the next game start";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"the voice file couldn't be written ({ex.Message}); it's tried again on the next change"; }
        }
        return note;
    }

    /// <summary>
    /// A line's responses as one clip: the clips joined with a short pause, at SkyLink's rate. Null when any response has no clip
    /// (the line is then silent for its length).
    /// </summary>
    public static byte[]? JoinedClip(JsonObject line, List<string> responses)
    {
        var parts = new List<float>();
        for (var i = 0; i < responses.Count; i++)
        {
            if (DialogueStore.Clip(line, i, responses[i]) is not { } clip) return null;
            var wav = WavPcm.ToSkyrim(File.ReadAllBytes(clip["wav"]!.ToString()), WavPcm.SkyrimRate);
            var info = WavPcm.Parse(wav);
            if (i > 0) parts.AddRange(new float[WavPcm.SkyrimRate * 3 / 10]);
            for (var s = 0; s + 1 < info.DataLength; s += 2) parts.Add(BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(info.DataOffset + s)) / 32768f);
        }
        return WavPcm.Write16(parts.ToArray(), WavPcm.SkyrimRate);
    }
}
