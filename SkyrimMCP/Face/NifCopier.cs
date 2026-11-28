namespace SkyrimMCP.Face;

/// <summary>
/// FEAT-310: where each block type of a head or face mesh (Skyrim SE, BS 100) keeps its references to other blocks and to the string
/// table, so blocks can be copied between files (a head part's mesh into a face file) and a file can be written again with only the
/// blocks still in use. Only the types head and face meshes are made of are known; anything else in a place that matters is refused.
/// Written from the block layouts as seen in game files (the same ones NifDocument and NifShape read).
/// </summary>
public static class NifLayout
{
    /// <summary>
    /// Ref: a block this one owns. Ptr: a block found elsewhere in the file (a skin's bones and its skeleton root). Str: a string-table
    /// index. Extra: an extra data block (dropped when its type is unknown). Optional: a controller, collision object or effect, which
    /// head parts don't need (dropped).
    /// </summary>
    public enum Kind { Ref, Ptr, Str, Extra, Optional }

    public static bool IsNodeType(string type) => type is "NiNode" or "BSFadeNode" or "BSFaceGenNiNode";

    /// <summary>The reference and string slots of a block, or null when its type isn't one SkyLink knows.</summary>
    public static List<(int Offset, Kind Kind)>? Slots(NifDocument nif, int b)
    {
        var type = nif.TypeOf(b);
        var slots = new List<(int, Kind)>();
        void ObjectNet(int at)
        {
            slots.Add((at, Kind.Str));
            var n = nif.Int(b, at + 4);
            for (var k = 0; k < n; k++) slots.Add((at + 8 + 4 * k, Kind.Extra));
            slots.Add((at + 8 + 4 * n, Kind.Optional));   // controller
        }
        switch (type)
        {
            case "NiNode" or "BSFadeNode" or "BSFaceGenNiNode":
            {
                ObjectNet(0);
                slots.Add((nif.CollisionAt(b), Kind.Optional));
                var at = nif.AfterAvObject(b);
                var children = nif.Int(b, at);
                for (var k = 0; k < children; k++) slots.Add((at + 4 + 4 * k, Kind.Ref));
                var effects = at + 4 + 4 * children;
                for (var k = 0; k < nif.Int(b, effects); k++) slots.Add((effects + 4 + 4 * k, Kind.Optional));
                return slots;
            }
            case "BSDynamicTriShape" or "BSTriShape":
                ObjectNet(0);
                slots.Add((nif.CollisionAt(b), Kind.Optional));
                slots.Add((nif.SkinAt(b), Kind.Ref));
                slots.Add((nif.ShaderAt(b), Kind.Ref));
                slots.Add((nif.AlphaAt(b), Kind.Ref));
                return slots;
            case "NiSkinInstance" or "BSDismemberSkinInstance":
            {
                slots.Add((0, Kind.Ref));   // skin data
                slots.Add((4, Kind.Ref));   // skin partition
                slots.Add((8, Kind.Ptr));   // skeleton root
                var bones = nif.Int(b, 12);
                for (var k = 0; k < bones; k++) slots.Add((16 + 4 * k, Kind.Ptr));
                return slots;
            }
            case "BSLightingShaderProperty":
                // The shader type comes first, then NiObjectNET, the two flag words, UV offset and scale, then the texture set.
                ObjectNet(4);
                slots.Add((40 + 4 * nif.Int(b, 8), Kind.Ref));
                return slots;
            case "NiAlphaProperty":
                ObjectNet(0);
                return slots;
            case "NiStringExtraData":
                slots.Add((0, Kind.Str));
                slots.Add((4, Kind.Str));
                return slots;
            case "NiIntegerExtraData" or "BSXFlags" or "NiFloatExtraData" or "NiBooleanExtraData":
                slots.Add((0, Kind.Str));
                return slots;
            case "NiSkinData" or "NiSkinPartition" or "BSShaderTextureSet":
                return slots;
            default:
                return null;
        }
    }

    /// <summary>
    /// Problems that would make the game refuse the file or crash on it: references out of range or to the wrong kind of block, strings
    /// out of range, skin data that doesn't match its bones, vertex positions that don't parse. Empty when none.
    /// </summary>
    public static List<string> Validate(NifDocument nif, bool faceFile)
    {
        var problems = new List<string>();
        var count = nif.Blocks.Count;
        bool Is(int block, params string[] types) => block >= 0 && block < count && types.Contains(nif.TypeOf(block));
        for (var b = 0; b < count; b++)
        {
            var type = nif.TypeOf(b);
            List<(int Offset, Kind Kind)>? slots;
            try { slots = Slots(nif, b); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { problems.Add($"block {b} ({type}) is cut short"); continue; }
            if (slots == null) continue;
            foreach (var (offset, kind) in slots)
            {
                if (offset + 4 > nif.Blocks[b].Length) { problems.Add($"block {b} ({type}) is cut short"); break; }
                var v = nif.Int(b, offset);
                if (kind == Kind.Str) { if (v < -1 || v >= nif.Strings.Count) problems.Add($"block {b} ({type}) names string {v} of {nif.Strings.Count}"); continue; }
                if (v == -1) continue;
                if (v < -1 || v >= count) problems.Add($"block {b} ({type}) points at block {v} of {count}");
            }
            if (type is "BSDynamicTriShape" or "BSTriShape")
            {
                var skin = nif.Int(b, nif.SkinAt(b));
                var shader = nif.Int(b, nif.ShaderAt(b));
                var alpha = nif.Int(b, nif.AlphaAt(b));
                if (skin != -1 && !Is(skin, "NiSkinInstance", "BSDismemberSkinInstance")) problems.Add($"{nif.Name(b)}: its skin is a {nif.TypeOf(skin)}");
                if (shader != -1 && !Is(shader, "BSLightingShaderProperty", "BSEffectShaderProperty")) problems.Add($"{nif.Name(b)}: its shader is a {nif.TypeOf(shader)}");
                if (alpha != -1 && !Is(alpha, "NiAlphaProperty")) problems.Add($"{nif.Name(b)}: its alpha property is a {nif.TypeOf(alpha)}");
                if (type == "BSDynamicTriShape" && FaceBlend.Dynamic(nif, b) == null) problems.Add($"{nif.Name(b)}: its vertex positions don't parse");
                if (Is(shader, "BSLightingShaderProperty") && !Is(nif.Int(shader, 40 + 4 * nif.Int(shader, 8)), "BSShaderTextureSet")) problems.Add($"{nif.Name(b)}: its shader has no texture set");
            }
            if (type is "NiSkinInstance" or "BSDismemberSkinInstance")
            {
                var data = nif.Int(b, 0);
                var bones = nif.Int(b, 12);
                if (!Is(data, "NiSkinData")) problems.Add($"skin {b}: no skin data");
                else if (nif.Int(data, 52) != bones) problems.Add($"skin {b}: {bones} bones but skin data for {nif.Int(data, 52)}");
                if (!Is(nif.Int(b, 4), "NiSkinPartition")) problems.Add($"skin {b}: no skin partition");
                for (var k = 0; k < bones; k++)
                    if (!Is(nif.Int(b, 16 + 4 * k), "NiNode", "BSFadeNode")) problems.Add($"skin {b}: bone {k} isn't a node");
            }
        }
        if (faceFile)
        {
            var root = nif.Roots().FirstOrDefault(-1);
            var children = root >= 0 && IsNodeType(nif.TypeOf(root)) ? nif.Children(root).ToList() : [];
            if (children.Count == 0 || nif.Name(children[^1]) != "BSFaceGenNiNodeSkinned")
                problems.Add("BSFaceGenNiNodeSkinned isn't the root's last child (the game refuses such a face file)");
            else
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var shape in nif.Children(children[^1]))
                    if (!names.Add(nif.Name(shape))) problems.Add($"two shapes are called {nif.Name(shape)}");
            }
        }
        return problems;
    }
}

/// <summary>Raised when a face file can't be rebuilt safely; the message says why, in words for the player.</summary>
public sealed class FacePartException(string message) : Exception(message);

/// <summary>
/// FEAT-310: copies a block, and every block it owns, from one file into another, renumbering references and strings. Pointers (a skin's
/// bones, its skeleton root) are resolved by the caller, since they name blocks that live elsewhere in the target file.
/// </summary>
public sealed class NifCopier(NifDocument source, NifDocument target, List<string> notes)
{
    private readonly Dictionary<int, int> _copied = [];

    /// <summary>Where a pointer to a source block lands in the target. Default: the block copied.</summary>
    public Func<int, int>? Pointer { get; set; }

    public int Copy(int block)
    {
        if (_copied.TryGetValue(block, out var known)) return known;
        var type = source.TypeOf(block);
        var slots = NifLayout.Slots(source, block) ?? throw new FacePartException($"it has a {type} block, which SkyLink can't copy safely");
        var bytes = (byte[])source.Blocks[block].Clone();
        var at = target.Add(target.TypeIndex(type), bytes);
        _copied[block] = at;
        foreach (var (offset, kind) in slots)
        {
            var v = source.Int(block, offset);
            int value;
            switch (kind)
            {
                case NifLayout.Kind.Str:
                    value = v >= 0 && v < source.Strings.Count ? target.StringIndex(source.Strings[v]) : v;
                    break;
                case NifLayout.Kind.Ref:
                    value = v < 0 ? -1 : Copy(v);
                    break;
                case NifLayout.Kind.Ptr:
                    value = v < 0 ? -1 : Pointer != null ? Pointer(v) : Copy(v);
                    break;
                case NifLayout.Kind.Extra:
                    if (v < 0) { value = -1; break; }
                    if (NifLayout.Slots(source, v) == null) { notes.Add($"left out a {source.TypeOf(v)} on {Label(block)}"); value = -1; break; }
                    value = Copy(v);
                    break;
                default:   // a controller, collision object or effect: head parts don't use them
                    if (v >= 0) notes.Add($"left out a {source.TypeOf(v)} on {Label(block)}");
                    value = -1;
                    break;
            }
            target.SetInt(at, offset, value);
        }
        return at;
    }

    private string Label(int block) => source.TypeOf(block) is "BSLightingShaderProperty" ? "a shader" : source.Name(block) is { Length: > 0 } n ? n : source.TypeOf(block);

    /// <summary>
    /// The same file with only the blocks reachable from its root, in tree order: what a face file looks like after head parts were taken
    /// out. A file with nothing unused comes back with the same blocks in the same order.
    /// </summary>
    public static NifDocument Compact(NifDocument nif, List<string> notes)
    {
        var roots = nif.Roots();
        if (roots.Count != 1) throw new FacePartException($"the face file has {roots.Count} roots instead of one");
        var target = nif.EmptyLike();
        var copier = new NifCopier(nif, target, notes);
        copier.Copy(roots[0]);
        return target;
    }
}
