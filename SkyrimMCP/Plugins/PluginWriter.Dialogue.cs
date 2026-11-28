// Provenance: field layouts copied from the game's own records, read byte by byte with scripts/record-dump.py (2026-11-28):
// Skyrim.esm's packages (DefaultSandboxLinkCustom02512 000DD837, DefaultSleepEditorLoc22x6 0010DEB5, DefaultEatEditorLoc6x1NOUNLOCK
// 000FFF3A, VC01FalionAtSummoningCircle 0010FF16) and quests (DialogueFollower 000750BA), and a follower mod's dialogue (topics,
// responses, branches, hellos, idles, its SEQ file and voice file names). No code from other plugin libraries was used or consulted.
using System.Buffers.Binary;
using System.Text;

namespace SkyrimMCP.Plugins;

/// <summary>FEAT-295: a keyword, here the link a package's place is found through (the character's linked reference with it).</summary>
public sealed class NewKeyword : NewRecord
{
    public override string Type => "KYWD";
}

/// <summary>
/// A condition (CTDA, 32 bytes). Function: the game's condition function index (GetIsID 72, GetStage 58). Param: a form ("Plugin.esm|0x..."
/// or an editor ID in the plugin), or null. Operator: 0 ==, 1 !=, 2 &gt;, 3 &gt;=, 4 &lt;, 5 &lt;=. RunOn 0 is the subject (the speaker).
/// </summary>
public sealed record NewCondition(ushort Function, float Value, string? Param = null, byte Operator = 0, uint RunOn = 0, bool Or = false)
{
    public const ushort GetIsID = 72, GetStage = 58;
}

/// <summary>
/// FEAT-294: a dialogue topic (DIAL) and its responses (INFO records, written in the topic's child group). Category and subtype as the
/// game stores them: a player topic is category 0 subtype 0 ("CUST"), a greeting category 7 subtype 79 ("HELO"), idle chatter
/// category 7 subtype 94 ("IDLE").
/// </summary>
public sealed class NewTopic : NewRecord
{
    public override string Type => "DIAL";
    /// <summary>The player's line (FULL), for a player topic; none for greetings and idles.</summary>
    public string? Prompt { get; init; }
    public float Priority { get; init; } = 50f;
    public required string Quest { get; init; }
    public string? Branch { get; init; }
    public byte Category { get; init; }
    public ushort Subtype { get; init; }
    public required string SubtypeName { get; init; }
    public byte Flags { get; init; }
    public List<NewInfo> Infos { get; init; } = [];

    public static NewTopic PlayerTopic(string editorId, string quest, string branch, string prompt, float priority = 50f) =>
        new() { EditorId = editorId, Quest = quest, Branch = branch, Prompt = prompt, Priority = priority, Category = 0, Subtype = 0, SubtypeName = "CUST" };
    public static NewTopic Hello(string editorId, string quest) =>
        new() { EditorId = editorId, Quest = quest, Category = 7, Subtype = 79, SubtypeName = "HELO" };
    public static NewTopic Idle(string editorId, string quest) =>
        new() { EditorId = editorId, Quest = quest, Category = 7, Subtype = 94, SubtypeName = "IDLE" };
}

/// <summary>
/// One INFO: what the character says, as one or more responses spoken in order (each its own voice file). The editor ID is only a key
/// for the plugin's own bookkeeping (form IDs, voice file names): INFO records carry none, as the game's own don't.
/// </summary>
public sealed class NewInfo : NewRecord
{
    public override string Type => "INFO";
    public List<string> Responses { get; init; } = [];
    public List<NewCondition> Conditions { get; init; } = [];
    /// <summary>ENAM flags: 0x0002 random (greetings and idles pick one at random), 0x0008 say once.</summary>
    public ushort Flags { get; init; }
    public ushort ResetHours { get; init; }
    /// <summary>
    /// FEAT-316: each response's text field padded with zeros to this many bytes, so SkyLink can write other words over it in place
    /// (the game reads a response's text from the plugin file each time it is said). Null: just the text.
    /// </summary>
    public int? Capacity { get; init; }
}

/// <summary>A dialogue branch (DLBR): a player topic shown at the top of the conversation (flags 1, top level).</summary>
public sealed class NewBranch : NewRecord
{
    public override string Type => "DLBR";
    public required string Quest { get; init; }
    public required string StartTopic { get; init; }
    public uint Flags { get; init; } = 1;
    public uint Category { get; init; }
}

/// <summary>Where a package sends the character: the game's location types (PLDT) SkyLink writes.</summary>
public enum PackageLocationKind : uint
{
    NearReference = 0,
    NearEditorLocation = 3,
    LinkedReference = 6,
    Alias = 8,
    NearSelf = 12,
}

/// <summary>Target: a reference (NearReference) or keyword (LinkedReference), as "Plugin.esm|0x..." or an editor ID; AliasId for Alias.</summary>
public sealed record PackageLocation(PackageLocationKind Kind, int Radius, string? Target = null, uint AliasId = 0);

/// <summary>Starts at Hour (0-23) and lasts Minutes; null schedule: any time.</summary>
public sealed record PackageSchedule(int Hour, int Minutes);

/// <summary>
/// FEAT-295: an AI package copied from one of the game's own (Template, "Skyrim.esm|0x000DD837"), with its own place, hours and owner
/// quest. Copying keeps every procedure setting exactly as the game made it; only the schedule (PSDT), the "Location" input (PLDT) and
/// the owner quest (QNAM) change. Script fragments and conditions of the original are left out.
/// </summary>
public sealed class NewPackage : NewRecord
{
    public override string Type => "PACK";
    public required string Template { get; init; }
    public PackageLocation? Location { get; init; }
    public PackageSchedule? Schedule { get; init; }
    public string? OwnerQuest { get; init; }
}

public static partial class PluginWriter
{
    static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }

    // As the game's own: operator in the top three bits, OR in bit 0; value; function; first parameter; run on; reference; -1.
    static void WriteCondition(Stream f, NewCondition c, Func<string, uint> resolve)
    {
        if (c.Operator > 5) throw new ArgumentException($"Condition operator {c.Operator} isn't 0 to 5.");
        var b = new byte[32];
        b[0] = (byte)((c.Operator << 5) | (c.Or ? 1 : 0));
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(4), c.Value);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), c.Function);
        if (c.Param != null) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), resolve(c.Param));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), c.RunOn);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), -1);
        Field(f, "CTDA", b);
    }

    static void WriteKeyword(Stream f, NewKeyword k) => Field(f, "EDID", ZString(k.EditorId));

    // Field order as the game's own topics: EDID, FULL, PNAM, BNAM, QNAM, DATA, SNAM, TIFC.
    static void WriteTopic(Stream f, NewTopic t, Func<string, uint> resolve)
    {
        Field(f, "EDID", ZString(t.EditorId));
        if (!string.IsNullOrEmpty(t.Prompt)) Field(f, "FULL", ZString(Limit(t.Prompt, 200, "player line")));
        Field(f, "PNAM", Float(t.Priority));
        if (t.Branch != null) Field(f, "BNAM", U32(resolve(t.Branch)));
        Field(f, "QNAM", U32(resolve(t.Quest)));
        Field(f, "DATA", [t.Flags, t.Category, (byte)(t.Subtype & 0xFF), (byte)(t.Subtype >> 8)]);
        if (t.SubtypeName.Length != 4) throw new ArgumentException($"{t.EditorId}: a topic subtype name is four letters.");
        Field(f, "SNAM", Encoding.ASCII.GetBytes(t.SubtypeName));
        Field(f, "TIFC", U32((uint)t.Infos.Count));
    }

    // As the game's own responses: ENAM, PNAM (the response before it in the topic), CNAM, then per response TRDT, NAM1, NAM2, NAM3;
    // the conditions last.
    static void WriteInfo(Stream f, NewInfo info, uint previous, Func<string, uint> resolve)
    {
        if (info.Responses.Count is 0 or > 9) throw new ArgumentException("A line needs 1 to 9 responses.");
        var enam = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(enam, info.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(enam.AsSpan(2), info.ResetHours);
        Field(f, "ENAM", enam);
        Field(f, "PNAM", U32(previous));
        Field(f, "CNAM", [0]);
        for (var i = 0; i < info.Responses.Count; i++)
        {
            var trdt = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(trdt.AsSpan(4), 50);   // emotion neutral, value 50
            trdt[12] = (byte)(i + 1);                                        // response number: the voice file's last part
            trdt[20] = 1;                                                    // use emotion animation
            Field(f, "TRDT", trdt);
            if (info.Capacity is int capacity)
            {
                var text = Text.GetBytes(info.Responses[i]);
                if (text.Length + 1 > capacity) throw new ArgumentException($"A response is longer than its {capacity - 1}-byte field.");
                var padded = new byte[capacity];
                text.CopyTo(padded, 0);
                Field(f, "NAM1", padded);
            }
            else Field(f, "NAM1", ZString(Limit(info.Responses[i], 400, "response")));
            Field(f, "NAM2", [0]);
            Field(f, "NAM3", [0]);
        }
        foreach (var c in info.Conditions) WriteCondition(f, c, resolve);
    }

    static void WriteBranch(Stream f, NewBranch b, Func<string, uint> resolve)
    {
        Field(f, "EDID", ZString(b.EditorId));
        Field(f, "QNAM", U32(resolve(b.Quest)));
        Field(f, "TNAM", U32(b.Category));
        Field(f, "DNAM", U32(b.Flags));
        Field(f, "SNAM", U32(resolve(b.StartTopic)));
    }

    /// <summary>
    /// The copy of a game package: its fields in order with the schedule, the place and the owner quest replaced. The template's form
    /// references (its package template, object lists) are Skyrim.esm's, so Skyrim.esm must be this plugin's first master.
    /// </summary>
    static void WritePackage(Stream f, NewPackage p, byte[] template, Func<string, uint> resolve)
    {
        var fields = PluginFile.Fields(template).ToList();
        if (!fields.Any(x => x.Type == "PKCU")) throw new ArgumentException($"{p.EditorId}: {p.Template} isn't a template-based package.");
        Field(f, "EDID", ZString(p.EditorId));
        var wroteOwner = false;
        var locationDone = false;
        string? lastInput = null;
        foreach (var (type, value) in fields)
        {
            switch (type)
            {
                case "EDID" or "VMAD" or "CTDA" or "CIS1" or "CIS2" or "QNAM": continue;
                case "PSDT":
                    Field(f, "PSDT", Schedule(p.Schedule));
                    continue;
                case "PKCU":
                    if (p.OwnerQuest != null && !wroteOwner) { Field(f, "QNAM", U32(resolve(p.OwnerQuest))); wroteOwner = true; }
                    break;
                case "ANAM":
                    lastInput = Encoding.ASCII.GetString(value.Span).TrimEnd('\0');
                    break;
                case "PLDT" when lastInput == "Location" && !locationDone && p.Location != null:
                    var pldt = new byte[12];
                    BinaryPrimitives.WriteUInt32LittleEndian(pldt, (uint)p.Location.Kind);
                    var target = p.Location.Kind switch
                    {
                        PackageLocationKind.Alias => p.Location.AliasId,
                        PackageLocationKind.NearReference or PackageLocationKind.LinkedReference when p.Location.Target != null => resolve(p.Location.Target),
                        PackageLocationKind.NearReference => throw new ArgumentException($"{p.EditorId}: a place near a reference needs the reference."),
                        _ => 0u,
                    };
                    BinaryPrimitives.WriteUInt32LittleEndian(pldt.AsSpan(4), target);
                    BinaryPrimitives.WriteInt32LittleEndian(pldt.AsSpan(8), p.Location.Radius);
                    Field(f, "PLDT", pldt);
                    locationDone = true;
                    continue;
            }
            Field(f, type, value.ToArray());
        }
        if (p.Location != null && !locationDone) throw new ArgumentException($"{p.EditorId}: {p.Template} has no Location input to set.");
    }

    // PSDT as the game's own: month and day of week any (-1), date 0, the hour, minute any (-1), three unused bytes, minutes.
    static byte[] Schedule(PackageSchedule? s)
    {
        var b = new byte[12];
        b[0] = b[1] = 0xFF;
        b[4] = 0xFF;
        if (s == null) { b[3] = 0xFF; return b; }
        if (s.Hour is < 0 or > 23) throw new ArgumentException($"A package's hour is 0 to 23 (got {s.Hour}).");
        if (s.Minutes is < 1 or > 24 * 60) throw new ArgumentException($"A package lasts 1 minute to 24 hours (got {s.Minutes} minutes).");
        b[3] = (byte)s.Hour;
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), s.Minutes);
        return b;
    }

    /// <summary>
    /// The SEQ file a plugin with start-game-enabled quests needs (Data\Seq\&lt;plugin&gt;.seq): their form IDs as in the file, four bytes
    /// each, as the game's mods ship it. Without it the quest's dialogue can be missing on a save made before the plugin was added.
    /// </summary>
    public static byte[] SeqFile(NewPlugin spec, BuiltPlugin built)
    {
        var quests = spec.Records.OfType<NewQuest>().Where(q => q.StartGameEnabled).Select(q => q.EditorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = built.Assigned.Where(a => a.Type == "QUST" && quests.Contains(a.EditorId)).Select(a => a.FormId).ToList();
        var b = new byte[4 * ids.Count];
        for (var i = 0; i < ids.Count; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4 * i), ids[i]);
        return b;
    }

    /// <summary>
    /// Where the game looks for a response's voice file: Sound\Voice\&lt;plugin&gt;\&lt;voice type&gt;\ and a name made of the quest's editor
    /// ID (first 10 letters), the topic's (first 15), the INFO's form ID (with 00 for the plugin's index) and the response number.
    /// Checked against a follower mod's shipped files (018AuriBos_018AFamiliarSon_004D65AE_1.wav). No extension.
    /// </summary>
    public static string VoicePath(string plugin, string voiceType, string questEditorId, string topicEditorId, uint infoFormId, int response) =>
        $@"sound\voice\{plugin}\{voiceType}\{Cut(questEditorId, 10)}_{Cut(topicEditorId, 15)}_{infoFormId & 0x00FFFFFF:X8}_{response}";

    static string Cut(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>FEAT-316: a DIAL (with its "infos") or DLBR record from CreatePlugin's JSON.</summary>
    static NewRecord ParseDialogue(string kind, System.Text.Json.Nodes.JsonObject o, string edid, uint? objectId, string where)
    {
        string? S(System.Text.Json.Nodes.JsonObject x, string k) => x[k]?.ToString();
        uint? Hex(string? h) => h == null ? null : Convert.ToUInt32(h.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? h[2..] : h, 16);
        if (kind == "DLBR")
            return new NewBranch
            {
                EditorId = edid, ObjectId = objectId, Quest = S(o, "quest") ?? throw new ArgumentException($"{where}: a branch needs its quest."),
                StartTopic = S(o, "startTopic") ?? throw new ArgumentException($"{where}: a branch needs its start topic."),
                Flags = (uint)(o["flags"] == null ? 1 : Number(o["flags"], where)),
            };
        var topic = new NewTopic
        {
            EditorId = edid, ObjectId = objectId, Quest = S(o, "quest") ?? throw new ArgumentException($"{where}: a topic needs its quest."),
            Branch = S(o, "branch"), Prompt = S(o, "prompt"), Priority = (float)(o["priority"] == null ? 50 : Number(o["priority"], where)),
            Category = (byte)Number(o["category"], where), Subtype = (ushort)Number(o["subtype"], where),
            SubtypeName = S(o, "subtypeName") ?? throw new ArgumentException($"{where}: a topic needs its subtype name (CUST, HELO, IDLE...)."),
            Flags = (byte)(o["flags"] == null ? 0 : Number(o["flags"], where)),
        };
        var i = 0;
        foreach (var node in o["infos"] as System.Text.Json.Nodes.JsonArray ?? [])
        {
            i++;
            if (node is not System.Text.Json.Nodes.JsonObject io) throw new ArgumentException($"{where}: response {i} isn't an object.");
            topic.Infos.Add(new NewInfo
            {
                EditorId = S(io, "key") ?? throw new ArgumentException($"{where}: response {i} needs a key."), ObjectId = Hex(S(io, "objectId")),
                Responses = (io["responses"] as System.Text.Json.Nodes.JsonArray ?? []).Select(r => r?.ToString() ?? "").ToList(),
                Flags = (ushort)(io["flags"] == null ? 0 : Number(io["flags"], where)),
                Capacity = io["capacity"] == null ? null : (int)Number(io["capacity"], where),
                Conditions = (io["conditions"] as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>().Select(c => new NewCondition(
                    (ushort)Number(c["function"], where), (float)Number(c["value"], where), S(c, "param"),
                    (byte)(c["operator"] == null ? 0 : Number(c["operator"], where)))).ToList(),
            });
        }
        return topic;
    }
}
