using System.Text.RegularExpressions;

namespace SkyrimMCP.Face;

/// <summary>
/// BUG-102: makes RaceMenu's exported head (CharGen.ExportHead) into a face file the game accepts on its own, without RaceMenu. Found
/// on Steam, 2026-11-22: (1) some shapes got the face's texture set; (2) a head part with a mesh but no shape in the file makes the game
/// ignore the whole file and build the head without its skin texture (KS Hairdos SMP names a mesh it doesn't contain); (3) physics bones
/// are renamed and all put at the origin, so loose hair bunches up; (4) a hair's physics marker is left out (BUG-107).
/// </summary>
public static partial class HeadRepair
{
    public sealed record Result(byte[] Bytes, List<string> Textures, List<string> StandIns, List<string> Bones, List<string> Problems);

    [GeneratedRegex(@"^hdtSSEPhysics_AutoRename_\w+?_[0-9A-Fa-f]{8} ")]
    private static partial Regex RenamedBone();

    /// <param name="parts">The character's head parts: editor ID and mesh path (null or empty when it has none).</param>
    /// <param name="readMesh">A mesh by its path, or null when no such file exists.</param>
    /// <param name="leftOut">Why a part with an installed mesh has no shape in the file (FEAT-310 passes its own reason).</param>
    public static Result Repair(byte[] mesh, IReadOnlyList<(string EditorId, string? Model)> parts, Func<string, byte[]?> readMesh,
        string leftOut = "RaceMenu didn't export it, so it won't be seen on this character")
    {
        var nif = NifDocument.Read(mesh);
        List<string> textures = [], standIns = [], bones = [], problems = [];
        var models = parts.Where(p => !string.IsNullOrEmpty(p.Model)).GroupBy(p => p.EditorId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Model!, StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<string, NifDocument?>(StringComparer.OrdinalIgnoreCase);
        NifDocument? Source(string model)
        {
            if (sources.TryGetValue(model, out var known)) return known;
            NifDocument? read = null;
            try { if (readMesh(model) is byte[] b) read = NifDocument.Read(b); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or IOException) { }
            return sources[model] = read;
        }
        var shapes = Enumerable.Range(0, nif.Blocks.Count).Where(nif.IsShape).ToList();

        // 1. Shapes given the face's textures take their own part's.
        var face = shapes.Select(s => nif.Lighting(s)).FirstOrDefault(l => l?.Type == 4);
        if (face is { } f)
        {
            var faceTextures = nif.Textures(f.TextureSet);
            foreach (var shape in shapes)
            {
                if (nif.Lighting(shape) is not { } light || light.Type == 4 || light.TextureSet == f.TextureSet) continue;
                if (!nif.Textures(light.TextureSet).SequenceEqual(faceTextures)) continue;
                var name = nif.Name(shape);
                var source = models.TryGetValue(name, out var model) ? Source(model) : null;
                var theirs = source == null ? [] : Enumerable.Range(0, source.Blocks.Count).Where(source.IsShape).Select(s => source.Lighting(s)).OfType<(int Shader, int TextureSet, uint Type)>().ToList();
                if (theirs.Count == 0) { problems.Add($"{name}: has the face's textures and its own weren't found"); continue; }
                var from = theirs.Any(t => t.Type == light.Type) ? theirs.First(t => t.Type == light.Type) : theirs[0];
                nif.SetTextures(light.TextureSet, source!.Textures(from.TextureSet));
                textures.Add(name);
            }
        }

        // 2. An empty, invisible shape for each part the export left out.
        var present = shapes.Select(nif.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var faceNode = Enumerable.Range(0, nif.Blocks.Count).FirstOrDefault(i => nif.IsNode(i) && nif.Name(i) == "BSFaceGenNiNodeSkinned", -1);
        // SMP-310: copied from a part that is drawn (the mouth, eyes or brows), never from a physics shape: a stand-in copied from KS hair's
        // VirtualGround was a second ground plane skinned to the skeleton's root.
        var smallest = shapes.Where(s => nif.TypeOf(nif.Int(s, nif.SkinAt(s))) is "NiSkinInstance" or "BSDismemberSkinInstance")
            .OrderBy(s => nif.Lighting(s) == null ? 1 : 0).ThenBy(s => nif.Blocks[s].Length).FirstOrDefault(-1);
        foreach (var (editorId, model) in models)
        {
            if (present.Contains(editorId)) continue;
            if (faceNode < 0 || smallest < 0) { problems.Add($"{editorId}: not in the exported head and no shape to stand in for it"); continue; }
            StandIn(nif, faceNode, smallest, editorId);
            standIns.Add(editorId);
            problems.Add(Source(model) == null
                ? $"{editorId}: its mesh ({model}) isn't installed, so it shows nothing in any face"
                : $"{editorId}: {leftOut}");
        }

        // 3. Physics markers: a hair's mesh names its physics file in an "HDT Skinned Mesh Physics Object" string on its root, and the
        //    export leaves it out, so FSMP gave a clone's KS hair no physics (BUG-107, GOG 2026-11-23). Copied onto the face file's root
        //    block (its BSFadeNode): for an NPC with a face file FSMP loads that file and reads the string from the root only (FSMP
        //    ActorManager::Skeleton::processGeometry, scanBBP on the loaded root). On BSFaceGenNiNodeSkinned it was never found.
        const int root = 0;
        var have = nif.ExtraData(root).Select(nif.StringExtraData).OfType<(string Name, string Text)>().ToHashSet();
        foreach (var (editorId, model) in models)
        {
            if (Source(model) is not { } source) continue;
            for (var i = 0; i < source.Blocks.Count; i++)
            {
                if (source.StringExtraData(i) is not { } marker || !marker.Name.StartsWith("HDT", StringComparison.OrdinalIgnoreCase)) continue;
                if (!have.Add(marker)) continue;
                nif.AddExtraData(root, nif.AddStringExtraData(marker.Name, marker.Text));
                bones.Add($"{editorId}: physics {marker.Text}");
            }
        }

        // 4. Physics bones: their own names, at rest where their part's mesh has them relative to the head.
        var taken = nif.Strings.ToHashSet();
        for (var i = 0; i < nif.Blocks.Count; i++)
        {
            if (!nif.IsNode(i)) continue;
            var name = nif.Name(i);
            var own = RenamedBone().Replace(name, "");
            if (own == name) continue;
            if (!taken.Add(own)) { problems.Add($"{name}: another bone is already called {own}"); continue; }
            nif.SetInt(i, 0, nif.AddString(own));
            bones.Add(own);
            foreach (var model in models.Values.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Source(model) is not { } source || RelativeToHead(source, own) is not { } rest) continue;
                nif.SetTransform(i, rest.Translation, rest.Rotation);
                break;
            }
        }
        // 5. Physics bones no vertex uses, such as the fixed bone a hair chain hangs from ("Honey Back 1"): the export leaves them out,
        //    and FSMP, building the physics from the face file, found no anchor, so the hair fell to the floor (BUG-109, GOG
        //    2026-11-23). Every node a part's mesh has below the head that isn't the skeleton's is added beside the others, at its
        //    place relative to the head (FSMP moves the root's nodes under the head).
        var inFile = Enumerable.Range(0, nif.Blocks.Count).Where(nif.IsNode).Select(nif.Name).ToHashSet();
        var template = Enumerable.Range(1, nif.Blocks.Count - 1).FirstOrDefault(i => nif.TypeOf(i) == "NiNode" && !nif.Name(i).StartsWith("NPC ") &&
            nif.Name(i) != "BSFaceGenNiNodeSkinned" && !nif.Children(i).Any() && !nif.ExtraData(i).Any(), -1);   // a bare bone to copy
        if (template >= 0)
            foreach (var model in models.Values.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Source(model) is not { } source) continue;
                for (var k = 0; k < source.Blocks.Count; k++)
                {
                    if (!source.IsNode(k) || source.Name(k) is var own && (own.StartsWith("NPC ") || inFile.Contains(own))) continue;
                    if (RelativeToHead(source, own) is not { } rest || rest.Translation.All(v => v == 0) && own == "NPC Head [Head]") continue;
                    var bone = nif.Add(nif.BlockTypes[template], (byte[])nif.Blocks[template].Clone());
                    nif.SetInt(bone, 0, nif.AddString(own));
                    nif.SetTransform(bone, rest.Translation, rest.Rotation);
                    nif.AddChild(0, bone, faceNode);   // before the face node: it must stay the root's last child, or the game rejects the file
                    inFile.Add(own);
                    bones.Add($"{own} (added: no vertex uses it)");
                }
            }

        var untouched = textures.Count + standIns.Count + bones.Count == 0;
        return new Result(untouched ? mesh : nif.ToBytes(), textures, standIns, bones, problems);
    }

    private static void StandIn(NifDocument nif, int faceNode, int from, string name)
    {
        var skin = nif.Int(from, nif.SkinAt(from));
        var (data, partition) = (nif.Int(skin, 0), nif.Int(skin, 4));
        int Copy(int block) => nif.Add(nif.BlockTypes[block], (byte[])nif.Blocks[block].Clone());
        var shape = Copy(from);
        var skinCopy = Copy(skin);
        if (data >= 0) nif.SetInt(skinCopy, 0, Copy(data));
        if (partition >= 0) nif.SetInt(skinCopy, 4, Copy(partition));
        nif.SetInt(shape, 0, nif.AddString(name));
        nif.SetInt(shape, nif.SkinAt(shape), skinCopy);
        nif.SetInt(shape, nif.ShaderAt(shape), -1);   // nothing to draw with: invisible
        nif.SetInt(shape, nif.AlphaAt(shape), -1);
        // SMP-310: physics finds a stand-in by its name too (KS hair's VirtualHairCollision_2 is in the hair's physics settings), so it
        // must not collide with anything: every vertex on one point, so its triangles have no area.
        var partitionCopy = nif.Int(skinCopy, 4);
        if (FaceBlend.Dynamic(nif, shape) is { } d)
        {
            var b = nif.Blocks[shape];
            for (var v = 1; v < d.Count; v++) Buffer.BlockCopy(b, d.At, b, d.At + 16 * v, 12);
        }
        if (partitionCopy >= 0 && nif.TypeOf(partitionCopy) == "NiSkinPartition")
        {
            var p = nif.Blocks[partitionCopy];
            var (size, stride) = (BitConverter.ToInt32(p, 4), BitConverter.ToInt32(p, 8));
            if (stride >= 12 && 20 + size <= p.Length)
                for (var v = 1; v < size / stride; v++) Buffer.BlockCopy(p, 20, p, 20 + stride * v, 12);
        }
        nif.AddChild(faceNode, shape);
    }

    internal static (float[] Translation, float[] Rotation)? RelativeToHead(NifDocument nif, string bone)
    {
        var parent = new Dictionary<int, int>();
        var node = -1;
        for (var i = 0; i < nif.Blocks.Count; i++)
        {
            if (!nif.IsNode(i)) continue;
            if (nif.Name(i) == bone) node = i;
            foreach (var c in nif.Children(i)) parent[c] = i;
        }
        if (node < 0) return null;
        float[] t = [0, 0, 0], r = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        for (var steps = 0; steps < 64; steps++)
        {
            if (nif.Name(node) == "NPC Head [Head]") return (t, r);
            var (nt, nr) = nif.Transform(node);
            t = Enumerable.Range(0, 3).Select(a => nt[a] + nr[3 * a] * t[0] + nr[3 * a + 1] * t[1] + nr[3 * a + 2] * t[2]).ToArray();
            r = Enumerable.Range(0, 9).Select(k => nr[3 * (k / 3)] * r[k % 3] + nr[3 * (k / 3) + 1] * r[3 + k % 3] + nr[3 * (k / 3) + 2] * r[6 + k % 3]).ToArray();
            if (!parent.TryGetValue(node, out node)) return null;
        }
        return null;
    }
}
