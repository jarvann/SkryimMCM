#include "BehaviourManager.h"
#include "Helpers.h"

#include <RE/Skyrim.h>
#include <SKSE/SKSE.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <format>
#include <string_view>
#include <vector>

namespace SkyrimMCP::BehaviourManager {

    namespace {
        // SkyLinkAI.esp (scripts/build-slot-plugin.py): place keywords from 0xB00, then per behaviour slot eight object IDs from 0xB10
        // holding six packages. Fixed once released: saves can refer to them.
        constexpr std::string_view kPlugin = "SkyLinkAI.esp";
        constexpr RE::FormID kKeywordBase = 0xB00;
        constexpr RE::FormID kPackageBase = 0xB10;
        constexpr int kSlots = 16;
        constexpr int kStride = 8;
        enum Place : int { kHome = 0, kSleep = 1, kWork = 2, kGuard = 3, kPlaceCount = 4 };
        // Package index -> the place it uses: sleep, breakfast, dinner, work, guard, home.
        constexpr std::array<int, 6> kPackagePlace = { kSleep, kHome, kHome, kWork, kGuard, kHome };
        constexpr int kHomePackage = 5;  // any time: no hours to set
        constexpr RE::FormID kStayPut = 0x000956B8;  // DefaultSandboxCurrentLocation256, the slot NPCs' own package
        constexpr RE::FormID kXMarker = 0x0000003B;

        RE::TESForm* FromHex(const std::string& id) {
            try { return id.empty() ? nullptr : RE::TESForm::LookupByID(Helpers::ParseFormId(id)); } catch (...) { return nullptr; }
        }

        std::string Hex(RE::FormID id) { return std::format("{:08X}", id); }

        json StableId(RE::TESForm* form) {
            auto* file = form ? form->GetFile(0) : nullptr;
            if (!file) return nullptr;
            return std::format("{}|{:06X}", file->GetFilename(), form->GetLocalFormID());
        }

        bool Persistent(const RE::TESObjectREFR* ref) {
            return (ref->GetFormFlags() & RE::TESForm::RecordFlags::kPersistent) != 0;
        }

        RE::BGSKeyword* Keyword(int place) {
            auto* data = RE::TESDataHandler::GetSingleton();
            return data && place >= 0 && place < kPlaceCount ? data->LookupForm<RE::BGSKeyword>(kKeywordBase + place, kPlugin) : nullptr;
        }

        RE::TESPackage* Package(int slot, int index) {
            auto* data = RE::TESDataHandler::GetSingleton();
            if (!data || slot < 0 || slot >= kSlots || index < 0 || index >= static_cast<int>(kPackagePlace.size())) return nullptr;
            return data->LookupForm<RE::TESPackage>(kPackageBase + slot * kStride + index, kPlugin);
        }

        json Where(RE::TESObjectREFR* ref) {
            auto* cell = ref->GetParentCell();
            auto* location = ref->GetCurrentLocation();
            const auto p = ref->GetPosition();
            return {{"refId", Hex(ref->GetFormID())},
                    {"base", ref->GetBaseObject() ? json(Hex(ref->GetBaseObject()->GetFormID())) : json(nullptr)},
                    {"x", p.x}, {"y", p.y}, {"z", p.z},
                    {"cell", cell && cell->GetFullName() && *cell->GetFullName() ? json(cell->GetFullName()) : json(nullptr)},
                    {"location", location && location->GetName() && *location->GetName() ? json(location->GetName()) : json(nullptr)}};
        }

        // The nearest persistent reference of the base game (markers first, then beds and seats), for an export: an alias can only be
        // given a reference that always exists and that every player has.
        json NearestLasting(RE::TESObjectREFR* at) {
            static constexpr std::string_view kBase[] = { "Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm" };
            auto* cell = at->GetParentCell();
            if (!cell) return nullptr;
            const auto origin = at->GetPosition();
            RE::TESObjectREFR* best = nullptr;
            float bestScore = 1e9f;
            const char* bestKind = nullptr;
            auto visit = [&](RE::TESObjectREFR* ref) {
                if (!ref || ref == at || ref->IsDisabled() || !Persistent(ref) || ref->Is(RE::FormType::ActorCharacter)) return RE::BSContainer::ForEachResult::kContinue;
                auto* file = ref->GetFile(0);
                auto* base = ref->GetBaseObject();
                if (!file || !base || std::find(std::begin(kBase), std::end(kBase), file->GetFilename()) == std::end(kBase)) return RE::BSContainer::ForEachResult::kContinue;
                int rank = -1;
                const char* kind = nullptr;
                if (base->GetFormID() == 0x34 || base->GetFormID() == kXMarker) { rank = 0; kind = "marker"; }
                else if (base->Is(RE::FormType::Furniture)) { rank = 1; kind = "bed, seat or idle spot"; }
                else if (base->GetFormID() == 0x10) { rank = 2; kind = "map marker"; }
                if (rank < 0) return RE::BSContainer::ForEachResult::kContinue;
                const float d = ref->GetPosition().GetDistance(origin);
                if (d > 2500.0f) return RE::BSContainer::ForEachResult::kContinue;
                const float score = d + rank * 300.0f;
                if (score < bestScore) { bestScore = score; best = ref; bestKind = kind; }
                return RE::BSContainer::ForEachResult::kContinue;
            };
            if (cell->IsInteriorCell()) cell->ForEachReference(visit);
            else if (auto* tes = RE::TES::GetSingleton()) tes->ForEachReferenceInRange(at, 2500.0f, visit);
            if (!best) return nullptr;
            return {{"stableId", StableId(best)}, {"refId", Hex(best->GetFormID())}, {"what", bestKind}, {"distance", std::round(best->GetPosition().GetDistance(origin))}};
        }

        // A link's target as the plan names it, checked: the same base object at the same spot, so a reference ID reused by something
        // else in another save isn't taken (SkyLink's slots are shared by every save of the game).
        RE::TESObjectREFR* LinkTarget(const json& link, std::string& why) {
            auto* ref = FromHex(link.value("ref", std::string()));
            auto* target = ref ? ref->As<RE::TESObjectREFR>() : nullptr;
            if (!target || target->IsDeleted()) { why = "not in this save"; return nullptr; }
            if (link.contains("base") && link["base"].is_string()) {
                auto* base = target->GetBaseObject();
                if (!base || Hex(base->GetFormID()) != link["base"].get<std::string>()) { why = "a different object in this save"; return nullptr; }
            }
            if (link.contains("x") && link["x"].is_number()) {
                const RE::NiPoint3 p{ link.value("x", 0.0f), link.value("y", 0.0f), link.value("z", 0.0f) };
                if (target->GetPosition().GetDistance(p) > 64.0f) { why = "moved, or a different object in this save"; return nullptr; }
            }
            if (!Persistent(target)) { why = "not a lasting reference"; return nullptr; }
            return target;
        }

        RE::Actor* SlotActor(const std::string& refId, RE::TESNPC*& npc) {
            auto* form = FromHex(refId);
            auto* actor = form ? form->As<RE::Actor>() : nullptr;
            npc = actor ? actor->GetActorBase() : nullptr;
            auto* file = npc ? npc->GetFile(0) : nullptr;
            if (!npc || !file || file->GetFilename() != kPlugin) return nullptr;
            return actor;
        }

        std::vector<RE::TESPackage*> CurrentList(RE::TESNPC* npc) {
            std::vector<RE::TESPackage*> list;
            for (auto* p : npc->aiPackages.packages) list.push_back(p);
            return list;
        }

        void SetList(RE::TESNPC* npc, const std::vector<RE::TESPackage*>& list) {
            npc->aiPackages.packages.clear();
            for (auto it = list.rbegin(); it != list.rend(); ++it) npc->aiPackages.packages.push_front(*it);
        }

        // The plan on the character: hours on the slot's packages, links to the places that exist in this save, and the package list
        // (the packages whose place was found, in order, then the stay-put package). changed: whether anything differed.
        json ApplyPlan(RE::Actor* actor, RE::TESNPC* npc, const json& plan, bool& changed) {
            json report = {{"skipped", json::array()}};
            const int slot = plan.value("slot", -1);
            if (slot < 0 || slot >= kSlots) return {{"error", std::format("behaviour slot {} isn't 0 to {}", slot, kSlots - 1)}};
            if (!Keyword(kHome) || !Package(slot, kHomePackage))
                return {{"error", "SkyLinkAI.esp in this game has no behaviour packages (it is older than SkyLink AI 1.7): install the 1.7 plugin and restart"}};
            std::array<bool, kPlaceCount> linked{};
            if (plan.contains("links") && plan["links"].is_array()) {
                for (const auto& link : plan["links"]) {
                    const int place = link.value("place", -1);
                    auto* keyword = Keyword(place);
                    if (!keyword) continue;
                    std::string why;
                    auto* target = LinkTarget(link, why);
                    if (!target) { report["skipped"].push_back({{"place", place}, {"why", why}}); continue; }
                    linked[place] = true;
                    if (actor && actor->GetLinkedRef(keyword) != target) {
                        actor->extraList.SetLinkedRef(target, keyword);
                        changed = true;
                    }
                }
            }
            std::vector<RE::TESPackage*> list;
            if (plan.contains("packages") && plan["packages"].is_array()) {
                for (const auto& p : plan["packages"]) {
                    const int index = p.value("index", -1);
                    auto* package = Package(slot, index);
                    if (!package) continue;
                    if (!linked[kPackagePlace[index]]) continue;  // its place isn't in this save: reported above
                    if (index != kHomePackage) {
                        auto& s = package->packSched.psData;
                        const auto hour = static_cast<std::int8_t>(std::clamp(p.value("hour", 0), 0, 23));
                        const auto minutes = std::clamp(p.value("minutes", 60), 1, 24 * 60);
                        if (s.hour != hour || s.duration != minutes) {
                            s.hour = hour;
                            s.minute = -1;
                            s.duration = minutes;
                            changed = true;
                        }
                    }
                    list.push_back(package);
                }
            }
            if (auto* stay = RE::TESForm::LookupByID<RE::TESPackage>(kStayPut)) list.push_back(stay);
            if (CurrentList(npc) != list) {
                SetList(npc, list);
                changed = true;
            }
            report["packages"] = static_cast<int>(list.size()) - 1;
            return report;
        }

        json PackageInfo(RE::TESPackage* p) {
            if (!p) return nullptr;
            const char* edid = p->GetFormEditorID();
            json j = {{"formId", Hex(p->GetFormID())}, {"stableId", StableId(p)}};
            if (edid && *edid) j["editorId"] = edid;
            return j;
        }
    }

    json Place(const json& params) {
        const auto mode = params.value("mode", std::string("here"));
        auto* player = RE::PlayerCharacter::GetSingleton();
        if (!player || !player->GetParentCell()) return {{"error", "The player isn't in the world"}};
        RE::TESObjectREFR* at = nullptr;
        if (mode == "ref") {
            auto* form = FromHex(params.value("refId", std::string()));
            at = form ? form->As<RE::TESObjectREFR>() : nullptr;
            // Steam test 2026-11-28: Lakeview's grindstone and tanning rack (listed by GetNearbyObjects) were refused as "not a reference
            // in the world": they are switched off until built. Say which.
            const auto asked = params.value("refId", std::string());
            if (!at || at->IsDeleted()) return {{"error", "Not a reference in the world: " + asked}};
            if (at->IsDisabled())
                return {{"error", "That object (" + asked + ") is switched off in the game: not built yet (Hearthfire and home mods keep unbuilt "
                                  "crafting stations switched off) or removed by a script. Use one that is there, or 'here' where the player stands."}};
            if (at->Is(RE::FormType::ActorCharacter)) return {{"error", "A place can't be a character"}};
            if (Persistent(at)) {
                auto where = Where(at);
                where["placed"] = false;
                where["lasting"] = NearestLasting(at);
                return where;
            }
        } else if (mode != "here") {
            return {{"error", "mode must be 'here' or 'ref'"}};
        }
        // A marker of SkyLink's own: lasting (the save keeps it wherever the player goes), invisible, on the spot.
        auto* base = RE::TESForm::LookupByID<RE::TESBoundObject>(kXMarker);
        if (!base) return {{"error", "The game's XMarker wasn't found"}};
        auto marker = player->PlaceObjectAtMe(base, true);
        if (!marker) return {{"error", "PlaceObjectAtMe returned nothing"}};
        const auto spot = at ? at->GetPosition() : player->GetPosition();
        marker->SetPosition(spot);
        marker->SetAngle(RE::NiPoint3{ 0.0f, 0.0f, at ? at->GetAngleZ() : player->GetAngleZ() });
        auto where = Where(marker.get());
        where["placed"] = true;
        where["lasting"] = NearestLasting(marker.get());
        return where;
    }

    json Apply(const std::string& refId, const json& plan) {
        RE::TESNPC* npc = nullptr;
        auto* actor = SlotActor(refId, npc);
        if (!actor) return {{"error", "Not a SkyLink slot character: " + refId}};
        bool changed = false;
        auto report = ApplyPlan(actor, npc, plan, changed);
        if (report.contains("error")) return report;
        if (changed) actor->EvaluatePackage(true, false);
        report["refId"] = refId;
        report["changed"] = changed;
        report["following"] = actor->IsPlayerTeammate();
        report["current"] = PackageInfo(actor->GetCurrentPackage());
        return report;
    }

    json Clear(const std::string& refId) {
        RE::TESNPC* npc = nullptr;
        auto* actor = SlotActor(refId, npc);
        if (!actor) return {{"error", "Not a SkyLink slot character: " + refId}};
        int unlinked = 0;
        for (int place = 0; place < kPlaceCount; ++place) {
            auto* keyword = Keyword(place);
            if (keyword && actor->GetLinkedRef(keyword)) {
                actor->extraList.SetLinkedRef(nullptr, keyword);
                ++unlinked;
            }
        }
        std::vector<RE::TESPackage*> list;
        if (auto* stay = RE::TESForm::LookupByID<RE::TESPackage>(kStayPut)) list.push_back(stay);
        SetList(npc, list);
        actor->EvaluatePackage(true, false);
        return {{"refId", refId}, {"cleared", true}, {"unlinked", unlinked}, {"current", PackageInfo(actor->GetCurrentPackage())}};
    }

    json Status(const std::string& refId) {
        RE::TESNPC* npc = nullptr;
        auto* actor = SlotActor(refId, npc);
        if (!actor) return {{"error", "Not a SkyLink slot character: " + refId}};
        json links = json::array();
        for (int place = 0; place < kPlaceCount; ++place) {
            auto* keyword = Keyword(place);
            auto* target = keyword ? actor->GetLinkedRef(keyword) : nullptr;
            if (target) links.push_back({{"place", place}, {"ref", Hex(target->GetFormID())}});
        }
        json packages = json::array();
        for (auto* p : npc->aiPackages.packages) packages.push_back(PackageInfo(p));
        return {{"refId", refId}, {"current", PackageInfo(actor->GetCurrentPackage())}, {"packages", packages}, {"links", links},
                {"following", actor->IsPlayerTeammate()}, {"behaviourPackagesInstalled", Package(0, kHomePackage) != nullptr}};
    }

    json Reapply(const json& entry, RE::TESNPC* npc) {
        if (!npc || !entry.contains("behaviour") || !entry["behaviour"].is_object() || !entry["behaviour"].contains("plan")) return nullptr;
        RE::Actor* actor = nullptr;
        if (entry.contains("refId") && entry["refId"].is_string()) {
            auto* form = FromHex(entry["refId"].get<std::string>());
            actor = form ? form->As<RE::Actor>() : nullptr;
            if (actor && actor->GetActorBase() != npc) actor = nullptr;
        }
        bool changed = false;
        auto report = ApplyPlan(actor, npc, entry["behaviour"]["plan"], changed);
        if (changed && actor) actor->EvaluatePackage(false, false);
        report["changed"] = changed;
        return report;
    }
}
