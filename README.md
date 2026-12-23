# Demo Map Switcher

A mod for **Flipping Is Hard** that makes the **Trashlands (demo)** map fully playable — and stays completely inert on the full map.

## Features

- **Demo map card** — the game's own map picker gets a `Trashlands (demo)` card in the 2nd slot, right after Trashlands.
- **Playable demo challenges** — the demo runs its 5 challenges, including **Ms. Elephant** and the star; trimmed extras are hidden so only the 5 counted boxes stay in the scene.
- **Honest HUD** — the coin counter shows `x/10` (the demo's intended total) and the challenge counter shows `x/5`, counting up as you collect/complete them. All 13 coin objects stay in the scene.
- **Cake ending fixed** — the star, win trigger, and stay-zone line up automatically, and the fireworks + cake celebration plays when you reach the end.
- **Full map untouched** — on the full Trashlands map the mod detects the scene is not the demo and does nothing.
- **Cleans up on exit** — leaving a run resets the mod so your next run starts fresh.

## Install

1. Make sure **BepInEx** is installed — you'll see a `BepInEx` folder inside the game directory. If you don't have it yet, install BepInEx for IL2CPP first.
2. In the game folder, go to `BepInEx\plugins\` and put the `DemoMapSwitcher` **folder** there. It should end up as:
   BepInEx\plugins\DemoMapSwitcher\DemoMapSwitcher.dll
3. (Optional) If you'd rather not pick the map in-game, set it in the config instead. Open `BepInEx\config\local.gaminggamer.demomapswitcher.cfg` in Notepad and set:
   Map setting
   Map = OfficialMap_TrashlandsStoryDemo
Set `Map` to a non-demo value (e.g. `OfficialMap_TrashlandsStory`) to make the mod do nothing at all.

## Config

`BepInEx\config\local.gaminggamer.demomapswitcher.cfg`

| Setting | Default | What it does |
|---------|---------|--------------|
| `Map` (under `Map setting`) | `OfficialMap_TrashlandsStoryDemo` | Master switch for the demo fixes. Any value containing `demo` = enabled. Set it to a non-demo value (e.g. `OfficialMap_TrashlandsStory`) to make the mod do nothing at all. The game's map picker decides which map actually loads — this setting only switches the mod's demo fixes on/off. |

## Usage

1. Launch the game.
2. Go to the map picker and pick the **`Trashlands (demo)`** card (2nd card, right after Trashlands).
3. Play — finish the 5 challenges (including Ms. Elephant), grab the coins, reach the cake.

---

## Advanced / troubleshooting

Everything below is for digging into what's happening under the hood. You don't need any of this to just play.

### Where the log lives

All mod activity is written to `BepInEx\LogOutput.log` (in the game folder). Each line starts with a short tag so you can find the relevant lines.

### Log tags

| Tag | What it covers |
|-----|---------------|
| `DemoCard:` | Injecting and positioning the `Trashlands (demo)` card in the native picker. |
| `Gate:` | Demo-scene gate checks (open on the demo map, closed on the full map). |
| `EndCake:` | Star swap, win-trigger alignment, zone snap, fireworks/cake activation, and cache resets. |
| `Counters:` | HUD counter trimming and counting. |
| `GameDude:` | Challenge hooks and per-tick challenge state. |
| `AchFix:` | Achievement unblocking. |
| `Diag:` | One-shot diagnostics: win move-test, collider parent chain, and the kept-challenge summary. |
| `Spatial:` | One-shot geometry dump of the kept challenge boxes when the map is trimmed. |
| `Prox:` | ENTER / LEAVE events as you cross a kept box's watch volume. |
| `Probe:` | Stale collider-bounds recovery: deferred re-reads (`FRESH` / `STILL STALE`) and the B1/B2/B3 re-sync steps. |
| `RunEnd:` | End-of-run counters check: HUD totals, uncollected coins, uncompleted challenges. |

`CakeFix`, `GameDudeFix`, `CounterProbe`, and `TotalFix` in the order line below are internal class names, not log tags — their output appears under the `EndCake:`, `GameDude:`, and `Counters:` tags.

If you finish a clean winning run, these tags appear in this order: `CakeFix` → `GameDudeFix` → `CounterProbe` → `TotalFix` → `AchFix`.
