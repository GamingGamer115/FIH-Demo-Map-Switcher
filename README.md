# Demo Map Switcher

A mod for **Flipping Is Hard** that makes the **Trashlands (demo)** map fully playable — and stays completely inert on the full map.

## What it does

- **Demo map card** — the game's own map picker gets a `Trashlands (demo)` card in the 2nd slot, right after Trashlands (styled like the Trashlands card).
- **Working demo challenges** — the demo runs its 5 challenges, including **Ms. Elephant** and the star. Trimmed extras are hidden so only the 5 counted boxes stay in the scene.
- **Honest HUD** — the coin counter shows `x/10` (the demo's intended total) and the challenge counter shows `x/5`, counting up as you collect/complete them. All 13 coin objects stay in the scene — the picker card and end-credits screen show `x/10` too.
- **Mod Menu support** — enable or disable the mod at runtime, no restart needed; disabling stops everything it does
- **Cake + fireworks ending** — the star, win trigger, and stay-zone line up automatically, and the cake/firework celebration plays when you win.
- **Full map untouched** — on the full Trashlands map the mod detects the scene is not the demo and does nothing (verified: full map plays exactly as the game intends).

## Install

1. Make sure **BepInEx** is installed — you'll see a `BepInEx` folder inside the game directory. If you don't have it yet, install BepInEx for IL2CPP first.
2. In the game folder, go to `BepInEx\plugins\` and put the `DemoMapSwitcher` **folder** there. It should end up as:
   `BepInEx\plugins\DemoMapSwitcher\DemoMapSwitcher.dll`
3. Launch the game.

## Usage

1. Launch the game and go to the map picker.
2. Pick the **`Trashlands (demo)`** card (2nd card, right after Trashlands).
3. Play — finish the 5 challenges (including Ms. Elephant), grab the coins, reach the cake.

## Config (optional)

`BepInEx\config\local.gaminggamer.demomapswitcher.cfg`

| Setting | Default | What it does |
|---------|---------|--------------|
| `Map` (under `Map setting`) | `OfficialMap_TrashlandsStoryDemo` | Master switch for the demo fixes. Any value containing `demo` = enabled. Set it to a non-demo value (e.g. `OfficialMap_TrashlandsStory`) to make the mod do nothing at all. |

The game's map picker decides which map actually loads — the config only switches the mod's demo fixes on/off.

---

## Advanced / troubleshooting

Everything below is for digging into what's happening under the hood. You don't need any of it to just play.

### Where the log lives

All mod activity is written to `BepInEx\LogOutput.log` (in the game folder). Each line starts with a short tag so you can find the relevant lines.

### Log tags

| Tag | What it covers |
|-----|---------------|
| `DemoCard:` | Injecting and positioning the `Trashlands (demo)` card in the native picker. |
| `Gate:` | Demo-scene gate checks (open on the demo map, closed on the full map). |
| `EndCake:` | Star swap, win-trigger alignment, zone snap, fireworks/cake activation, and cache resets. |
| `Counters:` | HUD counter trimming/counting, challenge and coin trims, HUD cap, and the run-end summary. |
| `SlotCap:` | Picker card coin cap (`x/10`). |
| `CreditsCap:` | End-credits coin cap (`x/10`). |
| `GameDude:` | Challenge hooks and per-tick challenge state. |
| `AchFix:` | Achievement unblocking. |
| `Diag:` / `Spatial:` | One-shot geometry dumps of the kept challenge boxes when the map is trimmed. |
| `Prox:` | ENTER / LEAVE events as you cross a kept box's watch volume. |
| `RunEnd:` | End-of-run counters check: HUD totals, uncollected coins, uncompleted challenges. |

### Troubleshooting

- **The demo card isn't in the picker** — open `BepInEx\LogOutput.log` and look for `DemoCard:` lines; `demo map not found in catalog` means the game build doesn't ship the demo map.
- **Mod effects showing up on the full map** — they shouldn't. Check for a `Gate:` line saying the gate is open; that would mean the scene was misdetected. Report it with the log.
- **The cake or fireworks don't play** — open `BepInEx\LogOutput.log`, scroll to the lines around the moment you reach the cake, and look for the `EndCake:` tag to see whether the win trigger fired.
- **HUD shows the wrong totals** — look for `Counters:` lines: the trim summary lists exactly which challenge boxes were kept vs trimmed, and the run-end `RunEnd:` block lists what was collected vs not.
