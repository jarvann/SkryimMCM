#include "LiveDialogueManager.h"
#include "Helpers.h"

#include <RE/Skyrim.h>
#include <SKSE/SKSE.h>

#include <algorithm>
#include <format>
#include <string_view>
#include <vector>

namespace SkyrimMCP::LiveDialogueManager {

    namespace {
        // SkyLinkAI.esp, kept in step with LiveDialogue.cs and build-slot-plugin.py; fixed once released.
        constexpr std::string_view kPlugin = "SkyLinkAI.esp";
        constexpr RE::FormID kFactionBase = 0xBA0;
        constexpr RE::FormID kSlotBase = 0xBD0;
        constexpr RE::FormID kSlotStride = 20;
        constexpr int kSlots = 16;
        constexpr int kTopics = 4;
        constexpr int kMaxRank[3] = { 2, 4, 2 };  // greetings, topics, idle lines
        constexpr const char* kPlaceholder = "...";

        RE::TESFaction* Faction(int slot, int kind) {
            auto* data = RE::TESDataHandler::GetSingleton();
            return data ? data->LookupForm<RE::TESFaction>(kFactionBase + 3 * slot + kind, kPlugin) : nullptr;
        }

        RE::TESTopic* Topic(int slot, int j) {
            auto* data = RE::TESDataHandler::GetSingleton();
            return data ? data->LookupForm<RE::TESTopic>(kSlotBase + kSlotStride * slot + 5 + 3 * j, kPlugin) : nullptr;
        }

        RE::TESTopic* AuditionTopic(int slot) {
            auto* data = RE::TESDataHandler::GetSingleton();
            return data ? data->LookupForm<RE::TESTopic>(kSlotBase + kSlotStride * slot + 16, kPlugin) : nullptr;
        }

        bool IsPoolFaction(const RE::TESFaction* f) {
            auto* file = f ? f->GetFile(0) : nullptr;
            if (!file || file->GetFilename() != kPlugin) return false;
            const auto id = f->GetLocalFormID();
            return id >= kFactionBase && id < kFactionBase + 3 * kSlots;
        }

        RE::Actor* SlotActor(const std::string& refId, RE::TESNPC*& npc) {
            RE::TESForm* form = nullptr;
            try { form = refId.empty() ? nullptr : RE::TESForm::LookupByID(Helpers::ParseFormId(refId)); } catch (...) {}
            auto* actor = form ? form->As<RE::Actor>() : nullptr;
            npc = actor ? actor->GetActorBase() : nullptr;
            auto* file = npc ? npc->GetFile(0) : nullptr;
            return npc && file && file->GetFilename() == kPlugin ? actor : nullptr;
        }

        // The rank a faction has on the record (-128: not a member).
        int BaseRank(RE::TESNPC* npc, RE::TESFaction* f) {
            for (const auto& r : npc->factions) if (r.faction == f) return r.rank;
            return -128;
        }

        // Base record and the loaded actor both, as SetFamily does; the record change is kept by saves (kFactions).
        bool SetRank(RE::TESNPC* npc, RE::Actor* actor, RE::TESFaction* f, int rank) {
            if (BaseRank(npc, f) == rank) return false;
            auto& list = npc->factions;
            for (std::uint32_t i = list.size(); i-- > 0;) if (list[i].faction == f) list.erase(list.begin() + i);
            if (rank >= 0) list.push_back(RE::FACTION_RANK{ f, static_cast<std::int8_t>(rank) });
            if (actor) {
                actor->RemoveFromFaction(f);
                if (rank >= 0) actor->AddToFaction(f, static_cast<std::int8_t>(rank));
            }
            npc->AddChange(RE::TESNPC::ChangeFlags::kFactions);
            return true;
        }

        // Off every pool faction except those of keepSlot (-1: all).
        int RemoveOthers(RE::TESNPC* npc, RE::Actor* actor, int keepSlot) {
            std::vector<RE::TESFaction*> drop;
            for (const auto& r : npc->factions) {
                if (!IsPoolFaction(r.faction)) continue;
                const int slot = static_cast<int>((r.faction->GetLocalFormID() - kFactionBase) / 3);
                if (slot != keepSlot) drop.push_back(r.faction);
            }
            for (auto* f : drop) SetRank(npc, actor, f, -1);
            return static_cast<int>(drop.size());
        }

        bool SetPrompt(RE::TESTopic* topic, const std::string& text) {
            if (!topic) return false;
            const char* now = topic->fullName.c_str();
            if (now && text == now) return false;
            topic->fullName = text.c_str();
            return true;
        }

        json ApplyPlan(RE::TESNPC* npc, RE::Actor* actor, const json& plan, bool& changed) {
            const int slot = plan.value("slot", -1);
            if (slot < 0 || slot >= kSlots) return {{"error", std::format("dialogue slot {} isn't 0 to {}", slot, kSlots - 1)}};
            if (!Faction(slot, 0) || !AuditionTopic(slot))
                return {{"error", "SkyLinkAI.esp in this game has no live dialogue (it is older than SkyLink AI 1.7.1): install the new plugin and its Seq file, and restart"}};
            changed |= RemoveOthers(npc, actor, slot) > 0;
            const char* keys[3] = { "greetings", "topics", "idles" };
            for (int kind = 0; kind < 3; ++kind) {
                const int rank = std::clamp(plan.value(keys[kind], 0), 0, kMaxRank[kind]);
                if (auto* f = Faction(slot, kind)) changed |= SetRank(npc, actor, f, rank);
            }
            json prompts = plan.contains("prompts") && plan["prompts"].is_array() ? plan["prompts"] : json::array();
            for (int j = 0; j < kTopics; ++j) {
                const std::string text = j < static_cast<int>(prompts.size()) && prompts[j].is_string() ? prompts[j].get<std::string>() : kPlaceholder;
                changed |= SetPrompt(Topic(slot, j), text);
            }
            auto* voice = npc->voiceType;
            const char* voiceId = voice ? voice->GetFormEditorID() : nullptr;
            return {{"slot", slot}, {"voiceType", voiceId && *voiceId ? json(voiceId) : json(nullptr)},
                    {"auditionTopic", std::format("{:08X}", AuditionTopic(slot)->GetFormID())}};
        }
    }

    json Apply(const std::string& refId, const json& plan) {
        RE::TESNPC* npc = nullptr;
        auto* actor = SlotActor(refId, npc);
        if (!actor) return {{"error", "Not a SkyLink slot character: " + refId}};
        bool changed = false;
        auto result = ApplyPlan(npc, actor, plan, changed);
        if (result.contains("error")) return result;
        result["refId"] = refId;
        result["changed"] = changed;
        return result;
    }

    json Clear(const std::string& refId) {
        RE::TESNPC* npc = nullptr;
        auto* actor = SlotActor(refId, npc);
        if (!actor) return {{"error", "Not a SkyLink slot character: " + refId}};
        int slot = -1;
        for (const auto& r : npc->factions)
            if (IsPoolFaction(r.faction)) slot = static_cast<int>((r.faction->GetLocalFormID() - kFactionBase) / 3);
        const int removed = RemoveOthers(npc, actor, -1);
        if (slot >= 0) for (int j = 0; j < kTopics; ++j) SetPrompt(Topic(slot, j), kPlaceholder);
        return {{"refId", refId}, {"factionsRemoved", removed}, {"slot", slot >= 0 ? json(slot) : json(nullptr)}};
    }

    json Reapply(const json& entry, RE::TESNPC* npc) {
        if (!npc) return nullptr;
        RE::Actor* actor = nullptr;
        if (entry.contains("refId") && entry["refId"].is_string()) {
            RE::TESForm* form = nullptr;
            try { form = RE::TESForm::LookupByID(Helpers::ParseFormId(entry["refId"].get<std::string>())); } catch (...) {}
            actor = form ? form->As<RE::Actor>() : nullptr;
            if (actor && actor->GetActorBase() != npc) actor = nullptr;
        }
        const bool has = entry.contains("talk") && entry["talk"].is_object() && entry["talk"].contains("plan") && entry["talk"]["plan"].is_object();
        if (!has) {
            // A slot record reused by a new character can still carry the last one's dialogue factions (saves keep them).
            const int removed = RemoveOthers(npc, actor, -1);
            return removed > 0 ? json{{"strayFactionsRemoved", removed}} : json(nullptr);
        }
        bool changed = false;
        auto result = ApplyPlan(npc, actor, entry["talk"]["plan"], changed);
        result["changed"] = changed;
        return result;
    }
}
