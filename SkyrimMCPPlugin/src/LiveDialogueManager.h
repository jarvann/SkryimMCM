#pragma once

#include <nlohmann/json.hpp>
#include <string>

namespace RE {
    class TESNPC;
}

namespace SkyrimMCP {

    using json = nlohmann::json;

    // FEAT-316: a made character's approved lines as dialogue in the running game (SkyrimMCP/Dialogue/LiveDialogue.cs). SkyLinkAI.esp
    // has 16 dialogue slots; a character in one is in that slot's three factions, ranked by how many greetings, topics and idle lines
    // are live (the pool's responses are conditioned on those ranks). A player topic's line is its in-memory name, set here; a
    // response's words are in the plugin file, which the server writes. No hooks: re-applied after every load (ReapplySlots).
    namespace LiveDialogueManager {
        // plan: {slot, greetings, topics, idles, prompts: [up to 4]}. Returns the voice type (its editor ID names the voice folder) and
        // the audition topic's form ID (said with Say).
        json Apply(const std::string& refId, const json& plan);
        // Out of every dialogue slot: factions off, its topics' lines back to "...".
        json Clear(const std::string& refId);
        // ReapplySlots: the entry's "talk" plan put back, or stray pool factions taken off a slot NPC that has none. Null when nothing to do.
        json Reapply(const json& entry, RE::TESNPC* npc);
    }

}
