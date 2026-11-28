using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using SkyrimMCP.Tools;

namespace SkyrimMCP;

/// <summary>
/// `dotnet SkyrimMCP.dll --self-check`: checks of pure functions that need no game (FEAT-298 token estimates and tool sets,
/// FEAT-312 question cards and the form request). Prints PASS/FAIL lines; exit code 1 when one fails. Runs on Linux too.
/// </summary>
internal static class SelfCheck
{
    private static int _failed;

    private static void Check(string what, bool ok, string detail = "")
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what + (ok ? "" : $"  [{detail}]"));
        if (!ok) _failed++;
    }

    public static int Run()
    {
        // Token estimates: a word is about a token per 4 letters; punctuation and digits cost more; long whitespace runs count.
        var prose = TokenCare.EstimateTokens("The family story is forgotten. Call again to start it.");
        Check("prose estimate is about one token per word", prose is >= 10 and <= 16, prose.ToString());
        var json = TokenCare.EstimateTokens("{\"totalItems\":120,\"totalWeight\":341.5,\"byType\":{\"weapon\":12,\"armor\":30}}");
        Check("JSON estimate counts punctuation", json is >= 22 and <= 40, json.ToString());
        Check("empty text is 0 tokens", TokenCare.EstimateTokens("") == 0 && TokenCare.EstimateTokens(null) == 0);
        var indented = TokenCare.EstimateTokens("{\n    \"a\": 1\n}");
        Check("line breaks and indentation count", indented > TokenCare.EstimateTokens("{\"a\":1}"), indented.ToString());

        // Picture sizes from PNG and JPEG headers, and Claude's token count for them.
        var png = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }.CopyTo(png, 0);
        png[18] = 0x06; png[19] = 0x20;   // width 1568
        png[22] = 0x03; png[23] = 0x72;   // height 882
        Check("PNG size read", TokenCare.ImageSize(Convert.ToBase64String(png)) == (1568, 882), TokenCare.ImageSize(Convert.ToBase64String(png))?.ToString() ?? "null");
        var pngTokens = TokenCare.EstimateImageTokens(Convert.ToBase64String(png));
        Check("1568x882 picture is about 1,500 tokens", pngTokens is > 1300 and < 1700, pngTokens.ToString());
        // FFD8, an APP0 segment (length 16), then SOF0: length 17, precision 8, height 600, width 800.
        var jpeg = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        jpeg.AddRange(new byte[14]);
        jpeg.AddRange(new byte[] { 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x02, 0x58, 0x03, 0x20, 0x03, 0x01, 0x22, 0x00 });
        jpeg.AddRange(new byte[16]);
        Check("JPEG size read", TokenCare.ImageSize(Convert.ToBase64String(jpeg.ToArray())) == (800, 600),
            TokenCare.ImageSize(Convert.ToBase64String(jpeg.ToArray()))?.ToString() ?? "null");
        Check("unknown picture counts as full size", TokenCare.EstimateImageTokens("bm90IGFuIGltYWdl") == 1600);

        // Tool sets.
        string[] all = ["check_connection", "wait_for_skyrim", "get_token_use", "get_held_reply", "get_sky_link_settings", "set_sky_link_setting",
            "get_inventory", "teleport", "spawn_npc", "family_story", "get_crash_log"];
        Check("'full' keeps everything", ToolProfiles.Resolve("full", all, out _) == null);
        var core = ToolProfiles.Resolve("core", all, out var u1);
        Check("'core' keeps core and always-on tools", core != null && core.Contains("get_inventory") && core.Contains("get_token_use") && !core.Contains("spawn_npc") && u1.Count == 0,
            string.Join(",", core ?? []));
        var mixed = ToolProfiles.Resolve("core, character, -teleport, GetCrashLog, nonsense", all, out var u2);
        Check("groups, single tools and '-name'", mixed != null && mixed.Contains("spawn_npc") && mixed.Contains("family_story") && !mixed.Contains("teleport")
            && mixed.Contains("get_crash_log") && u2.SequenceEqual(["nonsense"]), string.Join(",", mixed ?? []) + " unknown " + string.Join(",", u2));
        var noCheck = ToolProfiles.Resolve("core,-check_connection", all, out _);
        Check("always-on tools can't be removed", noCheck != null && noCheck.Contains("check_connection"));
        Check("PascalCase names map to the SDK's", ToolProfiles.Normal("GetNearbyNPCs") == "get_nearby_np_cs" && ToolProfiles.Normal("get_inventory") == "get_inventory");

        // Question cards and the form request (FEAT-312).
        var set = CharacterChoices.Ask("Lydia", null, null, null, "Nothing was spawned.", attractionMods: ["ORomance"], homeOptions: ["here (stays where it stands)", "Breezehome"]);
        var reply = JsonNode.Parse(JsonSerializer.Serialize(set!.ToReply(), TokenCare.Json))!;
        var questions = reply["questions"]!.AsArray();
        Check("follower, marryable, home, attraction asked", string.Join(",", questions.Select(q => q!["parameter"]!.ToString())) == "follower,marryable,home,attraction",
            reply.ToJsonString());
        Check("options carry a label and the value to pass", questions[0]!["options"]![0]!["value"]!.GetValue<bool>() && questions[0]!["options"]![0]!["label"]!.ToString() == "Yes, a follower");
        Check("'here' option passes 'here'", questions[2]!["options"]![0]!["value"]!.ToString() == "here");
        Check("howToAsk is in the reply", reply["howToAsk"]?.ToString().Contains("question card") == true);
        var request = JsonNode.Parse(JsonSerializer.Serialize(PlayerQuestions.BuildRequest("msg", set.Questions), McpJsonUtilities.DefaultOptions))!;
        var follower = request["requestedSchema"]?["properties"]?["follower"];
        Check("form: an enum per question with labels", follower?["type"]?.ToString() == "string" && follower["enum"]?.ToJsonString() == "[\"true\",\"false\"]"
            && follower["enumNames"]?[0]?.ToString() == "Yes, a follower", request.ToJsonString());
        Check("form: every question required", request["requestedSchema"]?["required"]?.AsArray().Count == 4, request.ToJsonString());
        Check("no form without a client that has forms", !PlayerQuestions.ClientHasForms(null));

        Console.WriteLine(_failed == 0 ? "all passed" : $"{_failed} failed");
        return _failed == 0 ? 0 : 1;
    }
}
