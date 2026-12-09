# Demo Map Switcher

A mod for **Flipping Is Hard** that lets you load the official demo map and makes its cake ending actually works.

## Features

- **Map switch** — pick the map from an in-game overlay on the New Game screen, or set it directly 

## Install

1. Make sure **BepInEx** for Flipping Is Hard is installed.
2. Drop the `DemoMapSwitcher.dll` into `BepInEx/plugins/`.
3. (Optional) Edit `BepInEx/config/local.gaminggamer.demomapswitcher.cfg`:
   ```
   [Map setting]
   Map = OfficialMap_TrashlandsStoryDemo
   ```
   Leave `Map` empty to use the default (non-demo) map.

## Config

`BepInEx/config/local.gaminggamer.demomapswitcher.cfg`

| Key | Default | Description |
|-----|---------|-------------|
| `Map` (section `Map setting`) | *(empty)* | Primary key of the map to load. Empty = default (non-demo) map. |

## Usage

1. Launch the game.
2. Load the demo map — either via the in-game overlay on the New Game screen, or by setting `Map = OfficialMap_TrashlandsStoryDemo` in config before launch.
3. Play.

## Log tags

Actions are logged with a stable prefix so you can filter `BepInEx/LogOutput.log`:

| Tag | Scope |
|-----|-------|
| `EndCake:` | Star swap, win-trigger alignment, zone snap, fireworks/cake activation, demo-map cache resets. |
| `Counters:` | HUD counter trimming and self-count. |
| `GameDude:` | Challenge-manager hooks and per-tick challenge state. |
| `AchFix:` | Achievement unblocking. |

A clean winning run emits these in order: `CakeFix` → `GameDudeFix` → `CounterProbe` → `TotalFix` → `AchFix`.

## Troubleshooting

- **Nothing happens / map doesn't load** — check that `Map` is set in config (or use the overlay) and that you're on a New Game screen.
- **EndCake triggers don't activate** — `grep` the log for `EndCake:` around the moment you reach the cake; the tags tell you if the win trigger activation fired.
