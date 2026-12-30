using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using EHS.Bootstraps;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace DemoMapSwitcher
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "local.gaminggamer.demomapswitcher";
        public const string PluginName = "Demo Map Switcher";
        public const string PluginVersion = "1.2.1";

        internal static ManualLogSource Logger;
        internal static ConfigEntry<string> SelectedMap;

        // rev15.7: tracked so Unload() can disable + destroy the ticking
        // component (previously the AddComponent result was discarded).
        private static Behaviour _behaviour;

        public override void Load()
        {
            Logger = Log;

            // rev15.5: the mod no longer picks maps - the game's own new-game
            // menu (with the injected "Trashlands (demo)" card) is the map
            // menu. This key only gates the demo-map gameplay fixes
            // (DemoGate.DemoSelected: key contains "demo"). Default = the
            // demo key so a fresh install ships with the fixes enabled;
            // their scene checks (Endcake anchor) keep them no-ops on the
            // full game's maps.
            // rev20 (mod-menu): Load() can run a SECOND time in the same
            // domain (disable -> re-enable, no restart). Keep the existing
            // binding instead of re-binding (this fork's double-Bind
            // behavior is unverified); DemoGate is null-safe either way.
            if (SelectedMap == null)
            {
                try
                {
                    SelectedMap = Config.Bind("Map setting", "Map", "OfficialMap_TrashlandsStoryDemo",
                        "Key containing 'demo' enables the demo-map gameplay fixes (scene-checked; no-ops on full maps).");
                }
                catch (Exception e)
                {
                    Logger.LogError("Config bind failed: " + e.Message);
                }
            }

            // rev20 (mod-menu): registration and AddComponent are INDEPENDENT
            // steps. The fork's ClassInjector carries no "already registered"
            // exception message in its #US heap (likely a no-op), but even
            // if it throws on the second Load() in one domain, the component
            // must still be added - one shared try/catch would have silently
            // left the mod dead after a mod-menu re-enable.
            try
            {
                ClassInjector.RegisterTypeInIl2Cpp<Behaviour>();
            }
            catch (Exception e)
            {
                Logger.LogWarning("RegisterTypeInIl2Cpp (second load?): " + e.Message);
            }
            _behaviour = null;
            try
            {
                _behaviour = AddComponent<Behaviour>();
            }
            catch (Exception e)
            {
                Logger.LogError("Could not add behaviour component: " + e);
            }

            Logger.LogInfo(PluginName + " " + PluginVersion + " loaded.");
        }

        // rev15.7: slim BepInEx-plugin Unload (pattern ported from PgoTracker
        // PR #1). Runs when the game unloads this plugin (domain reload /
        // quit). Every step is individually try/caught - one failure must
        // never block the rest. We clean up exactly the state this plugin
        // injected: the ticking Behaviour component, the demo card in the
        // map catalog (and its CatalogChanged subscription), the ProxWatch
        // box entries, the Fireworks win latch - and (rev20) the
        // NpcChallengeManager event hooks, the achievements block, and the
        // v1.2.1 cap latches. We do NOT restore any scene objects (no such
        // patches exist in this mod).
        public override bool Unload()
        {
            bool success = true;
            void Clean(string what, System.Action step)
            {
                try
                {
                    step();
                }
                catch (Exception e)
                {
                    success = false;
                    Logger.LogWarning("Unload: could not clean up " + what + ": " + e.Message);
                }
            }

            Clean("behaviour component", () =>
            {
                if (_behaviour != null)
                {
                    try { _behaviour.enabled = false; } catch { }
                    UnityEngine.Object.Destroy(_behaviour);
                    _behaviour = null;
                }
            });
            Clean("demo card", () => DemoCard.Remove());
            Clean("proximity watch", () => ProxWatch.Reset());
            Clean("fireworks win latch", () => Fireworks.ResetUnload());
            // rev20 (mod-menu): the mod menu's disable path calls Unload()
            // WITHOUT a domain reload - these four must stop every code path
            // that can still run while "disabled" (event hooks and the
            // game-side achievement block) and clear the one-shot latches
            // so a re-enabled plugin starts clean.
            Clean("manager event hooks", () => GameDudeFix.ResetUnload());
            Clean("achievements block", () => AchFix.ResetUnload());
            Clean("slot card cap", () => SlotCap.ResetUnload());
            Clean("credits cap", () => CreditsCap.ResetUnload());

            if (success)
            {
                Logger.LogInfo(PluginName + " " + PluginVersion + " unloaded (cleanup complete).");
            }
            return success;
        }
    }

    public class Behaviour : MonoBehaviour
    {

        private static float _lastGameplay = -999f; // 0.5.9: unconditional gameplay tick
        private static float _lastDemoCard = -999f; // rev15.4: keep the native picker's demo card

        public Behaviour(IntPtr ptr) : base(ptr)
        {
            try { DontDestroyOnLoad(gameObject); } catch { }
        }

        private void Update()
        {
            try
            {
                // v1.1.0 rev8: fireworks trigger poll - per FRAME (above
                // the 1 Hz block below) so IsInsideEndZone going true is
                // caught before the game's end transition. No-op unless
                // the player is at the cake this scene.
                Fireworks.Poll();

                // 0.5.9: gameplay ticks run unconditionally, BEFORE the
                // menu-visibility gate. In 0.5.8 the CakeFix call sat below
                // this gate, so it only ever ran on the START GAME screen
                // and never fired in-game.
                if (Time.time - _lastGameplay > 1f)
                {
                    _lastGameplay = Time.time;
                    CakeFix.Tick();
                    GameDudeFix.Tick();
                    CounterProbe.Tick();
                    TotalFix.Tick();
                    // v1.2.1: cap the picker slot card + end-credits coin
                    // totals at 10 (the scene keeps all 13). Both no-op
                    // off the demo map and at steady state (latched);
                    // one before/after log line each per playtest.
                    SlotCap.Tick();
                    CreditsCap.Tick();
                    // rev16-diag: one-shot [DIAG] spatial dump on ANY
                    // Trashlands scene (demo + full). After TotalFix so
                    // the demo dump sees the post-trim set; before
                    // ProxWatch so full-map watch arming (Reset+Capture)
                    // happens before the first bounds test. No-op after
                    // its latch fires; no-op in menus (no manager).
                    Diag.Poll();
                    ProxWatch.Tick();
                    AchFix.Tick();
                    // v1.1.0 rev15.3: deferred bounds probe (no-op, zero
                    // output, when its queue is empty).
                    BoundsProbe.Tick();
                }

                // rev15.4: keep the native picker's "Trashlands (demo)" card
                // present. Unconditional (like the gameplay ticks, NOT gated
                // on the start screen) so a catalog rebuild re-injects it;
                // zero output once the card is already in the menu list.
                if (Time.time - _lastDemoCard > 1f)
                {
                    _lastDemoCard = Time.time;
                    DemoCard.Tick();
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("Update: " + e.Message);
            }
        }

    }


    // --- map catalog access ---

    internal static class Maps
    {
        private static MapCatalog _catalog;
        private static BootstrapGlobal _bg;
        private static float _lastTry = -999f;

        internal static BootstrapGlobal GetBootstrapGlobal()
        {
            if (_bg != null)
            {
                try { if (!(_bg == null)) return _bg; } catch { }
                _bg = null;
            }
            float now;
            try { now = Time.time; } catch { return null; }
            if (now - _lastTry < 1f) return null;
            _lastTry = now;
            try { _bg = UnityEngine.Object.FindObjectOfType<BootstrapGlobal>(true); } catch { }
            return _bg;
        }

        internal static MapCatalog GetCatalog()
        {
            if (_catalog != null)
            {
                try { if (!(_catalog == null)) return _catalog; } catch { }
                _catalog = null;
            }
            var bg = GetBootstrapGlobal();
            if (bg == null) return null;
            try { _catalog = bg.GlobalRefs?.MapCatalog; } catch { }
            return _catalog;
        }
    }

    // --- rev15.4: native picker card for the demo map ---
    //
    // The native new-game screen only shows the maps in the catalog's
    // menuMaps list, and the demo map is absent from it (our own dropdown
    // already offers it via mapsByPrimaryKey). Instead of drawing our own
    // fake row (removed in rev15.4), add the real demo MapSo to the native
    // picker: styled like the Trashlands card (STORY badge, its thumbnail)
    // and placed right after the Trashlands card (2nd slot; rev15.6).
    // The game renders and handles everything itself, so selection, hover
    // and START GAME all keep native behaviour.
    //
    // Grounds (12/22 interop dumps): RebuildMenuMaps / CompareMenuMaps /
    // IsAvailable / ApplyRemoteAvailability are PRIVATE - never called.
    // menuMaps and mapsByPrimaryKey are pub get/set; every MapSo setter
    // used below is pub; List<T>.Add/Insert/RemoveAt/Count/indexer,
    // Dictionary<K,V> indexer and ContainsKey are pub (Il2Cppmscorlib
    // projections; verified 12/23). One-shot logging; zero output once
    // the card is already in its slot.

    internal static class DemoCard
    {
        internal const string DemoKey = "OfficialMap_TrashlandsStoryDemo";
        internal const string TrashlandsKey = "OfficialMap_TrashlandsStory";
        internal const string DemoTitle = "Trashlands (demo)";

        private static bool _running; // re-entrancy guard
        private static bool _warnedMissing;
        private static bool _announced;
        private static bool _diagDone; // one-shot name-field diagnostic
        private static MapCatalog _subscribed;
        private static Il2CppSystem.Action _changedHandler; // ONE instance: remove needs the same one add used

        // Build the Il2CppSystem.Action wrapper exactly once (from a
        // single System.Action) so add_ and remove_CatalogChanged always
        // hand the catalog the identical delegate instance.
        private static Il2CppSystem.Action ChangedHandler()
        {
            if (_changedHandler == null)
            {
                _changedHandler = new System.Action(OnCatalogChanged);
            }
            return _changedHandler;
        }

        internal static void Tick()
        {
            MapCatalog cat = null;
            try { cat = Maps.GetCatalog(); } catch { }
            if (cat == null) return;
            Ensure(cat);
        }

        internal static MapSo Resolve(MapCatalog cat, string key)
        {
            MapSo m = null;
            try { if (cat.TryResolve(key, out m)) return m; } catch { }
            m = null;
            try { if (cat.TryGetDisplayMap(key, out m)) return m; } catch { }
            return null;
        }

        private static void Ensure(MapCatalog cat)
        {
            if (cat == null) return;
            if (_running) return;
            _running = true;
            try
            {
                // Re-subscribe on catalog instance change: a rebuild
                // (CatalogChanged) replaces menuMaps, so re-run Ensure
                // once it fires.
                try
                {
                    if (!ReferenceEquals(cat, _subscribed))
                    {
                        if (_subscribed != null)
                        {
                            try { _subscribed.remove_CatalogChanged(ChangedHandler()); } catch { }
                        }
                        try { cat.add_CatalogChanged(ChangedHandler()); } catch { }
                        _subscribed = cat;
                    }
                }
                catch { }

                // 1. Resolve the demo card.
                MapSo demo = Resolve(cat, DemoKey);
                if (demo == null)
                {
                    if (!_warnedMissing)
                    {
                        _warnedMissing = true;
                        try { Plugin.Logger.LogWarning("DemoCard: demo map not found in catalog (key " + DemoKey + ")"); } catch { }
                    }
                    return;
                }

                // 2. Style it like the Trashlands card - only touch a value
                //    that actually differs (idempotent, no-op once done).
                try
                {
                    if (demo.displayName != DemoTitle)
                    {
                        try { demo.displayName = DemoTitle; } catch { }
                    }
                }
                catch { }
                try
                {
                    if (demo.sourceType != MapSourceType.Story)
                    {
                        try { demo.sourceType = MapSourceType.Story; } catch { }
                    }
                }
                catch { }
                try
                {
                    if (!demo.isDiscoverable)
                    {
                        try { demo.isDiscoverable = true; } catch { }
                    }
                }
                catch { }
                try
                {
                    if (ReferenceEquals(demo.previewImage, null))
                    {
                        var trash = Resolve(cat, TrashlandsKey);
                        if (trash != null)
                        {
                            var img = trash.previewImage;
                            if (!ReferenceEquals(img, null)) demo.previewImage = img;
                        }
                    }
                }
                catch { }

                // 2b. One-shot diagnostic: what the card's name fields hold
                //     after styling (tells us which label the picker path
                //     is likely to render).
                if (!_diagDone)
                {
                    _diagDone = true;
                    try
                    {
                        string dn = null, dnCap = null, loc = null;
                        try { dn = demo.displayName; } catch { }
                        try { dnCap = demo.DisplayName; } catch { }
                        try { loc = demo.LocalizedDisplayName.GetLocalizedString(); } catch { }
                        try { Plugin.Logger.LogInfo("DemoCard diag: displayName='" + dn + "' DisplayName='" + dnCap + "' localized='" + loc + "'"); } catch { }
                    }
                    catch { }
                }

                // 3. Place the card right after the Trashlands card (2nd
                //    slot; index 1 if Trashlands itself is missing). Insert
                //    or move only when the slot is actually wrong.
                bool moved = false;
                var list = cat.menuMaps;
                if (list != null)
                {
                    int n = 0;
                    try { n = list.Count; } catch { }
                    int demoIdx = -1;
                    int trashIdx = -1;
                    for (int i = 0; i < n; i++)
                    {
                        if (demoIdx >= 0 && trashIdx >= 0) break;
                        MapSo m = null;
                        try { m = list[i]; } catch { continue; }
                        if (m == null) continue;
                        string k = null;
                        try { k = m.PrimaryKey; } catch { }
                        bool isDemo = ReferenceEquals(m, demo) || (k == DemoKey);
                        if (isDemo)
                        {
                            if (demoIdx < 0) demoIdx = i;
                        }
                        else if (k == TrashlandsKey && trashIdx < 0)
                        {
                            trashIdx = i;
                        }
                    }
                    int target = (trashIdx >= 0) ? trashIdx + 1 : 1;
                    if (demoIdx < 0)
                    {
                        try
                        {
                            int at = (target < n) ? target : n;
                            list.Insert(at, demo);
                            moved = true;
                        }
                        catch { }
                    }
                    else if (demoIdx != target)
                    {
                        try
                        {
                            list.RemoveAt(demoIdx);
                            int at = target;
                            int c2 = 0;
                            try { c2 = list.Count; } catch { }
                            if (at > c2) at = c2;
                            list.Insert(at, demo);
                            moved = true;
                        }
                        catch { }
                    }
                }

                // 4. Renumber sortOrder 0..n-1 in the final display order so
                //    list order and sort key always agree (Trashlands/Winter
                //    can't be "squeezed" - contiguous renumber is the only
                //    reliable move). Writes only when a value actually
                //    differs, so it is a no-op once stable.
                try
                {
                    var menu = cat.menuMaps;
                    if (menu != null)
                    {
                        int c = 0;
                        try { c = menu.Count; } catch { }
                        for (int i = 0; i < c; i++)
                        {
                            MapSo m = null;
                            try { m = menu[i]; } catch { continue; }
                            if (m == null) continue;
                            int cur = -1; // -1 = could not read; force write
                            try { cur = m.sortOrder; } catch { }
                            if (cur != i)
                            {
                                try { m.sortOrder = i; } catch { }
                            }
                        }
                    }
                }
                catch { }

                // 5. Belt and braces: keep the key resolvable by id too.
                try
                {
                    var dict = cat.mapsByPrimaryKey;
                    if (dict != null)
                    {
                        bool has = false;
                        try { has = dict.ContainsKey(DemoKey); } catch { }
                        if (!has) dict[DemoKey] = demo;
                    }
                }
                catch { }

                // 6. Log once per actual placement change (insert or move);
                //    silent once the card is already in its slot.
                if (moved && !_announced)
                {
                    _announced = true;
                    try { Plugin.Logger.LogInfo("DemoCard: '" + DemoTitle + "' card positioned after Trashlands in the native picker"); } catch { }
                }
            }
            catch (Exception e)
            {
                try { Plugin.Logger.LogWarning("DemoCard: " + e.Message); } catch { }
            }
            finally
            {
                _running = false;
            }
        }

        private static void OnCatalogChanged()
        {
            // A rebuild replaces menuMaps; re-run Ensure (re-entry
            // guarded). Reset the announcement so a re-injection is
            // reported once, then silent again.
            _announced = false;
            try { Tick(); } catch { }
        }

        // rev15.7: slim Unload cleanup (pattern ported from PgoTracker
        // PR #1). Detach exactly what Ensure() attached: the
        // CatalogChanged subscription (with the SAME delegate instance -
        // remove with a different instance would silently no-op) and the
        // card's slot in the picker's menuMaps. Cosmetic styling
        // (display name etc.) is left alone - harmless after the card is
        // out of the list, and the original values are unknown. A
        // re-enabled plugin re-runs Ensure() and re-injects.
        internal static void Remove()
        {
            if (_subscribed != null)
            {
                try { _subscribed.remove_CatalogChanged(ChangedHandler()); } catch { }
                _subscribed = null;
            }

            try
            {
                MapCatalog cat = null;
                try { cat = Maps.GetCatalog(); } catch { }
                if (cat != null)
                {
                    var list = cat.menuMaps;
                    if (list != null)
                    {
                        MapSo demo = Resolve(cat, DemoKey);
                        int n = 0;
                        try { n = list.Count; } catch { }
                        for (int i = 0; i < n; i++)
                        {
                            MapSo m = null;
                            try { m = list[i]; } catch { continue; }
                            if (m == null) continue;
                            string k = null;
                            try { k = m.PrimaryKey; } catch { }
                            if (ReferenceEquals(m, demo) || k == DemoKey)
                            {
                                try { list.RemoveAt(i); } catch { }
                                break;
                            }
                        }
                    }
                }
            }
            catch { }

            // Reset the one-shot flags so a re-enable re-announces and
            // re-runs the diagnostic exactly once.
            _warnedMissing = false;
            _announced = false;
            _diagDone = false;
        }
    }

    // --- 0.5.8 / 0.7.1: demo map end-zone (cake) win trigger ---
    //
    // The demo's win check is a trigger collider owned by EHS.GameEndZoneChecker
    // (the detector volume counts the local player inside; the server ends the
    // game from that). In the live (full-game) build of the demo map the
    // detector hugs the cake so tightly that the player's collision body -
    // blocked by the cake's own physics - never enters it: the win never
    // fires even standing on the cake (v0.7.0, user-confirmed).
    //
    // v0.7.1: geometry transplanted from the WORKING demo build, captured at
    // runtime (DemoWinDump v0.1.1, 12/12 dumps identical):
    //   Endcake/EndZoneChecker/TriggerDetector
    //   collider enabled, isTrigger:
    //     boundsCenter=(-33.40, 305.45, 87.81)  boundsSize=(4.11, 5.15, 5.81)
    // a single box covering the whole cake, big enough that colliding with
    // the cake's surface puts the player inside it. (The demo even runs with
    // the detector script disabled - the collider geometry is what matters.)
    //
    // Fix (object manipulation only, no Harmony): on the demo map, set the
    // checker's trigger collider(s) to that fixed box. Because the target is
    // a captured CONSTANT - never measured from the live scene - the
    // v0.5.9-v0.6.0 compounding growth loop (write, re-measure, grow again ->
    // ~22 m box) is structurally impossible. Write-only-on-change, idempotent,
    // re-resolves after a scene reload, no scene walks (no hitches).
    // --- v1.1.0: shared demo-map gate + end-zone checker cache ---
    //
    // The "is the demo map selected?" check was copy-pasted into five
    // modules (CakeFix, GameDudeFix, CounterProbe, AchFix, TotalFix);
    // it now lives here once. GetDemoChecker() caches the demo-only
    // GameEndZoneChecker (the "demo scene is loaded" signal CakeFix and
    // AchFix both use) so the scene is walked at most once per second
    // instead of once per module per tick.
    internal static class DemoGate
    {
        private static MonoBehaviour _checker;
        private static float _lastFind = -999f;

        // True when the config-selected map key contains "demo".
        internal static bool DemoSelected()
        {
            string key = null;
            try { key = Plugin.SelectedMap.Value; } catch { return false; }
            return key != null && key.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // The demo-only end-zone checker, cached. Re-walks the scene only
        // when the cached reference is destroyed (fake-null), then at most
        // once per second (no checker = menus; avoid walking every tick).
        // Returns null when no DEMO checker exists in the current scene.
        //
        // rev12: the full game's map ALSO has a GameEndZoneChecker (its own
        // end zone), so a bare FindObjectOfType was leaking the wrong
        // checker onto the normal map - every consumer (Fireworks.Poll,
        // Fireworks.Activate, CakeFix, AchFix) was probing it. Only the
        // demo map's checker sits under an "Endcake" node, so accept a
        // found checker only when IsDemoCake() confirms the anchor.
        internal static MonoBehaviour GetDemoChecker()
        {
            if (_checker != null)
            {
                bool alive = true;
                try { alive = !(_checker == null); } catch { }
                if (alive) return _checker;
                _checker = null;
            }
            float now = -1f;
            try { now = Time.time; } catch { }
            if (now - _lastFind < 1f) return null;
            _lastFind = now;
            try { _checker = UnityEngine.Object.FindObjectOfType<EHS.GameEndZoneChecker>(true); }
            catch { _checker = null; }
            if (_checker != null && !IsDemoCake(_checker)) _checker = null;
            return _checker;
        }

        // rev12: true when the checker is the DEMO map's end-zone checker.
        // Anchor: the same "Endcake" node Fireworks.Activate walks up to
        // (<=8 parents). The full game's checker has no such ancestor.
        // Plain Transform API only (transform/name/parent) - no
        // reflection, IL2CPP-safe by construction.
        internal static bool IsDemoCake(MonoBehaviour checker)
        {
            if (checker == null) return false;
            Transform t = null;
            try { t = checker.transform; } catch { return false; }
            for (int i = 0; i < 8 && t != null; i++)
            {
                string n = null;
                try { n = t.name; } catch { }
                if (n != null && n.IndexOf("endcake", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                Transform p = null;
                try { p = t.parent; } catch { return false; }
                t = p;
            }
            return false;
        }
    }

    internal static class CakeFix
    {
        // Captured win volume from the demo build (see header comment).
        // v1.1.0 rev11: internal (not private) so Fireworks' position
        // gate shares this single source of truth.
        internal static readonly Vector3 WinCenter = new Vector3(-33.40f, 305.45f, 87.81f);
        internal static readonly Vector3 WinSize = new Vector3(4.11f, 5.15f, 5.81f);

        // "Already correct" tolerance: 5 cm on center or extents.
        private const float EpsilonSq = 0.05f * 0.05f;

        private static MonoBehaviour _checker;      // EHS.GameEndZoneChecker
        private static readonly List<Collider> _colliders = new List<Collider>();
        private static bool _applied;
        private static int _warned;
        private static bool _dumped;      // one-shot diagnostic dump per checker

        internal static void Tick()
        {
            try
            {
                // Only the demo map has the mis-placed end zone; the full
                // game's checker (if any) is left completely untouched.
                if (!DemoGate.DemoSelected()) return;

                // Shared cache: one scene walk per second max, shared with
                // AchFix (which uses the same checker as its load signal).
                MonoBehaviour checker = null;
                try { checker = DemoGate.GetDemoChecker(); } catch { }
                if (checker == null)
                {
                    // Normal in menus. Only clear (and log) when we actually
                    // had a live cache, i.e. the scene was unloaded.
                    if (_checker != null || _colliders.Count > 0)
                    {
                        Plugin.Logger.LogInfo("EndCake: end zone gone (scene change) - cache cleared");
                        // rev15.7: FALLBACK trigger. A demo win may bypass
                        // GameEndManager (its IsGameEnded never flips), in
                        // which case the end zone being destroyed IS the
                        // win signal. Fireworks self-gates everything:
                        // config, "a demo scene armed" evidence, and the
                        // one-shot latch (a scene that already fired from
                        // the primary path cannot fire again here).
                        try { Fireworks.ActivateFallback(); } catch { }
                        _checker = null; _colliders.Clear(); _applied = false; _dumped = false;
                        _warned = 0;
                    }
                    return;
                }

                if (!ReferenceEquals(checker, _checker))
                {
                    // New checker instance (scene (re)load): drop cached
                    // colliders, they are stale now.
                    if (_checker != null || _colliders.Count > 0)
                        Plugin.Logger.LogInfo("EndCake: checker changed - re-resolving colliders");
                    _colliders.Clear(); _applied = false; _dumped = false;
                    _warned = 0;
                    _checker = checker;
                }

                // v1.1.0: drop colliders destroyed since the last run. A
                // stale null entry would force need=true forever (the
                // apply loop would re-log "aligned 0/N" every tick).
                for (int i = _colliders.Count - 1; i >= 0; i--)
                {
                    bool alive = true;
                    try { alive = !(_colliders[i] == null); } catch { }
                    if (!alive) _colliders.RemoveAt(i);
                }

                if (_colliders.Count == 0)
                {
                    CollectColliders(_checker);
                    if (_colliders.Count == 0)
                    {
                        if (_warned < 4)
                        {
                            _warned++;
                            Plugin.Logger.LogWarning("EndCake: no trigger colliders; nothing to align");
                        }
                        return;
                    }
                }

                if (!_dumped)
                {
                    _dumped = true;
                    DumpDiagnostics(_checker);
                }

                Bounds target = new Bounds(WinCenter, WinSize);

                // Write-only-on-change: skip unless a collider drifted
                // (first apply, or something moved/resized it). The target
                // is a fixed captured constant, so re-applying is a no-op
                // and no growth loop is possible.
                bool need = !_applied;
                if (!need)
                {
                    for (int i = 0; i < _colliders.Count; i++)
                    {
                        var c = _colliders[i];
                        if (c == null) { need = true; break; }
                        Bounds b = c.bounds;
                        if ((b.center - target.center).sqrMagnitude > EpsilonSq ||
                            (b.extents - target.extents).sqrMagnitude > EpsilonSq)
                        {
                            need = true;
                            break;
                        }
                    }
                }
                if (!need) return;

                int applied = 0;
                for (int i = 0; i < _colliders.Count; i++)
                {
                    var c = _colliders[i];
                    if (c == null) continue;
                    if (ApplyBounds(c, target)) applied++;
                }
                _applied = true;
                Plugin.Logger.LogInfo("EndCake: zone aligned " + applied + "/" + _colliders.Count +
                    " trigger collider(s) to the demo win volume center=" + WinCenter +
                    " size=" + WinSize);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("EndCake: " + e.Message);
            }
        }

        // Collider.bounds is read-only in the IL2CPP image (true in Unity in
        // general), so we write the target bounds through each collider type's
        // own center/size setters, with a transform-scale fallback for the
        // rest (e.g. MeshCollider).
        private static bool ApplyBounds(Collider c, Bounds target)
        {
            Transform t = c.transform;
            UnityEngine.BoxCollider box = c as UnityEngine.BoxCollider;
            if (box != null)
            {
                Vector3 s = t.lossyScale;
                box.center = t.InverseTransformPoint(target.center);
                box.size = new Vector3(
                    target.size.x / Mathf.Max(1e-5f, s.x),
                    target.size.y / Mathf.Max(1e-5f, s.y),
                    target.size.z / Mathf.Max(1e-5f, s.z));
                return true;
            }
            UnityEngine.SphereCollider sph = c as UnityEngine.SphereCollider;
            if (sph != null)
            {
                float r = Mathf.Min(target.extents.x,
                            Mathf.Min(target.extents.y, target.extents.z));
                sph.center = t.InverseTransformPoint(target.center);
                sph.radius = r / Mathf.Max(1e-5f, t.lossyScale.x);
                return true;
            }
            UnityEngine.CapsuleCollider cap = c as UnityEngine.CapsuleCollider;
            if (cap != null)
            {
                float r = Mathf.Min(target.extents.x,
                            Mathf.Min(target.extents.y, target.extents.z));
                cap.center = t.InverseTransformPoint(target.center);
                cap.radius = r / Mathf.Max(1e-5f, t.lossyScale.x);
                cap.height = (2f * r) / Mathf.Max(1e-5f, t.lossyScale.y);
                return true;
            }
            // Fallback: scale the collider's transform to the target size.
            Vector3 cur = c.bounds.size;
            Vector3 offset = c.bounds.center - t.position;
            Vector3 sc = new Vector3(
                (cur.x > 1e-5f) ? target.size.x / cur.x : 1f,
                (cur.y > 1e-5f) ? target.size.y / cur.y : 1f,
                (cur.z > 1e-5f) ? target.size.z / cur.z : 1f);
            Vector3 ls = t.localScale;
            t.localScale = new Vector3(ls.x * sc.x, ls.y * sc.y, ls.z * sc.z);
            t.position = new Vector3(
                target.center.x - offset.x * sc.x,
                target.center.y - offset.y * sc.y,
                target.center.z - offset.z * sc.z);
            return true;
        }

        // One-shot diagnostic dump (per checker): the trigger colliders we
        // will touch, so a bad run is explainable from the log alone.
        private static void DumpDiagnostics(MonoBehaviour checker)
        {
            try
            {
                string pos = "?";
                try { if (checker.transform != null) pos = checker.transform.position.ToString(); } catch { }
                Plugin.Logger.LogInfo("EndCake [dump] checker \"" + checker.name + "\" @ " + pos);

                for (int i = 0; i < _colliders.Count; i++)
                {
                    var c = _colliders[i];
                    if (c == null) continue;
                    Bounds b = c.bounds;
                    Plugin.Logger.LogInfo("EndCake [dump] trigger " + c.GetType().Name +
                        " \"" + c.name + "\" center=" + b.center + " size=" + b.size);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("EndCake dump: " + e.Message);
            }
        }

        // Trigger colliders on the checker (and its children). If none live
        // there, the checker's serialized detector reference (e.g. the
        // 'triggerDetectorLocal' field) may point at another object - follow
        // any field whose name mentions a trigger/detector once.
        private static void CollectColliders(MonoBehaviour checker)
        {
            _colliders.Clear();
            CollectFrom(checker.gameObject);
            if (_colliders.Count == 0)
            {
                try
                {
                    FieldInfo[] fields = typeof(EHS.GameEndZoneChecker).GetFields();
                    for (int i = 0; i < fields.Length; i++)
                    {
                        var f = fields[i];
                        if (f == null) continue;
                        string fn = f.Name;
                        if (fn == null ||
                            (fn.IndexOf("trigger", StringComparison.OrdinalIgnoreCase) < 0 &&
                             fn.IndexOf("detector", StringComparison.OrdinalIgnoreCase) < 0))
                            continue;
                        object val = f.GetValue(checker);
                        if (val is Component comp) CollectFrom(comp.gameObject);
                        else if (val is GameObject go) CollectFrom(go);
                        if (_colliders.Count > 0) break;
                    }
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("EndCake field walk: " + e.Message);
                }
            }
        }

        private static void CollectFrom(GameObject go)
        {
            if (go == null) return;
            Component[] all = null;
            try { all = go.GetComponentsInChildren<Collider>(true); } catch { return; }
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i] as Collider;
                if (c == null) continue;
                bool trigger = true;
                try { trigger = c.isTrigger; } catch { }
                if (!trigger) continue;
                bool dup = false;
                for (int j = 0; j < _colliders.Count; j++)
                {
                    if (_colliders[j] == c) { dup = true; break; }
                }
                if (!dup) _colliders.Add(c);
            }
        }
    }

    // --- v1.1.0 rev7: end-of-course fireworks (Endcake directors) ---
    //
    // The demo's end-of-course celebration objects - the FireworkDirector
    // and CakeDirector GameObjects under A8_Demo/Endcake/ - are baked
    // INACTIVE in the live build, so the fireworks never play when the
    // course is finished (user-screenshotted, both inactive).
    //
    // Fix (object manipulation only, no Harmony): SetActive(true) on
    // every object under the Endcake node whose name contains "director"
    // (the FireworkDirector + CakeDirector objects above).
    // PRIMARY trigger (v1.1.0 rev8): the player reaches the cake -
    // GameEndZoneChecker.playersInside becomes non-empty (poll per frame,
    // Fireworks.Poll). SECONDARY OR trigger: the star challenge's
    // Completed event (kept in case a future build does start it).
    // One-shot per scene load; re-arms automatically when the demo scene
    // (re)loads (the checker instance changes).
    //
    // Discovery: GameObject.Find() cannot see inactive objects, so we
    // anchor on the already-cached EHS.GameEndZoneChecker (its path is
    // Endcake/EndZoneChecker/...) and walk its PARENTS up to the "Endcake"
    // node, then recursively enumerate the subtree with
    // Transform.childCount / GetChild(i) - that walk DOES include inactive
    // children. No GetComponentsInChildren<T>, no GetTypes(), no scene
    // walk (IL2CPP-safe, no hitch).
    internal static class Fireworks
    {
        private static bool _done;
        private static MonoBehaviour _sceneRef;

        // rev15.7: authoritative win-flag source. EHS.GameEndManager is
        // dumper-verified: base NetworkBehaviour (a MonoBehaviour, so
        // FindObjectOfType<..>(true) compiles), public
        // GameEndDataSyncVar (SyncVar<GameEndData>), public .Value,
        // public IsGameEnded. Cached; re-found when the object dies.
        private static EHS.GameEndManager _gameEndMgr;
        // rev15.7: IsGameEnded baseline captured when a scene first arms.
        // The celebration fires on the edge FROM this baseline - a scene
        // that loads with a stale "already ended" flag must NOT fire at
        // load (the rev8 failure mode: playersInside non-empty at load).
        private static bool _armBaselineEnded;
        // rev15.7: "a demo scene armed since (re)load" evidence, kept as a
        // plain bool because the armed checker reference is DEAD (fake
        // null) by the time the CakeFix fallback observes the zone gone.
        private static bool _armedScene;

        // rev15.7: Unload cleanup (PgoTracker PR #1 slim pattern) - drop
        // the one-shot latch and the caches so a re-enabled plugin
        // re-arms cleanly from scratch.
        internal static void ResetUnload()
        {
            _done = false;
            _sceneRef = null;
            _attemptedFor = null;
            _armedLoggedFor = null;
            _gameEndMgr = null;
            _armBaselineEnded = false;
            _baselineFor = null;
            _armedScene = false;
        }

        // Find and FIRE the Endcake celebration (FireworkDirector /
        // CakeDirector PlayableDirectors).
        //
        // rev15.7: SetActive(true) does NOT start PlayableDirector
        // playback (root cause #2 - the rev12 "activated" log was real
        // but nothing played). Playback is now driven explicitly:
        //   tier 1  EHS.GameEndCakeSequence.PlayDirectors() - the game's
        //           own sequence player (public, dumper-verified; plays
        //           its directors[] array).
        //   tier 2  the sequence's public directors array, one by one:
        //           PlayableDirector.Play() (no-arg, public).
        //   tier 3  the rev12 Endcake anchor walk + SetActive (last
        //           resort).
        // ONE "activated" log line names the path that fired
        // (PlayDirectors / Play / SetActive).
        //
        // Called from Fireworks.Poll (win-flag edge - PRIMARY),
        // CakeFix (end-zone-gone - FALLBACK) and GameDudeFix's star
        // Completed hook (secondary OR). Fully try/catch'd.
        internal static void Activate()
        {
            MonoBehaviour checker = null;
            try { checker = DemoGate.GetDemoChecker(); } catch { }
            if (checker == null) return; // menus - nothing to do
            ActivateCore(checker);
        }

        // rev15.7: fallback entry for the CakeFix "end zone gone" branch.
        // By that moment the checker is already dead - the live lookup
        // just failed (CakeFix's own branch condition), so any reference
        // we could pass as scene identity would be fake-null; none is
        // passed. Gates that remain: the config gate (inside
        // ActivateCore) and the "a demo scene armed" evidence, which
        // doubles as the one-shot latch: Poll sets it when a scene arms,
        // and EVERY successful activation consumes it (sets it false).
        // Result: a plain menu quit (no scene ever armed) cannot
        // celebrate; a scene that already fired from the primary path
        // cannot fire again from the fallback; the NEXT scene's arm
        // re-sets it, so it can fire again. No object-lifetime
        // dependence at all.
        internal static void ActivateFallback()
        {
            try
            {
                if (!_armedScene) return; // no demo scene armed since (re)load
            }
            catch { }
            ActivateCore(null);
        }

        private static void ActivateCore(MonoBehaviour checker)
        {
            try
            {
                if (!DemoGate.DemoSelected()) return;

                // v1.1.0 rev13: one-shot run-end verification summary
                // (log only, no game-state change). Fires here because
                // ActivateCore is the single funnel every run-end trigger
                // passes through, once per scene. TotalFix self-gates
                // (demo config + _summaryLogged latch + discovery state),
                // so a call on the wrong scene is a no-op.
                try { TotalFix.LogRunEndSummary(); } catch { }

                // One-shot per scene: fired for a still-alive scene?
                if (_done)
                {
                    if (_sceneRef != null) return; // already fired this scene
                    _done = false;                 // old scene is gone - re-arm
                }

                // rev15.7 tier 1: the game's OWN sequence player.
                // EHS.GameEndCakeSequence (dumper-verified: base
                // MonoBehaviour, public PlayDirectors(), public directors
                // array) is what the game calls on a real win to play the
                // cake + fireworks directors. SetActive(true) alone NEVER
                // starts PlayableDirector playback (root cause #2 of the
                // rev12 "activated but nothing played" bug), so playback
                // is driven explicitly - starting with the game's path.
                EHS.GameEndCakeSequence seq = null;
                try { seq = UnityEngine.Object.FindObjectOfType<EHS.GameEndCakeSequence>(true); } catch { }

                if (seq != null)
                {
                    try
                    {
                        seq.PlayDirectors();
                        _done = true;
                        _sceneRef = checker;
                        _armedScene = false; // consume the per-scene latch
                        Plugin.Logger.LogInfo("EndCake: celebration activated via GameEndCakeSequence.PlayDirectors()");
                        return;
                    }
                    catch (Exception e)
                    {
                        try { Plugin.Logger.LogWarning("EndCake: PlayDirectors() failed (" + e.Message + "); trying directors[] Play()"); } catch { }
                    }

                    // rev15.7 tier 2: the sequence's public directors
                    // array, played one by one (PlayableDirector.Play()
                    // no-arg, public; Il2CppReferenceArray Length/indexer
                    // are public interop members).
                    int playOk = 0;
                    int n = 0;
                    try { n = seq.directors.Length; } catch { n = 0; }
                    for (int i = 0; i < n; i++)
                    {
                        UnityEngine.Playables.PlayableDirector pd = null;
                        try { pd = seq.directors[i]; } catch { }
                        if (pd == null) continue;
                        try
                        {
                            pd.Play();
                            playOk++;
                        }
                        catch { }
                    }
                    if (playOk > 0)
                    {
                        _done = true;
                        _sceneRef = checker;
                        _armedScene = false; // consume the per-scene latch
                        Plugin.Logger.LogInfo("EndCake: celebration activated via " + playOk +
                            " director(s) Play()");
                        return;
                    }
                    try { Plugin.Logger.LogWarning("EndCake: PlayDirectors() and directors[] Play() failed; falling through to the SetActive walk"); } catch { }
                }

                // rev15.7 tier 3: the rev12 Endcake anchor walk +
                // SetActive (last resort - needs the live checker, so the
                // fallback path can never reach it).
                if (checker == null)
                {
                    Plugin.Logger.LogWarning("EndCake: all celebration paths failed (no live checker for the SetActive walk)");
                    return;
                }

                // 1) Anchor: walk up from the checker to the "Endcake" node.
                Transform t = null;
                try { t = checker.transform; } catch { }
                if (t == null)
                {
                    Plugin.Logger.LogWarning("EndCake: checker has no transform; aborting");
                    return;
                }
                string chain = "(chain)";
                GameObject endcake = null;
                for (int i = 0; i < 8 && t != null && endcake == null; i++)
                {
                    string n = "(?)";
                    try { n = t.name; } catch { }
                    if (n != null && n.IndexOf("endcake", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        endcake = t.gameObject;
                        break;
                    }
                    chain = chain + " > " + n;
                    Transform p = null;
                    try { p = t.parent; } catch { }
                    t = p;
                }
                if (endcake == null)
                {
                    Plugin.Logger.LogWarning("EndCake: node not found walking up " + chain);
                    return;
                }

                // 2) Collect every Endcake "director" object in the subtree
                // (any depth, inactive included).
                List<GameObject> fw = new List<GameObject>();
                Collect(endcake, fw);
                if (fw.Count == 0)
                {
                    Plugin.Logger.LogWarning("EndCake: no director object under Endcake; nothing activated");
                    return;
                }

                // 3) Activate + log each.
                int okCount = 0;
                for (int i = 0; i < fw.Count; i++)
                {
                    GameObject go = fw[i];
                    if (go == null) continue;
                    string name = "(?)";
                    bool was = false;
                    try { name = go.name; } catch { }
                    try { was = go.activeInHierarchy; } catch { }
                    bool ok = false;
                    try
                    {
                        go.SetActive(true);
                        ok = true;
                    }
                    catch { }
                    if (ok) okCount++;
                    Plugin.Logger.LogInfo("EndCake: " + (ok ? "activated" : "FAILED to activate") +
                        " \"" + name + "\"" + (was ? " (was already active)" : ""));
                }
                _done = true;
                _sceneRef = checker;
                _armedScene = false; // consume the per-scene latch
                Plugin.Logger.LogInfo("EndCake: " + okCount + "/" + fw.Count +
                    " celebration director(s) activated (SetActive path)");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("EndCake: " + e.Message);
            }
        }

        // v1.1.0 rev10: PRIMARY trigger - the LOCAL player reaching the cake.
        //
        // History: rev8 gated on playersInside becoming non-empty, but
        // that is the raw server/lobby-populated all-players list: already
        // non-empty at scene load, before the local player exists (the
        // celebration fired at load). rev9 looked for a LOCAL signal on
        // GameEndZoneChecker (IsLocalPlayerInside / localPlayerRefInside)
        // - the interop type does not expose those members (CS1061 at
        // compile) and runtime reflection found nothing either (log:
        // "waiting (playersInside=1, local signal not set)" all run,
        // while the game's own win still fired at the cake).
        //
        // rev10 used the game's own check: EHS.PlayerRef.IsLocalPlayer
        // (static, PlayerRef -> bool) on each playersInside entry. In
        // game that never opened: the log showed
        // "waiting (playersInside=1, none local)" for the WHOLE run
        // while the game's own win still fired at the cake. The
        // decompiled checker shows why: local-player detection routes
        // through a dedicated TriggerDetectorLocalPlayer component,
        // while playersInside is a generic all-players list whose one
        // entry is a lobby/server placeholder that IsLocalPlayer()
        // rightly reports as NOT local.
        //
        // rev11 therefore uses EHS.PlayerRef.LocalPlayer (static
        // property, decompiled PlayerRef.cs:265) - PlayerRef is a FishNet
        // NetworkBehaviour (a MonoBehaviour with a transform) - and tests
        // the local player's own world position against the captured win
        // volume (CakeFix.WinCenter/WinSize, expanded 1.8x). The rev10
        // entry scan is kept as a secondary OR fallback. All handles are
        // cached reflection; every access is try/catch'd; a missing
        // member degrades to the other signal plus a one-time
        // self-explaining line.
        //
        // rev12 fixes two field bugs found in the rev11 run: (1) the
        // normal full-game map ALSO has a GameEndZoneChecker, and
        // GetDemoChecker() was happily handing it out - so Poll() probed
        // the normal map's end zone the whole run (the 1 Hz "waiting
        // (playersInside=1, local dist=244.8)" spam in LogOutput.log).
        // Fix: DemoGate.IsDemoCake() filters the checker by the same
        // "Endcake" ancestor anchor Activate() already relies on
        // (plain Transform API, no new reflection), and Poll() now also
        // checks DemoGate.DemoSelected() up front, matching the other
        // consumers. (2) the 1 Hz "waiting" diagnostic itself: it fired
        // every second on EVERY map because haveLocal is always true.
        // Replaced with a single "armed" line per scene instance; the
        // log is now silent until "reached" or a one-shot missing-signal
        // line.
        //
        // The star challenge never Starts in the demo (failed run: zero
        // Started/Completed events), so the star's Completed event is kept
        // only as a secondary OR trigger in GameDudeFix._hookCompleted.
        //
        // Polled EVERY FRAME from Behaviour.Update (not the 1 Hz block),
        // so we catch the moment before the game's end transition can
        // race us. Cheap when not at the cake: a reference check plus a
        // scene walk throttled to 1/s (DemoGate.GetDemoChecker).
        //
        // The attempt is latched per checker instance (_attemptedFor):
        // one log line + one Activate() per scene load, whether or not
        // Activate succeeds - a broken scene must not retry (and warn)
        // every frame.
        private static MonoBehaviour _attemptedFor;

        // rev12: latch for the single "armed" line per scene instance
        // (replaces the rev10 1 Hz "waiting" diagnostic, which logged
        // every second for the whole run because haveLocal is true on
        // every map). Never fires the celebration.
        private static MonoBehaviour _armedLoggedFor;

        // rev10: cached handle for EHS.PlayerRef.IsLocalPlayer(PlayerRef).
        // Resolved once (IL2CPP reflection is slow); null = absent at
        // runtime, in which case the gate stays closed and a single
        // diagnostic line explains why.
        private static System.Reflection.MethodInfo _isLocal;
        private static bool _isLocalResolved;

        private static void ResolveIsLocal()
        {
            if (_isLocalResolved) return;
            _isLocalResolved = true;
            try
            {
                System.Type t = typeof(EHS.PlayerRef);
                try
                {
                    _isLocal = t.GetMethod("IsLocalPlayer",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                        null, new System.Type[] { typeof(EHS.PlayerRef) }, null);
                }
                catch { }
                if (_isLocal == null)
                {
                    try { _isLocal = t.GetMethod("IsLocalPlayer"); } catch { }
                }
            }
            catch { }
        }

        // rev10: true if ANY entry in the checker's playersInside list is
        // the local player, per the game's own IsLocalPlayer check. Fully
        // try/catch'd; any failure = false (gate stays closed).
        private static bool AnyLocalInside(MonoBehaviour checker)
        {
            ResolveIsLocal();
            if (_isLocal == null) return false;
            try
            {
                object pi = ((EHS.GameEndZoneChecker)checker).playersInside;
                if (pi == null) return false;
                System.Collections.IEnumerable en = pi as System.Collections.IEnumerable;
                if (en == null)
                {
                    return TryLocal(pi);   // single value, not a collection
                }
                foreach (object entry in en)
                {
                    if (entry == null) continue;
                    if (TryLocal(entry)) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool TryLocal(object entry)
        {
            try
            {
                object r = _isLocal.Invoke(null, new object[] { entry });
                return r is bool b && b;
            }
            catch { return false; }
        }

        // v1.1.0 rev11: PRIMARY signal - the LOCAL player's own position,
        // read from the game's static EHS.PlayerRef.LocalPlayer property
        // (decompiled PlayerRef.cs:265). PlayerRef is a FishNet
        // NetworkBehaviour (a MonoBehaviour), so its transform (or its
        // Rb / PlayerCollider fallbacks) gives the world position. This
        // bypasses the checker's playersInside list entirely - that list
        // holds a lobby/server placeholder entry which IsLocalPlayer()
        // rightly reports as NOT local (why rev10 never opened the gate
        // while the game's own win fired). Cached reflection handles;
        // every access try/catch'd; a missing member degrades the
        // position signal and a one-time line explains it.
        private static System.Reflection.PropertyInfo _localPlayerProp;
        private static System.Reflection.PropertyInfo _rbProp;
        private static System.Reflection.PropertyInfo _pcProp;
        private static bool _localPlayerResolved;

        private static void ResolveLocalPlayer()
        {
            if (_localPlayerResolved) return;
            _localPlayerResolved = true;
            try
            {
                System.Type t = typeof(EHS.PlayerRef);
                try
                {
                    _localPlayerProp = t.GetProperty("LocalPlayer",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                        null, typeof(EHS.PlayerRef), null, null);
                }
                catch { }
                if (_localPlayerProp == null)
                {
                    try { _localPlayerProp = t.GetProperty("LocalPlayer"); } catch { }
                }
                if (_localPlayerProp != null)
                {
                    try { _rbProp = t.GetProperty("Rb"); } catch { }
                    try { _pcProp = t.GetProperty("PlayerCollider"); } catch { }
                }
            }
            catch { }
        }

        // rev11: true + out pos when the local player's world position was
        // read (transform first, then Rb, then PlayerCollider). false =
        // local player not spawned, or no usable position accessor - the
        // gate signal is simply unavailable (never "not inside").
        // rev15.2: internal so ProxWatch can reuse the local-player
        // position source for its ENTER/LEAVE proximity logger.
        internal static bool LocalPlayerPos(out Vector3 pos)
        {
            pos = default(Vector3);
            ResolveLocalPlayer();
            if (_localPlayerProp == null) return false;
            object lp;
            try { lp = _localPlayerProp.GetValue(null, null); } catch { return false; }
            if (lp == null) return false;
            try
            {
                UnityEngine.Component c = lp as UnityEngine.Component;
                if (c != null)
                {
                    Transform t = null;
                    try { t = c.transform; } catch { }
                    if (t != null) { pos = t.position; return true; }
                }
            }
            catch { }
            if (_rbProp != null)
            {
                try
                {
                    object r = _rbProp.GetValue(lp, null);
                    UnityEngine.Rigidbody rig = r as UnityEngine.Rigidbody;
                    if (rig != null) { pos = rig.position; return true; }
                }
                catch { }
            }
            if (_pcProp != null)
            {
                try
                {
                    object col = _pcProp.GetValue(lp, null);
                    UnityEngine.Collider co = col as UnityEngine.Collider;
                    if (co != null)
                    {
                        Transform t = null;
                        try { t = co.transform; } catch { }
                        if (t != null) { pos = t.position; return true; }
                    }
                }
                catch { }
            }
            return false;
        }

        // rev15.7: per-scene IsGameEnded baseline (captured on the first
        // observation of each checker instance). A scene that LOADS with
        // the flag already true must not fire at load (the rev8 failure
        // mode); only an edge FROM the captured baseline fires.
        private static MonoBehaviour _baselineFor;

        // rev15.7: PRIMARY trigger - the game's own authoritative win
        // flag. EHS.GameEndManager (dumper-verified: base
        // NetworkBehaviour, i.e. a MonoBehaviour, so
        // FindObjectOfType<..>(true) compiles) exposes the PUBLIC
        // GameEndDataSyncVar (SyncVar<GameEndData>) whose public .Value
        // has the public IsGameEnded bool. The celebration fires on the
        // false -> true edge - the exact moment the game registers the
        // win, before any scene transition.
        //
        // The rev8-12 geometry gates (playersInside entry scan, local-
        // player position vs. the captured win volume) are retired as a
        // trigger: the playtest proved the demo's playersInside entry is
        // a non-moving lobby/server placeholder (zero ProxWatch ENTER
        // lines, "none local" all run) and the position gate never
        // opened, while the game's own win still fired. The helpers
        // remain (ProxWatch reuses LocalPlayerPos) but nothing here
        // calls them.
        //
        // Polled EVERY FRAME from Behaviour.Update, cheap when quiet:
        // config check, checker reference, one SyncVar bool read.
        internal static void Poll()
        {
            try
            {
                // rev12: explicit config gate (matches Activate/CakeFix/
                // AchFix). The real scene gate is DemoGate.IsDemoCake
                // inside GetDemoChecker: the config alone says "demo"
                // even while the player stands in the normal map.
                if (!DemoGate.DemoSelected()) return;

                MonoBehaviour checker = null;
                try { checker = DemoGate.GetDemoChecker(); } catch { }
                if (checker == null) return;          // menus or non-demo map - nothing to do
                if (ReferenceEquals(_attemptedFor, checker)) return; // already fired this scene

                // ONE self-explaining line per scene instance, then
                // silence until the win (the rev10 1 Hz "waiting" line
                // fired every second forever; this is the one-shot
                // version). Also sets the "a demo scene armed" evidence
                // the CakeFix fallback checks before it may fire.
                if (!ReferenceEquals(_armedLoggedFor, checker))
                {
                    _armedLoggedFor = checker;
                    _armedScene = true;
                    try { Plugin.Logger.LogInfo("EndCake: armed (waiting for the win flag)"); } catch { }
                }

                // Cached manager (re-found when the object dies on a
                // scene change); FindObjectOfType<..>(true) includes
                // inactive objects.
                if (_gameEndMgr == null)
                {
                    try { _gameEndMgr = UnityEngine.Object.FindObjectOfType<EHS.GameEndManager>(true); } catch { }
                }
                if (_gameEndMgr == null) return; // not spawned yet - again next frame

                bool ended = false;
                try { ended = _gameEndMgr.GameEndDataSyncVar.Value.IsGameEnded; } catch { return; }

                // First observation of THIS scene instance: capture the
                // flag as-is and wait for an edge. A stale "already
                // ended" state at load must NOT fire the celebration.
                if (!ReferenceEquals(_baselineFor, checker))
                {
                    _baselineFor = checker;
                    _armBaselineEnded = ended;
                    return;
                }
                if (ended == _armBaselineEnded) return; // no edge - stay quiet

                _armBaselineEnded = ended;
                if (!ended) return; // true -> false: run reset - re-armed, no fire

                // false -> true: THE WIN. Fire exactly now, one-shot.
                _attemptedFor = checker;
                try { Plugin.Logger.LogInfo("EndCake: win flag set (IsGameEnded false -> true) - firing celebration"); } catch { }
                Activate();
            }
            catch { }
        }

        // Recursive subtree walk (plain Transform API - sees inactive
        // children, no generics).
        private static void Collect(GameObject root, List<GameObject> outList)
        {
            Transform t = null;
            try { t = root.transform; } catch { return; }
            if (t == null) return;
            int n = 0;
            try { n = t.childCount; } catch { return; }
            for (int i = 0; i < n; i++)
            {
                Transform c = null;
                GameObject go = null;
                try { c = t.GetChild(i); } catch { continue; }
                try { go = c.gameObject; } catch { continue; }
                if (go == null) continue;
                string name = null;
                bool match = false;
                try { name = go.name; } catch { }
                try { match = name != null && name.IndexOf("director", StringComparison.OrdinalIgnoreCase) >= 0; } catch { }
                if (match) outList.Add(go);
                Collect(go, outList);
            }
        }
    }

    // --- v0.8.0: demo-map GameDude placement fix (v1.0.0: zone tuner) ---
    //
    // In the full game, InteractableNPC_GameDude sits at the story-map
    // position (-83.15, 1145.98, 72.25) rotY 2.53 deg. In the demo build it
    // is at (15.47, 303.50, 90.84) rotY 195 deg - right next to the cake.
    // This fix moves it to the demo position on the demo map only and
    // (v0.8.4) places GameDude's win star at the demo spot captured in
    // 2026-12-05.
    //
    // The stay-in zone (the controller's boundsTrigger box collider) is
    // too small for the course: its +X face sits just short of the win
    // star, so the final stretch runs outside and the per-tick bounds
    // check cancels the challenge (NpcChallengeEndReason.BoundsExit).
    // v0.8.5-v0.8.8 tried MOVING it, v0.8.9 proved the player starts
    // INSIDE it (so no list faking, ever), and v0.9.0 grew it blindly
    // x3. v1.0.0 replaces the guess with a live tuner: a wireframe box
    // shows the zone's exact volume; the user moves/rotates/scales it
    // until the whole course (incl. the star) is inside - mid-challenge
    // if needed - presses P to save, and the saved absolute values are
    // the permanent fix, re-applied on every demo scene load. v1.0.5 bakes
    // that tuned result in as constants (ZonePos/ZoneRot/ZoneScale) - no
    // tuner UI, no config.
    //
    // Gate: rev17 - DemoGate.DemoSelected() AND the demo-only Endcake checker
    // (GetDemoChecker(); the config key alone is stuck open because the game's
    // picker never writes it). On the story map the gate is closed; Tick()
    // does one cheap check and returns.
    //
    // One-shot: finds the Transform once per scene load, writes position and
    // rotation once, then re-snaps (read-only per tick) if the game drifts it.
    internal static class GameDudeFix
    {
        // internal: TotalFix's v1.0.3 spatial trim uses this as the
        // play-area anchor.
        internal static readonly Vector3 TargetPos = new Vector3(15.47f, 303.50f, 90.84f);
        private const float TargetRotY = 195.00f;
        private const float PosTol = 0.05f;
        private const float RotTol = 0.5f;
        private const string TargetName = "InteractableNPC_GameDude";

        // v1.0.5: the "stay-in zone" (the controller's boundsTrigger box) is
        // reshaped to cover the full course. These are the KNOWN-GOOD, tuned
        // geometry baked in as constants (Option B: pure hardcode, no config
        // override) - they are the permanent fix and re-apply on every demo
        // scene load (MaintainZone). Absolute world space:
        //   ZonePos   = the zone GO's world position
        //   ZoneRot   = the zone GO's eulerAngles, degrees
        //   ZoneScale = multiplier vs the original collider (1.0 = original)
        internal static readonly Vector3 ZonePos = new Vector3(30.3f, 327.7f, 110.15f);
        internal static readonly Vector3 ZoneRot = new Vector3(10f, 90f, 0f);
        internal const float ZoneScale = 1f;

        // v0.8.4: GameDude's win star (the controller's WinObjectTransform).
        // Captured from the standalone demo on 2026-12-05 (StarProbe run,
        // player standing on the spot): (31.013393, 335.25885, 78.02912).
        // The full game bakes it at (0.21, 340.36, 94.12) — the wrong spot,
        // and it is NOT a child of the NPC root (baked at y~340 while the
        // root sat in the pool at y~1145), so moving the root does not move
        // the star. v1.0.4 picks the controller by its STAR: the one whose
        // WinObjectTransform is NEAREST StarTarget wins. The star is the
        // stable landmark - the correct controller (row 6, 2f6487c0...) has
        // its star ~35u from StarTarget and is the only one anywhere near.
        // The stay-zone BOX is the moving part: baked 865u away at the
        // NPC's scene-load position + ~18.8u Y - which is EXACTLY what the
        // tuner moves to the play area. v1.0.3 selected by box and required
        // the box to sit within BoxMaxDist of the NPC, so it rejected the
        // correct controller, _starCtrl stayed null, and the zone init
        // early-returned with no wireframe. v1.0.4 drops that gate.
        // internal (not private) so TotalFix's star-retention check can
        // reference the same target spot (same convention as TargetPos).
        internal static readonly Vector3 StarTarget = new Vector3(31.013393f, 335.25885f, 78.02912f);
        // v1.1.0: the star's EFFECTIVE placement target. Raw StarTarget is
        // the standalone-demo spot; on the full game the stay-box sits ~800u
        // away, so MaintainStar clamps the star INTO the box and records
        // that clamped position here. The per-tick drift re-snap and
        // TotalFix's near-star retention check must anchor on THIS (the
        // place the star actually sits), not the raw StarTarget. Reset to
        // StarTarget wherever _starCtrl is cleared.
        internal static Vector3 StarTargetEffective = StarTarget;
        // v1.1.0: the selected star challenge controller (null until the
        // first-time path picks it). TotalFix uses it to force the star
        // into the kept-5 trim - it is the demo's star challenge, and
        // dropping it breaks completion + the HUD 1/5. Consumers must
        // match by PersistentId, never by reference: IL2CPP managed
        // wrapper identity is not reliable across separate accesses.
        internal static EHS.Interactables.NpcChallengeController StarController
        {
            get { return _starCtrl; }
        }
        private const float StarTol = 0.5f;
        // v1.0.4: throttle full-selection retries so a persistent failure
        // (challenge list not loaded yet) can't flood the log once per tick.
        private const int StarRetryThrottleFrames = 300;

        // v1.0.0: the "stay-in zone" (the controller's boundsTrigger) is a
        // box collider at c(-9.25, 322.34, 84.73) s(71.86, 59.50, 35.93)
        // (v0.8.9's decisive probe). Its +X face sits at x ~= +27, but the
        // win star sits at x = +31: the last stretch of the course runs
        // OUTSIDE the box and the per-tick bounds check cancels the
        // challenge mid-course (NpcChallengeEndReason.BoundsExit). The
        // player starts INSIDE the box (confirmed), so the box simply
        // must be reshaped to cover the course. v0.9.0 guessed (x3);
        // v1.0.0 shipped a live tuner to shape it; v1.0.5 baked the
        // tuned geometry in as constants (ZonePos/ZoneRot/ZoneScale),
        // re-applied on every demo scene load (MaintainZone).
        private static Transform _held;
        private static bool _done;
        private static int _warned;
        private static EHS.Interactables.NpcChallengeController _starCtrl;
        private static bool _starDone;
        // v1.1.0: the winTrigger GO + its trigger collider, captured when
        // AlignWinToStar runs. The per-tick guard in MaintainStar re-aligns
        // the collider onto StarTargetEffective if it drifts >0.5u
        // (same epsilon re-apply pattern as CakeFix).
        private static UnityEngine.GameObject _winGo;
        // rev15.2: one-shot identity-diagnostic latch (AlignWinToStar).
        private static bool _winDiagLogged;
        private static UnityEngine.Collider _winCol;
        // v1.1.0: one-shot WARN latch - set when a re-align move fails to
        // land (collider still >0.5u from the star), cleared on success.
        // Prevents a "re-aligned" info log spamming once per tick on a
        // persistent failure.
        private static bool _winAlignFailWarned;
        // v1.0.4: full-selection attempts are throttled to one per
        // StarRetryThrottleFrames so a persistent failure (challenge list not
        // loaded yet) can't flood the log once per tick.
        private static int _starRetryFrame;
        // v1.1.0: throttle the FindGameDude fallback full-scene Transform
        // scan (expensive) to once per 5s. The cheap GameObject.Find
        // liveness check still runs every tick.
        private static float _lastHeavyFind = -999f;
        // v1.0.5: zone geometry state - the baked-in constants
        // (ZonePos/ZoneRot/ZoneScale) are the permanent fix, applied once
        // per scene load (MaintainZone), then re-snapped per tick if the
        // game drifts them (same pattern as the star).
        private static bool _zoneReady;                  // one-shot init applied this scene
        private static Transform _zoneT;                 // zone GO transform (null until found)
        private static UnityEngine.Collider _zoneCol;    // the zone trigger collider
        private static UnityEngine.Vector3 _zoneBaseScale; // original local scale, captured ONCE
        private static bool _zoneBaseCaptured;           // base scale captured this scene
        // The GO position the drift re-snap must hold: ZonePos at start,
        // replaced by the measured "volume centered on the star" position
        // once MaintainZone's init runs (the box's volume center can be
        // offset from the GO origin by the collider's local center).
        private static UnityEngine.Vector3 _zoneSnapPos = ZonePos;
        // Scale multiplier the drift re-snap must hold (1f = original
        // size). Always 1f in v1.1.0 Stage 1: the baked-in geometry is
        // applied as-is; Stage 2 shapes the REAL stay-zone collider
        // directly and will never scale the GO transform again.
        private static float _zoneSnapScale = 1f;
        // v1.1.0: diagnostic event hooks on the NpcChallengeManager
        // (see AttachManagerHooks). Tied to the manager INSTANCE: never
        // cleared on scene reset (a persistent manager would accumulate
        // duplicate listeners if we re-subscribed), but detached and
        // re-attached when a NEW manager instance appears.
        private static EHS.Interactables.NpcChallengeManager _hookNm;
        private static System.Action<EHS.Interactables.NpcChallengeController> _hookStarted;
        private static System.Action<EHS.Interactables.NpcChallengeController, double, bool> _hookCompleted;
        private static System.Action<EHS.Interactables.NpcChallengeController, EHS.Interactables.NpcChallengeEndReason> _hookCanceled;

        // v1.1.0: shared per-scene state reset. Previously duplicated 3x in
        // Tick (demo-unloaded / GameDude-gone / new-GameDude branches); the
        // new-GameDude branch also now resets _lastHeavyFind so a fresh scene
        // can re-run the heavy find. Callers set _held themselves.
        private static void ResetState()
        {
            _done = false;
            _starCtrl = null; _starDone = false;
            StarTargetEffective = StarTarget; _winGo = null; _winCol = null; _winAlignFailWarned = false; _winDiagLogged = false;
            _zoneReady = false;
            _starRetryFrame = 0; _zoneBaseCaptured = false; _zoneSnapPos = ZonePos; _zoneSnapScale = 1f;
            _warned = 0; _lastHeavyFind = -999f;
        }

        // rev20 (mod-menu): Unload cleanup - detach the NpcChallengeManager
        // event hooks. They are the only code paths that can still run
        // while the plugin is "disabled": the Completed handler fires
        // Fireworks.Activate() and TotalFix.NoteChallengeCompleted (both
        // pass their demo gates while the demo map is loaded) and all
        // three handlers keep logging. Re-attach is automatic on
        // re-enable: AttachManagerHooks sees _hookNm == null and
        // re-subscribes on the same (or a new) manager instance. The
        // scene latches (snap/star/zone) are deliberately NOT reset -
        // same session, same scene; Tick() re-snaps anything that drifted
        // on its first tick after re-enable.
        internal static void ResetUnload()
        {
            try
            {
                if (_hookNm != null)
                {
                    try { if (_hookStarted != null) _hookNm.remove_ChallengeStarted(_hookStarted); } catch { }
                    try { if (_hookCompleted != null) _hookNm.remove_ChallengeCompleted(_hookCompleted); } catch { }
                    try { if (_hookCanceled != null) _hookNm.remove_ChallengeCanceled(_hookCanceled); } catch { }
                }
            }
            catch { }
            _hookStarted = null; _hookCompleted = null; _hookCanceled = null;
            _hookNm = null;
        }

        internal static void Tick()
        {
            try
            {
                // rev17: scene-verified gate. The config key alone is stuck
                // open (the game's picker never writes SelectedMap) - without
                // the demo checker this module was force-snapping the FULL
                // map's GameDude to the demo star position every tick.
                if (!DemoGate.DemoSelected() || DemoGate.GetDemoChecker() == null)
                {
                    if (_held != null)
                    {
                        Plugin.Logger.LogInfo("EndCake: demo map unloaded - cache cleared");
                        _held = null; ResetState();
                    }
                    return;
                }

                Transform t = FindGameDude();
                if (t == null)
                {
                    if (_held != null)
                    {
                        Plugin.Logger.LogInfo("EndCake: GameDude gone (scene change) - cache cleared");
                        _held = null; ResetState();
                    }
                    return;
                }

                if (!ReferenceEquals(t, _held))
                {
                    _held = t; ResetState();
                }

                if (_done)
                {
                    // Re-snap guard: read-only position check, no scene walk.
                    Vector3 p = _held.position;
                    if (Mathf.Abs(p.x - TargetPos.x) > PosTol ||
                        Mathf.Abs(p.y - TargetPos.y) > PosTol ||
                        Mathf.Abs(p.z - TargetPos.z) > PosTol)
                    {
                        _held.position = TargetPos;
                        Plugin.Logger.LogInfo("EndCake: NPC re-snapped (drift detected)");
                        if (_winCol != null) BoundsProbe.Enqueue(_winGo, _winCol, "npc-resnap");
                    }
                    MaintainStar();
                    MaintainZone();
                    return;
                }

                // First time: check position and rotation.
                Vector3 pos = _held.position;
                float rotY = _held.eulerAngles.y;
                bool offPos = Mathf.Abs(pos.x - TargetPos.x) > PosTol ||
                              Mathf.Abs(pos.y - TargetPos.y) > PosTol ||
                              Mathf.Abs(pos.z - TargetPos.z) > PosTol;
                bool offRot = AngleDiff(rotY, TargetRotY) > RotTol;

                if (!offPos && !offRot)
                {
                    _done = true;
                    MaintainStar();
                    MaintainZone();
                    return;
                }

                Plugin.Logger.LogInfo("EndCake: NPC moving from (" +
                    pos.x.ToString("F2") + ", " + pos.y.ToString("F2") + ", " + pos.z.ToString("F2") +
                    ") rotY " + rotY.ToString("F2") +
                    " -> (" + TargetPos.x.ToString("F2") + ", " + TargetPos.y.ToString("F2") + ", " + TargetPos.z.ToString("F2") +
                    ") rotY " + TargetRotY.ToString("F2"));

                _held.position = TargetPos;
                _held.eulerAngles = new Vector3(_held.eulerAngles.x, TargetRotY, _held.eulerAngles.z);
                _done = true;
                Plugin.Logger.LogInfo("EndCake: NPC applied");
                // rev15.3: if the win collider is already captured (re-snap
                // scenarios), verify its bounds survived this move.
                if (_winCol != null) BoundsProbe.Enqueue(_winGo, _winCol, "npc-move");
                MaintainStar();
                MaintainZone();
            }
            catch (Exception e)
            {
                if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake: " + e.Message); }
            }
        }

        private static Transform FindGameDude()
        {
            try
            {
                GameObject go = GameObject.Find(TargetName);
                if (go != null) return go.transform;
            }
            catch { }
            // v1.1.0: fallback is a FULL scene scan - too expensive to run
            // every tick while the NPC is genuinely absent (menus, or the
            // scene still loading). Throttle to once per 5s.
            float now = -1f;
            try { now = Time.time; } catch { }
            if (now - _lastHeavyFind < 5f) return null;
            _lastHeavyFind = now;
            try
            {
                var all = UnityEngine.Object.FindObjectsOfType<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].name == TargetName)
                        return all[i];
                }
            }
            catch { }
            return null;
        }

        private static float AngleDiff(float a, float b)
        {
            float d = Mathf.Abs(a - b) % 360f;
            return d > 180f ? 360f - d : d;
        }

        // v0.8.4 (v1.0.4 selection): place (and re-place) GameDude's win star.
        //
        // The NpcChallengeControllers carry no usable name, so the
        // controller is picked by its STAR: the one whose
        // WinObjectTransform is nearest StarTarget wins. v1.0.3 picked by
        // stay-zone BOX instead and rejected the correct controller (its
        // box is baked 865u away at the NPC's scene-load position - the
        // box moves, the star doesn't). The star is the stable landmark.
        // v1.1.0 rev6: the pick is gated to a star within 50u of
        // StarTarget - a safety margin, not a rejection: the real star is
        // ~35u from StarTarget (baked on the adjacent 340-platform) and
        // the next-closest is 243u away, so 50u picks the real one and
        // still rejects strays. If no star is within the gate, nothing
        // moves and vanilla completion keeps working. Runs only
        // on the demo map (Tick() is demo-gated) and only once the root
        // is at TargetPos, so the reference point is stable.
        private static void MaintainStar()
        {
            // Already placed: cheap drift check only.
            if (_starCtrl != null && _starDone)
            {
                Transform st = null;
                try { st = _starCtrl.WinObjectTransform; } catch { }
                if (st == null)
                {
                    _starCtrl = null; _starDone = false;
                    StarTargetEffective = StarTarget; _winGo = null; _winCol = null; _winAlignFailWarned = false; _winDiagLogged = false;
                    _zoneReady = false;
                    return;
                }
                // v1.1.0: the star sits at StarTargetEffective (the clamped
                // in-box position), NOT the raw StarTarget. Comparing against
                // the raw target made the re-snap fire every tick and drag
                // the star back OUT of the box - undoing the clamp.
                Vector3 eff = StarTargetEffective;
                Vector3 p = st.position;
                bool starOff = !(Mathf.Abs(p.x - eff.x) <= StarTol &&
                                 Mathf.Abs(p.y - eff.y) <= StarTol &&
                                 Mathf.Abs(p.z - eff.z) <= StarTol);
                if (starOff)
                {
                    try
                    {
                        st.position = eff;
                        Plugin.Logger.LogInfo("EndCake: star re-snapped (drift detected)");
                    }
                    catch (Exception e)
                    {
                        if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake star: " + e.Message); }
                    }
                }
                // Per-tick win-trigger guard (CakeFix epsilon pattern): if
                // the win collider drifts >0.5u from the star, re-align it.
                MaintainWinAlign(eff);
                return;
            }

            // v1.0.4: First time - locate the controller by its STAR.
            // Throttle a full-selection attempt so a persistent failure
            // (challenges not loaded yet) can't re-scan + log once/tick.
            int frame = 0;
            try { frame = Time.frameCount; } catch { }
            if (frame - _starRetryFrame < StarRetryThrottleFrames) return;
            _starRetryFrame = frame;

            EHS.Interactables.NpcChallengeManager nm = null;
            try { nm = UnityEngine.Object.FindObjectOfType<EHS.Interactables.NpcChallengeManager>(true); } catch { }
            if (nm == null) return;
            // v1.1.0: attach the diagnostic event hooks (idempotent per
            // manager instance) BEFORE the selection below, so we see
            // Started/Canceled/Completed even if controller selection
            // fails on this pass.
            AttachManagerHooks(nm);
            Il2CppSystem.Collections.Generic.List<EHS.Interactables.NpcChallengeController> list = null;
            try { list = nm.challenges; } catch { }
            if (list == null) return;
            int count = 0;
            try { count = list.Count; } catch { return; }

            // One pass: score every controller by STAR proximity (nearest
            // WinObjectTransform to StarTarget wins). v1.1.0 rev6: the gate
            // is a SAFETY margin, not a rejection of the real star - the
            // challenge star is ~35u from StarTarget (baked on the adjacent
            // 340-platform) while the next-closest star is 243u away, so a
            // 50u gate picks the real one and still rejects strays from other
            // parts of the map. If nothing is within the gate, log every
            // candidate and REFUSE to pick (vanilla star left untouched).
            const float StarSelectMaxDist = 50.0f;
            EHS.Interactables.NpcChallengeController best = null;
            Transform bestStar = null;
            float bestD = float.MaxValue;
            string candLog = "";
            for (int i = 0; i < count; i++)
            {
                EHS.Interactables.NpcChallengeController c = null;
                try { c = list[i]; } catch { continue; }
                if (c == null) continue;
                Transform starT = null;
                try { starT = c.WinObjectTransform; } catch { }
                if (starT == null) continue;
                Vector3 sp = starT.position;
                float dx = sp.x - StarTarget.x;
                float dy = sp.y - StarTarget.y;
                float dz = sp.z - StarTarget.z;
                float dStar = Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
                candLog = candLog + (candLog.Length > 0 ? "\n" : "")
                    + "  [" + i + "] star=(" + sp.x.ToString("F2") + ", " + sp.y.ToString("F2") + ", " + sp.z.ToString("F2")
                    + ") d=" + dStar.ToString("F1") + "u";
                if (dStar < bestD)
                {
                    best = c; bestStar = starT; bestD = dStar;
                }
            }

            if (best == null)
            {
                // No controller exposed a star - refuse to guess; the
                // throttle above keeps this from re-scanning every tick.
                return;
            }

            if (bestD > StarSelectMaxDist)
            {
                // v1.1.0 rev6: the nearest star is beyond the safety gate -
                // it belongs to a different part of the map. Refuse to grab
                // it (moving a far/stray star is what broke completion
                // before). Log every candidate for the log, then leave the
                // vanilla star untouched.
                Plugin.Logger.LogWarning("EndCake: nearest star is " + bestD.ToString("F1")
                    + "u from StarTarget (" + StarTarget.ToString("F1") + ") - exceeds "
                    + StarSelectMaxDist.ToString("F0") + "u gate; refusing to pick. "
                    + count + " candidates:");
                // v1.1.0: one line per candidate so log parsers / grep stay clean
                // (was a single multi-line warning with embedded \n).
                string[] candLines = candLog.Split('\n');
                for (int li = 0; li < candLines.Length; li++)
                {
                    if (candLines[li].Length > 0)
                        Plugin.Logger.LogWarning("EndCake:   " + candLines[li].TrimStart());
                }
                return;
            }

            string how = "nearest star (" + bestD.ToString("F1") + "u away)";
            Transform bestT = bestStar;
            _starCtrl = best;

            // v1.1.0 rev5: placement = "the star sits at StarTarget". The
            // user confirmed vanilla completion: stepping on the star at
            // the end-of-course platform (31, 334, 78) ~ StarTarget fires
            // Completed, so the baked stay-box + win-trigger already cover
            // that spot at challenge time. No box clamp, no deck scan, no
            // Y authority (the rev1 clamp / rev3 / rev4 placement math is
            // all removed - it anchored the star beside the NPC and broke
            // completion).
            Vector3 starPos = StarTarget;

            Vector3 before = new Vector3(0f, 0f, 0f);
            try { before = bestT.position; } catch { }
            bool already = (Mathf.Abs(before.x - starPos.x) <= StarTol &&
                            Mathf.Abs(before.y - starPos.y) <= StarTol &&
                            Mathf.Abs(before.z - starPos.z) <= StarTol);
            if (already)
            {
                // In range AND already at target: do NOT move it - moving
                // a correct star is how completion broke before.
                _starDone = true;
                StarTargetEffective = starPos;
                AlignWinToStar(best, starPos);
                Plugin.Logger.LogInfo("EndCake: star already at target ("
                    + before.x.ToString("F2") + ", " + before.y.ToString("F2") + ", " + before.z.ToString("F2")
                    + ") [" + how + ", of " + count + " challenges, " + DescribeWin(best) + "] - no move");
                return;
            }

            try
            {
                bestT.position = starPos;
                _starDone = true;
                // The star now sits AT StarTarget, so the effective target
                // equals the raw target and the drift re-snap stays quiet.
                StarTargetEffective = starPos;
                // Move the win trigger's collider onto the star (guarded:
                // skip + log if it is >50u away).
                AlignWinToStar(best, starPos);
                Plugin.Logger.LogInfo("EndCake: star moved from (" +
                    before.x.ToString("F2") + ", " + before.y.ToString("F2") + ", " + before.z.ToString("F2") +
                    ") -> (" +
                    starPos.x.ToString("F4") + ", " + starPos.y.ToString("F4") + ", " + starPos.z.ToString("F4") +
                    ") [" + how + ", of " + count + " challenges, " + DescribeWin(best) + "]");
            }
            catch (Exception e)
            {
                // Leave _starDone false so the next tick retries the move.
                if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake star: " + e.Message); }
            }
        }

        // v1.1.0 rev5: one-shot readout of the win trigger (position + own
        // collider bounds) for the placement log. Read-only, fully
        // try/catch'd (IL2CPP-safe).
        private static string DescribeWin(EHS.Interactables.NpcChallengeController c)
        {
            try
            {
                EHS.TriggerDetectorLocalPlayer wt = null;
                try { wt = c.winTrigger; } catch { }
                if (wt == null) return "win=n/a";
                UnityEngine.GameObject wgo = null;
                try { wgo = wt.gameObject; } catch { }
                if (wgo == null) return "win=n/a";
                Vector3 wp = wgo.transform.position;
                string cb = "winColl=n/a";
                UnityEngine.Collider wc = FindTriggerCollider(wgo);
                if (wc != null)
                {
                    UnityEngine.Bounds wb = wc.bounds;
                    cb = "winColl c(" + wb.center.x.ToString("F2") + ", " + wb.center.y.ToString("F2") + ", " + wb.center.z.ToString("F2")
                        + ") s(" + wb.size.x.ToString("F2") + ", " + wb.size.y.ToString("F2") + ", " + wb.size.z.ToString("F2") + ")";
                }
                return "win=(" + wp.x.ToString("F2") + ", " + wp.y.ToString("F2") + ", " + wp.z.ToString("F2") + ") " + cb;
            }
            catch { return "win=n/a"; }
        }

        // v1.1.0: align the win trigger's collider onto the star.
        //
        // FindTriggerCollider reads go.GetComponents<Collider>() (the GO's
        // OWN transform - no children), so the win collider's world center
        // moves by EXACTLY the GO's position delta for any collider type,
        // rotation, scale, or baked local offset. Moving the GO by
        // (starPos - colliderCenter) lands the collider center exactly at
        // the star - no per-collider math needed. The win collider is ~1.6u
        // tall vs the ~2u player capsule, so standing at the star guarantees
        // overlap -> OnWinTriggerEntered -> Completed.
        //
        // Re-asserts the star position right after the GO move (in case the
        // star visual happens to be a child of the win GO). Stores _winGo /
        // _winCol for the per-tick drift guard. Fully try/catch'd: a
        // failure just leaves the collider where it was.
        private static void AlignWinToStar(EHS.Interactables.NpcChallengeController c, Vector3 starPos)
        {
            UnityEngine.GameObject wgo = null;
            UnityEngine.Collider wc = null;
            try
            {
                EHS.TriggerDetectorLocalPlayer wt = null;
                try { wt = c.winTrigger; } catch { }
                if (wt == null) { _winGo = null; _winCol = null; return; }
                wgo = wt.gameObject;
                if (wgo == null) { _winGo = null; _winCol = null; return; }
                wc = FindTriggerCollider(wgo);
                if (wc == null) { _winGo = null; _winCol = null; return; }
            }
            catch { _winGo = null; _winCol = null; return; }
            _winGo = wgo; _winCol = wc;

            // rev15.2: ONE-SHOT identity diagnostic (diagnostic build only).
            // The rev15.1 log pins a self-paradox: FindTriggerCollider uses
            // wgo's OWN GetComponents, yet within this one call moving
            // wgo.transform.position moved the GO but wc.bounds.center did
            // not follow. Before the real move, capture the full identity
            // of both objects (name, instanceId, parent chain, scale),
            // check whether wc is really on wgo, enumerate every child
            // collider of wgo, and run a +1u/-1u live move test that
            // proves or kills "collider does not follow its GO". One-shot;
            // zero repeat output; every read try/catch'd.
            if (!_winDiagLogged)
            {
                _winDiagLogged = true;
                try
                {
                    string wgoI = "wgo name='" + wgo.name + "' id=" + wgo.GetInstanceID()
                        + " active=" + wgo.activeInHierarchy
                        + " pos=(" + wgo.transform.position.x.ToString("F2") + ", " + wgo.transform.position.y.ToString("F2") + ", " + wgo.transform.position.z.ToString("F2") + ")"
                        + " scale=(" + wgo.transform.lossyScale.x.ToString("F3") + ", " + wgo.transform.lossyScale.y.ToString("F3") + ", " + wgo.transform.lossyScale.z.ToString("F3") + ")";
                    Plugin.Logger.LogInfo("Diag: " + wgoI);

                    string wcI = "wc type=" + wc.GetType().Name
                        + " goName='" + wc.gameObject.name + "' goId=" + wc.gameObject.GetInstanceID()
                        + " onWgo=" + ReferenceEquals(wc.gameObject, wgo).ToString()
                        + " colId=" + wc.GetInstanceID()
                        + " colPos=(" + wc.transform.position.x.ToString("F2") + ", " + wc.transform.position.y.ToString("F2") + ", " + wc.transform.position.z.ToString("F2") + ")";
                    UnityEngine.Bounds wb = wc.bounds;
                    wcI = wcI + " bounds c=(" + wb.center.x.ToString("F2") + ", " + wb.center.y.ToString("F2") + ", " + wb.center.z.ToString("F2")
                        + ") s=(" + wb.size.x.ToString("F2") + ", " + wb.size.y.ToString("F2") + ", " + wb.size.z.ToString("F2") + ")";
                    Plugin.Logger.LogInfo("Diag: " + wcI);

                    string chain = "";
                    UnityEngine.Transform pt = null;
                    try { pt = wc.transform; } catch { }
                    for (int lvl = 0; lvl < 4 && pt != null; lvl++)
                    {
                        string pn = "?";
                        try { pn = pt.name; } catch { }
                        chain = chain + (chain.Length > 0 ? " <- " : "") + pn + "(" + pt.GetInstanceID() + ")";
                        pt = pt.parent;
                    }
                    Plugin.Logger.LogInfo("Diag: wc parent chain: " + chain);

                    UnityEngine.Collider[] kids = null;
                    try { kids = wgo.GetComponentsInChildren<UnityEngine.Collider>(); } catch { }
                    int cn = (kids == null) ? 0 : kids.Length;
                    string ks = "wgo child colliders (incl self) count=" + cn;
                    int cap = cn;
                    if (cap > 16) cap = 16;
                    for (int k = 0; k < cap; k++)
                    {
                        if (kids[k] == null) { ks = ks + "; k" + k + "=null"; continue; }
                        bool isWc = false;
                        try { isWc = ReferenceEquals(kids[k], wc); } catch { }
                        string cb = "b=n/a";
                        try
                        {
                            UnityEngine.Bounds b = kids[k].bounds;
                            cb = "c=(" + b.center.x.ToString("F2") + ", " + b.center.y.ToString("F2") + ", " + b.center.z.ToString("F2")
                                + ") s=(" + b.size.x.ToString("F2") + ", " + b.size.y.ToString("F2") + ", " + b.size.z.ToString("F2") + ")";
                        }
                        catch { }
                        ks = ks + "; k" + k + (isWc ? "*" : "") + " '" + kids[k].gameObject.name + "' " + cb;
                    }
                    Plugin.Logger.LogInfo("Diag: " + ks);

                    // Live move test: +1u y, read back the collider center,
                    // restore. If the collider follows, cAfter ~= c0 + (0,1,0).
                    Vector3 p0 = new Vector3(0f, 0f, 0f);
                    Vector3 b0 = new Vector3(0f, 0f, 0f);
                    try
                    {
                        p0 = wgo.transform.position;
                        b0 = wc.bounds.center;
                        wgo.transform.position = p0 + new Vector3(0f, 1f, 0f);
                        Vector3 b1 = wc.bounds.center;
                        Vector3 p1 = wgo.transform.position;
                        wgo.transform.position = p0;
                        Vector3 p2 = wgo.transform.position;
                        bool followed = false;
                        try { followed = (b1 - b0).magnitude > 0.5f; } catch { }
                        Plugin.Logger.LogInfo("Diag: win move-test go y " + p0.y.ToString("F2") + " -> " + p1.y.ToString("F2") + " -> restored " + p2.y.ToString("F2")
                            + " | coll c y " + b0.y.ToString("F2") + " -> " + b1.y.ToString("F2")
                            + " followed=" + followed.ToString());
                    }
                    catch (Exception mte)
                    {
                        try { wgo.transform.position = p0; } catch { }
                        Plugin.Logger.LogWarning("Diag: win move-test: " + mte.Message);
                    }
                }
                catch (Exception de)
                {
                    Plugin.Logger.LogWarning("Diag: win identity: " + de.Message);
                }
            }

            try
            {
                Vector3 c0 = wc.bounds.center;
                Vector3 delta = starPos - c0;
                if (delta.sqrMagnitude > 0.25f) // >0.5u away - needs a move
                {
                    // v1.1.0 rev5 guard: a win collider this far from the
                    // star (>50u) is stale/stray (the log showed one
                    // ~1500u away). Dragging it across the map is a
                    // catastrophic teleport - skip + log instead of moving.
                    if (delta.sqrMagnitude > 2500f) // 50u
                    {
                        Plugin.Logger.LogWarning("EndCake: win collider center ("
                            + c0.x.ToString("F2") + ", " + c0.y.ToString("F2") + ", " + c0.z.ToString("F2")
                            + ") is " + Mathf.Sqrt(delta.sqrMagnitude).ToString("F1")
                            + "u from star (" + starPos.x.ToString("F2") + ", " + starPos.y.ToString("F2") + ", " + starPos.z.ToString("F2")
                            + ") - >50u, win trigger NOT moved");
                        // rev15.3: the move is blocked, but THIS collider is
                        // exactly what needs diagnosing - enqueue it for a
                        // deferred bounds read + gated re-sync next tick.
                        BoundsProbe.Enqueue(wgo, wc, "win-guard-blocked");
                        return;
                    }
                    wgo.transform.position = wgo.transform.position + delta;
                    Vector3 c1 = wc.bounds.center;
                    Plugin.Logger.LogInfo("EndCake: win trigger aligned to star c("
                        + c0.x.ToString("F2") + ", " + c0.y.ToString("F2") + ", " + c0.z.ToString("F2")
                        + ") -> c("
                        + c1.x.ToString("F2") + ", " + c1.y.ToString("F2") + ", " + c1.z.ToString("F2") + ")");
                    // rev15.3: verify the bounds actually FOLLOWED the move
                    // (the cake collider's did not, same frame).
                    BoundsProbe.Enqueue(wgo, wc, "win-move");
                }
                // The star visual may be a CHILD of the win GO - the move
                // would have dragged it; re-assert the star's target spot.
                Transform st = null;
                try { st = c.WinObjectTransform; } catch { }
                if (st != null)
                {
                    try { st.position = starPos; } catch { }
                }
            }
            catch (Exception e)
            {
                if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake win align: " + e.Message); }
            }
        }

        // v1.1.0: per-tick guard - if the win collider drifts >0.5u from the
        // star (StarTargetEffective), re-apply the delta. Mirrors CakeFix's
        // epsilon re-apply. No-op unless _winGo/_winCol were captured and
        // the collider is actually off.
        private static void MaintainWinAlign(Vector3 starPos)
        {
            UnityEngine.GameObject wgo = _winGo;
            UnityEngine.Collider wc = _winCol;
            if (wgo == null || wc == null)
            {
                // v1.1.0: first capture failed (winTrigger or its collider
                // not ready when the star was placed). Retry now - the
                // one-shot first-time call never re-runs on its own, so
                // without this the win collider stays where the scene
                // baked it and standing on the star can't complete.
                if (_starCtrl == null) return;
                AlignWinToStar(_starCtrl, starPos);
                return;
            }
            Vector3 c = new Vector3(0f, 0f, 0f);
            try { c = wc.bounds.center; }
            catch { _winGo = null; _winCol = null; return; }
            float dx = c.x - starPos.x, dy = c.y - starPos.y, dz = c.z - starPos.z;
            if (dx * dx + dy * dy + dz * dz <= 0.25f) return; // within 0.5u
            // v1.1.0 rev5 guard: same >50u protection as AlignWinToStar -
            // a collider this far from the star is stale/stray, and
            // re-applying the delta every tick is the catastrophic
            // teleport we saw in the log (winColl c(-67.54, 1182.91, ...)).
            // Warn once (latch) and leave it alone.
            float sq = dx * dx + dy * dy + dz * dz;
            if (sq > 2500f) // 50u
            {
                if (!_winAlignFailWarned)
                {
                    _winAlignFailWarned = true;
                    Plugin.Logger.LogWarning("EndCake: win collider " + c.ToString("F2")
                        + " is " + Mathf.Sqrt(sq).ToString("F1") + "u from star " + starPos.ToString("F2")
                        + " - >50u, per-tick align NOT applied (further warnings suppressed)");
                }
                return;
            }
            Vector3 delta = new Vector3(-dx, -dy, -dz);
            try
            {
                wgo.transform.position = wgo.transform.position + delta;
                Transform st = null;
                try { st = _starCtrl.WinObjectTransform; } catch { }
                if (st != null)
                {
                    try { st.position = starPos; } catch { }
                }
                // v1.1.0: verify the move LANDED - a persistent failure
                // would otherwise log "re-aligned" once per tick forever.
                bool landed = false;
                try
                {
                    Vector3 c1 = wc.bounds.center;
                    float ex = c1.x - starPos.x, ey = c1.y - starPos.y, ez = c1.z - starPos.z;
                    landed = (ex * ex + ey * ey + ez * ez <= 0.25f);
                }
                catch { }
                if (landed)
                {
                    _winAlignFailWarned = false;
                    Plugin.Logger.LogInfo("EndCake: win trigger re-aligned to star (was c("
                        + c.x.ToString("F2") + ", " + c.y.ToString("F2") + ", " + c.z.ToString("F2")
                        + "), now at star " + starPos.ToString("F2") + ")");
                }
                else if (!_winAlignFailWarned)
                {
                    _winAlignFailWarned = true;
                    Plugin.Logger.LogWarning("EndCake: win trigger re-align did not land (collider still away from star "
                        + starPos.ToString("F2") + ") - further failures suppressed");
                }
            }
            catch (Exception e)
            {
                if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake win align: " + e.Message); }
            }
        }

        // v1.1.0: one-shot diagnostic event hooks on the NpcChallengeManager.
        //
        // Stage 1 is evidence-gathering only: log which controller's
        // challenge Started / Canceled (with the NpcChallengeEndReason) /
        // Completed, its PersistentId, and whether it is the star
        // controller we selected. That answers: (a) does the star
        // challenge start at all, (b) which reason cancels it (mid-course
        // or at the star), (c) does leaving the area fire Canceled - the
        // "stays active no matter where I go" complaint.
        //
        // IL2CPP-safe: every member access in its own try/catch; each
        // callback wrapped so a bad callback can't kill the game's event
        // dispatch. Stored as plain System.Action<T...> delegates - the
        // implicit delegate conversion to UnityEngine.Events.UnityAction
        // is the same proven pattern the menu code uses (System.Action
        // -> UnityAction on UnityEvent.AddListener).
        private static void AttachManagerHooks(EHS.Interactables.NpcChallengeManager nm)
        {
            try
            {
                if (ReferenceEquals(_hookNm, nm)) return; // already attached to this instance

                // First / new instance: detach from any old one first
                // (best effort - the old instance may be destroyed).
                if (_hookNm != null)
                {
                    try { if (_hookStarted != null) _hookNm.remove_ChallengeStarted(_hookStarted); } catch { }
                    try { if (_hookCompleted != null) _hookNm.remove_ChallengeCompleted(_hookCompleted); } catch { }
                    try { if (_hookCanceled != null) _hookNm.remove_ChallengeCanceled(_hookCanceled); } catch { }
                    _hookStarted = null; _hookCompleted = null; _hookCanceled = null;
                    _hookNm = null;
                }

                _hookStarted = (EHS.Interactables.NpcChallengeController c) =>
                {
                    try
                    {
                        string id = "(?)";
                        try { id = c.PersistentId; } catch { }
                        // Player world position (camera proxy, pure-Unity API)
                        // at start, to confirm the player is actually at/near
                        // the star and inside the box - rules out the "player
                        // spawns somewhere else" case. cam=n/a if unavailable.
                        string cam = "cam=n/a";
                        try
                        {
                            UnityEngine.Camera cm = null;
                            try { cm = UnityEngine.Camera.main; } catch { }
                            if (cm != null && cm.transform != null)
                            {
                                UnityEngine.Vector3 cp = cm.transform.position;
                                cam = "cam(" + cp.x.ToString("F1") + ", " + cp.y.ToString("F1") + ", " + cp.z.ToString("F1") + ")";
                            }
                        }
                        catch { }
                        Plugin.Logger.LogInfo("GameDude: Started id=" + id + " " + cam +
                            (ReferenceEquals(c, _starCtrl) ? " [STAR]" : ""));
                    }
                    catch { }
                };
                _hookCompleted = (EHS.Interactables.NpcChallengeController c, double time, bool flag) =>
                {
                    try
                    {
                        string id = "(?)";
                        try { id = c.PersistentId; } catch { }
                        Plugin.Logger.LogInfo("GameDude: Completed id=" + id +
                            " time=" + time.ToString("F4") + " flag=" + flag +
                            (ReferenceEquals(c, _starCtrl) ? " [STAR]" : ""));
                    }
                    catch { }
                    // v1.1.0 rev7: end-of-course celebration - the demo
                    // bakes the Endcake Firework object(s) INACTIVE, so
                    // they never play. Activate them at the same moment
                    // the STAR challenge completes. Gated on the star
                    // controller so challenges 1-4 don't fire it.
                    // (rev8: secondary OR trigger - the primary trigger
                    // is Fireworks.Poll on the cake's end zone.)
                    try
                    {
                        if (_starCtrl != null && ReferenceEquals(c, _starCtrl))
                            Fireworks.Activate();
                    }
                    catch { }
                    // v1.1.0 rev8: trim-independent per-run completion
                    // count (feeds TotalFix.SyncHud). Fires for ANY
                    // completed challenge - including one the distance
                    // trim later drops from the list, which the
                    // list-derived CompletedChallengesThisRun would miss.
                    // rev13: pass the id so the run-end summary can show
                    // which kept challenges completed.
                    try
                    {
                        string cid = "(?)";
                        try { cid = c.PersistentId; } catch { }
                        TotalFix.NoteChallengeCompleted(cid);
                    }
                    catch { }
                };
                _hookCanceled = (EHS.Interactables.NpcChallengeController c, EHS.Interactables.NpcChallengeEndReason reason) =>
                {
                    try
                    {
                        string id = "(?)";
                        try { id = c.PersistentId; } catch { }
                        string rs = "(?)";
                        try { rs = reason.ToString(); } catch { }
                        Plugin.Logger.LogWarning("GameDude: Canceled id=" + id +
                            " reason=" + rs +
                            (ReferenceEquals(c, _starCtrl) ? " [STAR]" : ""));
                    }
                    catch { }
                };

                nm.add_ChallengeStarted(_hookStarted);
                nm.add_ChallengeCompleted(_hookCompleted);
                nm.add_ChallengeCanceled(_hookCanceled);
                _hookNm = nm;
            }
            catch (Exception e)
            {
                if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("GameDude: hooks: " + e.Message); }
            }
        }

        // v1.0.5: zone setup + per-tick drift re-snap (mirrors
        // MaintainStar).
        //
        // First run per scene: captures the zone's original local scale
        // once, then applies the baked-in known-good geometry
        // (ZonePos/ZoneRot/ZoneScale) - the permanent fix. Subsequent
        // runs: cheap drift check; if the game moved or rotated the zone,
        // re-apply all three.
        //
        // There is deliberately NO "challenge not active" guard: the baked
        // geometry must apply even mid-session, right after a scene load.
        // The v0.8.9 lesson stands - geometry is the fix, no detector list
        // faking, ever.
        private static void MaintainZone()
        {
            // Already applied: cheap drift check only (star pattern).
            if (_zoneReady)
            {
                Transform zt = null;
                try { zt = _zoneT; } catch { }
                if (zt == null)
                {
                    _zoneReady = false;
                    return;
                }
                Vector3 snapPos = _zoneSnapPos;
                bool offPos = Mathf.Abs(zt.position.x - snapPos.x) > PosTol ||
                              Mathf.Abs(zt.position.y - snapPos.y) > PosTol ||
                              Mathf.Abs(zt.position.z - snapPos.z) > PosTol;
                bool offRot = Mathf.Abs(zt.eulerAngles.x - ZoneRot.x) > RotTol ||
                              Mathf.Abs(zt.eulerAngles.y - ZoneRot.y) > RotTol ||
                              Mathf.Abs(zt.eulerAngles.z - ZoneRot.z) > RotTol;
                Vector3 expScale = _zoneBaseScale * ZoneScale * _zoneSnapScale;
                bool offScale = false;
                try
                {
                    Vector3 cs = zt.localScale;
                    offScale = Mathf.Abs(cs.x - expScale.x) > 0.05f ||
                               Mathf.Abs(cs.y - expScale.y) > 0.05f ||
                               Mathf.Abs(cs.z - expScale.z) > 0.05f;
                }
                catch { offScale = true; } // can't verify -> force re-apply
                if (!offPos && !offRot && !offScale) return;
                try
                {
                    zt.position = snapPos;
                    zt.eulerAngles = ZoneRot;
                    zt.localScale = expScale;
                    Plugin.Logger.LogInfo("EndCake: zone re-snapped (drift detected)");
                }
                catch (Exception e)
                {
                    if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake zone re-snap: " + e.Message); }
                }
                return;
            }

            EHS.Interactables.NpcChallengeController ctrl = _starCtrl;
            if (ctrl == null) return; // star step hasn't found the controller yet

            EHS.TriggerDetectorLocalPlayer det = null;
            try { det = ctrl.boundsTrigger; } catch { return; }
            if (det == null) return;

            UnityEngine.GameObject go = null;
            try { go = det.gameObject; } catch { return; }
            if (go == null) return;

            UnityEngine.Transform t = null;
            try { t = go.transform; } catch { return; }
            if (t == null) return;

            _zoneT = t;
            _zoneCol = FindTriggerCollider(go);

            // Capture the original scale ONCE, before we touch it. A
            // re-init after a reset must multiply from this same base,
            // never from the (already modified) current scale.
            if (!_zoneBaseCaptured)
            {
                bool captured = false;
                try
                {
                    _zoneBaseScale = t.localScale;
                    _zoneBaseCaptured = true;
                    captured = true;
                }
                catch (Exception e)
                {
                    if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake zone capture: " + e.Message); }
                }
                if (!captured) return; // _zoneReady stays false -> next tick retries
            }

            // v1.0.5: apply the baked-in known-good geometry (Option B: pure
            // hardcode, no config). ZonePos/ZoneRot are absolute world
            // transforms; ZoneScale is a multiplier vs the original collider
            // (1.0 = original size).
            try
            {
                t.position = ZonePos;
                t.eulerAngles = ZoneRot;
                t.localScale = _zoneBaseScale * ZoneScale;
            }
            catch (Exception e)
            {
                if (_warned < 3) { _warned++; Plugin.Logger.LogWarning("EndCake zone apply: " + e.Message); }
                return; // _zoneReady stays false -> next tick retries
            }

            string state = "baked-in geometry applied";

            // v1.1.0 (Stage 1): the dev-build "center + grow" block is
            // REMOVED. It measured _zoneCol from FindTriggerCollider -
            // which on this challenge returns a STRAY ~2.5x2x1.6 trigger
            // collider (first trigger seen on the GO) with a large local
            // offset - and then scaled the GO TRANSFORM, blowing the
            // stray's world center out to Y~1164: a giant box the player
            // could neither complete in nor leave. v1.1.0 restores the
            // plain baked-in geometry (the v1.0.5 baseline); Stage 2
            // will shape the REAL stay-zone collider (identified by the
            // collider enumeration below) by local center/size only -
            // never by scaling the parent GO.

            // Record the final GO position so drift re-snaps hold the
            // shifted position, not the raw ZonePos constant.
            try { _zoneSnapPos = t.position; } catch { }

            // Stage 2 (move the zone GO onto the star) was REMOVED: the
            // stay-zone collider has baked world-space bounds that ignore the
            // GO's transform, so moving the GO did nothing (a no-op) and it
            // pointlessly repositioned the detector GO. The fix now lives on
            // the STAR side (clamp the star into the box, done in the star
            // move above), so the box is left exactly where it is.

            // One-shot diagnostic (Stage 1). Log (a) the volume
            // MaintainZone is holding - the first trigger collider on the
            // GO, which on THIS challenge is the known-wrong stray - and
            // (b) EVERY collider on the zone GO: type, trigger flag and
            // WORLD bounds. The enumeration reveals which collider is the
            // real stay-zone so Stage 2 can shape THAT one directly.
            string vol = "n/a";
            string starIn = "n/a";
            string playIn = "n/a";
            if (_zoneCol != null)
            {
                try
                {
                    UnityEngine.Bounds b = _zoneCol.bounds;
                    float cx = b.center.x, cy = b.center.y, cz = b.center.z;
                    float hx = b.size.x * 0.5f, hy = b.size.y * 0.5f, hz = b.size.z * 0.5f;
                    vol = "c(" + cx.ToString("F2") + ", " + cy.ToString("F2") + ", " + cz.ToString("F2")
                        + ") s(" + (hx * 2f).ToString("F2") + ", " + (hy * 2f).ToString("F2") + ", " + (hz * 2f).ToString("F2") + ")";
                    // Use the LIVE star transform (what we actually placed),
                    // not the raw StarTarget constant, so this diagnostic
                    // agrees with the star-move log above.
                    Vector3 ls = StarTarget;
                    try
                    {
                        Transform lst = null;
                        if (_starCtrl != null)
                        {
                            try { lst = _starCtrl.WinObjectTransform; } catch { }
                            if (lst != null) ls = lst.position;
                        }
                    }
                    catch { }
                    starIn = (ls.x > cx - hx && ls.x < cx + hx &&
                              ls.y > cy - hy && ls.y < cy + hy &&
                              ls.z > cz - hz && ls.z < cz + hz) ? "true" : "false";
                    playIn = (TargetPos.x > cx - hx && TargetPos.x < cx + hx &&
                              TargetPos.y > cy - hy && TargetPos.y < cy + hy &&
                              TargetPos.z > cz - hz && TargetPos.z < cz + hz) ? "true" : "false";
                }
                catch { }
            }

            string cols = "n/a";
            try
            {
                UnityEngine.Collider[] all = go.GetComponents<UnityEngine.Collider>();
                if (all == null || all.Length == 0)
                {
                    cols = "none";
                }
                else
                {
                    string sb = "";
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] == null) { sb += "[" + i + "]null "; continue; }
                        string tn;
                        if (all[i] is UnityEngine.BoxCollider) tn = "Box";
                        else if (all[i] is UnityEngine.SphereCollider) tn = "Sphere";
                        else if (all[i] is UnityEngine.CapsuleCollider) tn = "Capsule";
                        else if (all[i] is UnityEngine.MeshCollider) tn = "Mesh";
                        else tn = "Col";
                        bool trig = false;
                        try { trig = all[i].isTrigger; } catch { }
                        string bb = "n/a";
                        try
                        {
                            UnityEngine.Bounds b = all[i].bounds;
                            bb = "c(" + b.center.x.ToString("F1") + ", " + b.center.y.ToString("F1") + ", " + b.center.z.ToString("F1")
                                + ") s(" + b.size.x.ToString("F1") + ", " + b.size.y.ToString("F1") + ", " + b.size.z.ToString("F1") + ")";
                        }
                        catch { }
                        sb += "[" + i + "]" + tn + (trig ? " trig " : " solid ") + bb + " ";
                    }
                    cols = sb;
                }
            }
            catch { }

            Plugin.Logger.LogInfo("EndCake: zone " + state
                + " heldVol " + vol
                + " starInside=" + starIn
                + " playInside=" + playIn
                + " scaleM=" + _zoneSnapScale.ToString("F2"));
            Plugin.Logger.LogInfo("EndCake: zone colliders on zone GO: " + cols);
            _zoneReady = true;
        }

        // v1.0.3: the controller's stay-zone box (center + full size) from
        // the boundsTrigger collider — the same geometry source MaintainZone
        // reads. Used by TotalFix's spatial trim (hence internal).
        internal static bool ZoneBoxOf(EHS.Interactables.NpcChallengeController c,
            out Vector3 center, out Vector3 size)
        {
            center = new Vector3(0f, 0f, 0f);
            size = new Vector3(0f, 0f, 0f);
            try
            {
                EHS.TriggerDetectorLocalPlayer det = null;
                try { det = c.boundsTrigger; } catch { return false; }
                if (det == null) return false;
                GameObject go = null;
                try { go = det.gameObject; } catch { return false; }
                if (go == null) return false;
                UnityEngine.Collider col = FindTriggerCollider(go);
                if (col == null) return false;
                UnityEngine.Bounds b = col.bounds;
                center = b.center;
                size = b.size;
                return true;
            }
            catch { return false; }
        }

        // The zone's box collider (trigger) on the zone's GameObject.
        // rev15.2: internal so TotalFix/ProxWatch can dump win-collider
        // bounds at trim time.
        internal static UnityEngine.Collider FindTriggerCollider(UnityEngine.GameObject go)
        {
            try
            {
                UnityEngine.Collider[] all = go.GetComponents<UnityEngine.Collider>();
                if (all == null || all.Length == 0) return null;
                // v1.1.0: pick the LARGEST-volume trigger collider instead of
                // the FIRST. On the demo star challenge the first trigger box is
                // the known-stray ~2.5x2x1.6 box; the real stay-zone box is a
                // LATER, larger collider (Stage-1 collider enumeration). Choosing
                // by volume selects the real one without hardcoding an index.
                UnityEngine.Collider best = null;
                float bestVol = -1f;
                UnityEngine.Collider fallback = null;
                float fallbackVol = -1f;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] == null) continue;
                    float vol = -1f;
                    try { UnityEngine.Bounds b = all[i].bounds; vol = b.size.x * b.size.y * b.size.z; } catch { }
                    bool trig = false;
                    try { trig = all[i].isTrigger; } catch { }
                    if (trig) { if (vol > bestVol) { bestVol = vol; best = all[i]; } }
                    else { if (vol > fallbackVol) { fallbackVol = vol; fallback = all[i]; } }
                }
                if (best != null) return best;
                return fallback;
            }
            catch { }
            return null;
        }
    }

    // --- v1.1.0 rev15.3: deferred bounds probe + gated re-sync chain ---
    //
    // rev15.2 playtest proved the cake win collider's `bounds` do NOT
    // follow its GO's transform same-frame (move-test: GO y
    // 340.36 -> 341.36 -> restored 340.36, collider center stuck at
    // 1182.91, followed=False), while all 4 normal challenges have
    // wgoPos == winColl center exactly. Working hypothesis: the
    // physics-side copy of this collider is stale and needs an explicit
    // re-sync the game itself never issued for it.
    //
    // Phase A: every transform move we own (NPC move/re-snap, win GO
    // move, or the >50u-guard-blocked path) enqueues the collider with
    // an IMMEDIATE bounds read; the first enqueue per collider also
    // dumps identity (GetInstanceID + name + hierarchy) to prove which
    // GO was read vs moved.
    // Phase B: on the NEXT 1 Hz tick we re-read (DEFERRED). If still
    // stale, run a cheap -> heavy chain, one log line per step, stopping
    // the moment the bounds land:
    //   B1 Physics.SyncTransforms()
    //   B2 collider enabled = false; enabled = true
    //   B3 GetComponents<Rigidbody>: isKinematic=true, zero velocities
    // If any step lands the bounds, the existing per-tick MaintainWinAlign
    // loop finishes the actual alignment itself on the following tick.
    //
    // Discipline: zero output when the queue is empty, one-shot per
    // event (each entry is processed once, then dropped), plain List<T>,
    // every call try/catch'd, IL2CPP-safe (no Harmony, no reflection).
    // Every member used here is interop-proven: Physics + Rigidbody +
    // isKinematic + angularVelocity all live in
    // UnityEngine.PhysicsModule.dll, and GetComponents<> / enabled /
    // GetInstanceID are playtest-verified in this file.
    internal static class BoundsProbe
    {
        private class Entry
        {
            public UnityEngine.GameObject Go;
            public UnityEngine.Collider Col;
            public string Tag;
            public UnityEngine.Vector3 Imm; // immediate bounds center at enqueue
        }

        private static readonly System.Collections.Generic.List<Entry> _q =
            new System.Collections.Generic.List<Entry>();
        // one-shot identity dump per collider instance ID
        private static readonly System.Collections.Generic.List<int> _identityLogged =
            new System.Collections.Generic.List<int>();

        private static string F2(UnityEngine.Vector3 v)
        {
            return "(" + v.x.ToString("F2") + ", " + v.y.ToString("F2") + ", " + v.z.ToString("F2") + ")";
        }

        private static int Id(UnityEngine.Object o)
        {
            try { return o.GetInstanceID(); } catch { return int.MinValue; }
        }

        private static string Chain(UnityEngine.Object o)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            try
            {
                UnityEngine.Transform t = null;
                UnityEngine.Component c = o as UnityEngine.Component;
                if (c != null)
                {
                    try { t = c.transform; } catch { }
                }
                else
                {
                    UnityEngine.GameObject g = o as UnityEngine.GameObject;
                    if (g != null)
                    {
                        try { t = g.transform; } catch { }
                    }
                }
                int hops = 0;
                while (t != null && hops < 6)
                {
                    if (sb.Length > 0) sb.Append(" <- ");
                    sb.Append(t.gameObject.name).Append("(").Append(t.gameObject.GetInstanceID()).Append(")");
                    t = t.parent;
                    hops++;
                }
            }
            catch { }
            return sb.Length > 0 ? sb.ToString() : "(hierarchy unavailable)";
        }

        private static void IdentityOnce(UnityEngine.GameObject go, UnityEngine.Collider col, string tag, UnityEngine.Vector3 imm)
        {
            int cid = Id(col);
            try
            {
                if (cid != int.MinValue)
                {
                    for (int i = 0; i < _identityLogged.Count; i++)
                    {
                        if (_identityLogged[i] == cid) return;
                    }
                    _identityLogged.Add(cid);
                }
            }
            catch { }
            string auto = "?";
            try { auto = UnityEngine.Physics.autoSyncTransforms.ToString(); } catch { }
            Plugin.Logger.LogInfo("Probe: enqueued '" + tag + "' col " + col.name
                + " id " + cid + " chain " + Chain(col)
                + " go " + (go != null ? go.name + " id " + Id(go) : "null")
                + " immBounds " + F2(imm)
                + " autoSyncTransforms " + auto);
        }

        // Enqueue a collider for a deferred bounds read on the next 1 Hz
        // tick. One-shot per event: re-enqueueing the same collider
        // refreshes the existing entry instead of stacking a duplicate.
        public static void Enqueue(UnityEngine.GameObject go, UnityEngine.Collider col, string tag)
        {
            try
            {
                if (col == null) return;
                UnityEngine.Vector3 imm = UnityEngine.Vector3.zero;
                try { imm = col.bounds.center; } catch { }
                for (int i = 0; i < _q.Count; i++)
                {
                    if (ReferenceEquals(_q[i].Col, col))
                    {
                        _q[i].Go = go;
                        _q[i].Tag = tag;
                        _q[i].Imm = imm;
                        return;
                    }
                }
                _q.Add(new Entry { Go = go, Col = col, Tag = tag, Imm = imm });
                IdentityOnce(go, col, tag, imm);
            }
            catch { }
        }

        // Fresh = collider center within ~2u of the GO's own transform
        // (a ~1.8u-wide trigger's center sits at its GO; the 4 normal
        // challenges match exactly, so 2u never false-positives there).
        private static bool IsFresh(UnityEngine.GameObject go, UnityEngine.Collider col)
        {
            try
            {
                UnityEngine.Vector3 c = col.bounds.center;
                UnityEngine.Vector3 p = go.transform.position;
                UnityEngine.Vector3 d = c - p;
                return d.sqrMagnitude <= 4f;
            }
            catch { return false; }
        }

        private static UnityEngine.Vector3 ReRead(UnityEngine.Collider col)
        {
            try { return col.bounds.center; } catch { return UnityEngine.Vector3.zero; }
        }

        // --- Phase B steps (cheap -> heavy). Each returns true when its
        // action actually ran, false on no-op or exception. ---
        private static bool B1SyncTransforms()
        {
            try { UnityEngine.Physics.SyncTransforms(); return true; } catch { return false; }
        }

        private static bool B2ToggleEnabled(UnityEngine.Collider col)
        {
            try { col.enabled = false; col.enabled = true; return true; } catch { return false; }
        }

        private static bool B3RigidbodyKinematic(UnityEngine.Collider col)
        {
            try
            {
                UnityEngine.Rigidbody[] rb = col.GetComponents<UnityEngine.Rigidbody>();
                if (rb == null || rb.Length == 0) return false;
                for (int i = 0; i < rb.Length; i++)
                {
                    rb[i].isKinematic = true;
                    rb[i].velocity = UnityEngine.Vector3.zero;
                    rb[i].angularVelocity = UnityEngine.Vector3.zero;
                }
                return true;
            }
            catch { return false; }
        }

        // Process queued probes. Zero output when the queue is empty.
        public static void Tick()
        {
            if (_q.Count == 0) return;
            for (int i = _q.Count - 1; i >= 0; i--)
            {
                Entry e = _q[i];
                try
                {
                    UnityEngine.GameObject go = e.Go;
                    UnityEngine.Collider col = e.Col;
                    if (go == null || col == null)
                    {
                        _q.RemoveAt(i);
                        continue;
                    }

                    // Phase A: the deferred re-read (next 1 Hz tick).
                    UnityEngine.Vector3 def = ReRead(col);
                    UnityEngine.Vector3 gp = go.transform.position;
                    if (IsFresh(go, col))
                    {
                        Plugin.Logger.LogInfo("Probe '" + e.Tag + "': deferred bounds FRESH - immediate "
                            + F2(e.Imm) + " -> deferred " + F2(def) + " (GO at " + F2(gp) + ")");
                        _q.RemoveAt(i);
                        continue;
                    }

                    // Phase B: gated re-sync chain, one line per step.
                    if (B1SyncTransforms())
                    {
                        def = ReRead(col);
                        Plugin.Logger.LogInfo("Probe '" + e.Tag + "' B1 SyncTransforms -> " + F2(def));
                        if (IsFresh(go, col)) { _q.RemoveAt(i); continue; }
                    }
                    if (B2ToggleEnabled(col))
                    {
                        def = ReRead(col);
                        Plugin.Logger.LogInfo("Probe '" + e.Tag + "' B2 enabled-toggle -> " + F2(def));
                        if (IsFresh(go, col)) { _q.RemoveAt(i); continue; }
                    }
                    if (B3RigidbodyKinematic(col))
                    {
                        def = ReRead(col);
                        Plugin.Logger.LogInfo("Probe '" + e.Tag + "' B3 rigidbody-kinematic -> " + F2(def));
                        if (IsFresh(go, col)) { _q.RemoveAt(i); continue; }
                    }
                    // One-shot terminal line: nothing in the chain landed.
                    Plugin.Logger.LogWarning("Probe '" + e.Tag + "': STILL STALE after re-sync chain - "
                        + "immediate " + F2(e.Imm) + " deferred " + F2(def) + " GO " + F2(gp)
                        + " col " + col.name + " id " + Id(col));
                    _q.RemoveAt(i);
                }
                catch
                {
                    try { if (i < _q.Count) _q.RemoveAt(i); } catch { }
                }
            }
        }
    }

    // --- v0.8.1: read-only counter probe (v2, non-silent) ---
    //
    // v0.8.0's probe never logged a single line: its catch-all swallowed
    // every exception and the retry cap made it give up forever. v2:
    //   * per-object exception isolation - one bad object can't kill the walk
    //   * staged logging - every attempt reports what it saw, failures included
    //   * broad match - type names (Challenge/Coin/Counter/Ping) plus every
    //     "N/M" text value (the actual HUD counters, whatever class holds them)
    //
    // One-shot per scene load (bounded retries in case the HUD loads late),
    // demo-gated, 100% read-only (only .GetValue, never .SetValue).
    internal static class CounterProbe
    {
        private static int _attempts;
        private static int _textLines;
        private static int _ownerDumps;
        // v1.1.0: true once a "COUNTER TEXT" line was found; the probe is a
        // diagnostic, not a continuous monitor, so stop re-walking after the
        // first hit instead of burning MaxAttempts on it.
        private static bool _found;
        // v1.1.0: true on the last Tick, used to re-arm the attempt counter
        // when the demo gate goes closed -> open (a new demo session).
        private static bool _gatePrev;
        private const int MaxAttempts = 3;
        private const int MaxOwners = 15;
        private const int MaxProps = 40;
        private const int MaxTexts = 60;
        // v1.1.0: precompiled once instead of Regex.IsMatch's implicit
        // per-call lookup in ScanTexts (called once per property per object).
        private static readonly System.Text.RegularExpressions.Regex _fraction =
            new System.Text.RegularExpressions.Regex(@"^\s*\d+\s*/\s*\d+\s*$",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        internal static void Tick()
        {
            bool gate = false;
            // rev17: scene-verified (the config key alone is stuck open on
            // the full map - see TotalFix.GateOpen).
            try { gate = DemoGate.DemoSelected() && DemoGate.GetDemoChecker() != null; } catch { }
            if (!gate)
            {
                _gatePrev = false;
                return;
            }
            // New demo session: re-arm the attempt budget and clear the
            // found flag so the probe runs again in the fresh scene.
            if (!_gatePrev)
            {
                _gatePrev = true;
                _attempts = 0;
                _found = false;
            }
            if (_found) return;
            if (_attempts >= MaxAttempts) return;
            _attempts++;
            Log("probe attempt " + _attempts + "/" + MaxAttempts + " - walking scene");
            try
            {
                Walk();
            }
            catch (Exception e)
            {
                Log("attempt " + _attempts + "/" + MaxAttempts + " FAILED: " + e);
            }
        }

        private static void Walk()
        {
            _textLines = 0;
            _ownerDumps = 0;
            int scanned = 0;
            var all = UnityEngine.Object.FindObjectsOfType<MonoBehaviour>(true);
            for (int i = 0; i < all.Length; i++)
            {
                var o = all[i];
                if (o == null) continue;
                scanned++;
                Type t;
                try { t = o.GetType(); } catch { continue; }
                string tn = t.Name;

                if (_ownerDumps < MaxOwners &&
                    (tn.IndexOf("Challenge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     tn.IndexOf("Coin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     tn.IndexOf("Counter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     tn.IndexOf("Ping", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    _ownerDumps++;
                    Log("OWNER: " + t.FullName);
                    LogHierarchy(o);
                    DumpMembers(o, t);
                }

                try { ScanTexts(o, t, tn); }
                catch (Exception e) { Log("text scan of " + tn + ": " + e.Message); }
            }
            Log("attempt " + _attempts + "/" + MaxAttempts + " done: scanned " + scanned +
                " components, " + _ownerDumps + " owner dump(s), " + _textLines + " text line(s)");
        }

        private static void ScanTexts(object o, Type t, string tn)
        {
            PropertyInfo[] props = null;
            try
            {
                props = t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return; }
            for (int j = 0; j < props.Length; j++)
            {
                var p = props[j];
                if (p == null) continue;
                Type pt;
                try { pt = p.PropertyType; } catch { continue; }
                bool maybe = (pt.Name != null &&
                              pt.Name.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0) ||
                             (p.Name.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!maybe) continue;
                if (_textLines >= MaxTexts) return;
                object v = null;
                try { v = p.GetValue(o, null); } catch { continue; }
                if (v == null) continue;
                string txt = SafeText(v);
                string hay = tn + " " + p.Name;
                bool named = hay.IndexOf("Coin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             hay.IndexOf("Challenge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             hay.IndexOf("Counter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             hay.IndexOf("HUD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             hay.IndexOf("Ping", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             hay.IndexOf("Star", StringComparison.OrdinalIgnoreCase) >= 0;
                bool fraction = false;
                try
                {
                    fraction = txt != null && _fraction.IsMatch(txt);
                }
                catch { }
                if (fraction)
                {
                    _textLines++;
                    _found = true;
                    Log("COUNTER TEXT  " + tn + "." + p.Name + " = \"" + Trunc(txt, 80) + "\"");
                }
                else if (named && txt != null && txt.Length > 0)
                {
                    _textLines++;
                    Log("text  " + tn + "." + p.Name + " = \"" + Trunc(txt, 80) + "\"");
                }
            }
        }

        private static void DumpMembers(object o, Type t)
        {
            int n = 0;
            try
            {
                PropertyInfo[] props = t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < props.Length && n < MaxProps; i++)
                {
                    var p = props[i];
                    if (p == null) continue;
                    n++;
                    object v = null;
                    try { v = p.GetValue(o, null); }
                    catch (Exception e) { Log("  prop " + p.Name + " = <error: " + e.Message + ">"); continue; }
                    Log("  prop " + p.Name + " : " + p.PropertyType.Name +
                        " = " + (v == null ? "null" : Trunc(SafeStr(v), 100)));
                }
            }
            catch { Log("  (property dump unavailable)"); }
            try
            {
                FieldInfo[] fields = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < fields.Length && n < MaxProps; i++)
                {
                    var f = fields[i];
                    if (f == null) continue;
                    n++;
                    object v = null;
                    try { v = f.GetValue(o); }
                    catch (Exception e) { Log("  field " + f.Name + " = <error: " + e.Message + ">"); continue; }
                    Log("  field " + f.Name + " : " + f.FieldType.Name +
                        " = " + (v == null ? "null" : Trunc(SafeStr(v), 100)));
                }
            }
            catch { }
        }

        private static string SafeText(object v)
        {
            try
            {
                var p = v.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p == null) return null;
                return p.GetValue(v, null) as string;
            }
            catch { return null; }
        }

        private static string SafeStr(object v)
        {
            try { return v.ToString(); }
            catch { return "<non-printable>"; }
        }

        private static void LogHierarchy(object owner)
        {
            try
            {
                var comp = owner as Component;
                if (comp == null) { Log("  (not a Component; no hierarchy)"); return; }
                Transform tr = comp.transform;
                string path = "";
                int depth = 0;
                while (tr != null && depth < 10)
                {
                    path = tr.name + (path.Length > 0 ? "/" + path : "");
                    tr = tr.parent;
                    depth++;
                }
                Log("  hierarchy (root->self): " + path);
            }
            catch (Exception e) { Log("  hierarchy: <error: " + e.Message + ">"); }
        }

        private static string Trunc(string s, int max)
        {
            if (s == null) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        private static void Log(string msg)
        {
            try { Plugin.Logger.LogInfo("Counters: " + msg); } catch { }
        }
    }

    // 0.5.9: block achievements ONLY while the demo map is loaded.
    // Uses the game's built-in "streamer effects" blocking switch on
    // AchievementsManager (built into this game build): while set, the game
    // suppresses achievement pop-ups. Full-game sessions never touch the
    // flag, so normal achievements keep working there. We only ever write
    // when the flag differs, and only clear it if we are the ones who set it.
    internal static class AchFix
    {
        private static bool _setByUs;   // we (not the game) turned the block on
        private static int _warned;

        // rev20 (mod-menu): Unload cleanup - release the streamer-effects
        // achievement block if we set it. Without this, the block stays ON
        // in the game's manager with no Tick() left to release it (disable
        // mid-demo, or full map). If the manager isn't reachable (menus),
        // the latch stays set and the first Tick after re-enable releases
        // it when the gate closes - self-healing.
        internal static void ResetUnload()
        {
            try
            {
                if (!_setByUs) return;
                EHS.AchievementsManager m = null;
                try { m = GetManager(); } catch { }
                if (m == null) return; // keep the latch; next Tick self-heals
                try
                {
                    m.SetBlockedByStreamerEffects(false);
                }
                catch (Exception e)
                {
                    Warn("clear block (unload)", e);
                    return; // keep the latch; retry next Tick after re-enable
                }
                _setByUs = false;
                _warned = 0;
                Plugin.Logger.LogInfo("EndCake: achievements unblocked (mod unloaded)");
            }
            catch { }
        }

        internal static void Tick()
        {
            try
            {
                bool gate = GateOpen();
                EHS.AchievementsManager manager = GetManager();
                if (manager == null) return; // not booted yet; re-check next tick

                bool current = false;
                try { current = manager.isBlockedByStreamerEffects; } catch { }

                if (gate && !current)
                {
                    try
                    {
                        manager.SetBlockedByStreamerEffects(true);
                        if (!_setByUs)
                        {
                            _setByUs = true;
                            Plugin.Logger.LogInfo("AchFix: achievements blocked (demo map loaded)");
                        }
                    }
                    catch (Exception e) { Warn("enable block", e); }
                }
                else if (!gate && current && _setByUs)
                {
                    try
                    {
                        manager.SetBlockedByStreamerEffects(false);
                        _setByUs = false;
                        _warned = 0;   // v1.1.0: fresh warning budget per session
                        Plugin.Logger.LogInfo("EndCake: achievements unblocked (demo map ended)");
                    }
                    catch (Exception e) { Warn("clear block", e); }
                }
            }
            catch (Exception e) { Warn("tick", e); }
        }

        // Gate = demo selected in config AND demo map actually loaded,
        // signalled by the demo-only GameEndZoneChecker end zone (the same
        // signal CakeFix uses). On the menus or the full map the gate is
        // closed, so the block is released there. v1.1.0: both halves now
        // come from the shared DemoGate (one config read, one scene walk
        // per second max, shared with CakeFix).
        private static bool GateOpen()
        {
            if (!DemoGate.DemoSelected()) return false;
            return DemoGate.GetDemoChecker() != null;
        }

        private static EHS.AchievementsManager GetManager()
        {
            try
            {
                BootstrapGlobal bg = Maps.GetBootstrapGlobal();
                if (bg == null) return null;
                return bg.GlobalRefs?.AchievementsManager;
            }
            catch
            {
                return null;
            }
        }

        private static void Warn(string what, Exception e)
        {
            if (_warned < 3)
            {
                _warned++;
                Plugin.Logger.LogWarning("AchFix: " + what + ": " + e.Message);
            }
        }
    }

    // 0.8.2: make the demo map's coin/challenge TOTALS match the standalone
    // demo build (10 coins, 5 challenges).
    //
    // The full game's demo map spawns 13 collectible coins and 16 NPC
    // challenges; the standalone demo ships 10 and 5. The managers keep
    // their own lists (`CollectibleCoinsManager.collectibleCoins`,
    // `NpcChallengeManager.challenges`) and the HUD / menu totals are
    // derived from them, so the fix is data-level: keep the 10 coins the
    // player has collected (collected-first) and the 5 challenges the
    // player has completed (completed-first), then assign the smaller
    // lists back to the managers. This is NOT display-text rewriting, NOT
    // fake completions, and it does NOT remove any scene objects (the coin
    // and win-target GameObjects stay; only the managers' bookkeeping
    // lists shrink to the demo set).
    //
    // Hard gate: fires only when the config-selected map is the demo one.
    // The story map's managers are never touched.
    //
    // One-shot discovery per scene load (1s-throttled FindObjectOfType,
    // then cached with a liveness check - the same pattern as Maps).
    // Per-tick cost afterwards is two property reads; no scene walks.
    // Self-heals: if the game ever re-grows the lists, we trim again.
    internal static class TotalFix
    {
        // rev16: keep ALL 13 scene coins. The playtest report said "3
        // coins are missing in playground" - the trim to 10 hid them.
        // With total <= TargetCoins, TrimCoins() early-returns (no
        // hidden coins, no list reassign, no re-trim loop) and the HUD
        // reads the game's own 13/13 via SyncHud.
        internal const int TargetCoins = 13;
        private const int TargetChallenges = 5;
        // rev18: the scene keeps all 13 coins (TargetCoins), but the
        // DISPLAYED coin denominator is capped at 10 - the user's call:
        // "cap the hud at 10". The list and the collectible coins are
        // untouched; only the number the HUD text shows is capped.
        // v1.2.1: internal so SlotCap/CreditsCap reuse the same cap
        // instead of duplicating the literal.
        internal const int HudCoinCap = 10;

        private static EHS.CollectibleCoinsManager _coins;
        private static EHS.Interactables.NpcChallengeManager _chall;
        private static float _lastFind = -999f;
        private static int _warned;

        // Anti-spam: remember the list sizes of the last re-trim attempt.
        // While a re-trim keeps failing, only retry (and log) when a size
        // actually changed, instead of every 1s tick. v1.1.0: start at
        // int.MinValue (not -1) so the first attempt is never latched, and
        // a successful trim resets its latch so a later re-growth to the
        // same size is re-trimmed again.
        private static int _lastRetryCoins = int.MinValue;
        private static int _lastRetryChall = int.MinValue;

        // v1.1.0: one WARN per session if no kept box is near the star.
        private static bool _starTrimWarned;
        // v1.1.0: one INFO per session on the first successful HUD push.
        private static bool _hudFirstLogged;
        // rev18: one INFO per session noting the coin HUD cap (13 -> 10).
        private static bool _hudCapLogged;

        // v1.1.0 rev8: trim-independent numerator sources.
        // _coinBaseline: the all-time persisted TotalCollectedCoins,
        // captured at manager (re)discovery. This run's collections =
        // current value - baseline, which never depends on a collected
        // coin still sitting in the (trimmed) list.
        // _selfChallenges: +1 per ChallengeCompleted event (list-free).
        private static int _coinBaseline = -1;
        private static int _selfChallenges = 0;

        // v1.1.0 rev13: ids of the challenges completed this run, captured
        // in the ChallengeCompleted event hook (capped at 8 - enough for
        // the demo's 5 plus slack), for the one-shot run-end summary.
        // Plain List<string> - we never assign it back to a game type.
        private static List<string> _completedIds = new List<string>();
        // v1.1.0 rev13: one-shot latch for the run-end summary (re-armed
        // on each scene (re)discovery).
        private static bool _summaryLogged;

        // v1.1.0 rev11: if the baseline was captured while the coin list
        // was still empty (manager existed but its data - including the
        // all-time stat - had not loaded yet, so the capture read 0),
        // the baseline is re-anchored to the current all-time value as
        // long as nothing has been collected yet this run (the fresh
        // save case: HUD previously showed the previous save's total).
        private static bool _coinBaseAtEmptyList = false;

        // v1.1.0 rev8: push-on-change memory - SyncHud must not re-push
        // the same (num, total) every tick and fight the game's own
        // event-driven HUD writes. -1 = never pushed this scene.
        private static int _lastPushCoinNum = -1;
        private static int _lastPushCoinTotal = -1;
        private static int _lastPushChallNum = -1;
        private static int _lastPushChallTotal = -1;

        // v1.1.0 rev8: +1 per ChallengeCompleted event (called from
        // GameDudeFix's event hook). Trim-independent: it counts even a
        // challenge that the distance trim drops from the list. Demo-gated
        // so story-map completions never leak in.
        // v1.1.0 rev13: also stores the completed challenge's PersistentId
        // (from the hook) for the run-end summary; a bad id still
        // increments the count.
        internal static void NoteChallengeCompleted(string id)
        {
            try
            {
                bool demo = false;
                // rev17: scene-verified (config key alone is stuck open on
                // the full map - see TotalFix.GateOpen).
                try { demo = DemoGate.DemoSelected() && DemoGate.GetDemoChecker() != null; } catch { }
                if (!demo) return;
                _selfChallenges++;
                if (id != null && id.Length > 0 && _completedIds.Count < 8)
                {
                    _completedIds.Add(id);
                }
            }
            catch { }
        }

        internal static void Tick()
        {
            try
            {
                // Cached managers die with the scene; drop them so we
                // re-discover after a scene change.
                if (_coins != null)
                {
                    bool alive = true;
                    try { alive = !(_coins == null); } catch { }
                    if (!alive) _coins = null;
                }
                if (_chall != null)
                {
                    bool alive = true;
                    try { alive = !(_chall == null); } catch { }
                    if (!alive) _chall = null;
                }

                if (!GateOpen()) return;

                if (_coins == null || _chall == null)
                {
                    // One discovery pass per scene load, ~1s throttled.
                    float now;
                    try { now = Time.time; } catch { return; }
                    if (now - _lastFind < 1f) return;
                    _lastFind = now;
                    try { _coins = UnityEngine.Object.FindObjectOfType<EHS.CollectibleCoinsManager>(true); } catch { }
                    try { _chall = UnityEngine.Object.FindObjectOfType<EHS.Interactables.NpcChallengeManager>(true); } catch { }
                    if (_coins == null || _chall == null) return;

                    // v1.1.0: fresh scene - reset the anti-spam latches and
                    // the warning budget for this session.
                    _lastRetryCoins = int.MinValue;
                    _lastRetryChall = int.MinValue;
                    _warned = 0;
                    _starTrimWarned = false;
                    _hudFirstLogged = false;
                    // rev15.2: fresh scene - re-arm the spatial dump /
                    // proximity watch for the new kept boxes.
                    ProxWatch.Reset();
                    // v1.1.0 rev8: fresh scene - baseline the all-time coin
                    // counter (this run's delta = trim-independent HUD
                    // numerator), reset the per-run completion count and
                    // the push-on-change memory.
                    try { _coinBaseline = _coins.TotalCollectedCoins; } catch { _coinBaseline = -1; }
                    // v1.1.0 rev11: remember whether this capture
                    // happened before the list (and the all-time stat)
                    // had loaded - that value is 0, not the player's
                    // true all-time total, so the tick re-anchors it.
                    bool emptyList = true;
                    try { if (_coins.collectibleCoins != null && _coins.collectibleCoins.Count > 0) emptyList = false; } catch { }
                    _coinBaseAtEmptyList = emptyList;
                    _selfChallenges = 0;
                    _completedIds.Clear();   // rev13: fresh run-end capture
                    _summaryLogged = false;  // rev13: re-arm the one-shot
                    _lastPushCoinNum = -1; _lastPushCoinTotal = -1;
                    _lastPushChallNum = -1; _lastPushChallTotal = -1;
                    LogTotals("discovered");
                    TrimCoins();
                    TrimChallenges();
                    // v1.1.0: re-push the post-trim totals to the HUD text.
                    SyncHud();
                    LogTotals("after trim");
                    return;
                }

                // Self-heal: if the lists ever re-grow past the demo size,
                // trim them again.
                bool coinsOver = false;
                bool challOver = false;
                int nowCoins = -1;
                int nowChall = -1;
                try { if (_coins.collectibleCoins != null) { nowCoins = _coins.collectibleCoins.Count; if (nowCoins > TargetCoins) coinsOver = true; } } catch { coinsOver = true; }
                try { if (_chall.challenges != null) { nowChall = _chall.challenges.Count; if (nowChall > TargetChallenges) challOver = true; } } catch { challOver = true; }
                if (coinsOver || challOver)
                {
                    // Anti-spam: skip re-trim (and its log lines) when the
                    // sizes are unchanged since the last attempt — a failing
                    // re-trim would otherwise log every 1s tick.
                    if (nowCoins == _lastRetryCoins && nowChall == _lastRetryChall) return;
                    _lastRetryCoins = nowCoins;
                    _lastRetryChall = nowChall;
                    LogTotals("re-trim before");
                    bool okCoins = !coinsOver || TrimCoins();
                    bool okChall = !challOver || TrimChallenges();
                    // v1.1.0: a successful trim resets its latch so a later
                    // re-growth back to this same size is re-trimmed (the
                    // latch previously stuck on the old size forever).
                    if (okCoins) _lastRetryCoins = int.MinValue;
                    if (okChall) _lastRetryChall = int.MinValue;
                    LogTotals("re-trim after");
                }

                // v1.1.0 rev11: fix a too-early baseline (see above)
                // before the HUD is (re)synced.
                ReanchorCoinBaseline();
                // v1.1.0: keep the HUD in sync with the managers' current
                // values. The game only rewrites that text on its own
                // collect/complete events, which trimming never triggers,
                // so the HUD otherwise stays at the pre-trim totals.
                SyncHud();
            }
            catch (Exception e) { Warn("tick: " + e.Message); }
        }

        // rev17: the gate must be SCENE-VERIFIED, not just the config key.
        // The card picker is the game's own UI and never writes SelectedMap,
        // so DemoSelected() (config contains "demo") is true on EVERY map -
        // on the full Trashlands run this module was trimming the full map's
        // challenges (reassigning the list + SetActive(false) on 11 roots,
        // incl. the elephant box), hiding its coins, and rewriting its HUD.
        // The demo-only Endcake checker (GetDemoChecker; null on full maps)
        // is the real "demo scene is loaded" signal - same pattern AchFix
        // already uses. The config key stays the user's master enable.
        private static bool GateOpen()
        {
            bool open = false;
            try
            {
                open = DemoGate.DemoSelected() && DemoGate.GetDemoChecker() != null;
            }
            catch { }
            return open;
        }

        // Keep TargetCoins coins, preferring the ones the player already
        // collected (IsCollected/WasCollected) so the collected count is
        // preserved. Assign the trimmed list back to the manager.
        private static bool TrimCoins()
        {
            Il2CppSystem.Collections.Generic.List<EHS.CollectibleCoin> list = null;
            try { list = _coins.collectibleCoins; } catch { return false; }
            if (list == null) return false;

            int total = 0;
            try { total = list.Count; } catch { return false; }
            if (total <= TargetCoins) return true;   // already at/below target

            Il2CppSystem.Collections.Generic.List<EHS.CollectibleCoin> keep =
                new Il2CppSystem.Collections.Generic.List<EHS.CollectibleCoin>();
            for (int pass = 0; pass < 2 && keep.Count < TargetCoins; pass++)
            {
                for (int i = 0; i < total && keep.Count < TargetCoins; i++)
                {
                    EHS.CollectibleCoin c = null;
                    bool col = false;
                    try { c = list[i]; } catch { continue; }
                    if (c == null) continue;
                    try { col = c.IsCollected || c.WasCollected; } catch { }
                    if (pass == 0 && !col) continue;  // pass 1: collected only
                    if (pass == 1 && col) continue;   // pass 2: the rest only
                    if (keep.Contains(c)) continue;
                    keep.Add(c);
                }
            }

            // rev14 telemetry: enumerate the keep/trim split with each
            // coin's collection state, so the exact coins kept (and the
            // ones trimmed) are named in the log. One-shot per trim
            // (initial + re-trim), mirrors the challenge zone table.
            // No behavior change - the keep set is built exactly as
            // before; this only prints it.
            try
            {
                string table = "";
                for (int i = 0; i < total; i++)
                {
                    EHS.CollectibleCoin c = null;
                    string id = null;
                    string state = "?";
                    bool kept = false;
                    try { c = list[i]; } catch { }
                    if (c != null)
                    {
                        try { id = c.PersistentId; } catch { }
                        int st = -1;
                        try { st = (int)c.collectedState; } catch { }
                        if (st == 0) state = "Never";
                        else if (st == 1) state = "ThisRun";
                        else if (st == 2) state = "PreviousRun";
                        for (int k = 0; k < keep.Count && !kept; k++)
                        {
                            try { if (ReferenceEquals(keep[k], c)) kept = true; } catch { }
                        }
                    }
                    table = table + (i > 0 ? "\n" : "")
                        + i + ": " + (id ?? "null")
                        + " state=" + state
                        + (kept ? " KEPT" : " TRIMMED");
                }
                Plugin.Logger.LogInfo("Counters: coin table (" + total
                    + " total, keeping " + TargetCoins + "):\n" + table);
            }
            catch { }

            if (keep.Count != TargetCoins)
            {
                Warn("coin trim: kept " + keep.Count + " of " + total
                    + ", expected " + TargetCoins + " (not applied)");
                return false;
            }
            try { _coins.collectibleCoins = keep; }
            catch (Exception e) { Warn("coin assign: " + e.Message); return false; }
            // rev15: hide the trimmed coins so they can no longer be
            // picked up uncounted (the rev13/14 runs proved trimmed
            // coins stay fully functional in the scene - 93567fba/
            // 04871811/9568551d were pickable but counted nowhere).
            // Membership test = "not in keep", matched by PersistentId
            // (IL2CPP reference identity is unreliable). Never hide
            // something we cannot identify. SetActive(false) is
            // idempotent, so the re-trim path re-applies it harmlessly.
            for (int i = 0; i < total; i++)
            {
                EHS.CollectibleCoin c = null;
                string id = null;
                try { c = list[i]; } catch { }
                if (c == null) continue;
                try { id = c.PersistentId; } catch { }
                if (id == null) continue;
                bool keptNow = false;
                for (int k = 0; k < keep.Count && !keptNow; k++)
                {
                    string kid = null;
                    try { kid = keep[k].PersistentId; } catch { }
                    if (kid != null && kid == id) keptNow = true;
                }
                if (keptNow) continue;
                try { c.gameObject.SetActive(false); } catch { }
                Plugin.Logger.LogInfo("Counters: trimmed coin " + id + " hidden");
            }
            return true;
        }

        // v1.0.3: v0.9.0's PersistentId name match was structurally
        // impossible - the v1.0.2 log shows all 16 ids are bare 32-char
        // hex GUIDs with no NPC names embedded, so it could never match
        // 5 (and the v1.0.2 run confirmed 0/16). v1.0.3 picks spatially
        // instead: keep the TargetChallenges stay-zone boxes whose centers
        // are nearest the play area (GameDude's target spot). The five
        // demo arenas sit around their own courses; the v1.0.2 log
        // measured one non-demo box 800+ units away. All 16 rows (id, box
        // center, distance) plus the 5th/6th gap are logged, so a wrong
        // split is visible in the log without another in-game run.
        //
        // Assign the trimmed list back only when exactly 5 usable boxes
        // exist (same proven assign mechanism as the coin trim).
        private static bool TrimChallenges()
        {
            Il2CppSystem.Collections.Generic.List<EHS.Interactables.NpcChallengeController> list = null;
            try { list = _chall.challenges; } catch { return false; }
            if (list == null) return false;

            int total = 0;
            try { total = list.Count; } catch { return false; }
            if (total <= TargetChallenges) return true;   // already at/below target

            Vector3 refPos = GameDudeFix.TargetPos;

            float[] d = new float[total];
            string[] rows = new string[total];
            for (int i = 0; i < total; i++)
            {
                d[i] = float.MaxValue;
                rows[i] = (i + ": id=null box=none");
                EHS.Interactables.NpcChallengeController c = null;
                string id = null;
                try { c = list[i]; } catch { continue; }
                if (c == null) continue;
                try { id = c.PersistentId; } catch { }
                Vector3 boxC = new Vector3(0f, 0f, 0f);
                Vector3 boxS = new Vector3(0f, 0f, 0f);
                bool has = GameDudeFix.ZoneBoxOf(c, out boxC, out boxS);
                if (!has)
                {
                    rows[i] = (i + ": " + (id ?? "null") + " box=none");
                    continue;
                }
                float dx = boxC.x - refPos.x;
                float dy = boxC.y - refPos.y;
                float dz = boxC.z - refPos.z;
                d[i] = Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
                rows[i] = (i + ": " + (id ?? "null")
                    + " boxC=(" + boxC.x.ToString("F1") + ", " + boxC.y.ToString("F1") + ", " + boxC.z.ToString("F1") + ")"
                    + " d=" + d[i].ToString("F0"));
            }
            string table = "";
            for (int i = 0; i < total; i++)
            {
                table = table + (i > 0 ? "\n" : "") + rows[i];
            }
            Plugin.Logger.LogInfo("Counters: zone table (ref "
                + refPos.ToString() + "):\n" + table);

            // Selection sort by distance (total is ~16, one-shot, no LINQ).
            int[] order = new int[total];
            for (int i = 0; i < total; i++) order[i] = i;
            for (int i = 0; i < total; i++)
            {
                for (int j = i + 1; j < total; j++)
                {
                    if (d[order[j]] < d[order[i]])
                    {
                        int tmp = order[i]; order[i] = order[j]; order[j] = tmp;
                    }
                }
            }

            Il2CppSystem.Collections.Generic.List<EHS.Interactables.NpcChallengeController> keep =
                new Il2CppSystem.Collections.Generic.List<EHS.Interactables.NpcChallengeController>();
            for (int i = 0; i < total && i < TargetChallenges; i++)
            {
                EHS.Interactables.NpcChallengeController c = null;
                try { c = list[order[i]]; } catch { continue; }
                if (c != null && d[order[i]] < float.MaxValue) keep.Add(c);
            }

            if (keep.Count != TargetChallenges)
            {
                Warn("challenge trim: found " + keep.Count + " usable boxes of " + total
                    + ", expected " + TargetChallenges + " (not applied - see zone table)");
                return false;
            }

            // v1.1.0: the star challenge is the demo's completion target -
            // it MUST survive the trim. Its box sits in the play area
            // (hundreds of units from TargetPos, the raw star spot), so
            // the pure nearest-5 selection drops it. If the star
            // controller (matched by PersistentId - IL2CPP reference
            // identity is unreliable) is not in keep, swap it in for the
            // farthest kept box: keep is built nearest-first, so its last
            // element is the farthest.
            bool starForced = false;
            EHS.Interactables.NpcChallengeController starC = null;
            string starId = null;
            try { starC = GameDudeFix.StarController; } catch { }
            if (starC != null)
            {
                try { starId = starC.PersistentId; } catch { }
                bool inKeep = false;
                if (starId != null)
                {
                    for (int i = 0; i < keep.Count && !inKeep; i++)
                    {
                        string kid = null;
                        try { kid = keep[i].PersistentId; } catch { }
                        if (kid != null && kid == starId) inKeep = true;
                    }
                }
                if (!inKeep && keep.Count > 0)
                {
                    EHS.Interactables.NpcChallengeController dropped = null;
                    string droppedId = null;
                    try { dropped = keep[keep.Count - 1]; } catch { }
                    if (dropped != null)
                    {
                        try { droppedId = dropped.PersistentId; } catch { }
                    }
                    keep[keep.Count - 1] = starC;
                    starForced = true;
                    Plugin.Logger.LogInfo("Counters: star challenge forced into kept "
                        + TargetChallenges + " (id=" + (starId ?? "null") + ", swapped out "
                        + (droppedId ?? "null") + ") - the distance trim would have dropped it");
                }
            }

            // rev18: the elephant challenge MUST also survive the trim -
            // user-verified "ms elephant is part of the real demo map but
            // gingerbread fred is not". In rev17 the star swap above evicted
            // it (log: "swapped out 3dd718a6"). Same mechanics as the star
            // swap: if the elephant is not in keep, swap it in for the
            // farthest kept box - the star itself is protected. Located by
            // GameObject name (proven readable at trim time,
            // "InteractableNPC_MsElephant") with the PersistentId prefix as
            // fallback - IL2CPP reference identity is unreliable.
            bool elepForced = false;
            EHS.Interactables.NpcChallengeController elep = null;
            string elepId = null;
            for (int i = 0; i < total && elep == null; i++)
            {
                EHS.Interactables.NpcChallengeController c = null;
                string id = null;
                try { c = list[i]; } catch { continue; }
                if (c == null) continue;
                bool isEle = false;
                string nm = null;
                try { nm = c.gameObject.name; } catch { }
                if (nm != null && nm.IndexOf("Elephant", System.StringComparison.OrdinalIgnoreCase) >= 0) isEle = true;
                if (!isEle)
                {
                    try { id = c.PersistentId; } catch { }
                    if (id != null && id.StartsWith("3dd718a6")) isEle = true;
                }
                if (isEle)
                {
                    elep = c;
                    if (id == null) { try { id = c.PersistentId; } catch { } }
                    elepId = id;
                }
            }
            if (elep != null)
            {
                bool elepInKeep = false;
                if (elepId != null)
                {
                    for (int i = 0; i < keep.Count && !elepInKeep; i++)
                    {
                        string kid = null;
                        try { kid = keep[i].PersistentId; } catch { }
                        if (kid != null && kid == elepId) elepInKeep = true;
                    }
                }
                if (elepInKeep)
                {
                    Plugin.Logger.LogInfo("Counters: elephant challenge " + (elepId ?? "null") + " already in the kept set");
                }
                else if (keep.Count > 1)
                {
                    // Farthest kept box wins the eviction (keep is built
                    // nearest-first, so the farthest sits last - same as the
                    // star swap). A box without a computable center ranks
                    // as farthest (d = MaxValue), consistent with the
                    // selection sort above.
                    int evictIdx = -1;
                    float evictD = -1f;
                    for (int i = 0; i < keep.Count; i++)
                    {
                        string kid = null;
                        try { kid = keep[i].PersistentId; } catch { }
                        if (starId != null && kid != null && kid == starId) continue; // star is protected
                        float cd = float.MaxValue;
                        Vector3 bc = new Vector3(0f, 0f, 0f);
                        Vector3 bs = new Vector3(0f, 0f, 0f);
                        if (GameDudeFix.ZoneBoxOf(keep[i], out bc, out bs))
                        {
                            float dx = bc.x - refPos.x;
                            float dy = bc.y - refPos.y;
                            float dz = bc.z - refPos.z;
                            cd = Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
                        }
                        if (cd > evictD)
                        {
                            evictD = cd;
                            evictIdx = i;
                        }
                    }
                    if (evictIdx >= 0)
                    {
                        EHS.Interactables.NpcChallengeController dropped = null;
                        string droppedId = null;
                        try { dropped = keep[evictIdx]; } catch { }
                        if (dropped != null)
                        {
                            try { droppedId = dropped.PersistentId; } catch { }
                        }
                        keep[evictIdx] = elep;
                        elepForced = true;
                        Plugin.Logger.LogInfo("Counters: elephant challenge forced into kept "
                            + TargetChallenges + " (id=" + (elepId ?? "null") + ", swapped out "
                            + (droppedId ?? "null") + ") - the trim would have dropped it");
                    }
                }
            }

            // v1.1.0 safety net: the star challenge must be one of the kept
            // boxes. GameDudeFix (Stage 2) moves the star's stay-zone onto
            // the star, so its box center sits at StarTarget and it should
            // be the nearest box here. If none of the kept boxes is near
            // the star, the star may have been dropped (e.g. the zone move
            // ran after this trim). WARN only - no data change, one per
            // session.
            try
            {
                bool nearStar = false;
                // v1.1.0: anchor on the EFFECTIVE star target (the clamped
                // in-box position the star actually sits at). The raw
                // StarTarget is ~830u from the star's box, so the star
                // challenge got dropped from the kept 5.
                Vector3 st = GameDudeFix.StarTargetEffective;
                for (int i = 0; i < keep.Count && !nearStar; i++)
                {
                    EHS.Interactables.NpcChallengeController c = null;
                    try { c = keep[i]; } catch { continue; }
                    if (c == null) continue;
                    Vector3 bc = new Vector3(0f, 0f, 0f);
                    Vector3 bs = new Vector3(0f, 0f, 0f);
                    if (!GameDudeFix.ZoneBoxOf(c, out bc, out bs)) continue;
                    float sx = bc.x - st.x;
                    float sy = bc.y - st.y;
                    float sz = bc.z - st.z;
                    if (Mathf.Sqrt(sx * sx + sy * sy + sz * sz) <= 150f) nearStar = true;
                }
                if (!nearStar && !_starTrimWarned)
                {
                    _starTrimWarned = true;
                    Plugin.Logger.LogWarning("Counters: no kept challenge box within 150u of the star ("
                        + st.ToString("F1") + ") - the star challenge may not be in the trimmed list (timing?)");
                }
            }
            catch { }

            string gap = (total > TargetChallenges && d[order[TargetChallenges]] < float.MaxValue)
                ? "   gap #" + TargetChallenges + "/#" + (TargetChallenges + 1) + ": "
                    + d[order[TargetChallenges - 1]].ToString("F0") + " -> " + d[order[TargetChallenges]].ToString("F0") + "u"
                : "";
            string kept = "";
            for (int i = 0; i < keep.Count; i++)
            {
                string id = null;
                try { id = keep[i].PersistentId; } catch { }
                if (id != null) kept = kept + (i > 0 ? ";" : "") + id;
            }
            // rev14 telemetry: name the trimmed ones too, so the full
            // keep/trim split is in one place (kept is already logged).
            // Match by PersistentId, same as the star swap above -
            // IL2CPP reference identity is unreliable.
            string trimmed = "";
            int trimmedCount = 0;
            try
            {
                for (int i = 0; i < total; i++)
                {
                    EHS.Interactables.NpcChallengeController c = null;
                    string id = null;
                    try { c = list[i]; } catch { }
                    if (c == null) continue;
                    try { id = c.PersistentId; } catch { }
                    if (id == null) continue;
                    bool keptNow = false;
                    for (int k = 0; k < keep.Count && !keptNow; k++)
                    {
                        string kid = null;
                        try { kid = keep[k].PersistentId; } catch { }
                        if (kid != null && kid == id) keptNow = true;
                    }
                    if (keptNow) continue;
                    trimmed = trimmed + (trimmedCount > 0 ? ";" : "") + id;
                    trimmedCount++;
                }
            }
            catch { }
            try { _chall.challenges = keep; }
            catch (Exception e) { Warn("challenge assign: " + e.Message); return false; }
            Plugin.Logger.LogInfo("Counters: challenge trim applied (nearest " + TargetChallenges + " boxes"
                + (starForced ? ", star forced in" : "")
                + (elepForced ? ", elephant forced in" : "") + gap + "): kept [" + kept + "] trimmed [" + trimmed + "]");
            // rev15.1: one-shot diagnostic roster (diagnostic build only).
            // Trim-time only, zero 1 Hz output: logs every controller's
            // identity (name) plus trigger/active states so the dead
            // "MS elephant" box is identifiable from the name and its
            // failure mode from the trigger states. All interop reads
            // try/catch'd; a failing read just logs "n/a" for that field.
            for (int i = 0; i < total; i++)
            {
                EHS.Interactables.NpcChallengeController c = null;
                try { c = list[i]; } catch { }
                if (c == null) continue;
                string id = null, nm = "?";
                bool goAct = false;
                string bState = "n/a", wState = "n/a", ap = "?";
                bool bEn = false, wEn = false;
                try { id = c.PersistentId; } catch { }
                try { nm = c.gameObject.name; goAct = c.gameObject.activeInHierarchy; } catch { }
                EHS.TriggerDetectorLocalPlayer bt = null;
                try { bt = c.boundsTrigger; } catch { }
                if (bt == null) { bState = "NULL"; }
                else
                {
                    try { bState = bt.gameObject.activeInHierarchy ? "active" : "INACTIVE"; bEn = bt.enabled; }
                    catch { bState = "err"; }
                }
                EHS.TriggerDetectorLocalPlayer wt = null;
                try { wt = c.winTrigger; } catch { }
                if (wt == null) { wState = "NULL"; }
                else
                {
                    try { wState = wt.gameObject.activeInHierarchy ? "active" : "INACTIVE"; wEn = wt.enabled; }
                    catch { wState = "err"; }
                }
                try { ap = c.challengeActivePersistent.ToString(); } catch { }
                Plugin.Logger.LogInfo("Diag: " + (id ?? "?") + " name='" + nm + "' goActive=" + goAct
                    + " boundsTrig=" + bState + " bEn=" + bEn
                    + " winTrig=" + wState + " wEn=" + wEn
                    + " activePersist=" + ap);
            }
            // rev15: hide the trimmed challenges too - the scene should
            // contain exactly the counted set (same rationale as the
            // coin hiding: the trimmed 3dd718a6 box stayed completable
            // uncounted across the rev13/14 runs). Membership test =
            // "not in keep" by PersistentId; SetActive(false) on the
            // controller root removes NPC + zone box + win object.
            for (int i = 0; i < total; i++)
            {
                EHS.Interactables.NpcChallengeController c = null;
                string id = null;
                try { c = list[i]; } catch { }
                if (c == null) continue;
                try { id = c.PersistentId; } catch { }
                if (id == null) continue;
                bool keptNow = false;
                for (int k = 0; k < keep.Count && !keptNow; k++)
                {
                    string kid = null;
                    try { kid = keep[k].PersistentId; } catch { }
                    if (kid != null && kid == id) keptNow = true;
                }
                if (keptNow) continue;
                try { c.gameObject.SetActive(false); } catch { }
                Plugin.Logger.LogInfo("Counters: trimmed challenge " + id + " hidden");
            }
            // rev15.2 Step A: spatial dump of the kept boxes (one-shot per
            // scene) + arm the ENTER/LEAVE proximity watch. Trim-time
            // only, zero 1 Hz output.
            ProxWatch.Capture(keep);
            return true;
        }

        // v1.1.0: the in-game HUD (TextMeshProUGUI) is written by the two
        // canvas controllers' Update*Text(int, int) methods, which the game
        // only calls on its own collect/complete events. Trimming the
        // managers' lists changes the getter values the HUD would show, but
        // never triggers one of those events, so the HUD stayed at the
        // pre-trim totals (13/16). Re-pushing the current values keeps it in
        // sync (x/10 coins, x/5 challenges). Called from Tick: after the
        // discovery trim, and once per 1 Hz tick while the managers are
        // alive. Fully try/catch'd - a failure just leaves the HUD stale,
        // it never throws out.
        //
        // NUMERATOR GOTCHA (v1.1.0 fix): the managers expose BOTH all-time
        // totals (TotalCollectedCoins / TotalCompletedChallenges - these
        // persist across saves and restarts) and per-run counters
        // (CoinsCollected / CompletedChallengesThisRun - 0 on a fresh save).
        // Pushing the all-time getters made the HUD show stale counts on a
        // new save and clobbered the game's own event updates within a
        // second (flash-then-revert). We must push the PER-RUN getters.
        // Denominators (TotalCoins / TotalChallenges) are list-based and
        // already reflect the trim, so they stay.
        // v1.1.0 rev8: numerator = max(self-count, list-derived), capped
        // at the (trimmed) total.
        //   coins     : self-count = TotalCollectedCoins delta since scene
        //               discovery (all-time persisted counter - a coin
        //               counts even if the distance trim drops it from the
        //               list); list-derived = CoinsCollected.
        //   challenges: self-count = ChallengeCompleted event count (fires
        //               for any completed challenge, list-free);
        //               list-derived = CompletedChallengesThisRun.
        // The list-derived getters stay as fallback when a self-count is
        // unavailable. Push only when (num, total) changed since the last
        // push, so we don't fight the game's own event-driven HUD writes.
        // v1.1.0 rev11: the all-time TotalCollectedCoins stat loads AFTER
        // the manager is first discovered (discovery logged 0, re-trim
        // logged the player's previous-save total). While the baseline
        // was captured against an empty list and nothing has been
        // collected this run yet, re-anchor it to the current value so
        // this run's delta starts from the true all-time total. Logs
        // only when the value actually changes (at most a line or two
        // per scene). Fully try/catch'd; a failure just leaves the
        // baseline stale.
        private static void ReanchorCoinBaseline()
        {
            if (!_coinBaseAtEmptyList) return;
            if (_coins == null) return;
            try
            {
                int listN = -1;
                try { if (_coins.collectibleCoins != null) listN = _coins.collectibleCoins.Count; } catch { }
                if (listN <= 0) return;                          // data not loaded yet
                int perRun = -1;
                try { perRun = _coins.CoinsCollected; } catch { }
                if (perRun != 0) return;                         // run already started - don't touch
                int allTime = -1;
                try { allTime = _coins.TotalCollectedCoins; } catch { }
                if (allTime < 0) return;
                if (allTime != _coinBaseline)
                {
                    _coinBaseline = allTime;
                    try { Plugin.Logger.LogInfo("Counters: baseline re-anchored (TotalCollectedCoins=" + allTime + ")"); } catch { }
                }
            }
            catch { }
        }

        internal static void SyncHud()
        {
            int coinNum = -1, coinTotal = -1;
            int challNum = -1, challTotal = -1;
            EHS.CollectibleCoinsCanvasController coinCc = null;
            EHS.NpcChallengesCanvasController challCc = null;
            try
            {
                if (_coins != null)
                {
                    try { coinCc = _coins.collectibleCoinsCanvasController; } catch { }
                    if (coinCc != null)
                    {
                        int listDerived = -1;
                        int total = -1;
                        try { listDerived = _coins.CoinsCollected; } catch { }
                        try { total = _coins.TotalCoins; } catch { }
                        int selfCount = -1;
                        if (_coinBaseline >= 0)
                        {
                            int allTime = -1;
                            try { allTime = _coins.TotalCollectedCoins; } catch { }
                            if (allTime >= 0) selfCount = allTime - _coinBaseline;
                        }
                        int num = selfCount > listDerived ? selfCount : listDerived;
                        if (num < 0) num = 0;
                        if (total >= 0 && num > total) num = total; // cap at the trimmed total
                        if (total >= 0)
                        {
                            coinNum = num;
                            // rev18: cap the DISPLAYED coin denominator at 10.
                            // All 13 coins stay in the scene and in the
                            // manager's list (TargetCoins); only the number
                            // the HUD text shows is capped ("cap the hud at 10").
                            coinTotal = total < HudCoinCap ? total : HudCoinCap;
                            if (coinNum > coinTotal) coinNum = coinTotal;
                            if (total > HudCoinCap && !_hudCapLogged)
                            {
                                _hudCapLogged = true;
                                try { Plugin.Logger.LogInfo("Counters: HUD coin total capped at "
                                    + HudCoinCap + " (scene keeps " + total + " coins)"); } catch { }
                            }
                        }
                    }
                }
                if (_chall != null)
                {
                    try { challCc = _chall.challengesCanvasController; } catch { }
                    if (challCc != null)
                    {
                        int listDerived = -1;
                        int total = -1;
                        try { listDerived = _chall.CompletedChallengesThisRun; } catch { }
                        try { total = _chall.TotalChallenges; } catch { }
                        int num = _selfChallenges > listDerived ? _selfChallenges : listDerived;
                        if (num < 0) num = 0;
                        if (total >= 0 && num > total) num = total; // cap at the trimmed total
                        if (total >= 0)
                        {
                            challNum = num;
                            challTotal = total;
                        }
                    }
                }
            }
            catch { }

            bool pushed = false;
            try
            {
                if (coinCc != null && coinNum >= 0 && coinTotal >= 0 &&
                    (coinNum != _lastPushCoinNum || coinTotal != _lastPushCoinTotal))
                {
                    coinCc.UpdateCoinText(coinNum, coinTotal);
                    _lastPushCoinNum = coinNum;
                    _lastPushCoinTotal = coinTotal;
                    pushed = true;
                }
                if (challCc != null && challNum >= 0 && challTotal >= 0 &&
                    (challNum != _lastPushChallNum || challTotal != _lastPushChallTotal))
                {
                    challCc.UpdateChallengeText(challNum, challTotal);
                    _lastPushChallNum = challNum;
                    _lastPushChallTotal = challTotal;
                    pushed = true;
                }
            }
            catch { }

            if (pushed && !_hudFirstLogged)
            {
                _hudFirstLogged = true;
                Plugin.Logger.LogInfo("Counters: HUD sync active (pushed coins=" + coinNum + "/" + coinTotal
                    + " challenges=" + challNum + "/" + challTotal + ")");
            }
        }

        private static void LogTotals(string phase)
        {
            try
            {
                string coins = "n/a";
                try
                {
                    int listN = -1;
                    try { if (_coins.collectibleCoins != null) listN = _coins.collectibleCoins.Count; } catch { }
                    int tot = -1;
                    try { tot = _coins.TotalCoins; } catch { }
                    int got = -1;
                    try { got = _coins.CoinsCollected; } catch { }
                    int totGot = -1;
                    try { totGot = _coins.TotalCollectedCoins; } catch { }
                    coins = "coins: list=" + listN
                        + " TotalCoins=" + tot
                        + " CoinsCollected=" + got
                        + " TotalCollectedCoins=" + totGot;
                }
                catch { }

                string chall = "n/a";
                try
                {
                    int listN = -1;
                    try { if (_chall.challenges != null) listN = _chall.challenges.Count; } catch { }
                    int tot = -1;
                    try { tot = _chall.TotalChallenges; } catch { }
                    int done = -1;
                    try { done = _chall.TotalCompletedChallenges; } catch { }
                    int run = -1;
                    try { run = _chall.CompletedChallengesThisRun; } catch { }
                    chall = "challenges: list=" + listN
                        + " TotalChallenges=" + tot
                        + " TotalCompleted=" + done
                        + " ThisRun=" + run;
                }
                catch { }

                Plugin.Logger.LogInfo("Counters: " + phase + ": " + coins + " | " + chall);
            }
            catch { }
        }

        // v1.1.0 rev13: one-shot verification summary at run end.
        //
        // Purpose: ONE playthrough proves the counters are healthy. The
        // observed caps (coins 6/10, challenges 4/5) are expected, not a
        // counting bug - the cake arrives on its own schedule and ends
        // the run before everything can be collected/completed, and the
        // HUD shows collected-so-far / total. This block, logged at the
        // run-end moment (Fireworks.Activate, cake arrival), shows:
        //   1. the final HUD numerators and EVERY source that feeds them
        //      (per-run getters, self-counts, all-time totals), so a
        //      mismatch between the HUD and its sources would be visible;
        //   2. which kept coins were still uncollected at the end (name
        //      + world position) - if one of these sits in the demo
        //      course you played, the kept set is wrong (trigger for the
        //      selection fix); if they are all far away / other-arena,
        //      the kept set is right;
        //   3. which kept challenges were never completed this run.
        //
        // Fires once per scene (latched _summaryLogged, re-armed at
        // discovery). No per-second logs; ~10-20 lines per run. Demo-
        // gated twice (here + inside Activate). IL2CPP-safe: only
        // members proven in rev12 (IsCollected/WasCollected,
        // PersistentId) plus plain Component.name/transform.
        internal static void LogRunEndSummary()
        {
            try
            {
                if (!GateOpen()) return;
                if (_summaryLogged) return;
                if (_coins == null) return;   // managers not discovered yet
                _summaryLogged = true;

                // 1) Final numbers, every source that feeds the HUD.
                try
                {
                    int allTime = -1;
                    try { allTime = _coins.TotalCollectedCoins; } catch { }
                    int perRun = -1;
                    try { perRun = _coins.CoinsCollected; } catch { }
                    int total = -1;
                    try { total = _coins.TotalCoins; } catch { }
                    int self = (allTime >= 0 && _coinBaseline >= 0) ? allTime - _coinBaseline : -1;
                    int num = (self > perRun ? self : perRun);
                    if (num < 0) num = 0;
                    if (total >= 0 && num > total) num = total;
                    Plugin.Logger.LogInfo("RunEnd: coins HUD=" + num + "/" + total
                        + " | sources: per-run getter=" + perRun
                        + " self-count=" + self + " (all-time " + allTime
                        + " - baseline " + _coinBaseline + ")");
                }
                catch { }

                try
                {
                    int listRun = -1;
                    try { listRun = _chall.CompletedChallengesThisRun; } catch { }
                    int allTime = -1;
                    try { allTime = _chall.TotalCompletedChallenges; } catch { }
                    int total = -1;
                    try { total = _chall.TotalChallenges; } catch { }
                    int self = _selfChallenges;
                    int num = (self > listRun ? self : listRun);
                    if (num < 0) num = 0;
                    if (total >= 0 && num > total) num = total;
                    Plugin.Logger.LogInfo("RunEnd: challenges HUD=" + num + "/" + total
                        + " | sources: per-run getter=" + listRun
                        + " self-count=" + self + " events"
                        + " (all-time TotalCompleted=" + allTime + ")");
                }
                catch { }

                // 2) Kept coins still uncollected at run end.
                try
                {
                    Il2CppSystem.Collections.Generic.List<EHS.CollectibleCoin> list = null;
                    try { list = _coins.collectibleCoins; } catch { }
                    if (list != null)
                    {
                        int n = 0;
                        try { n = list.Count; } catch { }
                        int uncollected = 0;
                        for (int i = 0; i < n; i++)
                        {
                            EHS.CollectibleCoin c = null;
                            bool col = false;
                            try { c = list[i]; } catch { continue; }
                            if (c == null) continue;
                            try { col = c.IsCollected || c.WasCollected; } catch { }
                            if (col) continue;   // collected - not of interest
                            uncollected++;
                            string name = "(?)";
                            string pos = "(?)";
                            try { name = c.name; } catch { }
                            Transform t = null;
                            try { t = c.transform; } catch { }
                            if (t != null)
                            {
                                try { pos = t.position.ToString("F1"); } catch { }
                            }
                            Plugin.Logger.LogInfo("RunEnd: uncollected kept coin: " + name + " @ " + pos);
                        }
                        if (uncollected == 0)
                        {
                            Plugin.Logger.LogInfo("RunEnd: all " + n + " kept coins were collected this run");
                        }
                    }
                }
                catch { }

                // 3) Kept challenges never completed this run.
                try
                {
                    Il2CppSystem.Collections.Generic.List<EHS.Interactables.NpcChallengeController> list = null;
                    if (_chall != null)
                    {
                        try { list = _chall.challenges; } catch { }
                    }
                    if (list != null)
                    {
                        int n = 0;
                        try { n = list.Count; } catch { }
                        int missing = 0;
                        for (int i = 0; i < n; i++)
                        {
                            EHS.Interactables.NpcChallengeController c = null;
                            string id = null;
                            try { c = list[i]; } catch { continue; }
                            if (c == null) continue;
                            try { id = c.PersistentId; } catch { }
                            bool done = false;
                            if (id != null)
                            {
                                for (int j = 0; j < _completedIds.Count && !done; j++)
                                {
                                    try { if (_completedIds[j] == id) done = true; } catch { }
                                }
                            }
                            if (done) continue;
                            missing++;
                            string name = "(?)";
                            try { name = c.name; } catch { }
                            Plugin.Logger.LogInfo("RunEnd: kept challenge not completed this run: "
                                + name + " id=" + (id ?? "null"));
                        }
                        if (missing == 0)
                        {
                            Plugin.Logger.LogInfo("RunEnd: all " + n + " kept challenges were completed this run");
                        }
                    }
                }
                catch { }

                Plugin.Logger.LogInfo("RunEnd: summary end (if every coin you collected is absent from the uncollected list, the counters are healthy)");
            }
            catch { }
        }

        private static void Warn(string what)
        {
            if (_warned < 3)
            {
                _warned++;
                Plugin.Logger.LogWarning("Counters: " + what);
            }
        }
    }

    // rev16-diag: ONE-SHOT spatial dump on ANY Trashlands scene (demo or
    // full). Read-only - never moves or hides anything.
    //
    // Own discovery path: TotalFix's manager discovery sits behind the
    // demo gate (TotalFix.Tick bails on the full map before finding
    // anything), so Diag resolves the challenge manager itself - the
    // same 1 s-throttled FindObjectOfType idiom, fake-null liveness
    // check, cached afterwards.
    //
    // One-shot latch: selected map key + challenge count + id set. The
    // config key changes whenever the player picks a different card, so
    // demo and full each dump once even if both scenes carry the same
    // challenge ids. Ids and count never change mid-scene (NPCs move,
    // ids don't), so a moving NPC can't re-trigger the dump - zero 1 Hz
    // spam by construction.
    //
    // Full-map mode also arms the ProxWatch ENTER/LEAVE logger for ALL
    // boxes (log-only, event-driven). Demo mode leaves the kept-box
    // capture to TotalFix, exactly as before.
    //
    // Every interop read is try/catch'd; a failing read degrades to
    // "n/a" and never kills the dump.
    internal static class Diag
    {
        private static EHS.Interactables.NpcChallengeManager _mgr;
        private static float _lastFind = -999f;
        private static string _latch;

        private static string F(Vector3 v)
        {
            return "(" + v.x.ToString("F1") + ", " + v.y.ToString("F1") + ", " + v.z.ToString("F1") + ")";
        }

        internal static void Poll()
        {
            try
            {
                // 1) Manager: cache + fake-null liveness, then 1 s-
                //    throttled discovery.
                EHS.Interactables.NpcChallengeManager mgr = null;
                if (_mgr != null)
                {
                    bool alive = true;
                    try { alive = !(_mgr == null); } catch { }
                    if (!alive) _mgr = null;
                    else mgr = _mgr;
                }
                if (mgr == null)
                {
                    float now;
                    try { now = Time.time; } catch { return; }
                    if (now - _lastFind < 1f) return;
                    _lastFind = now;
                    try
                    {
                        mgr = UnityEngine.Object.FindObjectOfType<EHS.Interactables.NpcChallengeManager>(true);
                    }
                    catch { }
                    if (mgr != null) _mgr = mgr;
                }
                if (mgr == null)
                {
                    // Menus (no map scene): drop the latch so the next
                    // scene load re-dumps.
                    _latch = null;
                    return;
                }

                // 2) One-shot latch: selected map key + count + ids.
                Il2CppSystem.Collections.Generic.List<EHS.Interactables.NpcChallengeController> list = null;
                try { list = mgr.challenges; } catch { }
                int n = 0;
                try { n = (list == null) ? 0 : list.Count; } catch { }
                if (list == null || n == 0) return; // still loading; retry next tick
                string sel = null;
                try { sel = Plugin.SelectedMap.Value; } catch { }
                string ids = "";
                for (int i = 0; i < n; i++)
                {
                    EHS.Interactables.NpcChallengeController c = null;
                    try { c = list[i]; } catch { }
                    if (c == null) continue;
                    string id = null;
                    try { id = c.PersistentId; } catch { }
                    ids = ids + (id ?? "?") + ";";
                }
                string latch = "sel=" + (sel ?? "?") + " n=" + n + " ids=" + ids;
                if (latch == _latch) return;
                _latch = latch;

                // 3) The dump: header + one line per challenge.
                Vector3 pp = new Vector3(0f, 0f, 0f);
                bool haveP = false;
                try { haveP = Fireworks.LocalPlayerPos(out pp); } catch { }
                Plugin.Logger.LogInfo("[DIAG] scene='" + (sel ?? "?") + "'"
                    + " player=" + (haveP ? F(pp) : "n/a")
                    + " challenges=" + n);
                for (int i = 0; i < n; i++)
                {
                    EHS.Interactables.NpcChallengeController c = null;
                    try { c = list[i]; } catch { continue; }
                    if (c == null) continue;

                    string id = null, nm = "?";
                    Vector3 root = new Vector3(0f, 0f, 0f);
                    UnityEngine.GameObject go = null;
                    bool active = false;
                    try { id = c.PersistentId; } catch { }
                    try
                    {
                        go = c.gameObject;
                    }
                    catch { }
                    if (go != null)
                    {
                        try { nm = go.name; active = go.activeInHierarchy; } catch { }
                        try { root = go.transform.position; } catch { }
                    }

                    // stay-zone box (boundsTrigger collider) - the same
                    // geometry source ProxWatch watches.
                    Vector3 bc = new Vector3(0f, 0f, 0f);
                    Vector3 bs = new Vector3(0f, 0f, 0f);
                    bool haveBox = false;
                    try { haveBox = GameDudeFix.ZoneBoxOf(c, out bc, out bs); } catch { }

                    // win trigger position.
                    string win = "win=n/a";
                    try
                    {
                        EHS.TriggerDetectorLocalPlayer wt = null;
                        try { wt = c.winTrigger; } catch { }
                        if (wt == null) win = "winTrigger=NULL";
                        else
                        {
                            try { win = "win=" + F(wt.transform.position); } catch { }
                        }
                    }
                    catch { }

                    // parent chain, 2 levels up.
                    string chain = "";
                    try
                    {
                        UnityEngine.Transform t = null;
                        if (go != null) t = go.transform.parent;
                        for (int d = 0; d < 2 && t != null; d++)
                        {
                            string pn = "?";
                            try { pn = t.name; } catch { }
                            chain = chain + (chain.Length > 0 ? "/" : "") + pn;
                            t = t.parent;
                        }
                    }
                    catch { }

                    Plugin.Logger.LogInfo("[DIAG] box " + (id ?? "?")
                        + " name='" + nm + "'" + (active ? "" : " INACTIVE")
                        + " root=" + F(root)
                        + (haveBox
                            ? " box=" + F(bc) + " s(" + bs.x.ToString("F1") + ", " + bs.y.ToString("F1") + ", " + bs.z.ToString("F1") + ")"
                            : " box=n/a")
                        + " " + win
                        + " parent=[" + chain + "]");
                }
                Plugin.Logger.LogInfo("[DIAG] dump complete (" + n + " challenges) latch='" + latch + "'");

                // 4) Full-map mode: arm the ENTER/LEAVE watch for ALL
                //    boxes (log-only). Demo mode: TotalFix already
                //    captured the kept boxes - don't touch that.
                try
                {
                    if (!DemoGate.DemoSelected())
                    {
                        ProxWatch.Reset();
                        ProxWatch.Capture(list);
                    }
                }
                catch { }
            }
            catch { }
        }
    }

    // rev15.2 Step A: trim-time spatial dump of the kept challenge boxes +
    // a 1 Hz ENTER/LEAVE proximity logger.
    //
    // Purpose: the kept box a88f1295 (the "MS elephant") never starts its
    // challenge. The spatial dump (trim time, one-shot per scene) captures
    // the exact geometry of every kept box - stay-zone bounds, win trigger
    // bounds, controller root, direct children - and the proximity watch
    // then logs ENTER/LEAVE transitions as the local player crosses each
    // box's 1.5x-expanded volume. Log-only, transition-only: zero output
    // on the normal map (no kept boxes captured there + the demo gate) and
    // zero steady-state output on the demo map (only state changes print).
    // All interop reads try/catch'd; a failing read degrades to "n/a".
    internal static class ProxWatch
    {
        private class Entry
        {
            public string id;
            public Vector3 center;
            public Vector3 size;
            public bool inside;
        }

        private static readonly List<Entry> _entries = new List<Entry>();
        private static bool _captured;

        internal static void Reset()
        {
            try
            {
                _entries.Clear();
                _captured = false;
            }
            catch { }
        }

        private static string F(Vector3 v)
        {
            return "(" + v.x.ToString("F1") + ", " + v.y.ToString("F1") + ", " + v.z.ToString("F1") + ")";
        }

        // One-shot spatial dump of every kept box + arm the watch. Called
        // from TotalFix.TrimChallenges after the keep list is fixed and
        // the trimmed boxes are hidden. Trim-time only.
        internal static void Capture(
            Il2CppSystem.Collections.Generic.List<EHS.Interactables.NpcChallengeController> keep)
        {
            try
            {
                if (_captured || keep == null) return;
                _captured = true;

                int n = 0;
                try { n = keep.Count; } catch { n = 0; }
                for (int i = 0; i < n; i++)
                {
                    EHS.Interactables.NpcChallengeController c = null;
                    string id = null, nm = "?";
                    Vector3 root = new Vector3(0f, 0f, 0f);
                    UnityEngine.GameObject go = null;
                    try { c = keep[i]; } catch { continue; }
                    if (c == null) continue;
                    try { id = c.PersistentId; } catch { }
                    try { go = c.gameObject; } catch { }
                    if (go == null) continue;
                    try { nm = go.name; root = go.transform.position; } catch { }

                    // 1) stay-zone box (boundsTrigger collider bounds)
                    Vector3 bc = new Vector3(0f, 0f, 0f);
                    Vector3 bs = new Vector3(0f, 0f, 0f);
                    bool haveBox = false;
                    try { haveBox = GameDudeFix.ZoneBoxOf(c, out bc, out bs); } catch { }

                    // 2) win trigger GO identity + collider bounds
                    string win = "win=n/a";
                    try
                    {
                        EHS.TriggerDetectorLocalPlayer wt = null;
                        try { wt = c.winTrigger; } catch { }
                        if (wt == null) win = "winTrigger=NULL";
                        else
                        {
                            UnityEngine.GameObject wgo = null;
                            try { wgo = wt.gameObject; } catch { }
                            if (wgo == null) win = "winGo=NULL";
                            else
                            {
                                win = "winGo='" + wgo.name + "' wgoPos=" + F(wgo.transform.position);
                                UnityEngine.Collider wc = null;
                                try { wc = GameDudeFix.FindTriggerCollider(wgo); } catch { }
                                if (wc == null) win = win + " winColl=NONE";
                                else
                                {
                                    UnityEngine.Bounds wb = wc.bounds;
                                    win = win + " winColl " + F(wb.center)
                                        + " s(" + wb.size.x.ToString("F1") + ", " + wb.size.y.ToString("F1") + ", " + wb.size.z.ToString("F1") + ")";
                                }
                            }
                        }
                    }
                    catch { }

                    // 3) direct children: name + world position (cap 24)
                    string kids = "";
                    int kc = 0;
                    try { kc = go.transform.childCount; } catch { }
                    int kcap = kc;
                    if (kcap > 24) kcap = 24;
                    for (int k = 0; k < kcap; k++)
                    {
                        UnityEngine.Transform ch = null;
                        try { ch = go.transform.GetChild(k); } catch { break; }
                        if (ch == null)
                        {
                            kids = kids + (kids.Length > 0 ? "; " : "") + "k" + k + "=null";
                            continue;
                        }
                        string cname = "?";
                        Vector3 cpos = new Vector3(0f, 0f, 0f);
                        try { cname = ch.name; cpos = ch.position; } catch { }
                        kids = kids + (kids.Length > 0 ? "; " : "") + cname + "@" + F(cpos);
                    }

                    Plugin.Logger.LogInfo("Spatial: " + (id ?? "?") + " name='" + nm + "' root=" + F(root)
                        + (haveBox
                            ? " box " + F(bc) + " s(" + bs.x.ToString("F1") + ", " + bs.y.ToString("F1") + ", " + bs.z.ToString("F1") + ")"
                            : " box=n/a")
                        + " " + win
                        + " kids(" + kc + ")[" + kids + "]");

                    // Watch entry: 1.5x-expanded stay-zone box; fall back
                    // to a 20u box at the controller root when the zone
                    // box is unreadable (still covers "player at the NPC").
                    Vector3 wC = bc;
                    Vector3 wS = bs;
                    if (!haveBox)
                    {
                        wC = root;
                        wS = new Vector3(20f, 20f, 20f);
                    }
                    Entry e = new Entry();
                    e.id = (id != null) ? id : ("idx" + i);
                    e.center = wC;
                    e.size = wS;
                    e.inside = false;
                    _entries.Add(e);
                }
                Plugin.Logger.LogInfo("Spatial: watching " + _entries.Count
                    + " kept box(es); ENTER/LEAVE logged on transition (1.5x box, 1 Hz)");
            }
            catch { }
        }

        internal static void Tick()
        {
            try
            {
                // rev16-diag: the demo gate is REMOVED. Tick is a no-op
                // whenever nothing is captured (_entries empty - menus,
                // and full maps before Diag arms it), so the gate added
                // nothing. Full-map mode now arms the watch for ALL boxes
                // (Diag.Poll -> Reset + Capture), so ENTER/LEAVE is
                // logged there too - that's the diagnostic we need.
                if (_entries.Count == 0) return;
                Vector3 pos = new Vector3(0f, 0f, 0f);
                if (!Fireworks.LocalPlayerPos(out pos)) return;
                for (int i = 0; i < _entries.Count; i++)
                {
                    Entry e = null;
                    try { e = _entries[i]; } catch { continue; }
                    if (e == null) continue;
                    bool now = false;
                    try { now = new Bounds(e.center, e.size * 1.5f).Contains(pos); } catch { continue; }
                    if (now == e.inside) continue;
                    e.inside = now;
                    float dist = 0f;
                    try { dist = Vector3.Distance(pos, e.center); } catch { }
                    Plugin.Logger.LogInfo("Prox: " + (now ? "ENTER" : "LEAVE") + " box " + e.id
                        + " player=" + F(pos) + " boxC=" + F(e.center)
                        + " dist=" + dist.ToString("F1") + "u");
                }
            }
            catch { }
        }
    }

    // --- v1.2.1: picker slot card coin cap ---
    //
    // The native map picker's demo slot card shows the slot's saved
    // coin tally, so it reads "x/13" on the demo map. rev18 capped the
    // in-game HUD (TotalFix.SyncHud) but not the card; the end-credits
    // screen was also un-capped (CreditsCap).
    //
    // Display-side only: find the SaveSlotButton whose metadata is the
    // demo map and re-push the capped values through the game's OWN
    // formatter (SaveSlotView.SetCollectibleCount - public static,
    // verified in the interop metadata) - the same typed-call pattern
    // as the proven UpdateCoinText HUD push. The persisted
    // SaveSlotMetaData is never mutated.
    //
    // Latch: the last CONFIRMED text, not the data pair. If the game
    // re-inits the card text (even with unchanged data), the observed
    // text differs from what we pushed and we re-push next tick.
    // Steady state: one text read per second, zero writes, zero logs.
    //
    // Gate: demo selected AND the slot data total > the cap. Empty
    // slots (native EMPTY_COUNT_DISPLAY) and normal 10-coin slots are
    // never touched.
    internal static class SlotCap
    {
        private static string _confirmed;
        private static bool _logged;

        // rev20 (mod-menu): Unload cleanup - clear the latches so a
        // re-enabled plugin logs the before/after line exactly once.
        // Functionally a no-op: Tick latches on OBSERVED text, so a stale
        // latch self-heals the moment the game re-renders the line.
        internal static void ResetUnload()
        {
            _confirmed = null;
            _logged = false;
        }

        internal static void Tick()
        {
            try
            {
                if (!DemoGate.DemoSelected())
                {
                    _confirmed = null; // different map now; re-latch fresh
                    return;
                }
                EHS.SaveSlotButton[] buttons;
                try { buttons = UnityEngine.Object.FindObjectsOfType<EHS.SaveSlotButton>(true); }
                catch { return; }
                if (buttons == null)
                {
                    _confirmed = null;
                    return;
                }
                for (int i = 0; i < buttons.Length; i++)
                {
                    try
                    {
                        EHS.SaveSlotButton btn = null;
                        try { btn = buttons[i]; } catch { continue; }
                        if (btn == null) continue;

                        EHS.SaveSlotMetaData data = null;
                        try { data = btn.Data; } catch { continue; }
                        if (data == null) continue;
                        if (!IsDemoSlot(data)) continue;

                        int total = 0, got = 0;
                        try { total = data.CoinsTotal; } catch { continue; }
                        try { got = data.CoinsCollected; } catch { got = 0; }
                        if (total <= TotalFix.HudCoinCap) continue; // nothing to cap

                        EHS.SaveSlotView view = null;
                        try { view = btn.view; } catch { continue; }
                        if (view == null) continue;
                        TMPro.TextMeshProUGUI text = null;
                        try { text = view.coinsText; } catch { continue; }
                        if (text == null) continue;

                        string cur = null;
                        try { cur = text.text; } catch { continue; }
                        if (cur == _confirmed) continue; // already capped this text

                        int cap = TotalFix.HudCoinCap;
                        int num = got < total ? got : total;
                        if (num > cap) num = cap;
                        int den = total > cap ? cap : total;
                        EHS.SaveSlotView.SetCollectibleCount(text, num, den);

                        string after = null;
                        try { after = text.text; } catch { }
                        _confirmed = after ?? cur;
                        if (!_logged)
                        {
                            _logged = true;
                            Plugin.Logger.LogInfo("SlotCap: picker card coins '" + cur
                                + "' -> '" + after + "' (capped at " + cap
                                + ", slot data " + got + "/" + total + ")");
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // The demo card's metadata carries "demo" in one of its map
        // names - the same substring rule DemoGate.DemoSelected uses
        // on the config key.
        private static bool IsDemoSlot(EHS.SaveSlotMetaData data)
        {
            string a = null, b = null, c = null;
            try { a = data.SavedMapId; } catch { }
            try { b = data.ResolvedMapId; } catch { }
            try { c = data.MapDisplayName; } catch { }
            if (a != null && a.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (b != null && b.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (c != null && c.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }

    // --- v1.2.1: end-credits coin total cap ---
    //
    // The end-credits screen (GameEndStatsPanel - two instances on
    // GameEndScreenView, creditsStats + resultsOnlyStats) shows the
    // run's coin tally straight from the live manager: "x/13" on the
    // demo map. Rewrite "13" -> "10" IN PLACE in the coin text line -
    // format-agnostic ("7/13" -> "7/10", "13/13" -> "10/10").
    //
    // Gate: demo selected AND the line contains "13". On the demo map
    // the only 13 that can appear in that line is the total (or a
    // fully-collected 13), and capping both is exactly what's wanted.
    // The full map never runs this, so a larger legitimate tally can't
    // be mangled.
    //
    // Latch: per-panel, the last text we left the line at. If the game
    // rewrites the line back to the un-capped value we rewrite again
    // next tick (self-healing). Steady state: two text reads per
    // second, zero writes, zero logs.
    internal static class CreditsCap
    {
        private class Latch
        {
            public EHS.GameEndStatsPanel panel;
            public string text;
        }

        private static readonly List<Latch> _seen = new List<Latch>();
        private static bool _logged;

        // rev20 (mod-menu): Unload cleanup - see SlotCap.ResetUnload.
        internal static void ResetUnload()
        {
            _seen.Clear();
            _logged = false;
        }

        internal static void Tick()
        {
            try
            {
                if (!DemoGate.DemoSelected())
                {
                    _seen.Clear(); // different map now; re-latch fresh
                    return;
                }
                EHS.GameEndStatsPanel[] panels;
                try { panels = UnityEngine.Object.FindObjectsOfType<EHS.GameEndStatsPanel>(true); }
                catch { return; }
                if (panels == null) return;
                for (int i = 0; i < panels.Length; i++)
                {
                    try
                    {
                        EHS.GameEndStatsPanel p = null;
                        try { p = panels[i]; } catch { continue; }
                        if (p == null) continue;

                        TMPro.TextMeshProUGUI text = null;
                        try { text = p.coinsCollectedText; } catch { continue; }
                        if (text == null) continue;
                        string cur = null;
                        try { cur = text.text; } catch { continue; }
                        if (cur == null || cur.Length == 0) continue;

                        Latch l = null;
                        for (int k = 0; k < _seen.Count; k++)
                        {
                            try { if (ReferenceEquals(_seen[k].panel, p)) { l = _seen[k]; break; } } catch { }
                        }
                        if (l != null && l.text == cur) continue; // already handled

                        if (!cur.Contains("13"))
                        {
                            // No un-capped total in this line - remember
                            // it as-is (keeps the "game rewrote it"
                            // re-push trigger working).
                            if (l == null)
                            {
                                l = new Latch { panel = p, text = cur };
                                _seen.Add(l);
                            }
                            else l.text = cur;
                            continue;
                        }

                        string next = cur.Replace("13", "10");
                        try { text.text = next; } catch { continue; }
                        if (l == null)
                        {
                            l = new Latch { panel = p, text = next };
                            _seen.Add(l);
                        }
                        else l.text = next;
                        if (!_logged)
                        {
                            _logged = true;
                            Plugin.Logger.LogInfo("CreditsCap: credits coins '" + cur
                                + "' -> '" + next + "' (capped at " + TotalFix.HudCoinCap + ")");
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

}
