# Demo Map Switcher

A mod for **Flipping Is Hard** that lets you load the full and demo maps, and the cake ending works.

## Features

- **Map switch** — pick the map from an in-game overlay on the New Game screen, or set it directly in the config.
- **Cake ending fixed** — the star, win trigger, and stay-zone line up automatically, and the fireworks + cake celebration plays when you reach the end.
- **HUD counters** — the challenge and coin counters show the demo's real totals and count up as you finish them.
- **Cleans up on exit** — leaving a run resets the mod so your next run starts fresh.

## Install

1. Make sure **BepInEx** is installed — you'll see a `BepInEx` folder inside the game directory. If you don't have it yet, install BepInEx for IL2CPP first.
2. In the game folder, go to `BepInEx\plugins\` and put the `DemoMapSwitcher` **folder** there. It should end up as:
   BepInEx\plugins\DemoMapSwitcher\DemoMapSwitcher.dll
3. (Optional) If you'd rather not pick the map in-game, set it in the config instead. Open `BepInEx\config\local.gaminggamer.demomapswitcher.cfg` in Notepad and set:
   Map setting
   Map = OfficialMap_TrashlandsStoryDemo
Leave `Map` empty to use the default (non-demo) map.

## Config

`BepInEx\config\local.gaminggamer.demomapswitcher.cfg`

| Setting | Default | What it does |
|---------|---------|--------------|
| `Map` (under `Map setting`) | *(empty)* | Which map to load. Empty = the default (non-demo) map. |

## Usage

1. Launch the game.
2. Load the demo map — either pick it in the in-game overlay on the New Game screen, or set `Map = OfficialMap_TrashlandsStoryDemo` in the config before launching.
3. Play.

---

## Advanced / troubleshooting

Everything below is for digging into what's happening under the hood. You don't need any of it to just play.

### Where the log lives

All mod activity is written to `BepInEx\LogOutput.log` (in the game folder). Each line starts with a short tag so you can find the relevant lines.

### Log tags

| Tag | What it covers |
|-----|---------------|
| `EndCake:` | Star swap, win-trigger alignment, zone snap, fireworks/cake activation, and cache resets. |
| `Counters:` | HUD counter trimming and counting. |
| `GameDude:` | Challenge hooks and per-tick challenge state. |
| `AchFix:` | Achievement unblocking. |
| `Spatial:` | One-shot geometry dump of the kept challenge boxes when the map is trimmed. |
| `Prox:` | ENTER / LEAVE events as you cross a kept box's watch volume. |
| `Probe:` | Stale collider-bounds recovery: deferred re-reads (`FRESH` / `STILL STALE`) and the B1/B2/B3 re-sync steps. |
| `RunEnd:` | End-of-run counters check: HUD totals, uncollected coins, uncompleted challenges. |

`CakeFix`, `GameDudeFix`, `CounterProbe`, and `TotalFix` in the order line below are internal class names, not log tags — their output appears under the `EndCake:`, `GameDude:`, and `Counters:` tags.

If you finish a clean winning run, these tags appear in this order: `CakeFix` → `GameDudeFix` → `CounterProbe` → `TotalFix` → `AchFix`.
