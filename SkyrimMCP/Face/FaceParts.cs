using System.Numerics;

namespace SkyrimMCP.Face;

/// <summary>
/// FEAT-310: rebuilds a slot character's face file (FaceGeom NIF) after its head parts change. The face file holds one shape per head
/// part, named by the part's editor ID, and the game uses the file only while the record's parts match it (docs/1.6-plan.md, "Slot faces
/// on Steam"). So the shapes of parts that left are taken out and those of new parts are copied in from their own meshes (loose or in a
/// BSA), with the part record's textures and the character's hair colour. The face shape, its skin texture (tint) and every other part
/// stay as they are.
///
/// A face file has each part bent to the face's sculpt. A new part is fitted the same way where it can be: when it has the same vertices
/// as the part it replaces (eyes and brows often share a mesh), it takes that part's exact offsets; otherwise it moves with the skin under
/// it (the face file's head against the plain head mesh), as FaceBlend moves eyes and brows with a family face.
/// </summary>
public static class FaceParts
{
    /// <summary>A head part as the face file needs it. Textures: the part record's texture set (8 paths), null when it has none.</summary>
    public sealed record Part(string EditorId, string? Model, string Type, IReadOnlyList<string>? Textures, bool Extra);

    /// <summary>Which old part a new one takes the place of, so it can follow that part's fit.</summary>
    public sealed record Follow(string OldEditorId, string? OldModel);

    public sealed record Outcome(byte[] Bytes, List<string> Added, List<string> Removed, List<string> Fit, List<string> Notes, HeadRepair.Result Repair);

    private static readonly string[] StandInTypes = ["NiSkinInstance", "BSDismemberSkinInstance"];

    /// <param name="face">The character's current face file.</param>
    /// <param name="final">Every head part the character has after the change, extra parts included.</param>
    /// <param name="follows">New part editor ID to the old part it replaces.</param>
    /// <param name="hairColour">#RRGGBB, written into the hair-tinted shapes (hair, brows, beard), or null to leave them.</param>
    /// <param name="readMesh">A mesh by its path under meshes\, or null when it isn't installed.</param>
    /// <exception cref="FacePartException">When the file can't be rebuilt safely; nothing should be changed then.</exception>
    /// <param name="recopy">Parts whose shapes are copied again from their meshes though the file has them (a repair).</param>
    public static Outcome Rebuild(byte[] face, IReadOnlyList<Part> final, IReadOnlyDictionary<string, Follow> follows, string? hairColour,
        Func<string, byte[]?> readMesh, IReadOnlyCollection<string>? recopy = null)
    {
        NifDocument nif;
        try { nif = NifDocument.Read(face); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException) { throw new FacePartException("the face file can't be read: " + ex.Message); }
        var faceNode = FaceNode(nif) ?? throw new FacePartException("the face file has no BSFaceGenNiNodeSkinned node as the root's last child");
        List<string> added = [], removed = [], fit = [], notes = [];

        var meshes = new Dictionary<string, NifDocument?>(StringComparer.OrdinalIgnoreCase);
        NifDocument? Mesh(string? model)
        {
            if (string.IsNullOrEmpty(model)) return null;
            if (meshes.TryGetValue(model, out var known)) return known;
            NifDocument? doc = null;
            try { if (readMesh(model) is byte[] b) doc = NifDocument.Read(b); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or IOException) { notes.Add($"{model} can't be read: {ex.Message}"); }
            return meshes[model] = doc;
        }

        // Where every part sits now, before anything is taken out: an old part's offsets and the face's sculpt guide the new ones.
        var before = new Dictionary<string, Vector3[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var shape in nif.Children(faceNode).Where(nif.IsShape))
            if (FaceBlend.Read(nif, shape) is { Length: > 0 } points) before.TryAdd(nif.Name(shape), points);
        var facePart = final.FirstOrDefault(p => p.Type == "face");
        Vector3[]? faceBaked = FaceBlend.Head(nif, out var headShape) is { } h ? h : null;
        Vector3[]? facePlain = Mesh(facePart?.Model) is { } plainDoc ? FaceBlend.FirstShape(plainDoc) : null;
        Vector3[]? sculpt = faceBaked != null && facePlain?.Length == faceBaked.Length ? faceBaked.Zip(facePlain, (a, b) => a - b).ToArray() : null;
        if (headShape >= 0 && facePart != null && !nif.Name(headShape).Equals(facePart.EditorId, StringComparison.OrdinalIgnoreCase))
            notes.Add($"the face shape is called {nif.Name(headShape)}, not {facePart.EditorId}");

        // 1. Parts that left.
        var wanted = final.Select(p => p.EditorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var again = (recopy ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var shape in nif.Children(faceNode).ToList())
        {
            if (!nif.IsShape(shape) || (wanted.Contains(nif.Name(shape)) && !again.Contains(nif.Name(shape)))) continue;
            if (shape == headShape) throw new FacePartException("the face shape itself would have to go");
            nif.RemoveChild(faceNode, shape);
            if (!again.Contains(nif.Name(shape))) removed.Add(nif.Name(shape));
        }

        // 2. New parts, from their meshes.
        var present = nif.Children(faceNode).Where(nif.IsShape).Select(nif.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var part in final.Where(p => !present.Contains(p.EditorId) && !string.IsNullOrEmpty(p.Model)))
        {
            var source = Mesh(part.Model);
            if (source == null)
            {
                // An extra part whose mesh isn't installed (KS Hairdos SMP names a collision mesh it doesn't ship) still needs a shape in the
                // file: HeadRepair puts an invisible one in below. The part itself must have its mesh.
                if (part.Extra) continue;
                throw new FacePartException($"the mesh of {part.EditorId} ({part.Model}) isn't installed, loose or in an archive");
            }
            var shapes = Enumerable.Range(0, source.Blocks.Count).Where(source.IsShape).ToList();
            if (shapes.Count != 1)
                throw new FacePartException($"{part.EditorId}'s mesh has {shapes.Count} shapes; a face file holds exactly one per head part, so it can't be put in one safely");
            // A hair's physics collision part (VirtualHairCollision: no vertices, nothing to draw) gets the invisible stand-in RaceMenu's
            // exported heads needed too, which kept KS hair physics working (GOG, 2026-11-23).
            if (Vertices(source, shapes[0]) == 0 && source.Int(shapes[0], source.ShaderAt(shapes[0])) < 0) continue;
            var copied = CopyShape(source, shapes[0], nif, faceNode, part, notes);
            added.Add(part.EditorId);
            if (FitPart(nif, copied, part, follows, before, Mesh, facePlain, sculpt) is string how) fit.Add($"{part.EditorId}: {how}");
        }

        // 3. Physics markers no part uses any more ("HDT Skinned Mesh Physics Object" on the root): FSMP would build the old hair's physics.
        //    Only when every remaining part's mesh could be read: a marker of a part whose mesh wasn't found stays.
        var allRead = final.All(p => Mesh(p.Model) != null);
        var markers = final.Select(p => Mesh(p.Model)).OfType<NifDocument>()
            .SelectMany(d => Enumerable.Range(0, d.Blocks.Count).Select(d.StringExtraData).OfType<(string Name, string Text)>())
            .Where(m => m.Name.StartsWith("HDT", StringComparison.OrdinalIgnoreCase)).ToHashSet();
        var root = nif.Roots()[0];
        foreach (var data in nif.ExtraData(root).ToList())
            if (allRead && nif.StringExtraData(data) is { } m && m.Name.StartsWith("HDT", StringComparison.OrdinalIgnoreCase) && !markers.Contains(m))
            {
                nif.RemoveExtraData(root, data);
                notes.Add($"removed the physics settings {m.Text} (no part uses them now)");
            }

        // 4. Bones only the old parts used (physics chains): the root's nodes no skin points at and no remaining part's mesh has, apart
        //    from the skeleton's. A hair's fixed anchor bone stays (no vertex uses it, but its mesh has it: BUG-109).
        var used = Enumerable.Range(0, nif.Blocks.Count).Where(b => StandInTypes.Contains(nif.TypeOf(b)) && Reachable(nif, faceNode, b))
            .SelectMany(s => Enumerable.Range(0, nif.Int(s, 12)).Select(k => nif.Int(s, 16 + 4 * k))).ToHashSet();
        var meshBones = final.Select(p => Mesh(p.Model)).OfType<NifDocument>()
            .SelectMany(d => Enumerable.Range(0, d.Blocks.Count).Where(d.IsNode).Select(d.Name)).ToHashSet(StringComparer.Ordinal);
        // Wherever they sit (a chain under the head goes from its end up), until none is left.
        for (var removedOne = allRead; removedOne;)
        {
            removedOne = false;
            for (var b = 0; b < nif.Blocks.Count; b++)
            {
                if (b == root || b == faceNode || !nif.IsNode(b) || used.Contains(b) || meshBones.Contains(nif.Name(b)) ||
                    nif.Name(b).StartsWith("NPC ", StringComparison.Ordinal) || nif.Children(b).Any() || ParentOf(nif, b) is not int parent) continue;
                nif.RemoveChild(parent, b);
                removedOne = true;
            }
        }

        // 5. Written again with only what's still used, then the repairs every slot face gets (stand-ins, physics bones and markers).
        var compact = NifCopier.Compact(nif, notes);
        var bytes = compact.ToBytes();
        if (hairColour is { Length: 7 } && hairColour[0] == '#')
        {
            try { bytes = FaceBlend.HairColour(bytes, Convert.ToByte(hairColour[1..3], 16), Convert.ToByte(hairColour[3..5], 16), Convert.ToByte(hairColour[5..7], 16)); }
            catch (FormatException) { notes.Add($"the hair colour {hairColour} isn't #RRGGBB; the new hair keeps its mesh's tint"); }
        }
        var repair = HeadRepair.Repair(bytes, final.Select(p => (p.EditorId, p.Model)).ToList(), readMesh,
            leftOut: "nothing to draw (a physics collision part), so an invisible stand-in holds its place");
        var problems = NifLayout.Validate(NifDocument.Read(repair.Bytes), faceFile: true);
        if (problems.Count > 0) throw new FacePartException("the rebuilt face file didn't pass SkyLink's checks: " + string.Join("; ", problems.Take(5)));
        return new Outcome(repair.Bytes, added, removed, fit, notes, repair);
    }

    /// <summary>The BSFaceGenNiNodeSkinned node, when it is the root's last child (the game refuses the file otherwise).</summary>
    public static int? FaceNode(NifDocument nif)
    {
        var roots = nif.Roots();
        if (roots.Count == 0 || !nif.IsNode(roots[0])) return null;
        var children = nif.Children(roots[0]).ToList();
        return children.Count > 0 && nif.IsNode(children[^1]) && nif.Name(children[^1]) == "BSFaceGenNiNodeSkinned" ? children[^1] : null;
    }

    /// <summary>The names of the head part shapes in a face file.</summary>
    public static List<string> ShapeNames(NifDocument nif) =>
        FaceNode(nif) is int node ? nif.Children(node).Where(nif.IsShape).Select(nif.Name).ToList() : [];

    /// <summary>
    /// A shape's vertex count: its own (after the vertex description and the triangle count), or its skin partition's, where a skinned SE
    /// BSTriShape keeps its vertices with a count of 0 on the shape.
    /// </summary>
    private static int Vertices(NifDocument nif, int shape)
    {
        int own = BitConverter.ToUInt16(nif.Blocks[shape], nif.AlphaAt(shape) + 4 + 8 + 2);
        if (own > 0) return own;
        var skin = nif.Int(shape, nif.SkinAt(shape));
        var partition = StandInTypes.Contains(nif.TypeOf(skin)) ? nif.Int(skin, 4) : -1;
        if (nif.TypeOf(partition) != "NiSkinPartition") return 0;
        var size = nif.Int(partition, 8);
        return size > 0 ? nif.Int(partition, 4) / size : 0;
    }

    /// <summary>The node whose children include this block, or null.</summary>
    private static int? ParentOf(NifDocument nif, int block)
    {
        for (var b = 0; b < nif.Blocks.Count; b++)
            if (nif.IsNode(b) && nif.Children(b).Contains(block)) return b;
        return null;
    }

    private static bool Reachable(NifDocument nif, int faceNode, int skin) =>
        nif.Children(faceNode).Any(s => nif.IsShape(s) && nif.Int(s, nif.SkinAt(s)) == skin);

    /// <summary>Copies a head part's shape into the face file under the face node, named for the part, with bones matched by name.</summary>
    private static int CopyShape(NifDocument source, int shape, NifDocument nif, int faceNode, Part part, List<string> notes)
    {
        var skin = source.Int(shape, source.SkinAt(shape));
        if (!StandInTypes.Contains(source.TypeOf(skin)))
            throw new FacePartException($"{part.EditorId}'s mesh isn't skinned to the head, so it can't go in a face file");
        var root = nif.Roots()[0];
        var nodes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var child in nif.Children(root)) if (nif.IsNode(child)) nodes.TryAdd(nif.Name(child), child);
        for (var b = 0; b < nif.Blocks.Count; b++) if (nif.IsNode(b)) nodes.TryAdd(nif.Name(b), b);

        var copier = new NifCopier(source, nif, notes);
        var skinRoot = source.Int(skin, 8);
        var sourceParent = new Dictionary<int, int>();
        for (var b = 0; b < source.Blocks.Count; b++) if (source.IsNode(b)) foreach (var c in source.Children(b)) sourceParent[c] = b;
        var sourceRoot = source.Roots().FirstOrDefault(0);

        // A skeleton bone ("NPC ..."): the face file's own, else a bare one beside the others, before the face node.
        int Skeleton(int p)
        {
            var name = source.Name(p);
            if (nodes.TryGetValue(name, out var known)) return known;
            var (t, r) = RootSpace(source, p);
            var bone = nif.Add(nif.TypeIndex("NiNode"), BareNode(nif.StringIndex(name), t, r));
            nif.AddChild(root, bone, faceNode);
            return nodes[name] = bone;
        }

        // SMP-310 (Steam, 2026-11-28): a physics bone goes where its part's mesh has it: under the same skeleton bone, at the same local
        // place, with the chain between them (KS hair: NPC Head > R1 > R2 > ... R6). As loose nodes beside the root's children (R2 at
        // (7, 0, -5) from the root) the hair hung from the ground: physics attaches a node it doesn't know where the face file has it.
        // A node already in the file somewhere else (a flat bone from an earlier build) is moved into place.
        int Physics(int p)
        {
            var chain = new List<int>();
            var at = p;
            while (!source.Name(at).StartsWith("NPC ", StringComparison.Ordinal))
            {
                chain.Add(at);
                if (!sourceParent.TryGetValue(at, out var up) || up == sourceRoot) { at = -1; break; }
                at = up;
            }
            if (at < 0)
            {
                // No skeleton bone above it in the mesh: beside the others, where the mesh has it relative to the head.
                var name = source.Name(p);
                if (nodes.TryGetValue(name, out var known)) return known;
                var (t, r) = HeadRepair.RelativeToHead(source, name) ?? RootSpace(source, p);
                var loose = nif.Add(nif.TypeIndex("NiNode"), BareNode(nif.StringIndex(name), t, r));
                nif.AddChild(root, loose, faceNode);
                return nodes[name] = loose;
            }
            var parent = Skeleton(at);
            for (var k = chain.Count - 1; k >= 0; k--)
            {
                var s = chain[k];
                var name = source.Name(s);
                var (t, r) = source.Transform(s);
                if (nodes.TryGetValue(name, out var existing))
                {
                    if (ParentOf(nif, existing) is int was && was != parent)
                    {
                        nif.RemoveChild(was, existing);
                        nif.SetTransform(existing, t, r);
                        nif.AddChild(parent, existing);
                    }
                    parent = existing;
                    continue;
                }
                var bone = nif.Add(nif.TypeIndex("NiNode"), BareNode(nif.StringIndex(name), t, r));
                nif.AddChild(parent, bone);
                parent = nodes[name] = bone;
            }
            return parent;
        }

        copier.Pointer = p =>
        {
            if (p == skinRoot) return faceNode;
            if (!source.IsNode(p)) throw new FacePartException($"{part.EditorId}'s mesh points at a {source.TypeOf(p)} as a bone");
            return source.Name(p).StartsWith("NPC ", StringComparison.Ordinal) ? Skeleton(p) : Physics(p);
        };
        var copied = copier.Copy(shape);
        nif.SetInt(copied, 0, nif.StringIndex(part.EditorId));
        // The mesh's other physics nodes too, such as a chain's fixed top bone no vertex uses (Veneris R1): the physics settings hang the
        // chain from it (BUG-109).
        for (var b = 0; b < source.Blocks.Count; b++)
            if (b != sourceRoot && source.IsNode(b) && source.Name(b) is { Length: > 0 } n && n != "NPC" && !n.StartsWith("NPC ", StringComparison.Ordinal))
                Physics(b);

        if (nif.TypeOf(copied) == "BSTriShape") ToDynamic(nif, copied, part);
        if (FaceBlend.Dynamic(nif, copied) == null) throw new FacePartException($"{part.EditorId}'s mesh has vertex data SkyLink can't read");

        // The face file draws a part with its record's texture set (the eyes' colour is the record's, not the mesh's).
        if (part.Textures is { } textures && textures.Any(t => !string.IsNullOrEmpty(t)) && nif.Lighting(copied) is { } light)
        {
            var current = nif.Textures(light.TextureSet);
            var set = Enumerable.Range(0, Math.Max(9, current.Count)).Select(i => i < textures.Count ? textures[i] ?? "" : i < current.Count ? current[i] : "").ToList();
            nif.SetTextures(light.TextureSet, set);
        }
        // The game's face files mark every body part partition as shown in the editor (flag 1); head part meshes leave it off.
        var newSkin = nif.Int(copied, nif.SkinAt(copied));
        if (nif.TypeOf(newSkin) == "BSDismemberSkinInstance")
        {
            var at = 16 + 4 * nif.Int(newSkin, 12);
            for (var k = 0; k < nif.Int(newSkin, at); k++)
            {
                var flagAt = at + 4 + 4 * k;
                var flags = BitConverter.ToUInt16(nif.Blocks[newSkin], flagAt);
                BitConverter.GetBytes((ushort)(flags | 1)).CopyTo(nif.Blocks[newSkin], flagAt);
            }
        }
        nif.AddChild(faceNode, copied);
        return copied;
    }

    /// <summary>
    /// A face file's parts are BSDynamicTriShape (positions kept apart for the game to bend). A part made as a plain BSTriShape gets its
    /// positions copied out of its vertex data, or out of its skin partition where SE keeps a skinned mesh's vertices.
    /// </summary>
    private static void ToDynamic(NifDocument nif, int shape, Part part)
    {
        var b = nif.Blocks[shape];
        var at = nif.AlphaAt(shape) + 4;
        var desc = BitConverter.ToUInt64(b, at);
        int vertices = BitConverter.ToUInt16(b, at + 10);
        var dataSize = BitConverter.ToInt32(b, at + 12);
        byte[] data;
        int start, size;
        if (dataSize > 0)
        {
            (data, start, size) = (b, at + 16, (int)(desc & 0xF) * 4);
        }
        else
        {
            // A skinned SE BSTriShape keeps its vertices in the skin partition, and its own vertex count is often 0 there.
            var partition = nif.Int(nif.Int(shape, nif.SkinAt(shape)), 4);
            if (nif.TypeOf(partition) != "NiSkinPartition") throw new FacePartException($"{part.EditorId}'s mesh has no vertex data SkyLink can read");
            var p = nif.Blocks[partition];
            var partSize = BitConverter.ToInt32(p, 4);
            (data, start, size) = (p, 20, BitConverter.ToInt32(p, 8));
            var inSkin = size > 0 ? partSize / size : 0;
            if (vertices != 0 && inSkin != vertices) throw new FacePartException($"{part.EditorId}'s mesh keeps {inSkin} vertices in its skin but says it has {vertices}");
            vertices = inSkin;
        }
        if (vertices > ushort.MaxValue) throw new FacePartException($"{part.EditorId}'s mesh has {vertices} vertices, more than a face file's part can hold");
        if (size < 16 || start + vertices * size > data.Length) throw new FacePartException($"{part.EditorId}'s mesh stores its vertices in a way SkyLink can't read (vertex size {size})");
        BitConverter.GetBytes((ushort)vertices).CopyTo(b, at + 10);   // a dynamic shape's positions are counted by it
        using var s = new MemoryStream();
        s.Write(b);
        s.Write(BitConverter.GetBytes(16 * vertices));
        for (var v = 0; v < vertices; v++) s.Write(data, start + v * size, 16);   // x, y, z and the bitangent's x, as the game keeps them
        nif.Blocks[shape] = s.ToArray();
        nif.BlockTypes[shape] = nif.TypeIndex("BSDynamicTriShape");
    }

    /// <summary>Bends a new part to the face, as the game's face files have every part bent. Returns how, or null when it couldn't be.</summary>
    private static string? FitPart(NifDocument nif, int shape, Part part, IReadOnlyDictionary<string, Follow> follows,
        Dictionary<string, Vector3[]> before, Func<string?, NifDocument?> mesh, Vector3[]? facePlain, Vector3[]? sculpt)
    {
        // SMP-310: a shape with nothing to draw is a physics shape (VirtualHead, VirtualGround, a collision body): its vertices are the
        // collision its physics settings were made for, so they stay as the mesh has them.
        if (nif.Int(shape, nif.ShaderAt(shape)) < 0) return "kept as its mesh has it (a physics shape)";
        if (FaceBlend.Read(nif, shape) is not { Length: > 0 } plain) return null;
        if (follows.TryGetValue(part.EditorId, out var follow) && before.TryGetValue(follow.OldEditorId, out var oldBaked) && oldBaked.Length == plain.Length &&
            mesh(follow.OldModel) is { } oldDoc && FaceBlend.FirstShape(oldDoc) is { } oldPlain && oldPlain.Length == plain.Length)
        {
            var moved = plain.Select((p, i) => p + (oldBaked[i] - oldPlain[i])).ToArray();
            FaceBlend.Write(nif, shape, moved);
            return $"took {follow.OldEditorId}'s place exactly (same vertices), largest move {moved.Zip(plain, (a, b) => (a - b).Length()).Max():0.##}";
        }
        if (facePlain == null || sculpt == null) return "kept as its mesh has it (the plain mesh of the face part wasn't found, or has other vertices than the face file's head, so the sculpt can't be read)";
        var shift = plain.Select(p => FaceBlend.Interpolate(p, facePlain, sculpt, 1.5f, 9f)).ToArray();
        if (shift.Any(v => !float.IsFinite(v.X + v.Y + v.Z))) return "kept as its mesh has it (the fit gave impossible positions)";
        FaceBlend.Write(nif, shape, plain.Zip(shift, (p, d) => p + d).ToArray());
        return $"moved with the face's shape under it, largest move {shift.Max(v => v.Length()):0.##}";
    }

    /// <summary>A node's transform in the file's root space (its parents' transforms applied, the root's own left out).</summary>
    private static (float[] Translation, float[] Rotation) RootSpace(NifDocument nif, int node)
    {
        var parent = new Dictionary<int, int>();
        for (var i = 0; i < nif.Blocks.Count; i++) if (nif.IsNode(i)) foreach (var c in nif.Children(i)) parent[c] = i;
        var root = nif.Roots().FirstOrDefault(0);
        var (t, r) = nif.Transform(node);
        for (var n = node; parent.TryGetValue(n, out var up) && up != root; n = up)
        {
            var (pt, pr) = nif.Transform(up);
            t = Enumerable.Range(0, 3).Select(a => pt[a] + pr[3 * a] * t[0] + pr[3 * a + 1] * t[1] + pr[3 * a + 2] * t[2]).ToArray();
            var rr = r;
            r = Enumerable.Range(0, 9).Select(k => pr[3 * (k / 3)] * rr[k % 3] + pr[3 * (k / 3) + 1] * rr[3 + k % 3] + pr[3 * (k / 3) + 2] * rr[6 + k % 3]).ToArray();
        }
        return (t, r);
    }

    /// <summary>A NiNode with a name and transform and nothing else (Skyrim SE layout, flags as in the game's face files).</summary>
    private static byte[] BareNode(int name, float[] translation, float[] rotation)
    {
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write(name);
        w.Write(0);         // extra data
        w.Write(-1);        // controller
        w.Write(0x0Eu);     // flags
        foreach (var v in translation) w.Write(v);
        foreach (var v in rotation) w.Write(v);
        w.Write(1f);        // scale
        w.Write(-1);        // collision
        w.Write(0);         // children
        w.Write(0);         // effects
        return s.ToArray();
    }
}
