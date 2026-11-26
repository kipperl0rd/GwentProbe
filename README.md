# GwentProbe

An in-game deck-order tracker and overlay for Gwent The Witcher Card Game , built as a [BepInEx 6](https://builds.bepinex.dev) plugin.
It reads the game's own match state through Harmony hooks and draws a small uGUI overlay. No DLL injection, no memory scanning from outside the game.

> **Unofficial.** This project is not affiliated with, endorsed by or connected to CD PROJEKT RED. *Gwent* and *The Witcher* are
> trademarks of their respective owners. Use it at your own risk and check the game's Terms of Service yourself.

## Fair-play statement

GwentProbe uses **only information a player is allowed to see**:

- your own deck, hand and graveyard,
- the opponent's **public** information: cards he has played, his leader, his graveyard, how many cards he holds, public player data (name, MMR, rank).

It deliberately does **not** show or use the opponent's hidden deck or hand contents, even where such data may exist in client memory.
Pull requests that add hidden-information features will not be accepted.

## Features

- Deck order of your own deck: where each card can be (probabilities), what you drew, what was shuffled back, cards put on top / bottom of your deck.

- Marks for assimilated cards, returns (x N), power changes, highest / lowest power card.

- Base power of every unit on the board (hold Alt, or always on in the settings).

- Opponent provision tracker (public info only): provision spent per round from his hand, cumulative bar, gold / bronze counts,
  leader ability uses (with the game's own icon), round result, cards in hand / "Passed with N", and a per-round list of the cards he played.

- MMR and rank under the player names.

- Point difference of the running round: green (+ N) when you lead, red (- N) when he leads.

- Per-deck win / loss statistics (local file).

- Everything is draggable / resizable and can be switched off in the settings (gear icon).

Hotkeys: "F9" shows / hides the deck-order overlay, "Alt" shows base power.

## Install

1. Install **BepInEx 6 (IL2CPP, bleeding edge build for Windows x64)** into the Gwent folder.

https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip (Windows x64)

   Depending on your setup the proxy DLL may have to be renamed (for example "winhttp.dll" -> "version.dll") so that it loads.
   
2. In "BepInEx/config/BepInEx.cfg" set "UnityLogListening = false" if the game has trouble with the log listener.
3. Start the game once so that BepInEx generates its interop assemblies, then close it.
4. Copy "GwentProbe.dll" (from the [Releases](../../releases) page) into "BepInEx/plugins/".
5. Start the game. The overlay appears in a match. Data files are written to "BepInEx/GwentProbe/".

OR

1. Pre-prepared pack with a corrected BepInEx.cfg, a renamed proxy DLL ("winhttp.dll" -> "version.dll"), and the latest "GwentProbe.dll" plugin. Located in the "Release" folder as "latestprebuild.zip".
2. Download, unpack to Gwent folder next to Gwent.exe.
3. Play.


Notes:

- The overlay is drawn on the game's main window; with several monitors, keep the game on the primary monitor.
- Diagnostic logging is **off** by default ("debuglog 0" in "BepInEx/GwentProbe/overlay.cfg"). If you turn it on, "match.log" can contain
  player names / IDs and event details: review it before posting it anywhere.

## Build

Requirements: .NET SDK 6 or newer, a Gwent installation with BepInEx 6 IL2CPP that has been started once.

1. Copy the contents of "<Gwent>/BepInEx/interop/" into the "libs/" folder (see "libs/README.txt"). These files belong to the game and are not in this repository.
2. "dotnet build -c Release"
3. The plugin is "bin/Release/net6.0/GwentProbe.dll".

Layout:

| File | Content |
| --- | --- |
| "src/Plugin.cs" | plugin entry, hooks, match state snapshot, deck probabilities, provision tracker, MMR / score HUD |
| "src/Mods.cs" | card modifications (power changes, returns, assimilate) |
| "src/PickerDiag.cs" | marks in the "choose a card" window |
| "src/Ui.cs" | tiny immediate-mode uGUI helpers |

## Configuration

"BepInEx/GwentProbe/overlay.cfg" is written by the plugin (positions, sizes, toggles). "deckplace.txt" lists cards that create cards at the
top or bottom of a deck ("Card name=top|bottom", one per line) and can be extended by hand.

## Contributing

Issues and pull requests are welcome. Please keep the fair-play statement above intact, and do not commit game files, BepInEx files or match logs.

## License

[MIT](LICENSE)
