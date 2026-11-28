using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkyrimMCP.Dialogue;
using SkyrimMCP.Plugins;

namespace SkyrimMCP.Checks;

/// <summary>
/// FEAT-316: the whole SkyLinkAI.esp as build-slot-plugin.py asks CreatePlugin for it (its --dump-args file), built here the same way,
/// checked against the plugin released before: every record it had must be byte for byte the same (saves refer to them), and the new
/// ones must be LiveDialogue's. Writes the new plugin and its SEQ file to the output folder. Also checks the in-place text writing.
/// </summary>
public static class SlotPluginChecks
{
    public static void Run(string dataFolder, string outFolder, string argsFile, string releasedPlugin, Action<bool, string> check)
    {
        byte[]? Source(string reference) => GameRecords.Read(reference, dataFolder, "PACK");
        var args = JsonNode.Parse(File.ReadAllText(argsFile)) as JsonObject ?? throw new InvalidDataException("the args file isn't a JSON object");
        var records = PluginWriter.ParseRecords(args["records"]);
        var spec = new NewPlugin
        {
            Name = args["name"]!.ToString(), Author = args["author"]?.ToString(), Description = args["description"]?.ToString(), Light = args["light"]?.GetValue<bool>() != false,
            Masters = (args["masters"] as JsonArray ?? []).Select(m => m!.ToString()).ToList(), Records = records,
        };
        var built = PluginWriter.Build(spec, null, Source);
        Directory.CreateDirectory(outFolder);
        File.WriteAllBytes(Path.Combine(outFolder, spec.Name), built.Bytes);
        var seq = PluginWriter.SeqFile(spec, built);
        File.WriteAllBytes(Path.Combine(outFolder, Path.ChangeExtension(spec.Name, ".seq")), seq);

        var old = RecordsById(File.ReadAllBytes(releasedPlugin));
        var now = RecordsById(built.Bytes);
        var changed = old.Where(kv => !now.TryGetValue(kv.Key, out var n) || !n.AsSpan().SequenceEqual(kv.Value)).Select(kv => $"0x{kv.Key:X8}").ToList();
        check(changed.Count == 0, $"all {old.Count} records of the released plugin are byte for byte the same" + (changed.Count > 0 ? $" (changed: {string.Join(", ", changed.Take(8))})" : ""));
        var added = now.Keys.Except(old.Keys).ToList();
        check(added.All(id => (id & 0xFFF) >= LiveDialogue.Quest), $"{added.Count} records added, all from 0x{LiveDialogue.Quest:X3}, last 0x{added.DefaultIfEmpty().Max() & 0xFFF:X3} (light plugin: at most 0xFFF)");
        check(BuiltHeader(built.Bytes) == BuiltHeader(File.ReadAllBytes(releasedPlugin)), "the header is as before (flags, version, author, masters)");

        // The new records are LiveDialogue's, byte for byte.
        var mine = PluginWriter.Build(new NewPlugin { Name = spec.Name, Masters = ["Skyrim.esm"], Records = LiveDialogue.SlotPluginRecords() }, null, Source);
        var mineById = RecordsById(mine.Bytes);
        var differ = added.Where(id => !mineById.TryGetValue(id, out var m) || !m.AsSpan().SequenceEqual(now[id])).ToList();
        check(differ.Count == 0 && mineById.Count == added.Count, $"build-slot-plugin.py's {added.Count} live dialogue records match LiveDialogue.cs" + (differ.Count > 0 ? $" (differ: 0x{differ[0]:X8})" : ""));

        // What the plugin's C++ and the server look up.
        var read = PluginFile.ReadRecords(new MemoryStream(built.Bytes), spec.Name, max: 5000);
        JsonObject? Rec(uint id) => read.FirstOrDefault(r => r["formId"]?.ToString() == $"0x{0x01000000 | id:X8}");
        var quest = Rec(LiveDialogue.Quest);
        check(quest?["editorId"]?.ToString() == LiveDialogue.QuestEditorId && quest["questFlags"]?.ToString() == "0x0011", "the dialogue quest at 0xB90 starts with the game (flags 0x0011)");
        check(seq.Length == 4 && BinaryPrimitives.ReadUInt32LittleEndian(seq) == 0x01000B90, "the SEQ file lists the dialogue quest");
        for (var k = 0; k < LiveDialogue.Slots; k += 15)
        {
            var greet = Rec(LiveDialogue.GreetingInfo(k, 1));
            var cond = greet?["conditions"]?[0];
            check(greet?["topic"]?.ToString() == $"0x{0x01000000 | LiveDialogue.HelloTopic:X8}" && cond?["function"]?.ToString() == "73" && cond["operator"]?.ToString() == "3"
                  && cond["value"]?.GetValue<float>() == 2f && cond["param"]?.ToString() == $"0x{0x01000000 | LiveDialogue.Faction(k, 0):X8}",
                $"slot {k}: the second greeting plays when the greetings faction rank is 2 or more");
            var topic = Rec(LiveDialogue.TopicDial(k, 3));
            check(topic?["editorId"]?.ToString() == LiveDialogue.TopicEditorId(k, 3) && topic["branch"]?.ToString() == $"0x{0x01000000 | LiveDialogue.TopicBranch(k, 3):X8}",
                $"slot {k}: topic 4 is in its own branch");
            var heard = Rec(LiveDialogue.AuditionInfo(k));
            check(heard?["conditions"]?[0]?["function"]?.ToString() == "71" && heard["topic"]?.ToString() == $"0x{0x01000000 | LiveDialogue.AuditionDial(k):X8}", $"slot {k}: the audition line needs only the slot's faction");
        }
        var ids = LiveDialogue.Responses(0).Concat(LiveDialogue.Responses(15)).Select(r => r.Info).ToHashSet();
        var fields = LiveDialogue.FindTextFields(built.Bytes, ids, out var problem);
        check(fields.Count == ids.Count && problem == null, $"the {ids.Count} responses of slots 0 and 15 have one 512-byte text field each");

        // Writing words over a response in place: the file stays the same size and reads back with the words.
        var copy = Path.Combine(outFolder, "SkyLinkAI-textcheck.esp");
        File.WriteAllBytes(copy, built.Bytes);
        var words = "Back again? Good. I was starting to think the road had swallowed you whole, and I’d have to come looking.";
        var wrote = LiveDialogue.WriteResponses(copy, new Dictionary<uint, string> { [LiveDialogue.TopicInfo(3, 0)] = words, [0x123] = "x" });
        var after = File.ReadAllBytes(copy);
        var reply = PluginFile.ReadRecords(new MemoryStream(after), spec.Name, max: 5000).First(r => r["formId"]?.ToString() == $"0x{0x01000000 | LiveDialogue.TopicInfo(3, 0):X8}");
        check(wrote[LiveDialogue.TopicInfo(3, 0)] == null && after.Length == built.Bytes.Length && reply["responses"]?[0]?.ToString() == LiveDialogue.Plain(words),
            "a reply written in place reads back (same file size; curly quote made plain)");
        check(wrote[0x123] != null, "a record that isn't a pool response is refused: " + wrote[0x123]);
        var otherBytes = after.Length == built.Bytes.Length ? Enumerable.Range(0, after.Length).Count(i => after[i] != built.Bytes[i]) : -1;
        check(otherBytes > 0 && otherBytes <= Encoding.Latin1.GetByteCount(LiveDialogue.Plain(words)), $"only the reply's own bytes changed ({otherBytes})");
        Console.WriteLine(JsonSerializer.Serialize(new { slotPlugin = Path.Combine(outFolder, spec.Name), records = now.Count, added = added.Count, bytes = built.Bytes.Length }));
    }

    private static string BuiltHeader(byte[] plugin)
    {
        var h = PluginFile.Scan(new MemoryStream(plugin), "SkyLinkAI.esp").Header;
        return $"flags={h.Flags:X} version={h.VersionText} author={h.Author} description={h.Description} masters={string.Join(",", h.Masters)}";
    }

    /// <summary>Every record's bytes (header and data) by form ID.</summary>
    private static Dictionary<uint, byte[]> RecordsById(byte[] plugin)
    {
        var all = new Dictionary<uint, byte[]>();
        var p = 24 + (int)BinaryPrimitives.ReadUInt32LittleEndian(plugin.AsSpan(4));
        while (p + 24 <= plugin.Length)
        {
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(plugin.AsSpan(p + 4));
            if (Encoding.ASCII.GetString(plugin, p, 4) == "GRUP") { p += 24; continue; }
            all[BinaryPrimitives.ReadUInt32LittleEndian(plugin.AsSpan(p + 12))] = plugin.AsSpan(p, 24 + size).ToArray();
            p += 24 + size;
        }
        return all;
    }
}
