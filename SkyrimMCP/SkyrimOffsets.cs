using System.Collections.Generic;

namespace SkyrimMCP;

/// <summary>
/// Memory offsets and FormIDs for Skyrim
/// </summary>
public static class SkyrimOffsets
{
    /// <summary>
    /// Memory offsets for different game versions
    /// NOTE: These are placeholder values and need to be researched/updated
    /// </summary>
    public static class MemoryOffsets
    {
        // Skyrim SE 1.5.97 offsets
        public static class SE_1_5_97
        {
            public static readonly long[] PlayerBase = { 0x2F26A78 };
            public static readonly long[] PlayerLevel = { 0x2F26A78, 0x78, 0xB4 };
            public static readonly long[] PlayerHealth = { 0x2F26A78, 0x78, 0x260 };
            public static readonly long[] PlayerMagicka = { 0x2F26A78, 0x78, 0x268 };
            public static readonly long[] PlayerStamina = { 0x2F26A78, 0x78, 0x270 };
        }

        // Skyrim AE 1.6.x offsets
        public static class AE_1_6_X
        {
            public static readonly long[] PlayerBase = { 0x2F6B948 };
            public static readonly long[] PlayerLevel = { 0x2F6B948, 0x78, 0xB4 };
            public static readonly long[] PlayerHealth = { 0x2F6B948, 0x78, 0x260 };
            public static readonly long[] PlayerMagicka = { 0x2F6B948, 0x78, 0x268 };
            public static readonly long[] PlayerStamina = { 0x2F6B948, 0x78, 0x270 };
        }
    }

    /// <summary>
    /// Known FormIDs for common items
    /// These IDs are consistent across all game versions
    /// </summary>
    public static readonly Dictionary<string, string> Items = new()
    {
        // Currency and basics
        { "gold", "0000000F" },
        { "lockpick", "0000000A" },

        // Weapons
        { "iron_sword", "00012EB7" },
        { "iron_dagger", "0001397E" },
        { "steel_sword", "00013989" },
        { "steel_dagger", "00013983" },

        // Armor
        { "iron_armor", "00012E49" },
        { "iron_helmet", "00012E4D" },
        { "iron_boots", "00012E4B" },
        { "iron_gauntlets", "00012E4C" },

        // Potions
        { "health_potion", "0003EADE" },
        { "health_potion_minor", "0003EADE" },
        { "magicka_potion", "0003EAE1" },
        { "stamina_potion", "0003EAE0" },

        // Ingredients (commonly used)
        { "blue_mountain_flower", "0002E4F4" },
        { "wheat", "0006C5F4" },
        { "salt_pile", "00034CDF" },

        // Soul gems
        { "petty_soul_gem", "0002E4F4" },
        { "lesser_soul_gem", "0002E4FB" },
        { "common_soul_gem", "0002E4FC" },
        { "greater_soul_gem", "0002E4FD" },
        { "grand_soul_gem", "0002E4FF" },
        { "black_soul_gem", "0002E500" },

        // Crafting materials
        { "leather", "000DB5D2" },
        { "leather_strips", "000800E4" },
        { "iron_ingot", "0005ACE4" },
        { "steel_ingot", "0005ACE5" },
        { "gold_ingot", "0005AD9E" },
    };

    /// <summary>
    /// Known places for Teleport: a cell editor ID, or "ref:" and a map marker's form ID. Untracked bug A: Teleport("whiterun") was
    /// refused. The five walled cities are worldspaces whose cells have no editor IDs, and most of the old entries (solitude,
    /// windhelm, dawnstar...) named cells that don't exist; the Tamriel cell "Whiterun" lies outside the walls and isn't found by
    /// editor ID. Each city and town now goes to its map marker, where fast travel puts the player (inside the gate for the walled
    /// cities). Form IDs read from Skyrim.esm (2026-11-28); Skyrim.esm always loads first, so they are the same in every game.
    /// </summary>
    public static readonly Dictionary<string, string> Locations = new()
    {
        // Cities (map markers; the walled five are inside the gate)
        { "whiterun", "ref:000162CE" },
        { "solitude", "ref:0004D0F4" },
        { "windhelm", "ref:00038436" },
        { "riften", "ref:0001C390" },
        { "markarth", "ref:0001C38A" },
        { "winterhold", "ref:000177EF" },
        { "dawnstar", "ref:0001773A" },
        { "morthal", "ref:000177B0" },
        { "falkreath", "ref:00017760" },

        // Holds: their capital
        { "whiterun_hold", "ref:000162CE" },
        { "haafingar", "ref:0004D0F4" },
        { "eastmarch", "ref:00038436" },
        { "the_rift", "ref:0001C390" },
        { "rift", "ref:0001C390" },
        { "the_reach", "ref:0001C38A" },
        { "reach", "ref:0001C38A" },
        { "winterhold_hold", "ref:000177EF" },
        { "the_pale", "ref:0001773A" },
        { "pale", "ref:0001773A" },
        { "hjaalmarch", "ref:000177B0" },
        { "falkreath_hold", "ref:00017760" },

        // Palaces and the College (map markers)
        { "dragonsreach", "ref:000C44AD" },
        { "blue_palace", "ref:000C44AB" },
        { "palace_of_the_kings", "ref:000C44B3" },
        { "mistveil_keep", "ref:000C44B1" },
        { "understone_keep", "ref:000C44AF" },
        { "college_of_winterhold", "ref:00046BDF" },
        { "college", "ref:00046BDF" },

        // Towns and settlements (map markers)
        { "riverwood", "ref:000162A4" },
        { "rorikstead", "ref:000177CC" },
        { "ivarstead", "ref:00017791" },
        { "dragon_bridge", "ref:00017753" },
        { "dragonbridge", "ref:00017753" },
        { "karthwasten", "ref:0001779A" },
        { "kynesgrove", "ref:000177A1" },
        { "shors_stone", "ref:000177D7" },
        { "helgen", "ref:00017780" },

        // Dungeons and landmarks
        { "bleak_falls_barrow", "bleakfallsbarrow01" },
        { "high_hrothgar", "highhrothgar" },
        { "skyhaven_temple", "skyhaventemple" },
        { "sky_haven_temple", "skyhaventemple" },
        { "throat_of_the_world", "ref:000162C4" },

        // Player homes
        { "breezehome", "whiterunbreezehome" },
        { "honeyside", "riftenhoneyside" },
        { "proudspire_manor", "solitudeproudspiremanor" },
        { "proudspire", "solitudeproudspiremanor" },
        { "vlindrel_hall", "markarthvlindrelhall" },
        { "hjerim", "windhelmhjerim" },
        // Hearthfire homes (BUG-073: "lakeview manor" was refused; BYOHHouse1Exterior worked in game)
        { "lakeview_manor", "byohhouse1exterior" },
        { "lakeview", "byohhouse1exterior" },
        { "windstad_manor", "byohhouse2exterior" },
        { "windstad", "byohhouse2exterior" },
        { "heljarchen_hall", "byohhouse3exterior" },
        { "heljarchen", "byohhouse3exterior" },
    };

    /// <summary>
    /// Try to resolve item name to FormID
    /// </summary>
    public static string? GetItemFormId(string itemName)
    {
        var key = itemName.ToLower().Replace(" ", "_");
        return Items.TryGetValue(key, out var formId) ? formId : null;
    }

    /// <summary>
    /// Try to resolve location name to cell ID
    /// </summary>
    public static string? GetLocationCellId(string locationName) =>
        Locations.TryGetValue(LocationKey(locationName), out var cellId) ? cellId : null;

    /// <summary>A place name as a Locations key: lower case, spaces and dashes as '_', apostrophes dropped ("Shor's Stone" -> shors_stone).</summary>
    public static string LocationKey(string locationName) =>
        string.Join("_", locationName.Trim().ToLowerInvariant().Replace("'", "").Replace('-', ' ').Replace('_', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Get all known item names
    /// </summary>
    public static IEnumerable<string> GetAllItems() => Items.Keys;

    /// <summary>
    /// Get all known location names
    /// </summary>
    public static IEnumerable<string> GetAllLocations() => Locations.Keys;
}
