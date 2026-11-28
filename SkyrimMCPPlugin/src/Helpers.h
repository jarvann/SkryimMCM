#pragma once

#include <RE/Skyrim.h>
#include <SKSE/SKSE.h>

#include <excpt.h>
#include <format>
#include <stdexcept>
#include <cctype>
#include <algorithm>
#include <iterator>
#include <string_view>
#include <mutex>
#include <optional>
#include <string>
#include <filesystem>
#include <utility>
#include <vector>
#include <unordered_map>

#include <nlohmann/json.hpp>

namespace SkyrimMCP::Helpers {

    using json = nlohmann::json;

    // ==================== Form ID / Actor Value Helpers ====================

    // Strict: the whole string must be 1-8 hex digits (optional 0x, surrounding spaces allowed).
    // std::stoul alone stops at the first non-hex character, so a name like "Forsworn" parsed as
    // 0xF (gold) and "Beef" as 0xBEEF: TransferItems then matched the player's gold (2026-11-16).
    // BUG-083: game and mod strings are in the game's code page (Windows-1252 for most languages), not UTF-8; one accented
    // quest name made the blueprint fail to serialise. Valid UTF-8 is kept as is; anything else is read as Windows-1252.
    inline std::string Utf8(const char* text) {
        if (!text) return {};
        const auto* p = reinterpret_cast<const unsigned char*>(text);
        bool valid = true;
        for (size_t i = 0; p[i];) {
            const unsigned char c = p[i];
            int extra = c < 0x80 ? 0 : (c >> 5) == 0x6 ? 1 : (c >> 4) == 0xE ? 2 : (c >> 3) == 0x1E ? 3 : -1;
            if (extra < 0) { valid = false; break; }
            for (int k = 1; k <= extra; ++k) {
                if ((p[i + k] & 0xC0) != 0x80) { valid = false; break; }
            }
            if (!valid) break;
            i += extra + 1;
        }
        if (valid) return text;
        static const char16_t k80[32] = {0x20AC, 0xFFFD, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021, 0x02C6, 0x2030, 0x0160,
                                         0x2039, 0x0152, 0xFFFD, 0x017D, 0xFFFD, 0xFFFD, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022,
                                         0x2013, 0x2014, 0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0xFFFD, 0x017E, 0x0178};
        std::string out;
        for (size_t i = 0; p[i]; ++i) {
            unsigned cp = p[i] < 0x80 ? p[i] : p[i] < 0xA0 ? k80[p[i] - 0x80] : p[i];
            if (cp < 0x80) out += static_cast<char>(cp);
            else if (cp < 0x800) { out += static_cast<char>(0xC0 | (cp >> 6)); out += static_cast<char>(0x80 | (cp & 0x3F)); }
            else { out += static_cast<char>(0xE0 | (cp >> 12)); out += static_cast<char>(0x80 | ((cp >> 6) & 0x3F)); out += static_cast<char>(0x80 | (cp & 0x3F)); }
        }
        return out;
    }

    // BUG-088: this game's own "My Games" folder (Skyrim Special Edition, ... GOG, VR): SKSE's log folder's parent. State kept
    // under a fixed "Skyrim Special Edition" path was shared between the Steam and GOG games.
    inline std::filesystem::path GameDocumentsFolder() {
        if (auto logDir = SKSE::log::log_directory()) return logDir->parent_path();
        return {};
    }

    // BUG-090: the save system's character ID (the 8-digit hex in save file names, e.g. Save102_0369832C_...), which tells
    // two characters with the same name and race apart. Empty when there is none yet (the main menu).
    inline std::string CharacterId() {
        // The save system keeps the last character's ID at the main menu and while the next save loads (seen in game: at the
        // menu the ID still read the last character while the player record was the default Prisoner, and a write landed on
        // that character). No ID at the main menu, during a load, or before the player's 3D exists.
        // The character menu too: leaving it after naming a character gives a new ID (seen: 80D21D10 became 934E9087).
        if (auto* ui = RE::UI::GetSingleton();
            ui && (ui->IsMenuOpen("Main Menu") || ui->IsMenuOpen("Loading Menu") || ui->IsMenuOpen("RaceSex Menu"))) return {};
        auto* player = RE::PlayerCharacter::GetSingleton();
        if (!player || !player->Get3D(false) || !player->GetParentCell()) return {};
        auto* saves = RE::BGSSaveLoadManager::GetSingleton();
        if (!saves || saves->currentCharacterID == 0) return {};
        return std::format("{:08X}", saves->currentCharacterID);
    }

    // BUG-091: in a loaded game with the character ID at 0 (a console-made save was loaded before SkyLink kept the ID in its
    // co-save): not "no game yet" but "lost", which RepairCharacterId fixes.
    inline bool CharacterIdLost() {
        if (auto* ui = RE::UI::GetSingleton();
            ui && (ui->IsMenuOpen("Main Menu") || ui->IsMenuOpen("Loading Menu") || ui->IsMenuOpen("RaceSex Menu"))) return false;
        auto* player = RE::PlayerCharacter::GetSingleton();
        if (!player || !player->Get3D(false) || !player->GetParentCell()) return false;
        auto* saves = RE::BGSSaveLoadManager::GetSingleton();
        return saves && saves->currentCharacterID == 0;
    }

    // BUG-114: whether a piece of armour has a model for this actor's race and sex. An addon made for one race only (Deep Elf
    // clothes on a Nord) is worn but shows nothing: the character looked unclothed (Steam, 2026-11-24). Armour without addons
    // (nothing to draw) counts as showing.
    inline bool ArmorShowsOn(RE::TESObjectARMO* armor, RE::Actor* actor) {
        auto* npc = actor ? actor->GetActorBase() : nullptr;
        auto* race = actor ? actor->GetRace() : nullptr;
        if (!armor || !npc || !race || armor->armorAddons.empty()) return true;
        const auto sex = npc->GetSex() == RE::SEX::kFemale ? RE::SEXES::kFemale : RE::SEXES::kMale;
        for (auto* addon : armor->armorAddons) {
            if (!addon) continue;
            const bool fits = addon->IsValidRace(race) || (race->armorParentRace && addon->IsValidRace(race->armorParentRace));
            const char* model = addon->bipedModels[sex].GetModel();
            const char* other = addon->bipedModels[1 - sex].GetModel();
            if (fits && ((model && *model) || (other && *other))) return true;
        }
        return false;
    }

    inline RE::FormID ParseFormId(const std::string& text) {
        std::size_t start = text.find_first_not_of(" \t");
        std::size_t end = text.find_last_not_of(" \t");
        if (start == std::string::npos) throw std::invalid_argument("empty FormID");
        std::string hex = text.substr(start, end - start + 1);
        if (hex.size() > 2 && hex[0] == '0' && (hex[1] == 'x' || hex[1] == 'X')) hex = hex.substr(2);
        if (hex.empty() || hex.size() > 8 ||
            !std::all_of(hex.begin(), hex.end(), [](unsigned char c) { return std::isxdigit(c) != 0; })) {
            throw std::invalid_argument("not a FormID: " + text);
        }
        return static_cast<RE::FormID>(std::stoul(hex, nullptr, 16));
    }

    inline std::optional<RE::ActorValue> ResolveActorValue(const std::string& attribute) {
        static const std::unordered_map<std::string, RE::ActorValue> map = {
            {"health", RE::ActorValue::kHealth}, {"magicka", RE::ActorValue::kMagicka},
            {"stamina", RE::ActorValue::kStamina}, {"carryweight", RE::ActorValue::kCarryWeight},
            {"speedmult", RE::ActorValue::kSpeedMult}, {"onehanded", RE::ActorValue::kOneHanded},
            {"twohanded", RE::ActorValue::kTwoHanded}, {"archery", RE::ActorValue::kArchery},
            {"block", RE::ActorValue::kBlock}, {"smithing", RE::ActorValue::kSmithing},
            {"heavyarmor", RE::ActorValue::kHeavyArmor}, {"lightarmor", RE::ActorValue::kLightArmor},
            {"pickpocket", RE::ActorValue::kPickpocket}, {"lockpicking", RE::ActorValue::kLockpicking},
            {"sneak", RE::ActorValue::kSneak}, {"alchemy", RE::ActorValue::kAlchemy},
            {"speech", RE::ActorValue::kSpeech}, {"alteration", RE::ActorValue::kAlteration},
            {"conjuration", RE::ActorValue::kConjuration}, {"destruction", RE::ActorValue::kDestruction},
            {"illusion", RE::ActorValue::kIllusion}, {"restoration", RE::ActorValue::kRestoration},
            {"enchanting", RE::ActorValue::kEnchanting},
        };
        auto it = map.find(attribute);
        if (it != map.end()) return it->second;
        return std::nullopt;
    }

    // ==================== Actor Values ====================

    // The maximum the game's own bars use: base value plus permanent modifiers (perks, gear,
    // racial bonuses) plus temporary ones (potions, spells). GetBaseActorValue alone gave
    // "magicka 150 of 100" on a Breton (BUG-015).
    inline float ActorValueMax(RE::Actor* actor, RE::ActorValue av) {
        return actor ? actor->GetActorValueMax(av) : 0.0f;
    }

    // ==================== Actor Resolution ====================

    inline RE::Actor* ResolveActor(const std::string& refId = "") {
        if (refId.empty() || refId == "player") {
            return RE::PlayerCharacter::GetSingleton();
        }
        auto* form = RE::TESForm::LookupByID(ParseFormId(refId));
        return form ? form->As<RE::Actor>() : nullptr;
    }

    // ==================== Name Resolution ====================

    inline std::string GetRefName(RE::TESObjectREFR* ref) {
        if (!ref) return "unknown";
        auto name = ref->GetName();
        return (name && name[0]) ? name : std::format("{:08X}", ref->GetFormID());
    }

    inline std::string GetFormName(RE::FormID formId) {
        auto* form = RE::TESForm::LookupByID(formId);
        if (!form) return std::format("{:08X}", formId);
        auto name = form->GetName();
        return (name && name[0]) ? name : std::format("{:08X}", formId);
    }

    // ==================== Spell / Magic Helpers ====================

    inline std::string ActorValueToSchool(RE::ActorValue av) {
        switch (av) {
            case RE::ActorValue::kAlteration: return "Alteration";
            case RE::ActorValue::kConjuration: return "Conjuration";
            case RE::ActorValue::kDestruction: return "Destruction";
            case RE::ActorValue::kIllusion: return "Illusion";
            case RE::ActorValue::kRestoration: return "Restoration";
            case RE::ActorValue::kEnchanting: return "Enchanting";
            default: return "Other";
        }
    }

    inline std::string SpellTypeToString(RE::MagicSystem::SpellType type) {
        switch (type) {
            case RE::MagicSystem::SpellType::kSpell: return "spell";
            case RE::MagicSystem::SpellType::kDisease: return "disease";
            case RE::MagicSystem::SpellType::kPower: return "power";
            case RE::MagicSystem::SpellType::kLesserPower: return "lesserPower";
            case RE::MagicSystem::SpellType::kAbility: return "ability";
            case RE::MagicSystem::SpellType::kPoison: return "poison";
            case RE::MagicSystem::SpellType::kAddiction: return "addiction";
            case RE::MagicSystem::SpellType::kVoicePower: return "shout";
            default: return "other";
        }
    }

    // ==================== Console Output Capture ====================
    //
    // INFRA-005: lastMessage holds only the last line a command printed, so multi-line output (sqv, help) was lost. The
    // console log also keeps everything printed in `buffer`: mark it before a command and take what was added after. The
    // buffer is trimmed when it grows long, so the mark keeps the tail of the old text and finds it again rather than
    // trusting the old length. lastMessage stays the fallback when the buffer shows nothing new.

    struct ConsoleMark {
        std::string tail;
        std::size_t size = 0;
    };

    inline std::string ConsoleBufferText() {
        auto* console = RE::ConsoleLog::GetSingleton();
        const char* text = console ? console->buffer.c_str() : nullptr;
        return text ? std::string(text) : std::string{};
    }

    inline ConsoleMark MarkConsole() {
        auto* console = RE::ConsoleLog::GetSingleton();
        if (console) std::memset(console->lastMessage, 0, sizeof(console->lastMessage));
        const auto text = ConsoleBufferText();
        ConsoleMark mark;
        mark.size = text.size();
        mark.tail = text.size() > 256 ? text.substr(text.size() - 256) : text;
        return mark;
    }

    inline std::string ConsoleSince(const ConsoleMark& mark) {
        const auto text = ConsoleBufferText();
        std::string added;
        if (mark.tail.empty()) {
            added = text;
        } else if (auto at = text.rfind(mark.tail); at != std::string::npos) {
            added = text.substr(at + mark.tail.size());
        } else if (text.size() > mark.size) {
            added = text.substr(mark.size);
        }
        // Trim the newlines the console puts around each line.
        while (!added.empty() && (added.front() == '\n' || added.front() == '\r')) added.erase(added.begin());
        while (!added.empty() && (added.back() == '\n' || added.back() == '\r')) added.pop_back();
        if (added.empty()) {
            auto* console = RE::ConsoleLog::GetSingleton();
            if (console) added = std::string(console->lastMessage);
        }
        return added;
    }

    // BUG-081: windows drawn through SKSE Menu Framework (ImGui: OBody's preset window and others) never appear in the game's
    // menu list, so a face edit read as allowed under OBody's window. The framework exports IsAnyBlockingWindowOpened.
    inline bool MenuFrameworkWindowOpen() {
        auto module = REX::W32::GetModuleHandleW(L"SKSEMenuFramework.dll");
        if (!module) return false;
        using Fn = bool (*)();
        auto fn = reinterpret_cast<Fn>(REX::W32::GetProcAddress(module, "IsAnyBlockingWindowOpened"));
        return fn && fn();
    }

    // FEAT-259: is the player free to be moved (Teleport, studio trips)? Each reason that blocks it, plus warnings that don't.
    // The engine states that leave something broken if she is moved out of them: menus, combat, dialogue, kill moves, scenes,
    // controls taken by a script (cutscenes, OStim and other animation frameworks), furniture, mounts, ragdoll, falling,
    // bleeding out, a held object.
    struct PlayerFreeState {
        std::vector<std::string> blockers;
        std::vector<std::string> warnings;
    };

    inline PlayerFreeState CheckPlayerFree() {
        PlayerFreeState out;
        auto* ui = RE::UI::GetSingleton();
        // BUG-079/080: name the open menu, paused or not (a mod can keep menus from pausing, and a pausing one was reported
        // only as "a pausing menu"). Container, barter and gift menus show the world as it is: they block moves but not
        // captures. Any other menu that takes the cursor and isn't a permanent overlay (a mod's own menu, e.g. a custom skill
        // picker) blocks like the named ones.
        if (ui) {
            static constexpr std::pair<const char*, const char*> kMenus[] = {
                {"InventoryMenu", "the inventory"}, {"MagicMenu", "the magic menu"},
                {"MapMenu", "the map"}, {"Journal Menu", "the journal"}, {"StatsMenu", "the skills menu"},
                {"Book Menu", "a book"}, {"Lockpicking Menu", "lockpicking"}, {"Sleep/Wait Menu", "the sleep or wait menu"},
                {"Training Menu", "training"}, {"Crafting Menu", "a crafting station"}, {"RaceSex Menu", "the character menu"},
                {"MessageBoxMenu", "a message box"}, {"FavoritesMenu", "favourites"}, {"Console", "the console"},
                {"LevelUp Menu", "the level-up menu"}, {"Tutorial Menu", "a tutorial"}, {"Credits Menu", "the credits"},
                // Last: the skills menu opens over it and is what the player is looking at (BUG-080).
                {"TweenMenu", "the Tab menu"}};
            static constexpr std::pair<const char*, const char*> kWorldMenus[] = {
                {"ContainerMenu", "a container"}, {"BarterMenu", "a trade"}, {"GiftMenu", "the gift menu"}};
            static constexpr const char* kIgnore[] = {"Cursor Menu", "HUD Menu", "Loading Menu", "Dialogue Menu", "Fader Menu",
                "Main Menu", "Mist Menu", "LoadWaitSpinner", "TitleSequence Menu"};
            bool named = false;  // a menu that blocks captures too
            for (const auto& [name, friendly] : kMenus) {
                if (ui->IsMenuOpen(name)) {
                    out.blockers.push_back(std::string(friendly) + " is open (" + name + "): close it");
                    named = true;
                    break;
                }
            }
            if (!named && MenuFrameworkWindowOpen()) {
                out.blockers.push_back("a mod's menu is open (a SKSE Menu Framework window, such as OBody's): close it");
                named = true;
            }
            for (const auto& [name, friendly] : kWorldMenus) {
                if (ui->IsMenuOpen(name)) {
                    out.blockers.push_back(std::string(friendly) + " is open (" + name + "): close it before the player is moved");
                    break;
                }
            }
            // OStim's scene menu draws without a cursor and OStim's API reported no scene while it ran (2026-11-20: StopIdle
            // forced a pose under it and OStim.dll crashed in SceneMenu::BuildMenuData). Its menu being open is the signal.
            for (auto& [name, entry] : ui->menuMap) {
                const std::string_view n(name.c_str());
                if (!entry.menu || !entry.menu->OnStack()) continue;
                std::string lower(n);
                std::transform(lower.begin(), lower.end(), lower.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
                if (lower.find("ostim") != std::string::npos || lower == "scenemenu") {
                    out.blockers.push_back(std::string("an OStim scene is running (its menu ") + std::string(n) + " is open): wait for it to end");
                    break;
                }
            }
            for (auto& [name, entry] : ui->menuMap) {
                const auto& menu = entry.menu;
                if (!menu || !menu->OnStack() || menu->AlwaysOpen() || !menu->UsesCursor()) continue;
                const std::string_view n(name.c_str());
                bool known = std::any_of(std::begin(kIgnore), std::end(kIgnore), [&](const char* x) { return n == x; }) ||
                             std::any_of(std::begin(kMenus), std::end(kMenus), [&](const auto& m) { return n == m.first; }) ||
                             std::any_of(std::begin(kWorldMenus), std::end(kWorldMenus), [&](const auto& m) { return n == m.first; });
                if (known) continue;
                out.blockers.push_back(std::string("a mod's menu is open (") + std::string(n) + "): close it");
                named = true;
                break;
            }
            // Paused with nothing named that blocks captures (another menu, or a container that pauses on this setup): captures
            // refuse while paused, so say so.
            if (!named && ui->GameIsPaused()) {
                out.blockers.push_back("a menu is open (the game is paused): close it");
            }
        }
        if (ui && ui->IsMenuOpen("Loading Menu")) out.blockers.push_back("the game is loading");
        if (ui && ui->IsMenuOpen("Dialogue Menu")) out.blockers.push_back("the player is in a conversation: finish it");
        if (ui && !ui->IsSavingAllowed()) out.blockers.push_back("the game is saving or can't save right now");
        auto* player = RE::PlayerCharacter::GetSingleton();
        if (!player) { out.blockers.push_back("player not available"); return out; }
        if (player->IsInCombat()) out.blockers.push_back("the player is in combat");
        if (player->IsInKillMove()) out.blockers.push_back("the player is in a kill move");
        if (player->GetCurrentScene()) out.blockers.push_back("the player is in a scripted scene");
        if (auto* controls = RE::ControlMap::GetSingleton(); controls && !controls->IsMovementControlsEnabled()) {
            out.blockers.push_back("the player's controls are taken by a script (a cutscene, an animation scene such as OStim, or a quest)");
        }
        const bool mounted = player->IsOnMount();
        if (mounted) out.blockers.push_back("the player is on a mount: dismount first");
        if (auto* state = player->AsActorState()) {
            // Riding is a sit state too (BUG-078): on a horse, "dismount" is the only advice.
            if (!mounted && state->GetSitSleepState() != RE::SIT_SLEEP_STATE::kNormal) out.blockers.push_back("the player is sitting, lying down or using furniture: get up first");
            if (state->GetKnockState() != RE::KNOCK_STATE_ENUM::kNormal) out.blockers.push_back("the player is knocked down or ragdolled");
            if (state->IsBleedingOut()) out.blockers.push_back("the player is bleeding out");
            if (state->IsSwimming()) out.warnings.push_back("the player is swimming");
        }
        if (player->IsInRagdollState()) out.blockers.push_back("the player is ragdolled");
        if (player->IsInMidair()) out.blockers.push_back("the player is in the air (jumping or falling): try again in a moment");
        if (player->GetGrabbedRef()) out.blockers.push_back("the player is holding an object: drop it first");
        if (auto* race = player->GetRace()) {
            const char* edid = race->GetFormEditorID();
            const std::string id = edid ? edid : "";
            if (id.find("WerewolfBeastRace") != std::string::npos || id.find("VampireBeastRace") != std::string::npos) {
                out.warnings.push_back("the player is in beast form (face tools would act on the beast's head)");
            }
        }
        return out;
    }

    // Why the player can't be moved now, or empty when she can (BUG-073/075, FEAT-259).
    inline std::string MoveBlocker() {
        auto state = CheckPlayerFree();
        if (state.blockers.empty()) return {};
        std::string text = "Not now: ";
        for (size_t i = 0; i < state.blockers.size(); ++i) text += (i ? "; " : "") + state.blockers[i];
        return text + ".";
    }

    // ==================== Game State Safety Check ====================
    //
    // Check if the game is in a safe state for executing commands.
    // Returns a JSON object with safety status and active risk flags.

    struct GameSafetyState {
        bool safe = true;
        bool isLoading = false;
        bool isPaused = false;
        bool isInCombat = false;
        bool isInKillMove = false;
        bool isInDialogue = false;
        bool isInScene = false;
        bool isMenuOpen = false;
        bool isSaving = false;
        std::string warning;
    };

    inline GameSafetyState CheckGameSafety() {
        GameSafetyState state;

        auto* ui = RE::UI::GetSingleton();
        if (ui) {
            state.isPaused = ui->GameIsPaused();
            state.isSaving = !ui->IsSavingAllowed();  // if saving not allowed, save is in progress
            state.isMenuOpen = ui->IsMenuOpen("Loading Menu");
            state.isLoading = state.isMenuOpen;

            // Check for dialogue
            if (ui->IsMenuOpen("Dialogue Menu")) {
                state.isInDialogue = true;
            }
        }

        auto* player = RE::PlayerCharacter::GetSingleton();
        if (player) {
            state.isInCombat = player->IsInCombat();
            state.isInKillMove = player->IsInKillMove();
        }

        // Determine overall safety
        if (state.isLoading) {
            state.safe = false;
            state.warning = "Game is loading — commands will crash";
        } else if (state.isInKillMove) {
            state.safe = false;
            state.warning = "Player is in a kill move — commands may crash";
        } else if (state.isSaving) {
            state.safe = false;
            state.warning = "Game is saving — commands may corrupt save";
        }

        return state;
    }

    inline json GetGameSafetyJson() {
        auto state = CheckGameSafety();
        json result;
        result["safe"] = state.safe;
        result["isLoading"] = state.isLoading;
        result["isPaused"] = state.isPaused;
        result["isInCombat"] = state.isInCombat;
        result["isInKillMove"] = state.isInKillMove;
        result["isInDialogue"] = state.isInDialogue;
        result["isSaving"] = state.isSaving;
        // FEAT-289: Game.SetInChargen(abDisableSaving, abDisableWaiting, ...) sets these flags. Save-limiting mods use them
        // (Save Restrictions sets kDisableSaving outside the places it allows; bed-only mods the same), and so does the opening.
        // A console or SkyLink save doesn't check them, so the server does before saving.
        if (auto* player = RE::PlayerCharacter::GetSingleton()) {
            const auto flags = player->GetGameStatsData().byCharGenFlag;
            result["savingDisabledByScript"] = flags.all(RE::PlayerCharacter::ByCharGenFlag::kDisableSaving);
            result["waitingDisabledByScript"] = flags.all(RE::PlayerCharacter::ByCharGenFlag::kDisableWaiting);
        }
        if (auto* ui = RE::UI::GetSingleton()) result["menuSavingAllowed"] = ui->IsSavingAllowed();
        if (!state.warning.empty()) result["warning"] = state.warning;
        // FEAT-259: whether the player can be moved (Teleport, studio trips), and why not.
        auto freeState = CheckPlayerFree();
        result["canMovePlayer"] = freeState.blockers.empty();
        if (!freeState.blockers.empty()) result["moveBlockers"] = freeState.blockers;
        if (!freeState.warnings.empty()) result["notes"] = freeState.warnings;
        return result;
    }

    // ==================== Console Command Execution ====================
    //
    // Console command execution approach adapted from ConsoleUtilSSE by VersuchDrei
    // (https://github.com/VersuchDrei/ConsoleUtilSSE, MIT License)
    //
    // Key insight: the function moved to a new Address Library ID in 1.6.1130, so the
    // relocation has to be chosen by runtime version (441582 from 1.6.1130 onward).
    //
    // The whole version is compared, not the patch number alone: Skyrim 1.7.104 has
    // patch 104, which a "patch < 1130" test would send to the pre-1130 ID.

    inline void CompileAndRunImpl(RE::Script* script, RE::ScriptCompiler* compiler,
        RE::COMPILER_NAME name, RE::TESObjectREFR* targetRef) {
        using func_t = decltype(CompileAndRunImpl);
        REL::Relocation<func_t> func{
            RELOCATION_ID(21416, AE_CHECK(SKSE::RUNTIME_SSE_1_6_1130, 21890, 441582))
        };
        return func(script, compiler, name, targetRef);
    }

    inline void CompileAndRunSafe(RE::Script* script, RE::TESObjectREFR* targetRef,
        RE::COMPILER_NAME name = RE::COMPILER_NAME::kSystemWindowCompiler) {
        RE::ScriptCompiler compiler;
        CompileAndRunImpl(script, &compiler, name, targetRef);
    }

    // SEH wrapper for safety
    inline bool RunScriptSEH(RE::Script* script, RE::TESObjectREFR* targetRef) {
        __try {
            CompileAndRunSafe(script, targetRef);
            return true;
        } __except(EXCEPTION_EXECUTE_HANDLER) {
            return false;
        }
    }

    // Runs a console command as if `targetRef` were selected in the console. Null means
    // nothing selected, like typing the command with no reference clicked: some
    // commands act differently then (`tcl` with nothing selected is the player's
    // no-clip; with the player selected it only sets the player's reference flag).
    inline json ExecuteConsoleCommandOn(const std::string& command, RE::TESObjectREFR* targetRef) {
        // Console command execution using the approach from ConsoleUtilSSE
        // by VersuchDrei (https://github.com/VersuchDrei/ConsoleUtilSSE, MIT License)

        // Log safety state but don't block — individual functions handle their own fallbacks
        auto safety = CheckGameSafety();
        if (!safety.safe) {
            SKSE::log::warn("Command '{}' executing in unsafe state: {}", command, safety.warning);
        }

        auto* factory = RE::IFormFactory::GetConcreteFormFactoryByType<RE::Script>();
        if (!factory) return {{"error", "Script factory not available"}};

        auto* script = factory->Create();
        if (!script) return {{"error", "Failed to create script"}};

        const auto mark = MarkConsole();

        script->SetCommand(command);
        bool ok = RunScriptSEH(script, targetRef);

        std::string output = ConsoleSince(mark);

        if (!ok) {
            SKSE::log::error("Command '{}' caused an access violation — caught by SEH", command);
            return {{"error", "Command failed (caught safely): " + command},
                    {"command", command},
                    {"partialOutput", output}};
        }

        SKSE::log::info("Command '{}' executed, output: '{}' ({} bytes)",
            command, output.substr(0, 100), output.size());

        json result;
        result["executed"] = true;
        result["command"] = command;
        if (!output.empty()) {
            result["output"] = output;
            // Multi-line output (sqv, help) also as lines, so long results read cleanly.
            if (output.find('\n') != std::string::npos) {
                json lines = json::array();
                std::size_t start = 0;
                while (start <= output.size() && lines.size() < 2000) {
                    auto end = output.find('\n', start);
                    auto line = output.substr(start, end == std::string::npos ? std::string::npos : end - start);
                    if (!line.empty() && line.back() == '\r') line.pop_back();
                    lines.push_back(line);
                    if (end == std::string::npos) break;
                    start = end + 1;
                }
                result["lines"] = lines;
            }
        }
        return result;
    }

    // The execute_command tool's behaviour: the player is the selected reference, so
    // `additem f 100` gives the player gold without a `player.` prefix.
    inline json ExecuteConsoleCommand(const std::string& command) {
        auto* player = RE::PlayerCharacter::GetSingleton();
        if (!player) return {{"error", "Player not available"}};
        return ExecuteConsoleCommandOn(command, player);
    }

}
