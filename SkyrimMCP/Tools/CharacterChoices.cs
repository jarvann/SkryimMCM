namespace SkyrimMCP.Tools;

/// <summary>
/// The questions the AI must put to the player before a character is made: in the game (SpawnNpc) or in a mod (ExportCharacter).
/// Cory, 2026-11-23: "when making any NPC of any type, the AI should confirm if it needs to be a follower", and whether it's marryable.
/// </summary>
internal static class CharacterChoices
{
    /// <summary>BUG-111: the game counts a house as the player's when its cells are marked so, which many mods do before it's bought.</summary>
    public const string HouseNote = "Houses listed are marked as the player's in the game; many mods (and Hearthfire) mark them before they're bought, so offer only the ones the player says are theirs.";

    /// <summary>
    /// The unanswered questions, or null when every one is answered. familyRole: a Player Family role, never marryable unless roleMarryable.
    /// family: for an export of a relative, whether the role is kept (null: not yet asked). current: what the character is now, shown
    /// to the player as the likely answer.
    /// </summary>
    public static ChoiceSet? Ask(string name, bool? follower, bool? marryable, string? familyRole, string note,
        bool askFamily = false, bool? family = null, (bool follower, bool marryable)? current = null,
        IReadOnlyList<string>? attractionMods = null, string? attraction = null, bool roleMarryable = false,
        IReadOnlyList<string>? homeOptions = null, string? home = null, bool firstFamilyHome = false)
    {
        // FEAT-312: each question with options a client can put on a card (what the player sees, and the value to pass).
        var questions = new List<Question>();
        void Add(string parameter, string header, string question, params Choice[] options) => questions.Add(new Question(parameter, header, question, options));

        var familyOpen = askFamily && familyRole != null && family == null;
        if (familyOpen)
            Add("family", "Family role", $"{name} is the player's {familyRole} (Player Family). Keep that in the exported mod? Keeping it makes the mod " +
                "need SkyLink AI installed (the faction is in SkyLinkAI.esp); dropping it keeps the mod fully standalone.",
                Choice.Of("Keep the role (needs SkyLink AI)", true), Choice.Of("Drop it (fully standalone)", false));
        if (follower == null)
            Add("follower", "Follower", $"Should {name} be a follower, recruitable with the game's own dialogue?" + Now(current?.follower, "a follower"),
                Choice.Of("Yes, a follower", true), Choice.Of("No", false));
        // A relative is marryable only in a role that allows it (step-siblings); once an export drops the role, the question stands again.
        var relative = familyRole != null && !roleMarryable && !(askFamily && family == false);
        if (marryable == null && (!relative || familyOpen))
            Add("marryable", "Marriage", (familyOpen ? "Only if family is false: c" : "C") + $"an {name} be married (the Amulet of Mara dialogue)? Adults only." +
                Now(current?.marryable, "marryable"), Choice.Of("Yes, marryable", true), Choice.Of("No", false));
        // Every character lives somewhere (FEAT-307): where it stands, one of the player's houses, the family home or a SkyLink home.
        if (homeOptions is { Count: > 0 } && home == null)
            Add("home", "Home", $"Where does {name} live?" + (firstFamilyHome
                    ? " They're family and no family home is set yet: the house chosen becomes the family home (it can be changed with SetFamilyHome)."
                    : "") + " " + HouseNote,
                homeOptions.Select(o => o.StartsWith("here", StringComparison.OrdinalIgnoreCase) ? Choice.Of("Here, where they stand", "here") : Choice.Of(o)).ToArray());
        // Asked only when a mod uses it (Cory, 2026-11-23); open to every orientation, none assumed.
        if (attractionMods is { Count: > 0 } && attraction == null)
            Add("attraction", "Attraction", $"Who is {name} attracted to? ({string.Join(" and ", attractionMods)} use it.)",
                AttractionOptions);
        return questions.Count == 0 ? null : new ChoiceSet(name, questions, note);
    }

    /// <summary>Who a character can be attracted to, as card options (FEAT-312).</summary>
    public static Choice[] AttractionOptions =>
    [
        Choice.Of("Women", "women"), Choice.Of("Men", "men"), Choice.Of("Everyone", "everyone"), Choice.Of("No one", "no one"),
        Choice.Of("Let the mods decide", "mods decide"),
    ];

    /// <summary>Null when the attraction is one SkyLink knows (or not given), else why not.</summary>
    public static string? Attraction(string? attraction) =>
        attraction == null || attraction.Trim().ToLowerInvariant() is "women" or "men" or "everyone" or "no one" or "mods decide"
            ? null : "attraction must be women, men, everyone, no one or 'mods decide'";

    private static string Now(bool? now, string what) => now is bool b ? $" (Now {(b ? "" : "not ")}{what}.)" : "";
}

/// <summary>FEAT-312: the questions to put to the player before a character is made, and how they go back in a reply.</summary>
internal sealed record ChoiceSet(string Name, IReadOnlyList<Question> Questions, string Note)
{
    /// <summary>The message on the client's form, when it has one.</summary>
    public string FormMessage => $"SkyLink: a few choices for {Name}. (Close this to answer in the chat instead.)";

    public object ToReply(string? formNote = null) => new
    {
        needsChoice = Questions.Select(q => q.Parameter).ToList(),
        questions = Questions.Select(q => q.ToReply()).ToList(),
        howToAsk = PlayerQuestions.HowToAsk,
        note = Note,
        form = formNote,
    };
}
