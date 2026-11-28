using System.Text.Json.Nodes;

namespace SkyrimMCP;

/// <summary>
/// FEAT-285: journal, diary and notebook mods, and which of them can take a note from SkyLink in game.
///
/// The one with a notes API SkyLink knows: Dynamic Book Framework (DEFAU-LT, github.com/DEFAU-LT/Dynamic-Book-Framework; SKSE
/// DynamicBookFramework.dll, older builds DynamicJournalFramework.dll). Its books load their text from .txt files, mapped by book
/// title in SKSE\Plugins\DynamicBookFramework\*.ini ([Books] Title = file.txt). Its Papyrus call
///   DBF_ScriptUtil.AppendToFile(String bookTitle, String text)   (Global Native)
/// adds an entry to the book of that title; the entry belongs to the save made next (it keeps entries per save, so loading an
/// older save shows the book as it was). SkyLink calls it through the Papyrus bridge.
/// Journal Redesigned re-skins the game's journal with no notes of its own; other journal-named mods have no API SkyLink knows.
/// </summary>
public static class JournalMods
{
    public sealed record Info(string Name, string File, bool CanTakeNotes, List<string> Books, string? Note);

    const string DbfName = "Dynamic Book Framework";

    static bool Journalish(string n) =>
        n.Contains("journal", StringComparison.OrdinalIgnoreCase) || n.Contains("diary", StringComparison.OrdinalIgnoreCase) ||
        n.Contains("notebook", StringComparison.OrdinalIgnoreCase) || IsDbf(n);

    static bool IsDbf(string n) =>
        n.StartsWith("DynamicBookFramework", StringComparison.OrdinalIgnoreCase) || n.StartsWith("DynamicJournalFramework", StringComparison.OrdinalIgnoreCase) ||
        n.StartsWith("Dynamic Book Framework", StringComparison.OrdinalIgnoreCase);

    /// <summary>The journal mods in this game (plugins and SKSE DLLs), each with whether SkyLink can write notes into it.</summary>
    public static async Task<List<Info>> Find(IPipeClient pipe)
    {
        var names = new List<string>();
        var lo = await pipe.SendRequestAsync("get_load_order");
        names.AddRange((lo?["mods"] as JsonArray ?? []).Select(m => m?["name"]?.ToString() ?? "").Where(Journalish));
        var skse = await pipe.SendRequestAsync("get_loaded_skse_plugins");
        names.AddRange((skse?["plugins"] as JsonArray ?? []).Select(p => p?["name"]?.ToString() ?? "").Where(Journalish));
        var found = new List<Info>();
        var dbfDone = false;
        foreach (var n in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsDbf(n))
            {
                if (dbfDone) continue;
                dbfDone = true;
                var books = DbfBooks();
                found.Add(new Info(DbfName, n, books.Count > 0, books, books.Count > 0
                    ? "AddNote writes into one of these books (DBF_ScriptUtil.AppendToFile): the entry shows the next time the book is opened, and belongs to the save made next."
                    : "No book is mapped in its ini files (SKSE\\Plugins\\DynamicBookFramework\\*.ini, [Books] Title = file.txt), so there is nothing to write into yet."));
            }
            else if (n.Contains("Journal Redesigned", StringComparison.OrdinalIgnoreCase) || n.StartsWith("JournalRedesigned", StringComparison.OrdinalIgnoreCase))
                found.Add(new Info("Journal Redesigned", n, false, [], "Re-skins the game's journal; it keeps no notes of its own, so there is nothing to write into."));
            else
                found.Add(new Info(Path.GetFileNameWithoutExtension(n), n, false, [], "No notes API SkyLink knows (GetScriptFunctions shows a mod's Papyrus functions)."));
        }
        return found;
    }

    /// <summary>Book titles mapped by Dynamic Book Framework's ini files, across the config folders (MO2 mods too).</summary>
    public static List<string> DbfBooks()
    {
        var titles = new List<string>();
        foreach (var folder in SkyLinkSettings.ConfigFolders())
        {
            var inis = new List<string>();
            var sub = Path.Combine(folder, "DynamicBookFramework");
            try { if (Directory.Exists(sub)) inis.AddRange(Directory.EnumerateFiles(sub, "*.ini")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (var old in new[] { "DynamicBookFramework.ini", "DynamicJournalFramework.ini" })
                if (File.Exists(Path.Combine(folder, old))) inis.Add(Path.Combine(folder, old));
            foreach (var ini in inis)
            {
                try { titles.AddRange(BooksSection(File.ReadLines(ini))); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return titles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The keys of an ini file's [Books] section (book titles).</summary>
    public static IEnumerable<string> BooksSection(IEnumerable<string> lines)
    {
        var inBooks = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { inBooks = line[1..^1].Trim().Equals("Books", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inBooks || line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq > 0 && line[(eq + 1)..].Trim().Length > 0) yield return line[..eq].Trim();
        }
    }

    /// <summary>The book to write into: the one asked for (a title, any case), else one named like a journal, else the first.</summary>
    public static string? PickBook(IReadOnlyList<string> books, string? asked)
    {
        if (!string.IsNullOrWhiteSpace(asked))
            return books.FirstOrDefault(b => b.Equals(asked.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? books.FirstOrDefault(b => b.Contains(asked.Trim(), StringComparison.OrdinalIgnoreCase));
        string[] journalWords = ["journal", "diary", "chronicle", "notes", "notebook", "log"];
        return books.FirstOrDefault(b => journalWords.Any(w => b.Contains(w, StringComparison.OrdinalIgnoreCase))) ?? books.FirstOrDefault();
    }

    /// <summary>Adds an entry to a Dynamic Book Framework book through the Papyrus bridge. Returns null when done, else why not.</summary>
    public static async Task<string?> AppendToBook(IPipeClient pipe, string book, string text)
    {
        try
        {
            var r = await pipe.SendRequestAsync("call_papyrus_function", new JsonObject
            {
                ["className"] = "DBF_ScriptUtil", ["functionName"] = "AppendToFile", ["args"] = new JsonArray(book, text),
            });
            return r?["error"] is JsonNode e ? e.ToString() : null;
        }
        catch (ModelContextProtocol.McpException ex) { return ex.Message; }
    }
}
