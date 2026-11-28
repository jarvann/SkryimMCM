namespace SkyrimMCP.Characters;

/// <summary>
/// FEAT-313: relatives look their age and not alike. Desktop 1.6 test: the grandmother came from the same young template as the other
/// Nord women, and Roggvir and Roggvir Jr had one face. A Player Family role suggests an age (which templates SpawnNpc prefers) and how
/// much the relative takes after the player (the family look's strength): closer kin by blood more, step and in-law family not at all.
/// </summary>
public static class FamilyAges
{
    public static readonly string[] Ages = ["young", "adult", "old"];

    /// <summary>young, adult or old from what a caller wrote ("elder", "middle-aged"...); null when it isn't an age.</summary>
    public static string? Normal(string? age) => age?.Trim().ToLowerInvariant() switch
    {
        "young" or "younger" or "young adult" or "youth" => "young",
        "adult" or "middle-aged" or "middle aged" or "mature" or "grown" => "adult",
        "old" or "older" or "elder" or "elderly" or "aged" or "senior" => "old",
        _ => null,
    };

    /// <summary>The age a role suggests, or null when it suggests none (siblings and cousins: the player's own generation).</summary>
    public static string? AgeFor(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "grandfather" or "grandmother" or "ancestor" => "old",
        "father" or "mother" or "uncle" or "aunt" or "stepfather" or "stepmother" or "father-in-law" or "mother-in-law" or "guardian" => "adult",
        "son" or "daughter" or "nephew" or "niece" or "grandson" or "granddaughter" or "ward" => "young",
        _ => null,
    };

    /// <summary>
    /// How much a relative in this role takes after the player's face (0-1), when the caller doesn't say: a twin most, parents, children
    /// and siblings half, grandparents and grandchildren and half-siblings less, aunts, uncles and cousins less again, and relatives by
    /// marriage, step, adoption or friendship not at all. 0 without a role.
    /// </summary>
    public static double ResemblanceFor(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        null or "" => 0,
        "twin" => 0.85,
        "father" or "mother" or "son" or "daughter" or "brother" or "sister" => 0.5,
        "half-brother" or "half-sister" => 0.4,
        "grandfather" or "grandmother" or "grandson" or "granddaughter" => 0.35,
        "uncle" or "aunt" or "nephew" or "niece" or "relative" or "ancestor" => 0.3,
        "cousin" => 0.2,
        _ => 0,   // step, in-law, adopted relative, guardian, ward, family friend: not kin by blood
    };

    /// <summary>Whether a #RRGGBB hair colour is grey or white (the same test as the plugin's template choice).</summary>
    public static bool IsGrey(string? colour)
    {
        if (colour is not { Length: 7 } || colour[0] != '#' || !int.TryParse(colour[1..], System.Globalization.NumberStyles.HexNumber, null, out var rgb)) return false;
        int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        int hi = Math.Max(r, Math.Max(g, b)), lo = Math.Min(r, Math.Min(g, b));
        return hi - lo < 22 && hi > 75;
    }

    /// <summary>
    /// The grey an old relative's hair gets when the template's isn't grey already. Stored at half: the game draws hair at twice the
    /// stored colour (BUG-035), and #8E8A86 drew as white on Test Grandmother (Steam test 2026-11-28); this draws as about #9C9690.
    /// </summary>
    public const string ElderGrey = "#4E4B48";
}
