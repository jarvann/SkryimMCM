using System.Text.Json;

namespace SkyrimMCP.Face;

/// <summary>
/// FEAT-310: a check of the face file tools that runs without the game (from WSL too):
///   dotnet SkyrimMCP.dll --face-check FACE.nif [--meshes DIR] [--face-model MODEL] [--hair #RRGGBB] [--out FILE]
///       [--swap OLD_EDITOR_ID NEW_EDITOR_ID NEW_MODEL TYPE [--old-model MODEL] [--extra EDITOR_ID MODEL]... [--remove EDITOR_ID]...
///        [--model EDITOR_ID MODEL]... [--textures T0;T1;...]]
/// It reads the face file and writes it back (must be byte for byte), writes it again with only the blocks in use (CompactCheck), runs
/// SkyLink's structure checks, and with --swap replaces one head part (and gives the new one its extra parts) the way SetHeadPart does
/// on a slot character, then checks the result. MODEL paths are relative to meshes\ and are found under DIR\meshes (case ignored), as
/// scripts/bsa-extract.py writes them. Prints JSON; exit code 1 when a check fails.
/// </summary>
public static class FaceCheck
{
    public static int Run(string[] args)
    {
        var report = new Dictionary<string, object?>();
        var failed = false;
        try
        {
            var path = args[1];
            string? Option(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
            var meshRoot = Option("--meshes");
            byte[]? ReadMesh(string model)
            {
                if (meshRoot == null) return null;
                var file = FindInsensitive(Path.Combine(meshRoot, "meshes"), model.Replace('\\', '/').TrimStart('/'));
                return file == null ? null : File.ReadAllBytes(file);
            }

            var bytes = File.ReadAllBytes(path);
            var nif = NifDocument.Read(bytes);
            var again = nif.ToBytes();
            report["file"] = Path.GetFileName(path);
            report["blocks"] = nif.Blocks.Count;
            report["shapes"] = FaceParts.ShapeNames(nif);
            report["roundTrip"] = again.AsSpan().SequenceEqual(bytes) ? "byte for byte" : "DIFFERENT";
            failed |= !again.AsSpan().SequenceEqual(bytes);
            var problems = NifLayout.Validate(nif, faceFile: true);
            report["problems"] = problems;
            failed |= problems.Count > 0;

            var notes = new List<string>();
            var compact = NifCopier.Compact(nif, notes);
            var compactBytes = compact.ToBytes();
            report["compact"] = new
            {
                blocks = compact.Blocks.Count,
                same = compactBytes.AsSpan().SequenceEqual(bytes) ? "byte for byte" : $"rewritten ({nif.Blocks.Count - compact.Blocks.Count} unused blocks left out)",
                shapesKept = FaceParts.ShapeNames(compact).SequenceEqual(FaceParts.ShapeNames(nif)),
                positionsKept = SamePositions(nif, compact),
                problems = NifLayout.Validate(compact, faceFile: true),
                notes,
            };
            failed |= NifLayout.Validate(compact, faceFile: true).Count > 0 || !SamePositions(nif, compact);

            var swap = Array.IndexOf(args, "--swap");
            if (swap >= 0)
            {
                var (oldId, newId, newModel, type) = (args[swap + 1], args[swap + 2], args[swap + 3], args[swap + 4]);
                var textures = Option("--textures")?.Split(';');
                var extras = new List<FaceParts.Part>();
                for (var i = 0; i < args.Length - 2; i++)
                    if (args[i] == "--extra") extras.Add(new FaceParts.Part(args[i + 1], args[i + 2], type, null, true));
                var faceModel = Option("--face-model");
                var headName = FaceBlend.Head(nif, out var head) != null ? nif.Name(head) : null;
                // --model EDITOR_ID MODEL: an existing part's mesh (without it the old parts' physics markers and bones are left alone).
                var models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < args.Length - 2; i++) if (args[i] == "--model") models[args[i + 1]] = args[i + 2];
                var final = FaceParts.ShapeNames(nif).Where(n => !n.Equals(oldId, StringComparison.OrdinalIgnoreCase))
                    .Select(n => new FaceParts.Part(n, n == headName ? faceModel : models.GetValueOrDefault(n), n == headName ? "face" : "other", null, false))
                    .Append(new FaceParts.Part(newId, newModel, type, textures, false)).Concat(extras)
                    .GroupBy(p => p.EditorId, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).ToList();   // a part named twice: as given last
                // The old part's extras go too: those not wanted any more are the ones the check names with --remove.
                for (var i = 0; i < args.Length - 1; i++)
                    if (args[i] == "--remove") final.RemoveAll(p => p.EditorId.Equals(args[i + 1], StringComparison.OrdinalIgnoreCase));
                var follows = new Dictionary<string, FaceParts.Follow>(StringComparer.OrdinalIgnoreCase) { [newId] = new(oldId, Option("--old-model")) };
                // --recopy: the part is already there and its shapes are copied again (SetHeadPart's repair for a part it already has).
                var recopy = Array.IndexOf(args, "--recopy") >= 0 ? extras.Select(e => e.EditorId).Append(newId).ToList() : null;
                var outcome = FaceParts.Rebuild(bytes, final, follows, Option("--hair"), ReadMesh, recopy);
                var rebuilt = NifDocument.Read(outcome.Bytes);
                var names = FaceParts.ShapeNames(rebuilt);
                var newShape = FaceParts.FaceNode(rebuilt) is int fn ? rebuilt.Children(fn).FirstOrDefault(s => rebuilt.Name(s) == newId, -1) : -1;
                object? newInfo = null;
                if (newShape >= 0)
                {
                    var skin = rebuilt.Int(newShape, rebuilt.SkinAt(newShape));
                    var light = rebuilt.Lighting(newShape);
                    var tint = light is { Type: 6 } l ? rebuilt.Blocks[l.Shader][^12..] : null;
                    newInfo = new
                    {
                        type = rebuilt.TypeOf(newShape),
                        vertices = FaceBlend.Dynamic(rebuilt, newShape)?.Count,
                        skinRootIsFaceNode = rebuilt.Int(skin, 8) == FaceParts.FaceNode(rebuilt),
                        bones = Enumerable.Range(0, rebuilt.Int(skin, 12)).Select(k => rebuilt.Name(rebuilt.Int(skin, 16 + 4 * k))).ToList(),
                        textures = light is { } lt ? rebuilt.Textures(lt.TextureSet) : null,
                        hairTint = tint == null ? null : string.Join(",", Enumerable.Range(0, 3).Select(i => BitConverter.ToSingle(tint, 4 * i).ToString("0.###"))),
                        finite = FaceBlend.Read(rebuilt, newShape)?.All(v => float.IsFinite(v.X + v.Y + v.Z)),
                    };
                }
                var swapProblems = NifLayout.Validate(rebuilt, faceFile: true);
                if (!names.Contains(newId) || (oldId != newId && names.Contains(oldId, StringComparer.OrdinalIgnoreCase))) swapProblems.Add("the shapes aren't the ones asked for");
                var physics = PhysicsChecks(rebuilt, final.Where(p => outcome.Added.Contains(p.EditorId) || outcome.Repair.StandIns.Contains(p.EditorId)).ToList(), ReadMesh, outcome.Repair.StandIns);
                swapProblems.AddRange(physics.Problems);
                failed |= swapProblems.Count > 0;
                report["swap"] = new
                {
                    shapes = names, blocks = rebuilt.Blocks.Count, size = outcome.Bytes.Length, outcome.Added, outcome.Removed, outcome.Fit, outcome.Notes,
                    repairs = new { outcome.Repair.StandIns, outcome.Repair.Bones, outcome.Repair.Problems }, newShape = newInfo,
                    physics = physics.Checked, problems = swapProblems,
                };
                if (Option("--out") is string outPath) File.WriteAllBytes(outPath, outcome.Bytes);
            }
        }
        catch (Exception ex)
        {
            report["error"] = $"{ex.GetType().Name}: {ex.Message}";
            failed = true;
        }
        report["result"] = failed ? "FAILED" : "passed";
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return failed ? 1 : 0;
    }

    /// <summary>
    /// SMP-310: what a hair with physics needs from the face file, checked against the part's own mesh: each physics bone under the
    /// same parent at the same local place as in the mesh (the chain from the head, as the game builds it from the mesh), each physics
    /// shape (nothing to draw) with the mesh's own vertices, and each stand-in collapsed to one point so it collides with nothing.
    /// </summary>
    private static (List<string> Checked, List<string> Problems) PhysicsChecks(NifDocument nif, List<FaceParts.Part> parts, Func<string, byte[]?> readMesh, List<string> standIns)
    {
        List<string> done = [], problems = [];
        var parentOf = new Dictionary<int, int>();
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var b = 0; b < nif.Blocks.Count; b++)
            if (nif.IsNode(b)) { byName.TryAdd(nif.Name(b), b); foreach (var c in nif.Children(b)) parentOf[c] = b; }
        var faceNode = FaceParts.FaceNode(nif);
        foreach (var part in parts)
        {
            var shape = faceNode is int fn ? nif.Children(fn).FirstOrDefault(s => nif.Name(s) == part.EditorId, -1) : -1;
            if (standIns.Contains(part.EditorId))
            {
                var points = shape >= 0 ? FaceBlend.Read(nif, shape) : null;
                if (points == null || points.Distinct().Count() > 1) problems.Add($"{part.EditorId}: the stand-in isn't collapsed to one point");
                else done.Add($"{part.EditorId}: stand-in, {points.Length} vertices on one point");
                continue;
            }
            if (part.Model == null || readMesh(part.Model) is not byte[] bytes) continue;
            var mesh = NifDocument.Read(bytes);
            var meshParent = new Dictionary<int, int>();
            for (var b = 0; b < mesh.Blocks.Count; b++) if (mesh.IsNode(b)) foreach (var c in mesh.Children(b)) meshParent[c] = b;
            var bones = 0;
            for (var b = 0; b < mesh.Blocks.Count; b++)
            {
                if (!mesh.IsNode(b) || mesh.Name(b) is not { Length: > 0 } name || name == "NPC" || name.StartsWith("NPC ", StringComparison.Ordinal) || !meshParent.ContainsKey(b)) continue;
                if (!meshParent.TryGetValue(b, out var mp) || mesh.Name(mp) is var wantParent && wantParent == "") continue;
                bones++;
                if (!byName.TryGetValue(name, out var node)) { problems.Add($"{part.EditorId}: physics bone {name} is missing"); continue; }
                var parent = parentOf.TryGetValue(node, out var p) ? nif.Name(p) : "(none)";
                if (parent != wantParent) problems.Add($"{part.EditorId}: {name} is under {parent}, the mesh has it under {wantParent}");
                var (t, _) = nif.Transform(node);
                var (mt, _) = mesh.Transform(b);
                if (t.Zip(mt).Any(x => Math.Abs(x.First - x.Second) > 1e-4)) problems.Add($"{part.EditorId}: {name} isn't where the mesh has it");
            }
            if (bones > 0) done.Add($"{part.EditorId}: {bones} physics bones placed as in its mesh");
            if (shape >= 0 && nif.Int(shape, nif.ShaderAt(shape)) < 0)
            {
                var mine = FaceBlend.Read(nif, shape);
                var theirs = FaceBlend.FirstShape(mesh);
                if (mine == null || theirs == null || !mine.SequenceEqual(theirs)) problems.Add($"{part.EditorId}: the physics shape's vertices differ from its mesh");
                else done.Add($"{part.EditorId}: physics shape with its mesh's {mine.Length} vertices");
            }
        }
        return (done, problems);
    }

    private static bool SamePositions(NifDocument a, NifDocument b)
    {
        var pa = Positions(a);
        var pb = Positions(b);
        return pa.Count == pb.Count && pa.All(kv => pb.TryGetValue(kv.Key, out var v) && v.SequenceEqual(kv.Value));
    }

    private static Dictionary<string, System.Numerics.Vector3[]> Positions(NifDocument nif) =>
        FaceParts.FaceNode(nif) is int node
            ? nif.Children(node).Where(nif.IsShape).Select(s => (nif.Name(s), FaceBlend.Read(nif, s) ?? [])).GroupBy(p => p.Item1).ToDictionary(g => g.Key, g => g.First().Item2)
            : [];

    private static string? FindInsensitive(string root, string relative)
    {
        var dir = root;
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (!Directory.Exists(dir)) return null;
            var last = i == parts.Length - 1;
            var match = (last ? Directory.EnumerateFiles(dir) : Directory.EnumerateDirectories(dir))
                .FirstOrDefault(p => Path.GetFileName(p).Equals(parts[i], StringComparison.OrdinalIgnoreCase));
            if (match == null) return null;
            dir = match;
        }
        return dir;
    }
}
