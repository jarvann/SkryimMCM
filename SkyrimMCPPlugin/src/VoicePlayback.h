#pragma once

#include <nlohmann/json.hpp>
#include <string>

namespace SkyrimMCP {

    using json = nlohmann::json;

    // FEAT-293: plays a loose .wav through the game's own sound system, placed at an NPC like a real line of dialogue (the
    // Dialogue Output Model 3D default object) and scaled by the Voice slider. No lip movement: lip sync belongs to dialogue.
    // Logic DLL: a plain call on the game thread, no callbacks and nothing the game calls back into.
    namespace VoicePlayback {
        // dataPath: Data-relative, under Sound\ and ending in .wav. refId: the speaker to follow (empty: no position).
        // volume: 0-1 before the Voice slider. Stops the previous line played this way first.
        json PlayFile(const std::string& dataPath, const std::string& refId, float volume);
        // Stops the line played last, if it still plays.
        json Stop();
    }

}
