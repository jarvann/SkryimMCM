# SkyLink AI v1.7.0 "Voices"

Characters you make can now speak: you write their lines with the AI, hear them in a voice you pick from ElevenLabs, and keep
the ones you like as real dialogue. Made characters also get daily routines, hair changes and faces that look their age.
SkyLink connects to more AI clients, and it watches how many tokens it costs you. 22 new tools, 224 in all. Tested on Steam
1.7.104 with a large Vortex collection.

## Voices (optional, needs your own ElevenLabs key)

- **OpenApiKeyPage** opens a page on your own PC (127.0.0.1, a one-time address that closes after use) where you paste your
  ElevenLabs key. The key goes into Windows Credential Manager, never into a chat, a log, a settings file or a mod folder. A key
  ElevenLabs rejects isn't stored. **ApiKeyStatus** says whether a key is saved; **RemoveApiKey** deletes it.
- **ListElevenLabsVoices** lists the voices your account can use, with a preview link to hear each one for free.
  **SearchVoiceLibrary** searches ElevenLabs' public Voice Library by description ("old woman", "gravelly Nord"), English voices
  first; **AddLibraryVoice** adds one to your account after asking. Cloned voices are refused.
- **SetElevenLabsVoice** gives a character a voice. **SpeakLine** says a line in it; **PlayVoiceLine** plays a kept take again.
  Lines are played at the character in the game when they can be, else on your PC's speakers. Several lines or a long one are
  costed and asked about first, and each reply says how many credits it used. **VoiceQuota** shows what's left this month.
- **ApproveLine**, **VoiceLines** and **RemoveVoiceLine** keep the takes you like. Lip-sync files are made when FaceFXWrapper
  and FonixData.cdf are installed.

## A character's own dialogue

- **WriteCharacterLine** writes a line for a character you made: a greeting, a topic (what you say and what they answer), or an
  idle line. **AuditionCharacterLine** has the character say it in the game, with their own subtitle and moving lips, and no
  idle chatter of theirs talking over it. **ListCharacterLines** lists them.
- **Live dialogue:** approved topics become real dialogue in `SkyLinkAI.esp`. Up to four topics per character appear in the
  dialogue menu while you play: the words at once, their voice from the next game start.
- **ExportCharacter** writes every approved line (greetings, topics and idle lines) into the character's own mod as a dialogue
  quest with its voice files.

## Routines

- **SetCharacterBehaviour** gives a made character a routine: **daily** (work at a place by day, meals and sleep at home),
  **stay** (around one place all day), **guard** (watch a spot by day) or **travel** (set hours somewhere else). Places can be
  where the player stands or a bed, chair or marker; hours and meals can be set.
  **ListCharacterBehaviour** says what they're doing now; **ClearCharacterBehaviour** removes the routine and the markers
  SkyLink made for it. ExportCharacter writes the routine into the character's mod.

## Characters

- **Hair and head parts on made characters:** SetHeadPart now changes a slot character's hair, eyes, brows or beard and rebuilds
  their face file, so the change survives saves, reloads and restarts. SMP hair works.
- **Relatives look their age:** SpawnNpc takes an age (young, adult or old). Old relatives get an elder template and grey hair,
  and relatives of one family no longer share the same face.
- When every NPC slot is taken, SpawnNpc lists who holds them and how to free one.
- Giving a follower a home no longer takes away their follower status.
- **GetFollowers** finds followers in other cells too, with where they are.

## Other AI clients and token care

- **Setup command:** `dotnet SkyLinkLauncher.dll --setup` finds the AI clients installed on your PC (Claude Desktop, Claude
  Code, Gemini CLI, Google Antigravity, Cursor, VS Code, Windsurf, LM Studio, OpenAI Codex CLI), shows what it would add, asks,
  backs up the client's config and adds SkyLink. `--check` and `--remove` too. It never touches another entry.
- The installer has an **AI clients** page: tick the ones you use and it installs their setup steps.
- **Tool sets:** the `toolSet` setting (full, core, or groups) cuts the tool list for clients and models that struggle with 224
  tools. Core is about 50.
- **Token care:** large replies come with a note on their size and a cheaper way to ask; a very large one is held until you say
  to send it (**GetHeldReply**). **GetTokenUse** says what SkyLink has cost this conversation.
- Questions SkyLink asks (follower, marriage, home, race...) come as choice cards in clients that support them.
- When the game runs as administrator and the AI client doesn't (or the other way round), CheckConnection says so in plain
  words instead of "the plugin isn't answering".

## Saves

- **GetSaveRules** reads the rules of save-limiting mods in your load order (Safer Saving, Save Restrictions, survival modes) and
  SaveGame, RestartGame and CleanAndReload check them first: a refused save names the mod and the rule.
- **CleanSave** uses ReSaver++ (no Java needed) when it's installed, as well as ReSaver.
- Notes go into your journal mod when one with a notes API is installed.

## Fixes

- Teleport by city name ("Whiterun", "Solitude") works again.
- Launching the game a second time no longer wipes the running game's SkyLink log.
- Screenshots never overwrite an earlier one.
- SetHairColor on a made character is kept after a load.
- Voice searches with several words ("old woman", "deep male") find matches.

## Known issues

- Live greetings and idle lines aren't in this release: in the shared dialogue they show a subtitle but make no sound. They're
  kept and go into the character's export, and become live in a later version.
- Once the game has read a live line, it keeps `SkyLinkAI.esp` open, so new words can't be written into it while you play near
  that character. SkyLink keeps trying, and they're in at the latest when the game closes or RestartGame restarts it.
- A follower driven only by Nether's Follower Framework (no follower faction) isn't listed by GetFollowers yet.

## Updating from 1.6

The plugin DLL changed: restart Skyrim after installing. Install the new `SkyLinkAI.esp` with its `Seq\SkyLinkAI.seq` (the
installer's NPC slots option does both); characters you made with 1.6 are kept. New tools appear after Claude Desktop is quit
from the system tray and opened again.
