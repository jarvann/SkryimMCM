# Nexus upload text for 1.7.0

File: `SkyLinkAI-v1.7.0.zip` (copied to `C:\Users\cory\Downloads`). On the Files tab, "Update" the existing 1.6.0 file row,
version 1.7.0, tick "Update mod version".

## File description (255 characters max)

Voices: your characters speak lines you write with the AI, in an ElevenLabs voice (your own key), kept as real dialogue. Daily
routines, hair changes, relatives that look their age, setup for other AI clients. About 220 tools.

## Changelog (one entry per line)

Voices (your own ElevenLabs key): voices from your account or the Voice Library, lines spoken at the character in the game
Key page on your own PC; the key is kept in Windows Credential Manager, never in a chat or a file
A character's own greetings, topics and idle lines, written with you and auditioned in game with subtitles and lip sync
Live dialogue: approved topics appear in the dialogue menu while you play (voice from the next start); every line goes into the export
Routines for made characters: daily, stay, guard, travel (SetCharacterBehaviour, ListCharacterBehaviour, ClearCharacterBehaviour)
Hair, eyes, brows and beard changed on made characters, kept through saves and restarts (SMP hair too)
Relatives look their age (young, adult, old) and no longer share one face
Setup command for AI clients: dotnet SkyLinkLauncher.dll --setup (Claude, Gemini CLI, Antigravity, Cursor, VS Code and more)
Installer page for AI clients; toolSet trims the tool list; token care notes on large replies; GetTokenUse
Save rules of save-limiting mods checked before saving (GetSaveRules); CleanSave uses ReSaver++ when installed
Admin mismatch between the game and the AI client is explained in plain words
Fixes: teleport by city name, second launch wiping the log, screenshots overwritten, made characters' hair colour, follower status after a home
Known: live greetings and idle lines come in a later version (they're kept and exported)
Updating from 1.6: install the new SkyLinkAI.esp with its Seq file (installer option), restart Skyrim, reopen Claude Desktop from the tray

## Sticky post (BBCode)

[b]SkyLink AI 1.7.0 "Voices" is out.[/b]

Characters you make can now speak. Write their lines with the AI, hear them in a voice you pick from ElevenLabs (your own key,
entered on a page on your own PC and kept in Windows Credential Manager), and keep the ones you like: approved topics show up in
the dialogue menu while you play, and every line goes into the character's export. Made characters also get daily routines and
hair changes, and relatives now look their age. A setup command connects other AI clients (Gemini CLI, Antigravity, Cursor, VS
Code and more).

Updating from 1.6: install the new SkyLinkAI.esp with its Seq file (the installer's NPC slots option does both) and restart
Skyrim. New tools appear after Claude Desktop is quit from the system tray and opened again.

Known: live greetings and idle lines aren't in this release (they're kept and exported).

Full notes: [url=https://github.com/jarvann/SkryimMCM/releases/tag/v1.7.0]GitHub release v1.7.0[/url]

## Summary and long description

Summary: "about 200 tools" becomes "about 220 tools"; add "voices for your characters (new in 1.7)".
Long description: add a "Voices and dialogue (new in 1.7, needs your own ElevenLabs key)" section after Characters (text from
the release notes' Voices and dialogue sections), a line on routines under Characters, the setup command under Installation,
and ElevenLabs (optional) under requirements. Edit in place (anchored replacements), not a wholesale paste.
