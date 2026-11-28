using System.Text.Json;
using System.Text.Json.Nodes;
using SkyrimMCP.Characters;
using SkyrimMCP.Dialogue;
using SkyrimMCP.Plugins;

namespace SkyrimMCP.Checks;

/// <summary>
/// FEAT-294/295: a check that runs without the game (from WSL): builds the slot plugin's behaviour records and an exported character's
/// dialogue and routine, writes them, reads them back with SkyLink's plugin reader and compares what matters with what was asked, and
/// checks the copied packages field by field against the game's own. Prints each check and returns the number that failed.
/// </summary>
public static class RecordChecks
{
    private static int _failed, _passed;

    private static void Check(bool ok, string what)
    {
        if (ok) _passed++; else _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}");
    }

    /// <summary>slotScriptJson: optional, the records build-slot-plugin.py sends (its behaviour part), checked against Behaviour's own.</summary>
    public static int Run(string dataFolder, string outFolder, string? slotScriptJson = null, string? slotArgs = null, string? releasedPlugin = null)
    {
        Directory.CreateDirectory(outFolder);
        byte[]? Source(string reference) => GameRecords.Read(reference, dataFolder, "PACK");

        // Small pure parts first.
        var split = DialogueVoice.SplitResponses("I came here from Cyrodiil when I was young. My father traded wine along the Gold Road, and he took me everywhere he went, from the docks of Anvil to the markets of the Imperial City. Then the war came.");
        Check(split.Count >= 2 && split.All(s => s.Length <= 150), $"a long reply splits into responses of at most 150 characters ({string.Join(" | ", split.Select(s => s.Length))})");
        Check(string.Join(" ", split) == "I came here from Cyrodiil when I was young. My father traded wine along the Gold Road, and he took me everywhere he went, from the docks of Anvil to the markets of the Imperial City. Then the war came.", "splitting keeps every word");
        var oneWord = DialogueVoice.SplitResponses(new string('a', 200));
        Check(oneWord.Count == 2 && oneWord.Sum(s => s.Length) == 200, "a reply with no spaces is cut without losing letters");
        var wav = DialogueVoice.SilentWav(2.5);
        Check(wav.Length == 44 + 2 * (int)Math.Round(2.5 * 44100) && System.Text.Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && BitConverter.ToInt32(wav, 40) == wav.Length - 44,
            "a silent voice file is a 16-bit mono 44.1 kHz WAV of the right length");
        Check(PluginWriter.VoicePath("018Auri.esp", "018AuriVoice", "018AuriBosmerChat", "018AFamiliarSonTopic", 0x054D65AE, 1) == @"sound\voice\018Auri.esp\018AuriVoice\018AuriBos_018AFamiliarSon_004D65AE_1",
            "voice file names follow the shipped follower mod's (quest 10 letters, topic 15, form ID with 00, response)");

        // The slot plugin's behaviour records (SkyLinkAI.esp's new part, built the way build-slot-plugin.py asks the server to).
        var slotRecords = new List<NewRecord>
        {
            new NewNpc { EditorId = "SkyLinkSlotTest", ObjectId = 0x800, Race = "Skyrim.esm|0x00013746", Packages = ["Skyrim.esm|0x000956B8"] },
        };
        slotRecords.AddRange(Behaviour.SlotPluginRecords());
        var slotSpec = new NewPlugin { Name = "SkyLinkBehaviourCheck.esp", Masters = ["Skyrim.esm"], Records = slotRecords };
        BuiltPlugin slot;
        try { slot = PluginWriter.Build(slotSpec, null, Source); }
        catch (ArgumentException ex) { Check(false, "slot plugin records build: " + ex.Message); return _failed; }
        File.WriteAllBytes(Path.Combine(outFolder, slotSpec.Name), slot.Bytes);
        var read = Read(slot.Bytes, slotSpec.Name);
        var packs = read.Where(r => r["type"]?.ToString() == "PACK").ToList();
        Check(packs.Count == Behaviour.Slots * Behaviour.Activities.Length, $"{packs.Count} behaviour packages written");
        Check(read.Count(r => r["type"]?.ToString() == "KYWD") == 4, "four place keywords");
        var kw = read.Where(r => r["type"]?.ToString() == "KYWD").ToDictionary(r => r["editorId"]!.ToString(), r => Convert.ToUInt32(r["formId"]!.ToString()[2..], 16));
        Check(kw["SkyLinkPlaceHome"] == 0x01000B00 && kw["SkyLinkPlaceGuard"] == 0x01000B03, "keywords at 0xB00-0xB03 (as BehaviourManager.cpp looks them up)");
        foreach (var slotNumber in new[] { 0, 15 })
            foreach (var a in Behaviour.Activities)
            {
                var edid = Behaviour.PackageEditorId(slotNumber, a.Index);
                var r = packs.FirstOrDefault(p => p["editorId"]?.ToString() == edid);
                var expectId = 0x01000000u | (Behaviour.PackageBase + (uint)slotNumber * Behaviour.Stride + (uint)a.Index);
                Check(r != null && r["formId"]?.ToString() == $"0x{expectId:X8}", $"{edid} at 0x{expectId & 0xFFF:X3}");
                if (r == null) continue;
                var loc = r["location"] as JsonObject;
                Check(loc?["kind"].N() == 6 && loc["target"]?.ToString() == $"0x{kw[Behaviour.KeywordEditorId(a.Place)]:X8}" && loc["radius"].N() == a.Radius,
                    $"{edid} goes to its place by linked reference ({Behaviour.PlaceNames[a.Place]}, radius {a.Radius})");
                Check(r["hour"].N() == a.Hour && r["minutes"].N() == (a.Hour < 0 ? 0 : a.Minutes), $"{edid} hours {a.Hour} for {a.Minutes} minutes");
                // Everything else as the game's own package, field for field.
                var game = PluginFile.Fields(Source(a.Template)!).Select(f => (f.Type, Hex: Convert.ToHexString(f.Value.Span))).ToList();
                var ours = OwnFields(slot.Bytes, expectId);
                var same = game.Where(f => f.Type is not ("EDID" or "PSDT" or "PLDT" or "VMAD" or "CTDA" or "QNAM")).ToList();
                var mine = ours.Where(f => f.Type is not ("EDID" or "PSDT" or "PLDT" or "QNAM")).ToList();
                Check(same.SequenceEqual(mine), $"{edid} is the game's {a.Template} apart from its place and hours ({mine.Count} fields)");
            }
        var npc = read.First(r => r["type"]?.ToString() == "NPC_");
        Check(npc["formId"]?.ToString() == "0x01000800", "the slot NPC keeps its ID");

        // An exported character with dialogue and a routine.
        const string id = "MiraTest";
        var lines = new List<JsonObject>
        {
            new() { ["id"] = "g1", ["kind"] = "greeting", ["text"] = "Back again? Good." },
            new() { ["id"] = "g2", ["kind"] = "greeting", ["text"] = "Ah, it's you." },
            new() { ["id"] = "t1", ["kind"] = "topic", ["prompt"] = "Where are you from?", ["text"] = string.Join(" ", split) },
            new() { ["id"] = "t2", ["kind"] = "topic", ["prompt"] = "Do you like it here?", ["text"] = "Most days." },
            new() { ["id"] = "i1", ["kind"] = "idle", ["text"] = "Smells like rain." },
        };
        var (talk, voice, quest) = DialogueExport.Build(id, id, lines);
        var plan = Behaviour.Plan(3, [(0, 22, 480), (1, 7, 60), (2, 18, 60), (3, 9, 540), (5, -1, 0)],
            new Dictionary<int, JsonObject> { [Behaviour.Home] = new() { ["refId"] = "FF000801" }, [Behaviour.Work] = new() { ["refId"] = "FF000802" } });
        var notes = new List<string>();
        var routine = Behaviour.ExportPackages(id, id + "Home", plan, new Dictionary<int, uint> { [Behaviour.Home] = 0, [Behaviour.Sleep] = 0, [Behaviour.Work] = 2 }, notes);
        var records = new List<NewRecord>
        {
            new NewNpc { EditorId = id, ObjectId = 0x800, Name = "Mira", Female = true, Race = "Skyrim.esm|0x00013746", Voice = "Skyrim.esm|0x00013ADD", Packages = ["Skyrim.esm|0x000956B8"] },
            new NewQuest
            {
                EditorId = id + "Home", ObjectId = 0x803, StartGameEnabled = true, RunOnce = true, Priority = 10,
                Aliases = [new NewAlias(0, "Home", Forced: "Skyrim.esm|0x000D7A2C"), new NewAlias(1, "Character", Create: id, Packages: routine.Select(p => p.EditorId).ToList()),
                           new NewAlias(2, "WorkPlace", Forced: "Skyrim.esm|0x000A2C94", Flags: 0x2)],
            },
        };
        records.AddRange(routine);
        records.AddRange(talk);
        var spec = new NewPlugin { Name = "MiraTest.esp", Masters = ["Skyrim.esm"], Records = records };
        BuiltPlugin built;
        try { built = PluginWriter.Build(spec, null, Source); }
        catch (ArgumentException ex) { Check(false, "export build: " + ex.Message); return _failed; }
        File.WriteAllBytes(Path.Combine(outFolder, spec.Name), built.Bytes);
        var seq = PluginWriter.SeqFile(spec, built);
        File.WriteAllBytes(Path.Combine(outFolder, "MiraTest.seq"), seq);
        var back = Read(built.Bytes, spec.Name);
        var npcId = Id(built, id);
        var scan = PluginFile.Scan(new MemoryStream(built.Bytes), spec.Name);
        Check(scan.Header.NumRecords == scan.Records + scan.Groups, $"header counts records and groups ({scan.Header.NumRecords} = {scan.Records} + {scan.Groups})");
        Check(!scan.Truncated && scan.Types.ContainsKey("INFO") && scan.Types["INFO"].New == voice.Select(v => v.InfoKey).Distinct().Count(), "INFO records are read back from the topics' child groups");
        var questRec = back.First(r => r["editorId"]?.ToString() == quest);
        Check(questRec["startGameEnabled"]?.GetValue<bool>() == true && questRec["questFlags"]?.ToString() == "0x0011" && questRec["priority"].N() == 60,
            "the dialogue quest starts with the game (flags 0x0011, as the game's own dialogue quests) at priority 60");
        Check(questRec["conditions"] is JsonArray { Count: 1 } qc && qc[0]!["function"].N() == 72 && qc[0]!["param"]!.ToString() == $"0x{npcId:X8}",
            "the quest's dialogue is only the character's (GetIsID)");
        var questId = Id(built, quest);
        var topics = back.Where(r => r["type"]?.ToString() == "DIAL").ToList();
        var hello = topics.First(t => t["subtypeName"]?.ToString() == "HELO");
        Check(hello["category"].N() == 7 && hello["subtype"].N() == 79 && hello["infoCount"].N() == 2 && hello["quest"]?.ToString() == $"0x{questId:X8}",
            "greetings: a Hello topic (category 7, subtype 79) with both lines");
        var idle = topics.First(t => t["subtypeName"]?.ToString() == "IDLE");
        Check(idle["category"].N() == 7 && idle["subtype"].N() == 94 && idle["infoCount"].N() == 1, "idle chatter: an Idle topic (category 7, subtype 94)");
        var t1 = topics.First(t => t["prompt"]?.ToString() == "Where are you from?");
        var branch = back.First(r => r["type"]?.ToString() == "DLBR" && r["startTopic"]?.ToString() == t1["formId"]?.ToString());
        Check(t1["subtypeName"]?.ToString() == "CUST" && t1["category"].N() == 0 && t1["branch"]?.ToString() == branch["formId"]?.ToString()
              && branch["branchFlags"].N() == 1 && branch["quest"]?.ToString() == $"0x{questId:X8}",
            "a player topic: CUST topic with the player's line, in a top-level branch of the quest");
        var infos = back.Where(r => r["type"]?.ToString() == "INFO").ToList();
        var t1Infos = infos.Where(i => i["topic"]?.ToString() == t1["formId"]?.ToString()).ToList();
        Check(t1Infos.Count == 1 && (t1Infos[0]["responses"] as JsonArray)!.Select(x => x!.ToString()).SequenceEqual(split)
              && (t1Infos[0]["responseNumbers"] as JsonArray)!.Select(x => x.N()).SequenceEqual(Enumerable.Range(1, split.Count).Select(i => (long?)i)),
            "the reply's responses in order, numbered from 1");
        Check(infos.All(i => i["conditions"] is JsonArray c && c.Any(x => x!["function"].N() == 72 && x["param"]!.ToString() == $"0x{npcId:X8}" && x["value"]!.GetValue<float>() == 1f)),
            "every response has GetIsID == the character");
        var helloInfos = infos.Where(i => i["topic"]?.ToString() == hello["formId"]?.ToString()).ToList();
        Check(helloInfos.All(i => i["infoFlags"].N() == 2) && helloInfos[0]["previous"]?.ToString() == "0x00000000" && helloInfos[1]["previous"]?.ToString() == helloInfos[0]["formId"]?.ToString(),
            "greetings are random and chained as the game's (previous response)");
        Check(seq.Length == 8 && BitConverter.ToUInt32(seq, 0) is var q1 && BitConverter.ToUInt32(seq, 4) is var q2 && new[] { q1, q2 }.Order().SequenceEqual(new[] { questId, Id(built, id + "Home") }.Order()),
            "the SEQ file lists both start-game-enabled quests");
        var homeQuest = back.First(r => r["editorId"]?.ToString() == id + "Home");
        Check((homeQuest["aliasPackages"] as JsonArray)!.Select(x => x!.ToString()).SequenceEqual(routine.Select(p => $"0x{Id(built, p.EditorId):X8}")),
            "the Character alias runs the routine's packages in order");
        Check((homeQuest["aliasFlags"] as JsonArray)!.Select(x => x.N()).SequenceEqual(new long?[] { 0, 0, 2 }), "the work place alias is optional");
        var homeQuestId = Id(built, id + "Home");
        foreach (var p in routine)
        {
            var r = back.First(x => x["editorId"]?.ToString() == p.EditorId);
            var loc = (JsonObject)r["location"]!;
            Check(loc["kind"].N() == 8 && loc["target"]!.ToString() == $"0x{p.Location!.AliasId:X8}" && r["quest"]?.ToString() == $"0x{homeQuestId:X8}",
                $"{p.EditorId}: place is alias {p.Location!.AliasId} of the Home quest (owner quest set)");
        }
        var workPkg = back.First(x => x["editorId"]?.ToString() == id + "RoutineWork");
        Check(workPkg["hour"].N() == 9 && workPkg["minutes"].N() == 540, "the work hours as planned (9:00 for 9 hours)");
        // Voice files: one per response, named after the written records.
        var paths = voice.Select(v => PluginWriter.VoicePath(spec.Name, "FemaleEvenToned", quest, v.TopicEditorId, Id(built, v.InfoKey), v.Response)).ToList();
        Check(paths.Distinct().Count() == paths.Count && paths.All(x => x.StartsWith(@"sound\voice\MiraTest.esp\FemaleEvenToned\MiraTestTa_")), $"{paths.Count} distinct voice file paths ({paths[0]})");
        // The slot plugin script's records (as CreatePlugin parses them) must make the same bytes as Behaviour's definitions.
        if (slotScriptJson != null)
        {
            try
            {
                var fromScript = PluginWriter.ParseRecords(JsonNode.Parse(File.ReadAllText(slotScriptJson)));
                var a = PluginWriter.Build(new NewPlugin { Name = "A.esp", Masters = ["Skyrim.esm"], Records = fromScript }, null, Source);
                var b = PluginWriter.Build(new NewPlugin { Name = "A.esp", Masters = ["Skyrim.esm"], Records = Behaviour.SlotPluginRecords() }, null, Source);
                Check(a.Bytes.AsSpan().SequenceEqual(b.Bytes), $"build-slot-plugin.py's {fromScript.Count} behaviour records match Behaviour.cs byte for byte");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or JsonException) { Check(false, "slot script records: " + ex.Message); }
        }
        // FEAT-316: the whole slot plugin from build-slot-plugin.py --dump-args, against the released one.
        if (slotArgs != null && releasedPlugin != null)
        {
            try { SlotPluginChecks.Run(dataFolder, Path.Combine(outFolder, "slot-plugin"), slotArgs, releasedPlugin, Check); }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or JsonException) { Check(false, "slot plugin: " + ex.Message); }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { passed = _passed, failed = _failed, wrote = outFolder, voiceExample = paths.Take(3) }));
        return _failed;
    }

    private static long? N(this JsonNode? n) => n == null ? null : long.Parse(n.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static List<JsonObject> Read(byte[] bytes, string name) => PluginFile.ReadRecords(new MemoryStream(bytes), name, max: 10000);

    private static uint Id(BuiltPlugin b, string editorId) => b.Assigned.First(a => a.EditorId.Equals(editorId, StringComparison.OrdinalIgnoreCase)).FormId;

    /// <summary>The fields of one record of a built plugin, by form ID.</summary>
    private static List<(string Type, string Hex)> OwnFields(byte[] plugin, uint formId)
    {
        var p = 0;
        while (p + 24 <= plugin.Length)
        {
            var type = System.Text.Encoding.ASCII.GetString(plugin, p, 4);
            var size = BitConverter.ToInt32(plugin, p + 4);
            if (type == "GRUP") { p += 24; continue; }
            if (BitConverter.ToUInt32(plugin, p + 12) == formId)
                return PluginFile.Fields(new ReadOnlyMemory<byte>(plugin, p + 24, size)).Select(f => (f.Type, Convert.ToHexString(f.Value.Span))).ToList();
            p += 24 + size;
        }
        return [];
    }
}
