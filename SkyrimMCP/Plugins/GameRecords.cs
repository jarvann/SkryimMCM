using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SkyrimMCP.Plugins;

/// <summary>
/// FEAT-295: reads one record's fields out of a game plugin (Skyrim.esm), unpacking it when compressed, so SkyLink's packages can be
/// copies of the game's own. Records are found by walking record headers (data is skipped), and kept once read.
/// </summary>
public static class GameRecords
{
    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>Fields of the record "Plugin.esm|0x000DD837" in the game's Data folder (or the folder given), or null when not found.</summary>
    public static byte[]? Read(string reference, string? dataFolder = null, string? type = null)
    {
        var bar = reference.IndexOf('|');
        if (bar < 0) return null;
        var plugin = reference[..bar].Trim();
        var hex = reference[(bar + 1)..].Trim();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        if (!uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var id)) return null;
        var folder = dataFolder ?? SkyLinkSettings.DataPath();
        if (folder == null) return null;
        var path = Path.Combine(folder, plugin);
        var key = $"{path}|{id & 0xFFFFFF:X6}";
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var hit)) return hit;
            if (!File.Exists(path)) return null;
            var found = Find(path, id & 0xFFFFFF, type);
            if (found != null) Cache[key] = found;
            return found;
        }
    }

    /// <summary>The record whose object ID (low 24 bits) matches and whose master index is the plugin's own.</summary>
    private static byte[]? Find(string path, uint objectId, string? type)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var header = PluginFile.ReadHeader(path);
        var own = (uint)header.Masters.Count;
        var hdr = new byte[24];
        // TES4 first: skip it.
        if (s.Read(hdr) != 24) return null;
        s.Seek(BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4)), SeekOrigin.Current);
        while (s.Read(hdr) == 24)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4));
            if (Encoding.ASCII.GetString(hdr, 0, 4) == "GRUP")
            {
                // A top group of another record type is skipped whole; otherwise its records follow.
                if (type != null && BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(12)) == 0 && Encoding.ASCII.GetString(hdr, 8, 4) != type)
                    s.Seek(size - 24, SeekOrigin.Current);
                continue;
            }
            var formId = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12));
            if ((formId & 0xFFFFFF) != objectId || formId >> 24 != own)
            {
                s.Seek(size, SeekOrigin.Current);
                continue;
            }
            var data = new byte[size];
            try { s.ReadExactly(data); } catch (EndOfStreamException) { return null; }
            if ((BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8)) & 0x40000) == 0) return data;
            // Compressed: the unpacked size, then zlib.
            var unpacked = new byte[BinaryPrimitives.ReadUInt32LittleEndian(data)];
            using var z = new ZLibStream(new MemoryStream(data, 4, data.Length - 4), CompressionMode.Decompress);
            z.ReadExactly(unpacked);
            return unpacked;
        }
        return null;
    }
}
