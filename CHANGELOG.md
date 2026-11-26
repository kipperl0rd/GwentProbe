# Changelog

## 0.12.38
- Fixed the round tag being printed twice in the thick provision bar ("R2 R2 55").

## 0.12.37
- MMR and rank are shown under the player names (public information, also on the leaderboard).
- Point difference counter for the running round: green `+N` when you lead, red `-N` when the opponent leads. Draggable.
- New settings: "MMR under the names", "Point difference".

## 0.12.36
- Round tag `(R#)` in the segments of the thick provision bar for rounds 2 and 3.

## 0.12.x
- Opponent provision tracker (public information only): per round provision played from his hand, cumulative bar,
  gold / bronze counts, leader ability uses with the game's own icon, win / loss, cards left in hand, per-round card list.
- Deck-summoned cards count as provision; cards put into his hand or deck by effects are shown separately as `(+N)`.
- Settings: assimilate tags on / off, tracker size and opacity, draggable tracker, config persistence.
- Language-independent placement of cards created at the top / bottom of a deck via an editable `deckplace.txt`
  (English tooltip parsing is only a fallback).

## 0.1 – 0.11
- Deck-order overlay for your own deck (probability bookkeeping from the game's event history), card base power on the board (hold Alt),
  deck statistics, injection-free hooking through BepInEx 6 IL2CPP + Harmony.
