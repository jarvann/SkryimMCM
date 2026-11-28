#pragma once

#include <nlohmann/json.hpp>
#include <string>

namespace RE {
    class TESNPC;
}

namespace SkyrimMCP {

    using json = nlohmann::json;

    // FEAT-295: what a made character does through the day (sleep, meals, work or guard hours, home), with SkyLinkAI.esp's behaviour
    // packages. Each character with a routine has a behaviour slot: six packages copied from the game's own (sleep, two meals, work,
    // guard, home) whose hours are set here, and its places are linked references (SkyLink's place keywords) to markers. Nothing is
    // hooked: the slot NPC's package list, the packages' hours and the links are put back after every load (ReapplySlots), since
    // saves keep none of them for sure.
    namespace BehaviourManager {
        // A place for a routine: "here" puts a lasting invisible marker where the player stands; "ref" takes a reference (one that
        // isn't persistent gets a marker on its spot, since a link to a reference the game unloads would point at nothing). Also
        // returns the nearest lasting base game reference, which an exported character's package can use.
        json Place(const json& params);
        // Applies a plan now (the same as after a load) and says what was applied and what the character is doing.
        json Apply(const std::string& refId, const json& plan);
        // Back to staying where they are: SkyLink's links off, the package list back to the stay-put package.
        json Clear(const std::string& refId);
        // The character's current package and SkyLink's links.
        json Status(const std::string& refId);
        // ReapplySlots: a slot entry's "behaviour" plan put back (no-op when unchanged). Returns a short report, or null.
        json Reapply(const json& entry, RE::TESNPC* npc);
    }

}
