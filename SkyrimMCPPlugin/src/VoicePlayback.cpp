#include "VoicePlayback.h"
#include "Helpers.h"

#include <RE/Skyrim.h>
#include <SKSE/SKSE.h>

#include <algorithm>
#include <cctype>
#include <format>

// windows.h (via SKSE) defines GetObject as GetObjectA, which hides BGSDefaultObjectManager::GetObject.
#ifdef GetObject
#undef GetObject
#endif

namespace SkyrimMCP::VoicePlayback {

    using json = nlohmann::json;

    namespace {
        // The line played last, so the next audition stops it instead of talking over it. Only a sound ID: the audio manager
        // owns the sound, so nothing dangles when this DLL is swapped.
        RE::BSSoundHandle g_last;

        // The flags and priority the engine's own loose-file sounds use (0x1A, as GetSoundHandle's default).
        constexpr std::uint32_t kSoundFlags = 0x1A;
        constexpr std::uint32_t kSoundPriority = 128;

        std::string Lower(std::string s) {
            std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            return s;
        }

        template <class T>
        T* DefaultObject(RE::DEFAULT_OBJECT a_object) {
            auto* objects = RE::BGSDefaultObjectManager::GetSingleton();
            return objects ? objects->GetObject<T>(a_object) : nullptr;
        }
    }

    json PlayFile(const std::string& dataPath, const std::string& refId, float volume) {
        std::string path = dataPath;
        std::replace(path.begin(), path.end(), '/', '\\');
        const auto lower = Lower(path);
        // Only SkyLink's own kind of file: a wav under Sound\, inside Data.
        if (lower.rfind("sound\\", 0) != 0 || lower.find("..") != std::string::npos || lower.find(':') != std::string::npos ||
            lower.size() < 10 || lower.substr(lower.size() - 4) != ".wav") {
            return {{"error", "path must be a Data-relative .wav under Sound\\ (got '" + dataPath + "')"}};
        }

        auto* manager = RE::BSAudioManager::GetSingleton();
        if (!manager) return {{"error", "The game's audio manager isn't available"}};

        // The engine's own file lookup (loose files and archives, MO2's too). A sound opened from a missing file still gets a
        // valid handle and plays silence, so check first.
        {
            RE::BSResourceNiBinaryStream stream{ path.c_str() };
            if (!stream.good()) {
                return {{"error", "The game can't see " + path + " (files added after the game started are seen from the next start)"},
                        {"notVisible", true}};
            }
        }

        RE::Actor* speaker = nullptr;
        if (!refId.empty()) {
            speaker = Helpers::ResolveActor(refId);
            if (!speaker) return {{"error", "Not an actor: " + refId}};
        }

        if (g_last.IsValid() && g_last.IsPlaying()) g_last.Stop();

        RE::BSResource::ID id;
        id.GenerateFromPath(path.c_str());
        RE::BSSoundHandle handle;
        manager->GetSoundHandleByFile(handle, id, kSoundFlags, kSoundPriority);
        if (!handle.IsValid()) return {{"error", "The game couldn't make a sound from " + path}};

        // Real dialogue follows the Voice slider: a sound made from a bare file has no category, so scale it here.
        float voiceSlider = 1.0f;
        if (auto* category = DefaultObject<RE::BGSSoundCategory>(RE::DEFAULT_OBJECT::kDialogueVoiceCategory)) {
            voiceSlider = std::clamp(category->GetCategoryVolume(), 0.0f, 1.0f);
        }
        const float level = std::clamp(volume, 0.0f, 1.0f) * voiceSlider;
        handle.SetVolume(level);

        json result = {{"path", path}, {"volume", level}, {"voiceSlider", voiceSlider}};
        if (speaker) {
            result["speaker"] = Helpers::GetRefName(speaker);
            auto* node = speaker->Get3D();
            if (node) {
                // Without an output model a file sound plays centred and at full level wherever it is; a real NPC line goes
                // through this one, which places it and rolls it off with distance. The player's own lines stay centred.
                if (!speaker->IsPlayerRef()) {
                    if (const auto* model = DefaultObject<RE::BGSSoundOutput>(RE::DEFAULT_OBJECT::kDialogueOutputModel3D)) {
                        handle.SetOutputModel(model);
                        result["outputModel"] = std::format("{:08X}", model->GetFormID());
                    }
                }
                handle.SetObjectToFollow(node);
                result["placed"] = true;
            } else {
                result["placed"] = false;
                result["note"] = "The speaker isn't loaded nearby, so the line plays without a position.";
            }
        }

        if (!handle.Play()) return {{"error", "The game didn't start the sound for " + path}};
        g_last = handle;
        result["played"] = true;
        result["soundId"] = handle.soundID;
        // A small file may be kept in the audio cache and replayed from memory after the file changes.
        result["cache"] = {{"enabled", manager->GetCacheEnabled()}, {"maxSizeForCachedSound", manager->maxSizeForCachedSound}};
        return result;
    }

    json Stop() {
        const bool playing = g_last.IsValid() && g_last.IsPlaying();
        if (playing) g_last.Stop();
        return {{"stopped", playing}};
    }

}
