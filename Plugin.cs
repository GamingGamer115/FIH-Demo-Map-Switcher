using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using EHS.Bootstraps;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using HarmonyLib;
using UnityEngine;

namespace DemoMapSwitcher
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "local.gaminggamer.demomapswitcher";
        public const string PluginName = "Demo Map Switcher";
        public const string PluginVersion = "1.1.0";

        internal static ManualLogSource Logger;
        internal static ConfigEntry<string> SelectedMap;

        private Behaviour _behaviour;

        public override void Load()
        {
            Logger = Log;

            // Empty string = sentinel: on first catalog read we pick the
            // non-demo map and write it. Subsequent launches use the saved value.
            SelectedMap = Config.Bind("Map setting", "Map", "",
                "Primary key of the map to load. Empty = default (non-demo) map.");

            try
            {
                NativeMapPicker.Install();
                ClassInjector.RegisterTypeInIl2Cpp<Behaviour>();
                _behaviour = AddComponent<Behaviour>();
            }
            catch (Exception e)
            {
                Logger.LogError("Could not register behaviour component: " + e);
            }

            Logger.LogInfo(PluginName + " " + PluginVersion + " loaded.");
        }

        public override bool Unload()
        {
            bool success = true;
            void Clean(Action cleanup)
            {
                try { cleanup(); }
                catch (Exception e)
                {
                    success = false;
                    Log.LogWarning($"Demo Map Switcher cleanup failed: {e}");
                }
            }

            Clean(() =>
            {
                if (_behaviour == null) return;
                _behaviour.enabled = false;
                UnityEngine.Object.Destroy(_behaviour);
                _behaviour = null;
            });
            Clean(NativeMapPicker.Remove);
            Clean(NativeRow.Remove);
            Clean(Clicks.Clear);
            Clean(GameDudeFix.DetachManagerHooks);
            Clean(() => success &= SceneChanges.Restore());
            Clean(TotalFix.RefreshNativeHud);
            Clean(AchFix.Release);
            if (success) Log.LogInfo("Demo Map Switcher unloaded and restored its changes.");
            return success;
        }
    }

    // Keep the original value for each object and property the mod changes.
    // Unity destroys scene objects on exit, so their snapshots can be discarded.
    internal static class SceneChanges
    {
        private sealed class Change
        {
            internal UnityEngine.Object Owner;
            internal string Property;
            internal Action Restore;
        }
        private static readonly List<Change> Changes = new();
        private static readonly HashSet<(int, string)> Recorded = new();

        internal static void Remember<T>(UnityEngine.Object owner, string property,
            Func<T> read, Action<T> write)
        {
            var key = (owner.GetInstanceID(), property);
            if (Recorded.Contains(key)) return;

            var original = read();
            Changes.Add(new Change { Owner = owner, Property = property, Restore = () => write(original) });
            Recorded.Add(key);
        }

        internal static void RememberTransform(Transform transform)
        {
            Remember(transform, nameof(Transform.localPosition), () => transform.localPosition,
                value => transform.localPosition = value);
            Remember(transform, nameof(Transform.localRotation), () => transform.localRotation,
                value => transform.localRotation = value);
            Remember(transform, nameof(Transform.localScale), () => transform.localScale,
                value => transform.localScale = value);
        }

        internal static void SetActive(GameObject obj, bool active)
        {
            Remember(obj, nameof(GameObject.activeSelf), () => obj.activeSelf, obj.SetActive);
            obj.SetActive(active);
        }

        internal static void DiscardDestroyed()
        {
            if (Changes.RemoveAll(change => change.Owner == null) == 0) return;

            Recorded.Clear();
            foreach (var change in Changes)
                Recorded.Add((change.Owner.GetInstanceID(), change.Property));
        }

        internal static bool Restore()
        {
            bool success = true;
            for (int i = Changes.Count - 1; i >= 0; i--)
            {
                var change = Changes[i];
                try
                {
                    if (change.Owner != null) change.Restore();
                }
                catch (Exception e)
                {
                    success = false;
                    Plugin.Logger.LogWarning($"Could not restore {change.Property}: {e.Message}");
                }
            }

            Changes.Clear();
            Recorded.Clear();
            Physics.SyncTransforms();
            return success;
        }
    }

    internal static class MapSelection
    {
        private static readonly MethodInfo CurrentSetter = typeof(EHS.StartGameManager)
            .GetMethod("SetSelectedMap", new[] { typeof(MapSo), typeof(bool) });

        private static readonly MethodInfo LegacySetter = typeof(EHS.StartGameManager)
            .GetMethod("SetSelectedMap", new[] { typeof(MapSo) });

        internal static void Apply(EHS.StartGameManager manager, MapSo map)
        {
            SceneChanges.Remember(manager, "selectedMap", manager.GetSelectedMap,
                prior => SetMap(manager, prior));
            SetMap(manager, map);
        }

        private static void SetMap(EHS.StartGameManager manager, MapSo map)
        {
            if (CurrentSetter != null)
            {
                // This map was resolved from the catalog, so it is available.
                CurrentSetter.Invoke(manager, new object[] { map, false });
                return;
            }

            if (LegacySetter != null)
            {
                LegacySetter.Invoke(manager, new object[] { map });
                return;
            }

            throw new MissingMethodException(typeof(EHS.StartGameManager).FullName, "SetSelectedMap");
        }
    }

    internal static class NativeMapPicker
    {
        private const string DemoMapKey = "OfficialMap_TrashlandsStoryDemo";

        internal static bool Installed { get; private set; }
        private static Harmony _harmony;
        private static EHS.MapSelectionPanel _panel;
        private static readonly List<Il2CppSystem.Collections.Generic.List<MapSo>> AddedTo = new();

        internal static void Remove()
        {
            _harmony?.UnpatchSelf();
            if (_panel != null && _panel.spawnedButtons?.Count > 0) _panel.Close();
            _panel = null;
            _harmony = null;
            Installed = false;

            foreach (var maps in AddedTo)
                for (int i = maps.Count - 1; i >= 0; i--)
                    if (maps[i]?.PrimaryKey == DemoMapKey) maps.RemoveAt(i);
            AddedTo.Clear();
        }

        internal static void Install()
        {
            var open = AccessTools.Method(typeof(EHS.MapSelectionPanel), "Open", new[]
            {
                typeof(MapCatalog), typeof(MapSo), typeof(Il2CppSystem.Action<MapSo>), typeof(Il2CppSystem.Action)
            });
            var picked = AccessTools.Method(typeof(EHS.StartGameManager), "OnMapPicked", new[] { typeof(MapSo) });
            if (open == null || picked == null) return;

            var harmony = new Harmony(Plugin.PluginGuid);
            try
            {
                harmony.Patch(open, prefix: new HarmonyMethod(typeof(NativeMapPicker), nameof(AddDemoMap)));
                harmony.Patch(picked, postfix: new HarmonyMethod(typeof(NativeMapPicker), nameof(RememberMap)));
                _harmony = harmony;
                Installed = true;
            }
            catch (Exception e)
            {
                harmony.UnpatchSelf();
                Plugin.Logger.LogWarning("Could not integrate with the game map picker: " + e);
            }
        }

        private static void AddDemoMap(EHS.MapSelectionPanel __instance, MapCatalog __0)
        {
            try
            {
                if (__0 == null || !__0.TryResolve(DemoMapKey, out var demo) || demo == null) return;

                var maps = __0.menuMaps;
                if (maps == null) return;
                for (int i = 0; i < maps.Count; i++)
                    if (maps[i]?.PrimaryKey == DemoMapKey) return;

                maps.Add(demo);
                _panel = __instance;
                if (!AddedTo.Exists(list => list.Pointer == maps.Pointer)) AddedTo.Add(maps);
                Plugin.Logger.LogInfo("Added The Trashlands (demo) to the game's map picker.");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("Could not add the demo map to the game map picker: " + e);
            }
        }

        private static void RememberMap(EHS.StartGameManager __instance)
        {
            var selected = __instance.GetSelectedMap();
            if (selected == null || string.IsNullOrEmpty(selected.PrimaryKey)) return;

            Plugin.SelectedMap.Value = selected.PrimaryKey;
            Plugin.Logger.LogInfo("Game map picker selected " + selected.PrimaryKey);
        }
    }

    public class Behaviour : MonoBehaviour
    {
        internal static bool Visible;
        internal static bool DropdownOpen;
        internal static int SelectedRow = -1;

        private static float _lastDetect = -999f;
        private static float _lastResync = -999f;
        private static float _lastGameplay = -999f; // 0.5.9: unconditional gameplay tick
        private static bool _defaultPicked;
        private static bool _wasNativeLive; // native row was driving the UI last tick

        public Behaviour(IntPtr ptr) : base(ptr)
        {
            try { DontDestroyOnLoad(gameObject); } catch { }
        }

        private void Update()
        {
            try
            {
                if (Time.time - _lastDetect > 1f)
                {
                    _lastDetect = Time.time;
                    Visible = !NativeMapPicker.Installed && DetectNewGameScreen();

                    if (!Visible)
                    {
                        DropdownOpen = false;
                        SelectedRow = -1;
                    }
                    else
                    {
                        // Refresh the projected START GAME / DIFFICULTY anchors;
                        // while the settings column is hidden (no save slot
                        // picked) the overlay stays out of the way.
                        Overlay.RefreshAnchors();
                        if (!Overlay.ColumnVisible())
                        {
                            DropdownOpen = false;
                            SelectedRow = -1;
                        }
                        else
                        {
                            // Preferred UI: a clone of the game's own DIFFICULTY
                            // row, relabelled "MAP", inserted directly below it
                            // inside the native GAME SETTINGS column.
                            if (!NativeRow.IsLive()) NativeRow.Ensure();
                            if (NativeRow.IsLive())
                            {
                                DropdownOpen = false;
                                SelectedRow = -1;
                            }
                        }

                        // If the native row died while we were on screen, the
                        // START GAME panel itself is being torn down (back to
                        // the main menu). Detection (above) can stay stale-true
                        // for up to 1s; drop Visible right now so the IMGUI
                        // fallback can't flash over the main menu in that window.
                        bool liveNow = NativeRow.IsLive();
                        if (_wasNativeLive && !liveNow)
                        {
                            Visible = false;
                            DropdownOpen = false;
                            SelectedRow = -1;
                        }
                        _wasNativeLive = liveNow;

                        if (!_defaultPicked &&
                            (Plugin.SelectedMap.Value == "" ||
                             IsPlaceholderKey(Plugin.SelectedMap.Value)))
                        {
                            PickDefaultMap();
                        }
                    }
                }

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
                    SceneChanges.DiscardDestroyed();
                    CakeFix.Tick();
                    GameDudeFix.Tick();
                    CounterProbe.Tick();
                    TotalFix.Tick();
                    ProxWatch.Tick();
                    AchFix.Tick();
                    // v1.1.0 rev15.3: deferred bounds probe (no-op, zero
                    // output, when its queue is empty).
                    BoundsProbe.Tick();
                }

                if (!Visible) return;

                Clicks.Dispatch();

                // 0.4.3: keep the native START GAME labels free of "(Story)"
                // (per-frame dirty check; a no-op unless the game re-set one).
                NativeRow.SweepStory();

                // Keep the new-game screen's own selection in step with ours:
                // the game may reset StartGameManager.selectedMap after a
                // catalog change, so re-assert once per second while visible.
                if (Time.time - _lastResync > 1f)
                {
                    _lastResync = Time.time;
                    ResyncStartGameManager();
                    if (NativeRow.IsLive()) NativeRow.Sync();
                }

                try
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
                catch { }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("Update: " + e.Message);
            }
        }

        private void OnGUI()
        {
            if (!Visible) return;
            if (NativeRow.IsLive()) return; // native clone is driving the UI; IMGUI fallback off
            if (!Overlay.StillVisible()) return; // panel already gone (main menu); no flicker
            var ev = Event.current;
            if (ev == null || ev.type != EventType.Repaint) return;

            Clicks.Begin();
            try
            {
                Overlay.Draw();
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("Overlay: " + e);
            }
        }

        // --- screen detection ---
        // The START GAME screen's controller is EHS.StartGameManager.
        // FindObjectOfType searches every loaded scene (the UI can live in a
        // scene that isn't the "active" one) and only needs the concrete type -
        // the generic GetComponentsInChildren<Component> scan throws in this
        // IL2CPP image (instantiation not present) and was failing silently.
        private static bool _lastDetected;

        private static bool DetectNewGameScreen()
        {
            bool found = false;
            try
            {
                found = UnityEngine.Object.FindObjectOfType<EHS.StartGameManager>(true) != null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("FindObjectOfType(StartGameManager): " + e.Message);
            }

            if (found != _lastDetected)
            {
                _lastDetected = found;
                string sceneName = "?";
                try { sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; } catch { }
                Plugin.Logger.LogInfo("Screen detect: " +
                    (found ? "START GAME screen found" : "not on START GAME screen") +
                    " (active scene: " + sceneName + ")");
            }
            return found;
        }

        // --- default map selection ---

        // "OfficialMap_Empty" etc. are placeholder entries in the catalog,
        // not real maps. Treat them as unset so a persisted one gets re-picked.
        private static bool IsPlaceholderKey(string key)
        {
            return key != null &&
                   key.IndexOf("empty", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsDemoKey(string key)
        {
            return key != null &&
                   key.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // In rows? (guards against a stale config value)
        private static bool RowExists(IList<MapRow> rows, string key)
        {
            foreach (var r in rows)
            {
                if (r.Key == key) return true;
            }
            return false;
        }

        private static void PickDefaultMap()
        {
            var cat = Maps.GetCatalog();
            if (cat == null) return;

            var rows = Maps.GetAll(cat);
            if (rows.Count == 0) return;

            // The requirement is "default = the non-demo map", so a candidate
            // key must exist in the catalog, not be a placeholder, and not
            // be a demo variant.
            bool Accept(string key)
            {
                if (string.IsNullOrEmpty(key)) return false;
                if (IsPlaceholderKey(key) || IsDemoKey(key)) return false;
                return RowExists(rows, key);
            }

            // Prefer the game's own defaults, in order:
            //  1. BuildDefaultPrimaryKey - the key this build ships as default
            //  2. DefaultMenuMap         - the menu's default map
            //  3. First real entry of menuMaps (the game's non-demo list)
            string chosen = null;

            if (chosen == null)
            {
                string bd = null;
                try { bd = cat.BuildDefaultPrimaryKey; } catch { }
                if (Accept(bd)) chosen = bd;
            }

            if (chosen == null)
            {
                MapSo dmm = null;
                try { dmm = cat.DefaultMenuMap; } catch { }
                if (dmm != null)
                {
                    string k = null;
                    try { k = dmm.PrimaryKey; } catch { }
                    if (Accept(k)) chosen = k;
                }
            }

            if (chosen == null)
            {
                try
                {
                    var menu = cat.menuMaps;
                    if (menu != null)
                    {
                        foreach (var m in menu)
                        {
                            if (m == null) continue;
                            string k = null;
                            try { k = m.PrimaryKey; } catch { }
                            if (Accept(k)) { chosen = k; break; }
                        }
                    }
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("menuMaps: " + e.Message);
                }
            }

            // Last resort: first catalog entry that is neither demo nor placeholder.
            if (chosen == null)
            {
                foreach (var r in rows)
                {
                    if (Accept(r.Key)) { chosen = r.Key; break; }
                }
            }
            if (chosen == null) chosen = rows[0].Key;

            try
            {
                Plugin.SelectedMap.Value = chosen;
                _defaultPicked = true;
                Plugin.Logger.LogInfo("Default map selected: " + chosen);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("Could not persist default map: " + e.Message);
            }
        }

        // Re-assert our chosen map on StartGameManager if it drifted (the
        // game resets its selection on catalog changes / menu init).
        private static void ResyncStartGameManager()
        {
            try
            {
                var key = Plugin.SelectedMap.Value;
                if (string.IsNullOrEmpty(key) || IsPlaceholderKey(key)) return;

                var smgm = UnityEngine.Object.FindObjectOfType<EHS.StartGameManager>(true);
                if (smgm == null) return;

                MapSo cur = null;
                try { cur = smgm.GetSelectedMap(); } catch { }
                if (cur == null) return;

                string curKey = null;
                try { curKey = cur.PrimaryKey; } catch { }
                if (curKey == key) return;

                var cat = Maps.GetCatalog();
                MapSo want = null;
                if (cat != null)
                {
                    MapSo r = null;
                    try { if (cat.TryResolve(key, out r)) want = r; } catch { }
                }
                if (want == null) return;

                try
                {
                    MapSelection.Apply(smgm, want);
                    Plugin.Logger.LogInfo("Resync: StartGameManager now on " + key + " (was " + curKey + ")");
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("Resync SetSelectedMap: " + e.Message);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("Resync: " + e.Message);
            }
        }
    }

    // --- native-input click registry (same pattern FIHNavigator proved works) ---

    internal static class Clicks
    {
        private struct Hit
        {
            internal Rect rect;
            internal Action action;
        }

        private static readonly List<Hit> _hits = new List<Hit>();

        internal static void Begin() => _hits.Clear();
        internal static void Clear() => _hits.Clear();

        internal static void Register(Rect rect, Action action)
        {
            if (action == null) return;
            _hits.Add(new Hit { rect = rect, action = action });
        }

        internal static bool Dispatch()
        {
            if (_hits.Count == 0) return false;
            if (!Input.GetMouseButtonDown(0)) return false;

            Vector2 mp = Input.mousePosition;
            var pos = new Vector2(mp.x, Screen.height - mp.y);

            for (int i = _hits.Count - 1; i >= 0; i--)
            {
                if (!_hits[i].rect.Contains(pos)) continue;
                try { _hits[i].action(); }
                catch (Exception ex) { Plugin.Logger.LogWarning("click: " + ex.Message); }
                return true;
            }
            return false;
        }
    }

    // --- colour gamma fix (this game renders IMGUI in linear space) ---

    internal static class Ui
    {
        private const float Gamma = 1f / 2.2f;

        internal static Color Fix(Color c)
        {
            return new Color(
                Mathf.Pow(Mathf.Clamp01(c.r), Gamma),
                Mathf.Pow(Mathf.Clamp01(c.g), Gamma),
                Mathf.Pow(Mathf.Clamp01(c.b), Gamma),
                Mathf.Clamp01(c.a));
        }

        internal static void Fill(Rect r, Color c)
        {
            GUI.color = Fix(c);
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = Color.white;
        }

        internal static bool MouseOver(Rect r)
        {
            try
            {
                var mp = Input.mousePosition;
                return r.Contains(new Vector2(mp.x, Screen.height - mp.y));
            }
            catch { return false; }
        }
    }

    // --- "Map setting" overlay ---

    internal static class Overlay
    {
        private static GUIStyle _heading;
        private static GUIStyle _label;
        private static GUIStyle _box;
        private static GUIStyle _chev;
        private static GUIStyle _row;
        private static GUIStyle _rowSel;
        private static GUIStyle _dim;

        // Colours matched to the native START GAME settings column: white
        // bold ALL-CAPS heading/labels, white dropdown box with black text
        // and a dark chevron (same as DIFFICULTY / STEAM LOBBY MODE rows).
        private static readonly Color BoxBg     = new Color(0.96f, 0.96f, 0.97f);
        private static readonly Color BoxHover  = new Color(0.88f, 0.89f, 0.91f);
        private static readonly Color BoxBorder = new Color(0.12f, 0.13f, 0.15f);
        private static readonly Color ListBg    = new Color(0.09f, 0.10f, 0.13f, 0.97f);
        private static readonly Color RowHover  = new Color(0.23f, 0.25f, 0.31f, 0.90f);
        private static readonly Color White     = new Color(0.93f, 0.94f, 0.96f);
        private static readonly Color Black     = new Color(0.10f, 0.11f, 0.13f);
        private static readonly Color Dim       = new Color(0.62f, 0.65f, 0.70f);

        private const int MaxRows = 8;

        // --- anchors into the native column (refreshed at ~1 Hz by Behaviour) ---
        //
        // No hard-coded positions: the StartGameManager gives us its own START
        // GAME button and DIFFICULTY dropdown, and we project those RectTransforms
        // into IMGUI screen space. The "MAP SETTINGS" heading + "MAP" row sit in
        // the free gap above the button, with the box/label geometry copied from
        // the DIFFICULTY row so it reads as part of the native column.
        private static EHS.StartGameManager _smgm;
        private static bool _columnVisible;
        private static Canvas _canvas;
        private static Camera _canvasCam;
        private static Vector3 _canvasPos;  // canvas root world position (screen centre for overlay)
        private static Rect _btnRect;     // green START GAME button (screen space)
        private static Rect _boxRect;     // DIFFICULTY dropdown box (screen space)
        private static Rect _columnRect;  // settings column (screen space)
        private static bool _logged;

        internal static bool ColumnVisible()
        {
            return _columnVisible;
        }

        // Immediate liveness probe for the OnGUI gate. The cached _columnVisible
        // can be stale for up to one second after the START GAME screen is gone
        // (detection runs once per second in Behaviour.Update); without this
        // check the IMGUI fallback would flash over the main menu in that
        // window. Two cheap property reads per GUI frame when it runs.
        internal static bool StillVisible()
        {
            if (!_columnVisible) return false;
            try
            {
                var smgm = _smgm;
                if (smgm == null) return false;
                var dd = smgm.difficultyDropdown;
                if (dd == null) return false;
                if (!dd.gameObject.activeInHierarchy)
                {
                    _columnVisible = false;
                    return false;
                }
            }
            catch
            {
                return false;
            }
            return true;
        }

        private static bool OnScreen(Rect r)
        {
            return r.width > 0f && r.height > 0f &&
                   r.x < Screen.width && r.y < Screen.height &&
                   r.xMax > 0f && r.yMax > 0f;
        }

        private static Canvas FindCanvas(Transform t)
        {
            while (t != null)
            {
                try
                {
                    Canvas c = ((Component)t).GetComponent<Canvas>();
                    if (c != null) return c;
                }
                catch { }
                t = t.parent;
            }
            return null;
        }

        // First ancestor whose projected rect is clearly wider than the dropdown
        // box = the settings column (or a full-width row inside it).
        private static Rect FindColumn(Transform t, float boxW)
        {
            while (t != null)
            {
                var rt = t as RectTransform;
                if (rt != null && boxW > 1f)
                {
                    Rect r = Project(rt);
                    if (r.width >= boxW * 1.5f) return r;
                }
                t = t.parent;
            }
            return Rect.zero;
        }

        // RectTransform -> IMGUI screen space.
        // For a ScreenSpaceOverlay canvas Unity guarantees 1 world unit = 1
        // screen pixel. The canvas root sits at the screen centre, so a point
        // in canvas-local space becomes a screen coordinate (y-up, bottom-left
        // origin) by adding the canvas root's world position. This uses only
        // core Transform APIs (no UIModule utility stubs).
        internal static Rect Project(Transform t)
        {
            // Resolve defensively: in IL2CPP interop the object materialized for
            // `transform` may be the base Transform type, in which case a direct
            // cast can silently fail. GetComponent<> (the FindCanvas pattern) is
            // the proven-safe route.
            RectTransform rt = null;
            try { rt = t as RectTransform; } catch { }
            if (rt == null)
            {
                try { rt = ((Component)t).GetComponent<RectTransform>(); } catch { }
            }
            if (rt == null)
            {
                Diag("rt", "target transform could not be resolved as RectTransform");
                return Rect.zero;
            }

            RectTransform crt = null;
            try { crt = _canvas.transform as RectTransform; } catch { }
            if (crt == null)
            {
                try { crt = ((Component)_canvas).GetComponent<RectTransform>(); } catch { }
            }
            if (crt == null)
            {
                Diag("crt", "canvas transform is not a RectTransform");
                return Rect.zero;
            }

            Rect lr = rt.rect;
            Vector2[] corners = {
                new Vector2(lr.xMin, lr.yMin),
                new Vector2(lr.xMax, lr.yMin),
                new Vector2(lr.xMin, lr.yMax),
                new Vector2(lr.xMax, lr.yMax),
            };

            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                Vector3 w = rt.TransformPoint(new Vector3(corners[i].x, corners[i].y, 0f));
                Vector2 sp;
                if (_canvasCam == null)
                {
                    Vector3 cl = crt.InverseTransformPoint(w);
                    sp = new Vector2(cl.x + _canvasPos.x, cl.y + _canvasPos.y);
                }
                else
                {
                    Vector3 s3 = _canvasCam.WorldToScreenPoint(w);
                    if (s3.z <= 0f)
                    {
                        Diag("behind", "corner behind canvas camera");
                        return Rect.zero;
                    }
                    sp = new Vector2(s3.x, s3.y);
                }
                if (sp.x < minX) minX = sp.x;
                if (sp.x > maxX) maxX = sp.x;
                if (sp.y < minY) minY = sp.y;
                if (sp.y > maxY) maxY = sp.y;
            }

            // One-shot: log every stage of the first projection so we can see
            // exactly where (if anywhere) values go to zero.
            if (!_projLogged)
            {
                _projLogged = true;
                Vector3 w0 = rt.TransformPoint(new Vector3(corners[0].x, corners[0].y, 0f));
                Vector3 cl0 = crt.InverseTransformPoint(w0);
                Plugin.Logger.LogWarning("Anchors [projdbg]: localRect=" + lr +
                    " world0=" + w0 + " canvasLocal0=" + cl0 +
                    " canvasPos=" + _canvasPos +
                    " canvas=" + _canvas + " cam=" + _canvasCam);
            }

            return new Rect(minX, minY, maxX - minX, maxY - minY);
        }

        private static bool _projLogged = false;

        // One-time diagnostics for each failure point (1 Hz caller, no spam).
        private static readonly HashSet<string> _diagnosed = new HashSet<string>();

        private static void Diag(string key, string msg)
        {
            if (_diagnosed.Add(key))
            {
                Plugin.Logger.LogWarning("Anchors [" + key + "]: " + msg);
            }
        }

        // Called from Behaviour.Update at ~1 Hz while the START GAME screen is
        // up. Finds the StartGameManager's start button + difficulty dropdown and
        // projects their rects into IMGUI screen space.
        internal static void RefreshAnchors()
        {
            try
            {
                EHS.StartGameManager smgm = _smgm;
                if (smgm != null)
                {
                    smgm = null;
                    _smgm = null;
                }
                if (smgm == null)
                {
                    try { smgm = UnityEngine.Object.FindObjectOfType<EHS.StartGameManager>(true); }
                    catch { smgm = null; }
                }
                _smgm = smgm;
                if (smgm == null) { _columnVisible = false; return; }

                UnityEngine.UI.Button btn = null;
                try { btn = smgm.gameStartBtn; }
                catch (Exception e) { Diag("btnexc", e.Message); }
                TMPro.TMP_Dropdown dd = null;
                try { dd = smgm.difficultyDropdown; }
                catch (Exception e) { Diag("ddexc", e.Message); }

                if (btn == null || dd == null)
                {
                    _columnVisible = false;
                    Diag("missing", "gameStartBtn=" + (btn != null) + " difficultyDropdown=" + (dd != null));
                    return;
                }

                bool active = true;
                try { active = dd.gameObject.activeInHierarchy; } catch { }
                if (!active)
                {
                    _columnVisible = false;
                    Diag("inactive", "difficulty dropdown not active in hierarchy");
                    return;
                }

                Canvas canvas = FindCanvas(dd.transform);
                if (canvas == null)
                {
                    _columnVisible = false;
                    Diag("canvas", "no Canvas found on dropdown transform parents");
                    return;
                }

                RenderMode rm = RenderMode.ScreenSpaceOverlay;
                try { rm = canvas.renderMode; } catch { }
                Camera cam = null;
                if (rm != RenderMode.ScreenSpaceOverlay)
                {
                    try { cam = canvas.worldCamera; } catch { }
                }
                _canvas = canvas;
                _canvasCam = cam;
                try { _canvasPos = canvas.transform.position; }
                catch { _canvasPos = new Vector3(Screen.width * 0.5f, Screen.height * 0.5f, 0f); }
                if (Mathf.Approximately(_canvasPos.x, 0f) && Mathf.Approximately(_canvasPos.y, 0f))
                {
                    _canvasPos = new Vector3(Screen.width * 0.5f, Screen.height * 0.5f, 0f);
                }

                _btnRect = Project(btn.transform);
                _boxRect = Project(dd.transform);

                if (!OnScreen(_btnRect) || !OnScreen(_boxRect) ||
                    _btnRect.height < 4f || _boxRect.height < 4f)
                {
                    _columnVisible = false;
                    Diag("project", "rm=" + rm + " cam=" + (cam != null) +
                        " btn=" + _btnRect + " box=" + _boxRect +
                        " screen=" + Screen.width + "x" + Screen.height);
                    return;
                }

                _columnRect = FindColumn(dd.transform, _boxRect.width);

                // The START GAME button is centred in the column - recover the
                // column from it if no wide ancestor was found.
                if (_columnRect.width < 1f && _btnRect.width > 1f)
                {
                    float w = Mathf.Max(_btnRect.width * 2.2f, _boxRect.width * 1.8f);
                    float cx = _btnRect.center.x;
                    _columnRect = new Rect(cx - w * 0.5f, _boxRect.yMin, w, _boxRect.height);
                }

                _columnVisible = true;

                if (!_logged)
                {
                    _logged = true;
                    Plugin.Logger.LogInfo("Anchors: btn=" + _btnRect + " box=" + _boxRect +
                        " col=" + _columnRect + " screen=" + Screen.width + "x" + Screen.height);
                }
            }
            catch (Exception e)
            {
                _columnVisible = false;
                Diag("ex", e.Message);
            }
        }

        private static GUIStyle Style(int size, Color color, bool bold, TextAnchor anchor)
        {
            var st = new GUIStyle
            {
                fontSize = size,
                alignment = anchor,
                richText = false,
                wordWrap = false,
                fontStyle = bold ? FontStyle.Bold : FontStyle.Normal
            };
            st.normal.textColor = Ui.Fix(color);
            return st;
        }

        private static void EnsureStyles()
        {
            if (_heading != null) return;
            _heading = Style(15, White, true, TextAnchor.MiddleCenter);
            _label   = Style(13, White, true, TextAnchor.MiddleLeft);
            _box     = Style(13, Black, true, TextAnchor.MiddleLeft);
            _chev    = Style(12, Black, false, TextAnchor.MiddleCenter);
            _row     = Style(13, White, false, TextAnchor.MiddleLeft);
            _rowSel  = Style(13, Black, true, TextAnchor.MiddleLeft);
            _dim     = Style(12, Dim, false, TextAnchor.MiddleLeft);
        }

        internal static void Draw()
        {
            if (!ColumnVisible()) return;
            EnsureStyles();

            // Scale everything to screen size (~1.0 at 1080p).
            float s = Mathf.Clamp(Screen.height / 1080f, 0.7f, 2.5f);
            _heading.fontSize = Mathf.RoundToInt(15f * s);
            _label.fontSize   = Mathf.RoundToInt(13f * s);
            _box.fontSize     = Mathf.RoundToInt(13f * s);
            _chev.fontSize    = Mathf.RoundToInt(12f * s);
            _row.fontSize     = Mathf.RoundToInt(13f * s);
            _rowSel.fontSize  = Mathf.RoundToInt(13f * s);
            _dim.fontSize     = Mathf.RoundToInt(12f * s);

            var cat = Maps.GetCatalog();
            var rows = cat != null ? Maps.GetAll(cat) : new List<MapRow>();
            int n = rows.Count;
            if (n == 0) return;

            // --- settings row: same x/width/height as the native DIFFICULTY
            // box, sitting in the free gap directly above the START GAME
            // button (IMGUI space: y grows upward) ---
            float gap = 16f * s;
            float rowH = Mathf.Max(16f * s, _boxRect.height);
            float boxX = _boxRect.x;
            float boxW = Mathf.Max(120f * s, _boxRect.width);
            if (boxX + boxW > Screen.width - 4f) boxX = Screen.width - 4f - boxW;
            if (boxX < 4f) boxX = 4f;
            float boxY = _btnRect.yMin + gap;
            var box = new Rect(boxX, boxY, boxW, rowH);

            // "MAP" label at the left edge of the column, same row as the box.
            bool haveCol = _columnRect.width > 1f;
            float colX = haveCol ? _columnRect.x : (boxX - 140f * s);
            float labelX = colX + 10f * s;
            float labelW = Mathf.Max(30f * s, boxX - labelX - 8f * s);
            var labelRect = new Rect(labelX, boxY, labelW, rowH);

            // "MAP SETTINGS" heading centred on the column, just above the row.
            float headH = 22f * s;
            float headX = haveCol ? _columnRect.x : (boxX - 40f * s);
            float headW = haveCol ? _columnRect.width : Mathf.Max(boxW, labelW);
            var headRect = new Rect(headX, boxY + rowH + 6f * s, headW, headH);

            // When the list is open, a full-screen backdrop closes it on any
            // outside click. It is registered FIRST so the box and rows,
            // registered afterwards, win the dispatch (last-registered wins).
            if (Behaviour.DropdownOpen)
            {
                Clicks.Register(new Rect(0f, 0f, Screen.width, Screen.height), () =>
                {
                    Behaviour.DropdownOpen = false;
                    Behaviour.SelectedRow = -1;
                });
            }

            string currentKey = Plugin.SelectedMap.Value ?? "";
            string currentLabel = "…";
            foreach (var r in rows)
            {
                if (r.Key == currentKey) { currentLabel = r.Label; break; }
            }

            GUI.Label(headRect, "MAP SETTINGS", _heading);
            GUI.Label(labelRect, "MAP", _label);

            DrawNativeDropdown(box, currentLabel, s,
                () =>
                {
                    Behaviour.DropdownOpen = !Behaviour.DropdownOpen;
                    Behaviour.SelectedRow = -1;
                });

            // --- dropdown list: opens downward from the box, clamped into
            // the column's x-range ---
            if (Behaviour.DropdownOpen)
            {
                int shown = Mathf.Min(n, MaxRows);
                float listRow = 30f * s;
                float listPad = 4f * s;
                float listW = Mathf.Max(boxW, 240f * s);
                float listX = boxX;
                if (haveCol)
                {
                    if (listX < _columnRect.x) listX = _columnRect.x;
                    if (listX + listW > _columnRect.xMax) listX = _columnRect.xMax - listW;
                }
                float moreH = (n > MaxRows) ? 18f * s : 0f;
                float listH = shown * listRow + listPad * 2f + moreH;
                float listY = boxY - listH;              // opens downward
                if (listY < 4f) listY = boxY + rowH;     // no room below: flip up
                var listRect = new Rect(listX, listY, listW, listH);

                Ui.Fill(listRect, ListBg);

                float innerTop = listRect.yMax - listPad; // topmost inner edge
                for (int i = 0; i < shown; i++)
                {
                    var r = rows[i];
                    var rr = new Rect(listRect.x + listPad,
                                      innerTop - (i + 1) * listRow,
                                      listRect.width - listPad * 2f, listRow);

                    bool selected = r.Key == currentKey;
                    bool hover = Ui.MouseOver(rr);
                    if (selected) Ui.Fill(rr, BoxBg);
                    else if (hover) Ui.Fill(rr, RowHover);

                    GUI.Label(new Rect(rr.x + 8f * s, rr.y, rr.width - 16f * s, rr.height),
                              r.Label, selected ? _rowSel : _row);

                    Clicks.Register(rr, () =>
                    {
                        string key = r.Key;
                        ApplySelection(key);
                        Behaviour.DropdownOpen = false;
                        Behaviour.SelectedRow = -1;
                    });
                }

                if (n > MaxRows)
                {
                    GUI.Label(new Rect(listRect.x + listPad,
                                       innerTop - shown * listRow - moreH,
                                       listRect.width - listPad * 2f, moreH),
                              "… " + (n - MaxRows) + " more", _dim);
                }
            }
        }

        // Native GAME SETTINGS dropdown: white box, black bold text, dark chevron.
        private static void DrawNativeDropdown(Rect r, string text, float s, Action action)
        {
            bool hover = Ui.MouseOver(r);
            float pad = Mathf.Max(1f, 1f * s);
            Ui.Fill(new Rect(r.x - pad, r.y - pad, r.width + pad * 2f, r.height + pad * 2f), BoxBorder);
            Ui.Fill(r, hover ? BoxHover : BoxBg);
            GUI.Label(new Rect(r.x + 8f * s, r.y, r.width - 34f * s, r.height), text, _box);
            GUI.Label(new Rect(r.x + r.width - 28f * s, r.y, 22f * s, r.height), "▼", _chev);
            Clicks.Register(r, action);
        }

        // --- apply a selection: TryActivate + reflect onto the new-game screen + persist ---
        //
        // The START GAME button reads its map from StartGameManager
        // (GetSelectedMap / selectedMap), NOT from MapCatalog.ActiveMap -
        // activating the catalog alone turned out to be insufficient, so we
        // also push the resolved MapSo into StartGameManager.SetSelectedMap.
        internal static void ApplySelection(string key)
        {
            MapSo map = null;
            try
            {
                var cat = Maps.GetCatalog();
                if (cat != null)
                {
                    bool ok = false;
                    try { ok = cat.TryActivate(key); }
                    catch (Exception e)
                    {
                        Plugin.Logger.LogWarning("TryActivate failed: " + e.Message);
                    }
                    Plugin.Logger.LogInfo("TryActivate(" + key + ") -> " + ok);

                    MapSo resolved = null;
                    try
                    {
                        if (cat.TryResolve(key, out resolved)) map = resolved;
                    }
                    catch (Exception e)
                    {
                        Plugin.Logger.LogWarning("TryResolve failed: " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("ApplySelection: " + e.Message);
            }

            ReflectOnStartGameManager(key, map);

            try { Plugin.SelectedMap.Value = key; }
            catch { }
        }

        // Push our chosen MapSo into the game's own new-game screen.
        private static void ReflectOnStartGameManager(string key, MapSo map)
        {
            try
            {
                var smgm = UnityEngine.Object.FindObjectOfType<EHS.StartGameManager>(true);
                if (smgm == null)
                {
                    Plugin.Logger.LogWarning("StartGameManager not found; Start button keeps its own map");
                    return;
                }
                if (map == null)
                {
                    Plugin.Logger.LogWarning("No MapSo resolved for " + key + "; StartGameManager not updated");
                    return;
                }
                try
                {
                    MapSelection.Apply(smgm, map);
                    Plugin.Logger.LogInfo("StartGameManager.SetSelectedMap(" + key + ") ok");
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("SetSelectedMap: " + e.Message);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("ReflectOnStartGameManager: " + e.Message);
            }
        }
    }

    // --- native-column UI -------------------------------------------------
    // Clone the game's OWN DIFFICULTY row (label + dropdown box) and insert
    // it into the START GAME settings column, directly below the native
    // DIFFICULTY row (inside the GAME SETTINGS section). Because the clone is
    // the game's real UI, the font, colours, box and chevron are
    // pixel-identical to native. The IMGUI overlay (Overlay.Draw) stays as a
    // fallback: when the clone is live, Behaviour.Update and OnGUI both skip
    // it (IsLive gate).
    internal static class NativeRow
    {
        private static GameObject _clone;         // cloned DIFFICULTY row
        private static Transform _row;            // the original DIFFICULTY row
        private static Transform _startBtn;       // START GAME button (fallback anchor)
        private static TMPro.TMP_Dropdown _dd;    // the clone's dropdown
        private static List<string> _optionKeys;
        private static List<string> _optionLabels; // map labels we put in the dropdown
        private static AnyText _label;            // the clone's "MAP" label
        private static bool _live;
        private static bool _failed;
        private static bool _built;
        // --- placement bookkeeping (manual-shift fallback) ---
        private struct ShiftEntry { public Transform t; public Vector3 orig; }
        private static readonly List<ShiftEntry> _shifts = new List<ShiftEntry>();
        private static float _naturalGap = -1f;   // spacing the game uses below the row
        private static bool _relLogged;
        // --- 0.4.3: the MAP card (own clone of the native difficulty card) and
        //     the clone's inherited SelectableEffectsHintBox re-pointed at it ---
        private static EHS.SelectableEffectsHintBox _hintBox;
        private static GameObject _mapCard;
        private static AnyText _cardTitle;
        private static AnyText _cardDesc;
        private static List<AnyText> _cardHidden = new List<AnyText>();
        // --- 0.4.6: the save icons (diskette sprites) inherited in the card ---
        private static List<UnityEngine.UI.Image> _cardIcons = new List<UnityEngine.UI.Image>();
        // --- 0.5.0: the two static map-option description slots (word-wrapped) ---
        private static AnyText _descMain;
        private static AnyText _descDemo;
        // --- 0.5.1: the two rows' name/symbol slots + row-2's container GO.
        //     The game's panel refresh overwrites the row names with the
        //     selected difficulty ("CHILL") and deactivates the Coming-Soon
        //     row container - so all of these are re-asserted every Sync tick.
        private static AnyText _nameMain;
        private static AnyText _symMain;
        private static AnyText _nameDemo;
        private static AnyText _symDemo;
        private static GameObject _row1GO;
        private static GameObject _row2GO;
        private static GameObject _row3GO;
        // The native card keeps its TWO visible difficulty rows 136px apart:
        // row1 at anchoredY 0, the lower row at anchoredY -136. The
        // "ComingSoon" row is a hidden placeholder stacked on row1 (y=0).
        // We park our demo map in the lower (-136) slot and hide row3.
        private const float Row2AnchoredY = -136f;
        // --- 0.4.3: the per-frame "(Story)" label sweep ---
        private static Transform _screenRoot;
        private static List<AnyText> _screenTexts;
        private static float _lastSweepLog = -999f;
        private static float _lastSweepRebuild = -999f;

        internal static bool IsLive()
        {
            if (!_live) return false;
            if (_clone == null) return false;
            try { return _clone.activeInHierarchy; } catch { return false; }
        }

        internal static void Ensure()
        {
            if (_failed) return;
            if (_built)
            {
                // The clone is gone entirely (the game's panel refresh may
                // destroy stray objects) -> reset and rebuild it.
                if (ObjectDead(_clone))
                {
                    Plugin.Logger.LogInfo("NativeRow: clone was destroyed by the game -> rebuilding");
                    ResetState();
                }
                else return;
            }
            try
            {
                EHS.StartGameManager smgm = UnityEngine.Object.FindObjectOfType<EHS.StartGameManager>(true);
                if (smgm == null) return; // panel not up yet; Behaviour retries next tick

                TMPro.TMP_Dropdown ddOrig = null;
                try { ddOrig = smgm.difficultyDropdown; } catch { }
                if (ddOrig == null || ddOrig.gameObject == null) return; // panel still building

                UnityEngine.UI.Button btn = null;
                try { btn = smgm.gameStartBtn; } catch { }
                if (btn == null) return; // panel still building
                _startBtn = btn.transform;

                Transform start = ddOrig.transform;
                Transform row = FindRow(start);
                if (row == null) { Fail("no row container"); return; }
                _row = row;

                // 0.4.3 (C): the sweep root = the screen's canvas; set as soon
                // as the row is known so even the IMGUI fallback path can run
                // the "(Story)" label sweep.
                _screenRoot = FindScreenRoot(row);
                if (_screenRoot != null)
                    Plugin.Logger.LogInfo("NativeRow: story-sweep root = \"" + _screenRoot.name + "\"");
                else
                    Plugin.Logger.LogWarning("NativeRow: no canvas above the row -> story sweep off");

                var cat = Maps.GetCatalog();
                var rows = (cat != null) ? Maps.GetAll(cat) : new List<MapRow>();
                if (rows.Count == 0) return; // map catalog not ready; retry next tick

                // --- clone the DIFFICULTY row ---
                GameObject clone = UnityEngine.Object.Instantiate<GameObject>(row.gameObject);
                clone.name = "DemoMapSwitcher_MapRow";
                clone.SetActive(true);
                _clone = clone;

                // --- rename the row label (content-based, recursive; TMP + UGUI).
                //     The native "GAME SETTINGS" heading above the original row
                //     stays untouched and serves both rows (shared section).
                //     NOTE: the game's panel refresh reverts this (seen in the
                //     log after a slot is selected), so Sync() re-asserts it. ---
                int renLabel = RenameTexts(clone.transform, "DIFFICULTY", "MAP");
                _label = FindRowLabel(clone.transform);
                // Always dump the full text structure so the log tells us exactly
                // what the visible label is (TMP_Text vs UI.Text, which node).
                DumpTree(clone.transform, "clone");
                // One-time structural dump of the settings column so placement
                // issues are debuggable from the log alone.
                DumpColumn(FindColumnParent(row, _startBtn));

                // --- the clone's dropdown ---
                _dd = GetTMPDropdown(clone.transform);
                if (_dd == null) { Fail("no dropdown in clone"); return; }

                // --- neutralize the difficulty description-card trigger (clone only).
                //     The native DIFFICULTY row carries click wiring that opens the
                //     game's difficulty info panel (StartGameManager.ShowGameInfo ->
                //     extraInfoPanel); the clone inherits it and pops that card on
                //     any MAP-row click. Disable the row's non-dropdown buttons and
                //     GameInfoView components here; the dropdown's own original
                //     onValueChanged listener is dropped below, just before ours is
                //     added. The native DIFFICULTY row is untouched.
                NeutralizeInfoTriggers(clone.transform);

                // The game uses this component to lock the third difficulty
                // option (Insane). Remove it from the cloned item template
                // so it cannot lock the third map option when the list opens.
                var difficultyItems = clone.GetComponentsInChildren<EHS.DifficultyDropdownItem>(true);
                foreach (var item in difficultyItems)
                {
                    item.enabled = false;
                    UnityEngine.Object.Destroy(item);
                }

                // The map list owns its labels. Stop the cloned difficulty
                // localizer from writing its options back into this dropdown.
                var difficultyLabels = clone.GetComponentsInChildren<EHS.LocalizedDropdown>(true);
                foreach (var labelsComponent in difficultyLabels)
                {
                    labelsComponent.enabled = false;
                    UnityEngine.Object.Destroy(labelsComponent);
                }

                Plugin.Logger.LogInfo($"NativeRow: detached {difficultyItems.Length} difficulty item(s) and {difficultyLabels.Length} difficulty localizer(s)");

                var keys = new List<string>();
                var labels = new List<string>();
                foreach (var r in rows)
                {
                    keys.Add(r.Key);
                    labels.Add(r.Label);
                }
                _optionKeys = keys;
                _optionLabels = labels;

                bool okOpts = true;
                try { _dd.ClearOptions(); }
                catch (Exception e) { okOpts = false; Plugin.Logger.LogWarning("NativeRow ClearOptions: " + e.Message); }
                if (okOpts)
                {
                    try
                    {
                        var optLabels = new Il2CppSystem.Collections.Generic.List<string>();
                        foreach (var s in labels) optLabels.Add(s);
                        _dd.AddOptions(optLabels);
                    }
                    catch (Exception e) { okOpts = false; Plugin.Logger.LogWarning("NativeRow AddOptions: " + e.Message); }
                }
                if (!okOpts) { Fail("dropdown repopulate failed"); return; }

                try
                {
                    // interop UnityAction<T> is a class, not a delegate: type the
                    // callback as System.Action<int> and rely on the implicit
                    // operator UnityAction<int>(System.Action<int>).
                    System.Action<int> cb = (int i) =>
                    {
                        // Never map an index onto _optionKeys if the game has
                        // reset this dropdown's options back to difficulty
                        // entries: EnsureOptions re-asserts our map list; if it
                        // can't, skip this selection and let Sync() fix it.
                        if (!EnsureOptions()) return;
                        if (i >= 0 && i < _optionKeys.Count) Overlay.ApplySelection(_optionKeys[i]);
                    };
                    try
                    {
                        // The clone's dropdown still carries the native row's
                        // ORIGINAL onValueChanged listener (a UnityEvent that
                        // points at the live StartGameManager) - it fires the
                        // difficulty card on every MAP selection. At this point
                        // only the game's listeners exist; ours is added right
                        // after.
                        _dd.onValueChanged.RemoveAllListeners();
                    }
                    catch (Exception e)
                    {
                        Plugin.Logger.LogWarning("NativeRow strip onValueChanged: " + e.Message);
                    }
                    _dd.onValueChanged.AddListener(cb);
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("NativeRow: onValueChanged wire failed: " + e.Message);
                }

                int idx = FindIndexByKey(Plugin.SelectedMap.Value ?? "");
                if (idx >= 0)
                {
                    try { _dd.SetValueWithoutNotify(idx); } catch { }
                    try { _dd.RefreshShownValue(); } catch { }
                }

                Relocate(row, clone.transform);

                // 0.4.3 (A+B): give the MAP row its OWN card. The clone
                // inherited the native row's SelectableEffectsHintBox, which
                // fades in the shared difficulty card panel - that is the card
                // leak. Keep the component (its base wiring drives the fade),
                // clone the card panel, re-point the box's private
                // `hintCanvasGroup` at the clone, and fill MAP content.
                // Runs after Relocate so the (MAP row - DIFFICULTY row) delta
                // used to offset the card is already final.
                SetupMapCard(row, clone.transform);

                _live = true;
                _built = true;
                Plugin.Logger.LogInfo("NativeRow: built options=" + keys.Count +
                    " renLabel=" + renLabel +
                    " initial=" + (idx >= 0 ? idx.ToString() : "?"));
            }
            catch (Exception e)
            {
                Fail(e.Message);
            }
        }

        internal static void Sync()
        {
            if (!IsLive()) return;
            try
            {
                if (_dd == null || _optionKeys == null) return;

                // (0) the game's slot-select panel refresh may repopulate the
                //     clone's dropdown with difficulty entries; make sure our
                //     map options are in place before anything reads `value`.
                if (!EnsureOptions()) return;

                int curVal;
                try { curVal = _dd.value; } catch { return; }
                string sel = Plugin.SelectedMap.Value ?? "";

                // (1) the user moved the dropdown; the IL2CPP callback may not
                //     have fired, so re-assert the selection from the value.
                if (curVal >= 0 && curVal < _optionKeys.Count)
                {
                    string curKey = _optionKeys[curVal];
                    if (curKey != sel) Overlay.ApplySelection(curKey);
                }

                // (2) keep the visible value in step with the persisted selection.
                int idx = FindIndexByKey(sel);
                if (idx >= 0)
                {
                    int now;
                    try { now = _dd.value; } catch { now = -1; }
                    if (idx != now)
                    {
                        try { _dd.SetValueWithoutNotify(idx); } catch { }
                        try { _dd.RefreshShownValue(); } catch { }
                    }
                }

                // (3) the game's panel refresh reverts our "MAP" label back to
                //     "DIFFICULTY" (seen in the log after a slot is selected) -
                //     re-assert it, and log once when that actually happens so
                //     we can see the game's reset timing.
                AssertLabel();

                // (4) keep the MAP card's texts honest: title/description are
                //     ours, the value slot follows the current selection
                //     (write-only-on-change inside).
                AssertCardContent();

                // (5) keep the row in its slot: directly below the native
                //     DIFFICULTY row (idempotent; a no-op while already placed).
                if (_row != null && _clone != null) Relocate(_row, _clone.transform);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("NativeRow.Sync: " + e.Message);
            }
        }

        // Re-assert the clone's dropdown options if the game's panel refresh
        // reverted them (slot-select already provably resets label + selection,
        // and the options list was reverting to the difficulty entries too).
        // Cheap in the common case: a count + per-entry comparison.
        private static bool EnsureOptions()
        {
            if (_dd == null || _optionKeys == null || _optionLabels == null) return true;
            if (_optionLabels.Count != _optionKeys.Count) return true; // inconsistent state; leave it
            try
            {
                // `options` is List<TMP_Dropdown.OptionData>; each entry carries
                // the visible label in its `text` field.
                Il2CppSystem.Collections.Generic.List<TMPro.TMP_Dropdown.OptionData> cur = null;
                try { cur = _dd.options; } catch { return true; }
                bool same = cur != null && cur.Count == _optionLabels.Count;
                if (same)
                {
                    for (int i = 0; i < cur.Count; i++)
                    {
                        string t = null;
                        try { t = cur[i].text; } catch { t = null; }
                        if (t != _optionLabels[i]) { same = false; break; }
                    }
                }
                if (same) return true;

                _dd.ClearOptions();
                var optLabels = new Il2CppSystem.Collections.Generic.List<string>();
                foreach (var s in _optionLabels) optLabels.Add(s);
                _dd.AddOptions(optLabels);

                int idx = FindIndexByKey(Plugin.SelectedMap.Value ?? "");
                if (idx >= 0)
                {
                    try { _dd.SetValueWithoutNotify(idx); } catch { }
                    try { _dd.RefreshShownValue(); } catch { }
                }
                Plugin.Logger.LogInfo("NativeRow: options were reset by the game -> re-asserted (" + _optionLabels.Count + " entries)");
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("NativeRow EnsureOptions: " + e.Message);
                return false;
            }
        }

        private static void AssertLabel()
        {
            bool alive = false;
            try { alive = (_label.tmp != null) || (_label.ugui != null); } catch { }
            if (!alive && _clone != null)
            {
                // the game may have replaced the component; re-look it up
                _label = FindRowLabel(_clone.transform);
                try { alive = (_label.tmp != null) || (_label.ugui != null); } catch { }
            }
            if (!alive) return;

            string cur = null;
            bool stale = false;
            foreach (var s in _label.Values())
            {
                if (s == null) continue;
                cur = s;
                if (s.Trim() != "MAP") stale = true;
                break;
            }
            if (!stale) return;
            try
            {
                _label.Set("MAP");
                Plugin.Logger.LogInfo("NativeRow: label re-asserted \"" + cur + "\" -> \"MAP\"");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("NativeRow: label re-assert: " + e.Message);
            }
        }

        internal static void Remove()
        {
            if (_dd != null)
            {
                _dd.Hide();
                _dd.onValueChanged.RemoveAllListeners();
            }
            if (_clone != null)
            {
                _clone.SetActive(false);
                UnityEngine.Object.Destroy(_clone);
            }
            if (_mapCard != null)
            {
                _mapCard.SetActive(false);
                UnityEngine.Object.Destroy(_mapCard);
            }
            ResetState();
        }

        private static void Fail(string why)
        {
            _failed = true;
            _live = false;
            // remove a partially built clone so a retry can't leak strays
            try { if (_clone != null) UnityEngine.Object.Destroy(_clone); } catch { }
            _clone = null;
            _dd = null;
            Plugin.Logger.LogWarning("NativeRow: build failed (" + why + ") -> IMGUI fallback");
        }

        // Clear everything a previous build cached so Ensure() can start over.
        private static void ResetState()
        {
            _live = false;
            _built = false;
            _clone = null;
            _dd = null;
            _optionKeys = null;
            _optionLabels = null;
            _label = default(AnyText);
            _row = null;
            _shifts.Clear();
            _naturalGap = -1f;
            _relLogged = false;
            _hintBox = null;
            _mapCard = null;
            _cardTitle = default(AnyText);
            _cardDesc = default(AnyText);
            _descMain = default(AnyText);
            _descDemo = default(AnyText);
            _nameMain = default(AnyText);
            _symMain = default(AnyText);
            _nameDemo = default(AnyText);
            _symDemo = default(AnyText);
            _row2GO = null;
            _cardHidden.Clear();
            _cardIcons.Clear();
            _screenRoot = null;
            _screenTexts = null;
            _lastSweepLog = -999f;
            _lastSweepRebuild = -999f;
        }

        // --- 0.4.3 (A): give the MAP row its own card -----------------------
        // The clone inherited the native DIFFICULTY row's
        // EHS.SelectableEffectsHintBox. Its base auto-resolves in Awake/
        // OnEnable, and the box fades in its serialized `hintCanvasGroup`
        // (the shared difficulty card panel) whenever the row is focused -
        // that is the card leak. We keep the box (its base wiring drives the
        // fade, and ResetEffects/Execute* are its public entry points), but
        // re-point `hintCanvasGroup` at a private clone of the card panel
        // that we fill with MAP content. If any step fails we disable the
        // box instead, which also removes the leak.
        private static void SetupMapCard(Transform row, Transform cloneRoot)
        {
            // (1) the box inherited by the clone (prefers an enabled one)
            EHS.SelectableEffectsHintBox box = null;
            try
            {
                var all = ((Component)cloneRoot).GetComponentsInChildren<EHS.SelectableEffectsHintBox>(true);
                if (all != null)
                {
                    foreach (var b in all) { if (b != null && b.enabled) { box = b; break; } }
                    if (box == null) foreach (var b in all) { if (b != null) { box = b; break; } }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: hint box find: " + e.Message); }

            if (box == null)
            {
                Plugin.Logger.LogInfo("NativeRow: no SelectableEffectsHintBox on the clone -> nothing to re-point");
                return;
            }
            _hintBox = box;
            Plugin.Logger.LogInfo("NativeRow: hint box = \"" + box.gameObject.name + "\" enabled=" + box.enabled);

            // (2) the box's hintCanvasGroup -> the shared native card panel.
            //     0.4.3 looked it up with GetField and found nothing: in the
            //     interop assembly this member is a PROPERTY (get_/set_
            //     hintCanvasGroup accessors; verified by compile probe), so
            //     direct access is the right handle. A field reflection
            //     fallback stays in case the runtime type ever differs.
            System.Reflection.FieldInfo fallbackField = null;
            UnityEngine.CanvasGroup origCG = null;
            try { origCG = box.hintCanvasGroup; }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: hintCanvasGroup property read: " + e.Message); }
            if (origCG == null)
            {
                try
                {
                    fallbackField = box.GetType().GetField("hintCanvasGroup",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (fallbackField != null) origCG = fallbackField.GetValue(box) as UnityEngine.CanvasGroup;
                }
                catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: hintCanvasGroup field read: " + e.Message); }
                if (origCG != null) Plugin.Logger.LogInfo("NativeRow: hintCanvasGroup read via field fallback \"" + fallbackField.Name + "\"");
            }
            if (origCG == null)
            {
                // Triage: dump the runtime property surface so the next
                // failure round is diagnosable without a rebuild.
                var sb = new System.Text.StringBuilder();
                sb.Append("type=").Append(box.GetType().FullName ?? "?");
                try
                {
                    foreach (var p in box.GetType().GetProperties(System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Instance))
                    { sb.Append(' ').Append(p.Name).Append(':').Append(p.PropertyType.Name); }
                }
                catch (Exception e) { sb.Append(" prop-dump-err: ").Append(e.Message); }
                Plugin.Logger.LogWarning("NativeRow: hintCanvasGroup read failed: " + sb.ToString());
                DisableHintBox("hintCanvasGroup is empty");
                return;
            }

            if (ObjectDead(origCG))
            {
                DisableHintBox("hintCanvasGroup is empty");
                return;
            }
            Plugin.Logger.LogInfo("NativeRow: original card panel = \"" + origCG.gameObject.name
                + "\" parent=\"" + (origCG.transform.parent != null ? origCG.transform.parent.name : "<root>") + "\"");

            // (3) clone the card panel and park it where the card would sit
            //     next to the MAP row: original position + (MAP row - DIFF row)
            GameObject card = null;
            try { card = UnityEngine.Object.Instantiate(origCG.gameObject); }
            catch (Exception e) { DisableHintBox("card clone failed: " + e.Message); return; }
            _mapCard = card;

            if (origCG.transform.parent != null)
                card.transform.SetParent(origCG.transform.parent, false);

            Vector2 origPos = Vector2.zero;
            Vector2 rowAP = Vector2.zero, cloneAP = Vector2.zero;
            bool haveAP = true;
            try { origPos = (origCG.transform as RectTransform).anchoredPosition; }
            catch { haveAP = false; }
            try { rowAP = (row as RectTransform).anchoredPosition; }
            catch { haveAP = false; }
            try { cloneAP = (cloneRoot as RectTransform).anchoredPosition; }
            catch { haveAP = false; }
            if (!haveAP)
            {
                origPos = new Vector2(origCG.transform.position.x, origCG.transform.position.y);
                rowAP = new Vector2(row.position.x, row.position.y);
                cloneAP = new Vector2(cloneRoot.position.x, cloneRoot.position.y);
            }
            Vector2 cardPos = origPos + (cloneAP - rowAP);
            var cardRT = card.transform as RectTransform;
            if (cardRT != null) cardRT.anchoredPosition = cardPos;
            Plugin.Logger.LogInfo("NativeRow: map card \"" + card.name
                + "\" pos=" + cardPos.ToString("F1") + " (original=" + origPos.ToString("F1")
                + " delta=" + (cloneAP - rowAP).ToString("F1") + ")");

            // (4) re-point the box at the clone's CanvasGroup (same position
            //     in the hierarchy as the original's own group, which is the
            //     first one in a depth-first walk of an identical clone)
            UnityEngine.CanvasGroup cgClone = null;
            try
            {
                var cgs = card.GetComponentsInChildren<UnityEngine.CanvasGroup>(true);
                if (cgs != null) foreach (var c in cgs) { if (c != null) { cgClone = c; break; } }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: card CanvasGroup find: " + e.Message); }
            if (cgClone == null) { DisableHintBox("no CanvasGroup on the card clone"); return; }
            try
            {
                if (fallbackField != null) fallbackField.SetValue(box, cgClone);
                else box.hintCanvasGroup = cgClone;
                UnityEngine.CanvasGroup readBack = null;
                try
                {
                    readBack = fallbackField != null
                        ? fallbackField.GetValue(box) as UnityEngine.CanvasGroup
                        : box.hintCanvasGroup;
                }
                catch { }
                Plugin.Logger.LogInfo("NativeRow: hint box re-pointed -> \"" + cgClone.gameObject.name
                    + "\" readback=\"" + (readBack != null ? readBack.gameObject.name : "<null>") + "\"");
                // Start from the hidden state: whatever alpha the original
                // had at clone time, the first focus must fade IN.
                try { box.ResetEffects(); } catch { }
            }
            catch (Exception e)
            {
                DisableHintBox("hintCanvasGroup write failed: " + e.Message);
                return;
            }

            // (5) fill MAP content into the cloned card
            MapCardContent(row);
        }

        // Disable the inherited hint box: the card leak is gone either way,
        // we just lose the MAP card. Non-fatal.
        private static void DisableHintBox(string why)
        {
            try { if (_hintBox != null && _hintBox.enabled) _hintBox.enabled = false; }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: hint box disable: " + e.Message); }
            Plugin.Logger.LogWarning("NativeRow: map card unavailable (" + why + ") -> inherited hint box disabled, no card leak");
        }

        // --- 0.5.0: the MAP card's static two-option layout ----------------
        // The cloned card is a copy of the native difficulty card, so its
        // text slots are addressed in DFS order (verified against the live
        // card dump):
        //   [0] title                [1] hint line
        //   [2..4]  first table row:  name / symbol / description
        //   [5..7]  second table row: name / symbol / description
        //   [8] "Coming Soon" badge  [9..11] third table row
        // The two table rows become the two map options (a middle dot in
        // each native "+" symbol slot); everything else is hidden and the
        // card keeps its full native size (the 0.4.7 compaction is gone).
        private static void MapCardContent(Transform row)
        {
            if (_mapCard == null || ObjectDead(_mapCard)) return;
            var texts = EnumAllTexts(_mapCard.transform);
            if (texts.Count < 12)
            {
                Plugin.Logger.LogWarning("NativeRow: map card text slots < 12 (found " + texts.Count + ") -> content skipped");
                return;
            }

            _cardTitle = texts[0];
            _cardDesc = texts[1];
            _descMain = texts[4];
            _descDemo = texts[7];
            _nameMain = texts[2];
            _symMain = texts[3];
            _nameDemo = texts[5];
            _symDemo = texts[6];
            _row1GO = RowContainer(_nameMain);
            _row2GO = RowContainer(_nameDemo);

            _cardTitle.Set("MAP");
            _cardDesc.Set(CardDescription);

            // Row 1: the main story map.
            _nameMain.Set("TRASHLANDS");
            _symMain.Set("\u00B7");
            _descMain.Set("The Flipping is hard Full Game map");
            EnableWrap(_descMain);

            // Row 2: the demo map. The clone inherits the game's state for
            // this (Coming-Soon) row, so make sure the container is active
            // before writing into it.
            ActivateRow2();
            _nameDemo.Set("THE TRASHLANDS (DEMO)");
            _symDemo.Set("\u00B7");
            _descDemo.Set("The Flipping is hard Demo map");
            EnableWrap(_descDemo);

            // Title (top band) stays at its native x=183. The bottom band
            // keeps the native "· description" arrangement: bullet dot at
            // x=17, description right after it at x=38, both locked to the
            // SAME fixed text size (auto-sizing off).
            SetSlotPos(_nameMain, 183f, 62f);
            SetSlotPos(_nameDemo, 183f, 62f);
            SetSlotPos(_symMain, 17f, 12f);
            SetSlotPos(_symDemo, 17f, 12f);
            NormalizeDescriptions();

            // THE OVERLAP FIX (v0.5.4). In the native card the two visible
            // rows live at DIFFERENT y-bands: row1 at anchoredY 0 and the
            // lower row at anchoredY -136, split by a "Slider" separator at
            // y=-35. But the "ComingSoon" row - which we repurpose as the
            // DEMO map - is a hidden placeholder stacked ON TOP of row1 at
            // the SAME pos (0,0). Merely activating it makes the two maps'
            // names + descriptions pile on top of each other (the overlap
            // that kept getting rejected). So park the DEMO row in the lower
            // (-136) slot and hide the native "InfoHard" row that currently
            // occupies it. The title underline + row divider are kept, so
            // the two maps read as two clean rows just like the native card.
            SetRowY(_row2GO, Row2AnchoredY);
            HideRow3();

            // The "Coming Soon" badge and the whole third table row are
            // gone for good; AssertCardContent re-asserts this.
            _cardHidden.Clear();
            for (int i = 8; i <= 11; i++)
            {
                HideSlot(texts[i], default(AnyText));
                _cardHidden.Add(texts[i]);
            }
            Plugin.Logger.LogInfo("NativeRow: map card content set (two map options, slots 8-11 hidden, bullets restored, desc size-matched)");

            // The cloned card also inherits the native table's icons
            // (diskette sprites, padlock) and separator lines. Fade them
            // out so only the text lines remain.
            CollectCardIcons();

            // One-shot hierarchy dump of the live card layout.
            DumpCardStructure();
        }

        // Hide a leftover card slot: disable its GameObject (removes it from
        // render + layout). If the slot's GO contains the value slot (or is
        // the value slot itself), disabling would hide the map name too - in
        // that case fall back to emptying the text instead, which is always
        // safe. Idempotent, so it can be re-run from AssertCardContent.
        private static void HideSlot(AnyText slot, AnyText valueSlot)
        {
            UnityEngine.GameObject go = SlotGO(slot);
            UnityEngine.GameObject vgo = valueSlot.Alive() ? SlotGO(valueSlot) : null;
            try
            {
                if (go == null) { slot.Set(""); return; }
                bool sameGo = vgo != null && vgo == go;
                bool containsValue = false;
                if (!sameGo && vgo != null)
                {
                    try { containsValue = vgo.transform.IsChildOf(go.transform); } catch { }
                }
                if (!sameGo && !containsValue)
                {
                    go.SetActive(false);
                    return;
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: hide slot: " + e.Message); }
            // Shared hierarchy with the value slot: just blank the text.
            try { slot.Set(""); } catch { }
        }

        private static UnityEngine.GameObject SlotGO(AnyText a)
        {
            if (!a.Alive()) return null;
            if (a.tmp != null) return a.tmp.gameObject;
            if (a.ugui != null) return a.ugui.gameObject;
            return null;
        }

        // The row container for a slot: the closest ancestor that sits
        // directly inside the card's "Container" column (i.e. the
        // InfoChill / InfoChill(ComingSoon) / InfoHard row GameObject).
        private static GameObject RowContainer(AnyText a)
        {
            var go = SlotGO(a);
            if (go == null) return null;
            Transform cur = go.transform;
            while (cur != null)
            {
                Transform p = cur.parent;
                if (p != null && p.name == "Container") return cur.gameObject;
                cur = p;
            }
            return null;
        }

        private static bool _row2Log;
        // Re-activate the demo row's container. The game's panel refresh
        // deactivates this (Coming-Soon) row as part of its difficulty
        // state sync, which makes the whole row disappear. Idempotent.
        private static void ActivateRow2()
        {
            if (_row2GO == null || ObjectDead(_row2GO)) return;
            try
            {
                if (!_row2GO.activeSelf)
                {
                    _row2GO.SetActive(true);
                    if (!_row2Log)
                    {
                        _row2Log = true;
                        Plugin.Logger.LogInfo("NativeRow: demo row was deactivated by the game -> re-activated");
                    }
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: activate row2: " + e.Message); }
        }

        private const string CardDescription = "Choose the map to start your game on.";

        // Reposition a card text slot. Write-only-on-change (epsilon) so we
        // don't churn the layout system; re-runnable from AssertCardContent
        // in case the game's refresh moves the slot back.
        private static void SetSlotPos(AnyText a, float x, float y)
        {
            try
            {
                var go = SlotGO(a);
                if (go == null) return;
                var rt = GetRT(go.transform);
                if (rt == null) return;
                if (Mathf.Approximately(rt.anchoredPosition.x, x) &&
                    Mathf.Approximately(rt.anchoredPosition.y, y)) return;
                rt.anchoredPosition = new Vector2(x, y);
            }
            catch { }
        }

        // --- 0.5.5: description left-edge + size normalization ---

        // Read a text slot's font size (TMP or legacy UGUI). 0 when absent.
        private static int ReadFS(AnyText a)
        {
            try
            {
                if (a.tmp != null) return Mathf.RoundToInt(a.tmp.fontSize);
                if (a.ugui != null) return a.ugui.fontSize;
            }
            catch { }
            return 0;
        }

        // Set a text slot's font size to a FIXED value. Disables TMP auto-
        // sizing (min = max = value) so long and short strings render at the
        // SAME size. This is what made the longer "Main Story map"
        // description render smaller than the shorter "Demo map" one: with
        // auto-sizing on, the longer text shrinks to fit the box.
        private static void SetFS(AnyText a, int fs)
        {
            try
            {
                if (a.tmp != null)
                {
                    if (a.tmp.enableAutoSizing) a.tmp.enableAutoSizing = false;
                    if (Mathf.Abs(a.tmp.fontSize - fs) > 0.01f ||
                        a.tmp.fontSizeMin != fs || a.tmp.fontSizeMax != fs)
                    {
                        a.tmp.fontSize = fs;
                        a.tmp.fontSizeMin = fs;
                        a.tmp.fontSizeMax = fs;
                    }
                }
                if (a.ugui != null && a.ugui.fontSize != fs) a.ugui.fontSize = fs;
            }
            catch { }
        }

        // Ensure a text slot's GameObject is visible again (v0.5.5 briefly
        // hid the bullet dots; a refresh or stale state must not keep them
        // hidden). No-op when already active or absent.
        private static void ShowSlot(AnyText a)
        {
            try
            {
                var go = SlotGO(a);
                if (go != null && !go.activeSelf) go.SetActive(true);
            }
            catch { }
        }

        // Lock BOTH map descriptions to the SAME fixed text size (taken from
        // the demo description, which the user considers the correct size)
        // and re-pin the native "· description" bottom-band arrangement
        // (bullet at x=17, description at x=38). Re-runnable every Sync
        // tick: the game's refresh can re-enable TMP auto-sizing or move
        // the slots back.
        private static void NormalizeDescriptions()
        {
            try
            {
                if (!_descMain.Alive() && !_descDemo.Alive()) return;
                int fs = ReadFS(_descDemo);
                if (fs <= 0) fs = ReadFS(_descMain);
                if (fs <= 0) fs = 20;
                SetFS(_descMain, fs);
                SetFS(_descDemo, fs);
                ShowSlot(_symMain);
                ShowSlot(_symDemo);
                SetSlotPos(_symMain, 17f, 12f);
                SetSlotPos(_symDemo, 17f, 12f);
                SetSlotPos(_descMain, 38f, 12f);
                SetSlotPos(_descDemo, 38f, 12f);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: normalize desc: " + e.Message); }
        }

        // Reposition a whole ROW container (a direct child of the card's
        // "Container"). The native card stacks its two visible rows 136px
        // apart; the Coming-Soon row sits ON TOP of row1 (same anchoredY 0),
        // which is why merely re-activating it makes row1 + row2 overlap.
        // We move our demo row into the lower slot instead. Write-only-on-
        // change; re-runnable from AssertCardContent (the game's refresh may
        // move it back).
        private static void SetRowY(GameObject go, float y)
        {
            try
            {
                if (go == null || ObjectDead(go)) return;
                var rt = GetRT(go.transform);
                if (rt == null) return;
                if (Mathf.Approximately(rt.anchoredPosition.y, y)) return;
                rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, y);
            }
            catch { }
        }

        // Row 3 = the row container that is neither row1 (main) nor row2
        // (demo). Natively this is "InfoHard". We hide it so only the two
        // map options remain.
        private static GameObject FindRow3()
        {
            if (_row2GO == null || ObjectDead(_row2GO)) return null;
            Transform container = _row2GO.transform.parent;
            if (container == null) return null;
            // Prefer the native "InfoHard" row (the lower row we park our
            // DEMO row onto) by name; fall back to any "Info" row we don't
            // own. Never return row1 or row2.
            GameObject fallback = null;
            for (int i = 0; i < container.childCount; i++)
            {
                GameObject ch = container.GetChild(i).gameObject;
                if (ch == _row2GO) continue;
                if (_row1GO != null && ch == _row1GO) continue;
                if (ch.name.IndexOf("Info", 0, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (ch.name.IndexOf("InfoHard", 0, StringComparison.OrdinalIgnoreCase) >= 0) return ch;
                fallback = ch;
            }
            return fallback;
        }

        // Hide row3 (InfoHard "Hard"/Checkpoints) so only the two map rows
        // are shown. Idempotent; re-runnable from AssertCardContent.
        private static void HideRow3()
        {
            try
            {
                if (_row3GO == null) _row3GO = FindRow3();
                if (_row3GO != null && !ObjectDead(_row3GO) && _row3GO.activeSelf)
                    _row3GO.SetActive(false);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: hide row3: " + e.Message); }
        }

        // Enable word wrapping so a long description wraps to a second
        // line inside the 100px-tall row instead of spilling past the
        // card edge. The card's slots are all TMP (verified via the live
        // dump); idempotent, so it can be re-asserted every Sync tick
        // (the game's refresh may reset the flag).
        private static void EnableWrap(AnyText a)
        {
            try
            {
                if (a.tmp != null && !a.tmp.enableWordWrapping) a.tmp.enableWordWrapping = true;
            }
            catch { }
        }

        // The cloned card inherits the native table's icons (the "save"
        // diskette = T_Checkpoint_Atlas_6, T_Padlock) and the table's
        // separator lines (Slider sprites). Fade ALL of them so only the
        // text lines remain - safer than disabling the GameObjects, since
        // it keeps the card layout intact. The card's background
        // (ElementBackground) sprites are left as-is.
        private static void CollectCardIcons()
        {
            _cardIcons.Clear();
            if (_mapCard == null || ObjectDead(_mapCard)) return;
            try { WalkCardIcons(_mapCard.transform, 0); }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: card icons: " + e.Message); }
            Plugin.Logger.LogInfo("NativeRow: card icons faded=" + _cardIcons.Count);
        }

        // One-shot structural dump of the card: full indented hierarchy with
        // each node's active state, rect size, and (for Images) the sprite
        // name. This tells us which containers the text rows live in and
        // where the card's height actually comes from, so the compact layout
        // can target the right nodes.
        private static bool _cardDumped2;
        private static void DumpCardStructure()
        {
            if (_cardDumped2) return;
            _cardDumped2 = true;
            if (_mapCard == null || ObjectDead(_mapCard)) return;
            try { WalkCardStructure(_mapCard.transform, 0); }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: card dump: " + e.Message); }
        }

        private static void WalkCardStructure(Transform t, int depth)
        {
            if (t == null || depth > 12) return;
            string pad = new string(' ', depth * 2);
            string info = "";
            try
            {
                bool act = true;
                try { act = t.gameObject.activeInHierarchy; } catch { }
                info += "act=" + (act ? "Y" : "N");
                RectTransform rt = GetRT(t);
                if (rt != null)
                {
                    try
                    {
                        info += " rect=(" + Mathf.Round(rt.rect.width) + "x" + Mathf.Round(rt.rect.height) + ")"
                            + " anchor=(" + Mathf.Round(rt.anchorMin.x) + "," + Mathf.Round(rt.anchorMin.y) + ")-"
                            + "(" + Mathf.Round(rt.anchorMax.x) + "," + Mathf.Round(rt.anchorMax.y) + ")"
                            + " pivot=(" + Mathf.Round(rt.pivot.x) + "," + Mathf.Round(rt.pivot.y) + ")"
                            + " pos=(" + Mathf.Round(rt.anchoredPosition.x) + "," + Mathf.Round(rt.anchoredPosition.y) + ")";
                    }
                    catch { }
                }
                var img = t.GetComponent<UnityEngine.UI.Image>();
                if (img != null && img.sprite != null) info += " img=\"" + img.sprite.name + "\"";
                var tmp = t.GetComponent<TMPro.TMP_Text>();
                if (tmp != null)
                {
                    try
                    {
                        info += " TMP=\"" + (tmp.text ?? "").Trim() + "\""
                            + " fs=" + tmp.fontSize
                            + " line=" + Mathf.Round(tmp.lineSpacing)
                            + " wrap=" + tmp.enableWordWrapping
                            + " valign=" + tmp.verticalAlignment
                            + " align=" + tmp.alignment;
                    }
                    catch { }
                }
            }
            catch { }
            Plugin.Logger.LogInfo("NativeRow: cardtree " + pad + t.name + " " + info);
            for (int i = 0; i < t.childCount; i++) WalkCardStructure(t.GetChild(i), depth + 1);
        }

        private static void WalkCardIcons(Transform t, int depth)
        {
            if (t == null || depth > 10) return;
            try
            {
                var img = t.GetComponent<UnityEngine.UI.Image>();
                if (img != null && img.sprite != null)
                {
                    string sn = img.sprite.name ?? "";
                    // Keep the card's background (ElementBackground) AND the
                    // "Slider" lines visible - the one under the title is the
                    // card's underline and the one at y=-35 is the divider
                    // BETWEEN the two map rows, so keeping them makes the
                    // card read like the native difficulty card. Fade only the
                    // per-row diskette (T_Checkpoint) / padlock (T_Padlock)
                    // icons, which carry no meaning on a MAP card.
                    bool keep = sn.IndexOf("Slider", StringComparison.OrdinalIgnoreCase) >= 0
                             || sn.IndexOf("ElementBackground", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!keep)
                    {
                        Color c = img.color; c.a = 0f; img.color = c;
                        _cardIcons.Add(img);
                    }
                }
            }
            catch { }
            for (int i = 0; i < t.childCount; i++) WalkCardIcons(t.GetChild(i), depth + 1);
        }

        // Re-assert the card's texts + layout (called from Sync, i.e. within
        // ~1s of any game-side reset and after a map change). The game's
        // panel refresh overwrites the row names with the selected
        // difficulty ("CHILL"), deactivates the Coming-Soon row container,
        // and resets TMP settings - so ALL of the card's text slots, the
        // row-2 container, the hidden slots and the word-wrap flags are
        // re-asserted here. Write-only-on-change so we don't force TMP
        // reflow or layout every second.
        private static void AssertCardContent()
        {
            if (_mapCard == null || ObjectDead(_mapCard)) return;
            try
            {
                SetIfChanged(_cardTitle, "MAP");
                SetIfChanged(_cardDesc, CardDescription);
                SetIfChanged(_nameMain, "TRASHLANDS");
                SetIfChanged(_symMain, "\u00B7");
                SetIfChanged(_descMain, "The Flipping is hard Full Game map");
                SetIfChanged(_nameDemo, "THE TRASHLANDS (DEMO)");
                SetIfChanged(_symDemo, "\u00B7");
                SetIfChanged(_descDemo, "The Flipping is hard Demo map");
                EnableWrap(_descMain);
                EnableWrap(_descDemo);
                SetSlotPos(_nameMain, 183f, 62f);
                SetSlotPos(_nameDemo, 183f, 62f);
                // Re-lock both descriptions to the SAME fixed text size and
                // re-pin the "· description" arrangement (the game's refresh
                // can re-enable TMP auto-sizing or move slots back between
                // ticks).
                NormalizeDescriptions();
                ActivateRow2();
                // Re-park the DEMO row in the lower slot and keep the native
                // "InfoHard" row hidden - the game's refresh can move it back
                // onto row1 (y=0) or restore InfoHard between ticks.
                SetRowY(_row2GO, Row2AnchoredY);
                HideRow3();
                foreach (var h in _cardHidden) HideSlot(h, default(AnyText));
                foreach (var im in _cardIcons)
                {
                    if (im == null) continue;
                    Color c = im.color; c.a = 0f; im.color = c;
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: card content assert: " + e.Message); }
        }

        private static void SetIfChanged(AnyText a, string want)
        {
            if (!a.Alive()) return;
            foreach (var s in a.Values())
            {
                if (s == want) return;
                a.Set(want);
                return;
            }
            // all values were null - write anyway
            a.Set(want);
        }

        // --- 0.4.3 (C): the per-frame "(Story)" label sweep -----------------
        // The native save-slot header, map preview and map button render the
        // catalog's raw DisplayName ("THE TRASHLANDS (STORY) (DEMO)"), which
        // the game only sets on its own refresh. We find them by text content
        // (no class dependency), and while the screen is visible we rewrite
        // any of them that contain "(Story)" (case-insensitive). Per-frame
        // dirty check = zero flicker even when the game re-sets a label.
        internal static void SweepStory()
        {
            if (_screenRoot == null || ObjectDead(_screenRoot.gameObject))
            {
                _screenRoot = null;
                _screenTexts = null;
                return;
            }

            float now = Time.unscaledTime;
            // Rebuild the slot list at most once a second; it only matters
            // that it is fresh enough to catch texts the game (re)creates.
            if (_screenTexts == null || now - _lastSweepRebuild > 1f)
            {
                try { _screenTexts = EnumAllTexts(_screenRoot); } catch { _screenTexts = null; }
                _lastSweepRebuild = now;
                if (_screenTexts == null) return;
            }

            foreach (var a in _screenTexts)
            {
                try
                {
                    foreach (var s in a.Values())
                    {
                        if (s == null) continue;
                        string cleaned = CleanStory(s);
                        if (cleaned == s) continue;
                        string before = s;
                        a.RememberText();
                        a.Set(cleaned);
                        if (now - _lastSweepLog > 5f)
                        {
                            Plugin.Logger.LogInfo("NativeRow: story-sweep \"" + before + "\" -> \"" + cleaned + "\"");
                            _lastSweepLog = now;
                        }
                    }
                }
                catch { }
            }
        }

        // "THE TRASHLANDS (STORY) (DEMO)" -> "THE TRASHLANDS (DEMO)".
        // Removes the (Story) marker in any casing, then tidies the doubled
        // space it leaves behind. No-op when the marker is absent.
        private static string CleanStory(string s)
        {
            try
            {
                string r = System.Text.RegularExpressions.Regex.Replace(s, @"\(\s*Story\s*\)", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (r == s) return s;
                r = System.Text.RegularExpressions.Regex.Replace(r, "  +", " ");
                return r;
            }
            catch { return s; }
        }

        // Walk up from the row to the nearest Canvas: that is the START GAME
        // screen's root, under which the header/preview/button labels live.
        private static Transform FindScreenRoot(Transform row)
        {
            Transform t = row;
            for (int depth = 0; t != null && depth < 12; depth++, t = t.parent)
            {
                try
                {
                    if (((Component)t).GetComponent<UnityEngine.Canvas>() != null) return t;
                }
                catch { }
            }
            return null;
        }

        // Unity-object "dead" check that survives IL2CPP interop (overloaded
        // == treats a destroyed object as null; the plain field check is kept
        // for the never-assigned case).
        private static bool ObjectDead(UnityEngine.Object o)
        {
            try { return o == null; } catch { return true; }
        }

        private struct AnyText
        {
            public TMPro.TMP_Text tmp;
            public UnityEngine.UI.Text ugui;

            public bool Alive()
            {
                return tmp != null || ugui != null;
            }

            public string Kind()
            {
                if (tmp != null && ugui != null) return "TMP+UGUI";
                if (tmp != null) return "TMP";
                return "UGUI";
            }

            public string[] Values()
            {
                var r = new List<string>();
                try { if (tmp != null) r.Add(tmp.text); } catch { }
                try { if (ugui != null) r.Add(ugui.text); } catch { }
                return r.ToArray();
            }

            public void RememberText()
            {
                var tmpLabel = tmp;
                var uiLabel = ugui;
                if (tmpLabel != null)
                    SceneChanges.Remember(tmpLabel, "text", () => tmpLabel.text, value => tmpLabel.text = value);
                if (uiLabel != null)
                    SceneChanges.Remember(uiLabel, "text", () => uiLabel.text, value => uiLabel.text = value);
            }

            public void Set(string v)
            {
                try { if (tmp != null) tmp.text = v; } catch { }
                try { if (ugui != null) ugui.text = v; } catch { }
            }
        }

        private static int RenameTexts(Transform root, string from, string to)
        {
            int n = 0;
            foreach (var a in EnumAllTexts(root))
            {
                try
                {
                    bool match = false;
                    foreach (var s in a.Values())
                        if (s != null && s.Trim().ToUpperInvariant() == from) { match = true; break; }
                    if (!match) continue;
                    a.Set(to);
                    string rb = "?";
                    foreach (var s in a.Values()) { if (s != null) { rb = s; break; } }
                    Plugin.Logger.LogInfo("NativeRow: " + a.Kind() + " \"" + from + "\" -> \"" + to + "\" readback=\"" + rb + "\"");
                    n++;
                }
                catch (Exception e) { Plugin.Logger.LogWarning("NativeRow: rename: " + e.Message); }
            }
            return n;
        }

        private static List<AnyText> EnumAllTexts(Transform root)
        {
            var list = new List<AnyText>();
            if (root == null) return list;
            WalkAllTexts(root, 0, list);
            return list;
        }

        private static void WalkAllTexts(Transform t, int depth, List<AnyText> list)
        {
            if (t == null || depth > 8) return;
            try
            {
                var comp = (Component)t;
                var tmp = comp.GetComponent<TMPro.TMP_Text>();
                var ugui = comp.GetComponent<UnityEngine.UI.Text>();
                if (tmp != null || ugui != null) list.Add(new AnyText { tmp = tmp, ugui = ugui });
            }
            catch { }
            for (int i = 0; i < t.childCount; i++) WalkAllTexts(t.GetChild(i), depth + 1, list);
        }

        private static void DumpTree(Transform root, string tag)
        {
            if (root == null) return;
            DumpWalk(root, 0, tag);
        }

        private static void DumpWalk(Transform t, int depth, string tag)
        {
            if (t == null || depth > 8) return;
            var sb = new System.Text.StringBuilder();
            try
            {
                var comp = (Component)t;
                var tmp = comp.GetComponent<TMPro.TMP_Text>();
                if (tmp != null) { try { sb.Append(" TMP=\"").Append(tmp.text).Append('"'); } catch { sb.Append(" TMP=?"); } }
                var ugui = comp.GetComponent<UnityEngine.UI.Text>();
                if (ugui != null) { try { sb.Append(" UGUI=\"").Append(ugui.text).Append('"'); } catch { sb.Append(" UGUI=?"); } }
                if (comp.GetComponent<TMPro.TMP_Dropdown>() != null) sb.Append(" DROPDOWN");
            }
            catch (Exception e) { sb.Append(" ERR=").Append(e.Message); }
            Plugin.Logger.LogInfo("NativeRow[" + tag + "] " + new string(' ', depth * 2) + t.name + (t.gameObject.activeSelf ? "" : " [INACTIVE]") + sb.ToString());
            for (int i = 0; i < t.childCount; i++) DumpWalk(t.GetChild(i), depth + 1, tag);
        }

        private static int FindIndexByKey(string key)
        {
            if (key == null || _optionKeys == null) return -1;
            for (int i = 0; i < _optionKeys.Count; i++)
                if (_optionKeys[i] == key) return i;
            return -1;
        }

        // --- hierarchy helpers (defensive GetComponent, no unsafe casts) ---

        private static bool HasDropdown(Transform t)
        {
            if (t == null) return false;
            try { return ((Component)t).GetComponent<TMPro.TMP_Dropdown>() != null; } catch { return false; }
        }

        private static TMPro.TMP_Dropdown GetTMPDropdown(Transform t)
        {
            if (t == null) return null;
            try { var d = ((Component)t).GetComponent<TMPro.TMP_Dropdown>(); if (d != null) return d; } catch { }
            for (int i = 0; i < t.childCount; i++)
            {
                var c = t.GetChild(i);
                try { var d = ((Component)c).GetComponent<TMPro.TMP_Dropdown>(); if (d != null) return d; } catch { }
            }
            return null;
        }

        // Strip every component on the clone that can open the game's
        // difficulty description card (StartGameManager.extraInfoPanel via
        // ShowGameInfo). The native DIFFICULTY row's wiring is cloned along
        // with it:
        //   - Buttons on the row outside the dropdown (onClick -> info panel)
        //   - EHS.GameInfoView components, if any sit on the row
        // The dropdown's own button (its root and the template subtree, where
        // the popup item buttons live) is kept intact so the MAP dropdown
        // still opens and its entries are clickable.
        private static void NeutralizeInfoTriggers(Transform root)
        {
            int buttons = 0;
            int views = 0;
            CollectTriggers(root, 0, ref buttons, ref views);
            Plugin.Logger.LogInfo("NativeRow: neutralized difficulty-card triggers on clone (buttons=" + buttons + " infoViews=" + views + ")");
        }

        private static void CollectTriggers(Transform t, int depth, ref int buttons, ref int views)
        {
            if (t == null || depth > 8) return;
            try
            {
                var gv = ((Component)t).GetComponent<EHS.GameInfoView>();
                if (gv != null)
                {
                    try
                    {
                        if (gv.enabled) gv.enabled = false;
                        views++;
                    }
                    catch (Exception e) { Plugin.Logger.LogWarning("NativeRow infoView disable: " + e.Message); }
                }
                var b = ((Component)t).GetComponent<UnityEngine.UI.Button>();
                if (b != null)
                {
                    // Keep the dropdown's own button (root + template subtree).
                    bool keep = false;
                    try { keep = (_dd != null) && ((b.gameObject == _dd.gameObject) || IsDescendant(t, _dd.transform)); } catch { }
                    if (keep) return;
                    try
                    {
                        if (b.enabled) { b.enabled = false; buttons++; }
                        b.onClick.RemoveAllListeners();
                    }
                    catch (Exception e) { Plugin.Logger.LogWarning("NativeRow button neutralize: " + e.Message); }
                }
            }
            catch { }
            for (int i = 0; i < t.childCount; i++) CollectTriggers(t.GetChild(i), depth + 1, ref buttons, ref views);
        }

        // True when maybeChild is root or a descendant of root.
        private static bool IsDescendant(Transform maybeChild, Transform root)
        {
            if (root == null) return false;
            Transform t = maybeChild;
            while (t != null)
            {
                if (t == root) return true;
                t = t.parent;
            }
            return false;
        }

        // Smallest ancestor of the dropdown that also owns a text label
        // (a sibling child) = the row container.
        private static Transform FindRow(Transform start)
        {
            if (start == null) return null;
            Transform t = start.parent;
            for (int depth = 0; t != null && depth < 6; depth++)
            {
                if (FindRowLabel(t).Alive()) return t;
                t = t.parent;
            }
            return null;
        }

        // The row's label = a child text component that is not the dropdown
        // box (TMP_Text and/or UGUI Text). Returns an AnyText (Alive() is true
        // when a component was found).
        private static AnyText FindRowLabel(Transform rowT)
        {
            var r = default(AnyText);
            if (rowT == null) return r;
            for (int i = 0; i < rowT.childCount; i++)
            {
                var c = rowT.GetChild(i);
                if (HasDropdown(c)) continue;
                try
                {
                    var comp = (Component)c;
                    var tmp = comp.GetComponent<TMPro.TMP_Text>();
                    var ugui = comp.GetComponent<UnityEngine.UI.Text>();
                    if (tmp != null || ugui != null) return new AnyText { tmp = tmp, ugui = ugui };
                }
                catch { }
            }
            return r;
        }

        // Insert the clone directly below the native DIFFICULTY row (inside the
        // GAME SETTINGS section). Two strategies:
        //   1. A VerticalLayoutGroup owns the column -> parent the clone there
        //      and SetSiblingIndex right after the DIFFICULTY row, then force a
        //      layout rebuild so the shift happens immediately.
        //   2. No layout group -> hand-place the clone just below the row and
        //      shift every sibling that was below the row down by
        //      (row height + gap). Original positions are captured on first
        //      sight so repeated calls don't accumulate drift.
        // Idempotent: safe to call every tick.
        private static void Relocate(Transform rowOrig, Transform cloneT)
        {
            if (rowOrig == null || cloneT == null) return;
            try
            {
                Transform parent = FindColumnParent(rowOrig, _startBtn);
                if (parent == null) parent = rowOrig.parent;
                if (parent == null) return;

                // --- strategy 1: VerticalLayoutGroup ---
                var vlg = FindLayoutRoot(rowOrig, parent);
                if (vlg != null && rowOrig.parent == vlg.transform)
                {
                    Transform layoutRoot = vlg.transform;
                    cloneT.SetParent(layoutRoot, true);
                    cloneT.SetSiblingIndex(SiblingIndex(rowOrig, layoutRoot) + 1);
                    var rt = GetRT(layoutRoot);
                    if (rt != null)
                    {
                        try { UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(rt); } catch { }
                    }
                    LogRelocate("layout");
                    return;
                }

                // --- strategy 2: hand placement ---
                RectTransform rowRt = GetRT(rowOrig);
                RectTransform cloneRt = GetRT(cloneT);
                if (rowRt == null || cloneRt == null) return;
                cloneT.SetParent(parent, true);
                float rowH = cloneRt.rect.height > 0f ? cloneRt.rect.height : rowRt.rect.height;
                Vector3 rowBottom = rowRt.TransformPoint(new Vector3(0f, -rowRt.rect.height * 0.5f, 0f));

                // Measure the game's own spacing below the row (first call only).
                if (_naturalGap <= 0f)
                {
                    float nearestTop = float.MaxValue;
                    for (int i = 0; i < parent.childCount; i++)
                    {
                        var c = parent.GetChild(i);
                        if (c == rowOrig || c == cloneT) continue;
                        var cr = GetRT(c);
                        if (cr == null) continue;
                        Vector3 cTop = cr.TransformPoint(new Vector3(0f, cr.rect.height * 0.5f, 0f));
                        if (cTop.y > rowBottom.y && cTop.y < nearestTop) nearestTop = cTop.y;
                    }
                    if (nearestTop < float.MaxValue && nearestTop - rowBottom.y > 0f)
                        _naturalGap = nearestTop - rowBottom.y;
                }
                float gap = _naturalGap > 0f ? _naturalGap : 10f;
                float shift = rowH + gap;

                cloneRt.position = new Vector3(rowBottom.x, rowBottom.y - rowH * 0.5f - gap, rowBottom.z);

                for (int i = 0; i < parent.childCount; i++)
                {
                    var c = parent.GetChild(i);
                    if (c == rowOrig || c == cloneT) continue;
                    var cr = GetRT(c);
                    if (cr == null) continue;
                    Vector3 cBot = cr.TransformPoint(new Vector3(0f, -cr.rect.height * 0.5f, 0f));
                    if (cBot.y >= rowBottom.y - 0.5f) continue; // not below the row
                    ShiftEntry entry = default;
                    bool have = false;
                    for (int k = 0; k < _shifts.Count; k++)
                    {
                        if (_shifts[k].t == c) { entry = _shifts[k]; have = true; break; }
                    }
                    if (!have)
                    {
                        entry.t = c;
                        entry.orig = cr.position;
                        _shifts.Add(entry);
                    }
                    SceneChanges.RememberTransform(cr);
                    cr.position = new Vector3(entry.orig.x, entry.orig.y - shift, entry.orig.z);
                }
                LogRelocate("manual");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("NativeRow.Relocate: " + e.Message);
            }
        }

        // Nearest common ancestor of the row and the START button (the column).
        private static Transform FindColumnParent(Transform from, Transform stop)
        {
            if (from == null) return null;
            if (stop != null)
            {
                Transform t = from.parent;
                for (int depth = 0; t != null && depth < 12; depth++)
                {
                    if (IsAncestor(t, stop)) return t;
                    t = t.parent;
                }
            }
            return from.parent;
        }

        private static bool IsAncestor(Transform maybeRoot, Transform target)
        {
            Transform t = target;
            while (t != null)
            {
                if (t == maybeRoot) return true;
                t = t.parent;
            }
            return false;
        }

        // Nearest ancestor of the row (up to columnParent) with a VerticalLayoutGroup.
        private static UnityEngine.UI.VerticalLayoutGroup FindLayoutRoot(Transform rowOrig, Transform columnParent)
        {
            Transform t = rowOrig.parent;
            for (int depth = 0; t != null && depth < 12; depth++)
            {
                var vlg = GetVLG(t);
                if (vlg != null) return vlg;
                if (t == columnParent) break;
                t = t.parent;
            }
            return null;
        }

        private static UnityEngine.UI.VerticalLayoutGroup GetVLG(Transform t)
        {
            if (t == null) return null;
            try { return ((Component)t).GetComponent<UnityEngine.UI.VerticalLayoutGroup>(); } catch { return null; }
        }

        private static int SiblingIndex(Transform child, Transform parent)
        {
            if (child == null || parent == null) return 0;
            for (int i = 0; i < parent.childCount; i++)
                if (parent.GetChild(i) == child) return i;
            return parent.childCount;
        }

        private static RectTransform GetRT(Transform t)
        {
            if (t == null) return null;
            RectTransform rt = t as RectTransform;
            if (rt != null) return rt;
            try { rt = ((Component)t).GetComponent<RectTransform>(); } catch { }
            return rt;
        }

        private static void LogRelocate(string mode)
        {
            if (_relLogged) return;
            _relLogged = true;
            Plugin.Logger.LogInfo("NativeRow: relocated via " + mode +
                " shifted=" + _shifts.Count +
                " gap=" + (_naturalGap > 0f ? _naturalGap.ToString("F0") : "10(default)"));
        }

        // One-time structural dump of the settings column so placement can be
        // debugged from the log alone (child names, rects, layout components).
        private static bool _dumpedColumn;
        private static void DumpColumn(Transform column)
        {
            if (column == null || _dumpedColumn) return;
            _dumpedColumn = true;
            try
            {
                var rt = GetRT(column);
                var comps = new System.Text.StringBuilder();
                try { if (GetVLG(column) != null) comps.Append(" VerticalLayoutGroup"); } catch { }
                try { if (((Component)column).GetComponent<UnityEngine.UI.HorizontalLayoutGroup>() != null) comps.Append(" HorizontalLayoutGroup"); } catch { }
                try { if (((Component)column).GetComponent<UnityEngine.UI.GridLayoutGroup>() != null) comps.Append(" GridLayoutGroup"); } catch { }
                try { if (((Component)column).GetComponent<UnityEngine.UI.ContentSizeFitter>() != null) comps.Append(" ContentSizeFitter"); } catch { }
                try { if (((Component)column).GetComponent<UnityEngine.UI.LayoutRebuilder>() != null) comps.Append(" LayoutRebuilder"); } catch { }
                Plugin.Logger.LogInfo("NativeRow[col] " + column.name +
                    (rt != null ? " rect=" + rt.rect : "") + comps.ToString());
                for (int i = 0; i < column.childCount; i++)
                {
                    var c = column.GetChild(i);
                    var crt = GetRT(c);
                    var cc = new System.Text.StringBuilder();
                    try { if (GetVLG(c) != null) cc.Append(" VLG"); } catch { }
                    try { if (((Component)c).GetComponent<UnityEngine.UI.HorizontalLayoutGroup>() != null) cc.Append(" HLG"); } catch { }
                    try { if (((Component)c).GetComponent<UnityEngine.UI.LayoutElement>() != null) cc.Append(" LayoutElement"); } catch { }
                    try { if (((Component)c).GetComponent<TMPro.TMP_Dropdown>() != null) cc.Append(" DROPDOWN"); } catch { }
                    var lab = FindRowLabel(c);
                    if (lab.Alive())
                    {
                        foreach (var s in lab.Values()) { if (s != null) { cc.Append(" TEXT=\"").Append(s).Append('"'); break; } }
                    }
                    Plugin.Logger.LogInfo("NativeRow[col]   [" + i + "] " + c.name +
                        (c.gameObject.activeSelf ? "" : " [INACTIVE]") +
                        (crt != null ? " rect=" + crt.rect : "") + cc.ToString());
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("NativeRow[col] dump: " + e.Message);
            }
        }
    }

    // --- map catalog access ---

    internal struct MapRow
    {
        internal string Key;
        internal string Label;
    }

    internal static class Maps
    {
        private static MapCatalog _catalog;
        private static BootstrapGlobal _bg;
        private static List<MapRow> _rows;
        private static MapCatalog _rowsCatalog;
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

        internal static List<MapRow> GetAll(MapCatalog cat)
        {
            if (cat == null) return new List<MapRow>();
            if (_rows != null && ReferenceEquals(_rowsCatalog, cat)) return _rows;

            var rows = new List<MapRow>();
            try
            {
                foreach (var kv in cat.mapsByPrimaryKey)
                {
                    if (kv.Key == null) continue;
                    // "OfficialMap_Empty" is a catalog placeholder, not a map
                    // you can actually play - keep it out of the drop-down.
                    if (kv.Key.IndexOf("empty", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    MapSo m = null;
                    try { m = kv.Value; } catch { }
                    if (m == null) continue;

                    string label = Safe(() => m.DisplayName);
                    if (string.IsNullOrEmpty(label)) label = Safe(() => m.displayName);
                    if (string.IsNullOrEmpty(label)) label = kv.Key;
                    label = CleanLabel(label);

                    rows.Add(new MapRow { Key = kv.Key, Label = label });
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("map list: " + e.Message);
            }

            // The requirement is "full game first, demo second". A plain
            // alphabetical sort over the catalog labels gets this wrong (the
            // demo label sorts before the full map's), so order by demo rank
            // first and only break ties alphabetically.
            rows.Sort((a, b) =>
            {
                int d = DemoRank(a) - DemoRank(b);
                if (d != 0) return d;
                return string.CompareOrdinal(a.Label, b.Label);
            });
            // One-time dump of the actual rows so label/order questions are
            // self-diagnosing in future versions.
            for (int i = 0; i < rows.Count; i++)
            {
                Plugin.Logger.LogInfo("NativeRow: row " + i + ": \"" +
                    rows[i].Label + "\" (" + rows[i].Key + ")");
            }
            _rowsCatalog = cat;
            _rows = rows;
            return rows;
        }

        private static string Safe(Func<string> f)
        {
            try { return f(); } catch { return null; }
        }

        // Demo maps (key or label contains "demo", case-insensitive) always
        // rank after non-demo maps, regardless of the catalog labels.
        private static int DemoRank(MapRow r)
        {
            bool demo =
                (r.Key != null && r.Key.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0) ||
                (r.Label != null && r.Label.IndexOf("demo", StringComparison.OrdinalIgnoreCase) >= 0);
            return demo ? 1 : 0;
        }

        // The catalog names carry a "(Story)" token that makes the dropdown
        // text cramped and hard to read (e.g. "THE TRASHLANDS (STORY) (DEMO)").
        // Drop any parenthesized group whose trimmed contents are exactly
        // "story" (case-insensitive) and tidy the resulting spacing. Everything
        // else - including "(Demo)" - is left untouched.
        private static string CleanLabel(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            int n = s.Length;
            while (i < n)
            {
                char c = s[i];
                if (c == '(')
                {
                    int close = s.IndexOf(')', i + 1);
                    if (close > i)
                    {
                        string inner = s.Substring(i + 1, close - i - 1).Trim();
                        if (inner.Equals("story", StringComparison.OrdinalIgnoreCase))
                        {
                            i = close + 1; // skip the whole "(story)"
                            continue;
                        }
                    }
                }
                sb.Append(c);
                i++;
            }
            string r = sb.ToString();
            while (r.Contains("  ")) r = r.Replace("  ", " ");
            return r.Trim();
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
                SceneChanges.Remember(box, "center", () => box.center, value => box.center = value);
                SceneChanges.Remember(box, "size", () => box.size, value => box.size = value);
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
                SceneChanges.Remember(sph, "center", () => sph.center, value => sph.center = value);
                SceneChanges.Remember(sph, "radius", () => sph.radius, value => sph.radius = value);
                sph.center = t.InverseTransformPoint(target.center);
                sph.radius = r / Mathf.Max(1e-5f, t.lossyScale.x);
                return true;
            }
            UnityEngine.CapsuleCollider cap = c as UnityEngine.CapsuleCollider;
            if (cap != null)
            {
                float r = Mathf.Min(target.extents.x,
                            Mathf.Min(target.extents.y, target.extents.z));
                SceneChanges.Remember(cap, "center", () => cap.center, value => cap.center = value);
                SceneChanges.Remember(cap, "radius", () => cap.radius, value => cap.radius = value);
                SceneChanges.Remember(cap, "height", () => cap.height, value => cap.height = value);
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
            SceneChanges.RememberTransform(t);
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

        // Find and activate the Endcake celebration objects (FireworkDirector,
        // CakeDirector). Called from
        // GameDudeFix._hookCompleted (already gated to the star challenge).
        // Fully try/catch'd: a failure just logs.
        internal static void Activate()
        {
            try
            {
                if (!DemoGate.DemoSelected()) return;

                MonoBehaviour checker = null;
                try { checker = DemoGate.GetDemoChecker(); } catch { }
                if (checker == null) return; // menus - nothing to do

                // v1.1.0 rev13: one-shot run-end verification summary
                // (log only, no game-state change). Fires here because
                // Activate is the single funnel both run-end triggers
                // pass through (cake reach in Poll, star completion in
                // GameDudeFix's hook), once per scene. TotalFix self-
                // gates (demo config + _summaryLogged latch + discovery
                // state), so a call on the wrong scene is a no-op.
                try { TotalFix.LogRunEndSummary(); } catch { }

                if (_done)
                {
                    if (ReferenceEquals(_sceneRef, checker)) return; // already fired this scene
                    _done = false; // scene changed (new checker instance) - re-arm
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
                        SceneChanges.SetActive(go, true);
                        ok = true;
                    }
                    catch { }
                    if (ok) okCount++;
                    Plugin.Logger.LogInfo("EndCake: " + (ok ? "activated" : "FAILED to activate") +
                        " \"" + name + "\"" + (was ? " (was already active)" : ""));
                }
                _done = true;
                _sceneRef = checker;
                Plugin.Logger.LogInfo("EndCake: " + okCount + "/" + fw.Count +
                    " celebration director(s) activated");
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
        private static bool _noSigLogged;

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
        private static bool _noLocalPropLogged;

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
                if (ReferenceEquals(_attemptedFor, checker)) return; // already attempted this scene

                // rev12: ONE self-explaining line per scene instance,
                // then silence until "reached" or a failure. (The rev10
                // 1 Hz "waiting" line fired every second forever -
                // haveLocal is true on any map, so the old condition
                // never went quiet.)
                if (!ReferenceEquals(_armedLoggedFor, checker))
                {
                    _armedLoggedFor = checker;
                    try { Plugin.Logger.LogInfo("EndCake: armed (waiting for the local player to reach the cake)"); } catch { }
                }

                // rev11: PRIMARY - the local player's own position inside
                // the (1.8x expanded) captured win volume. SECONDARY -
                // the rev10 entry scan on playersInside. Either one opens
                // the gate; any failure keeps it closed.
                bool haveLocal = LocalPlayerPos(out Vector3 lpPos);

                if (haveLocal &&
                    new Bounds(CakeFix.WinCenter, CakeFix.WinSize * 1.8f).Contains(lpPos))
                {
                    _attemptedFor = checker;
                    try { Plugin.Logger.LogInfo("EndCake: reached (local player at cake, pos=" + lpPos + ")"); } catch { }
                    Activate();
                    return;
                }
                if (AnyLocalInside(checker))
                {
                    _attemptedFor = checker;
                    try { Plugin.Logger.LogInfo("EndCake: reached (playersInside entry is local)"); } catch { }
                    Activate();
                    return;
                }

                // Diagnostic only (1 Hz): a stuck gate self-explains in
                // the next run's log. Never fires the celebration.
                ResolveIsLocal();
                ResolveLocalPlayer();
                if (_isLocal == null && !_noSigLogged)
                {
                    _noSigLogged = true;
                    try { Plugin.Logger.LogInfo("EndCake: IsLocalPlayer not found on EHS.PlayerRef at runtime - entry signal disabled"); } catch { }
                }
                if (_localPlayerProp == null && !_noLocalPropLogged)
                {
                    _noLocalPropLogged = true;
                    try { Plugin.Logger.LogInfo("EndCake: LocalPlayer property not found on EHS.PlayerRef at runtime - position signal disabled"); } catch { }
                }
                return;                            // player not at the cake yet - stay quiet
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
    // Gate: DemoGate.DemoSelected() (config key contains "demo"). On the story map
    // the gate is closed; Tick() and Frame() each do one cheap check and
    // return.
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
        private static UnityEngine.Events.UnityAction<EHS.Interactables.NpcChallengeController> _hookStarted;
        private static UnityEngine.Events.UnityAction<EHS.Interactables.NpcChallengeController, double, bool> _hookCompleted;
        private static UnityEngine.Events.UnityAction<EHS.Interactables.NpcChallengeController, EHS.Interactables.NpcChallengeEndReason> _hookCanceled;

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

        internal static void Tick()
        {
            try
            {
                if (!DemoGate.DemoSelected())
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
                        SceneChanges.RememberTransform(_held);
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

                SceneChanges.RememberTransform(_held);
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
                        SceneChanges.RememberTransform(st);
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
                SceneChanges.RememberTransform(bestT);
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
                    SceneChanges.RememberTransform(wgo.transform);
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
                    try { SceneChanges.RememberTransform(st); st.position = starPos; } catch { }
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
                SceneChanges.RememberTransform(wgo.transform);
                wgo.transform.position = wgo.transform.position + delta;
                Transform st = null;
                try { st = _starCtrl.WinObjectTransform; } catch { }
                if (st != null)
                {
                    try { SceneChanges.RememberTransform(st); st.position = starPos; } catch { }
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
        internal static void DetachManagerHooks()
        {
            if (_hookNm != null)
            {
                try
                {
                    if (_hookStarted != null) _hookNm.remove_ChallengeStarted(_hookStarted);
                }
                finally
                {
                    try
                    {
                        if (_hookCompleted != null) _hookNm.remove_ChallengeCompleted(_hookCompleted);
                    }
                    finally
                    {
                        if (_hookCanceled != null) _hookNm.remove_ChallengeCanceled(_hookCanceled);
                    }
                }
            }
            _hookStarted = null;
            _hookCompleted = null;
            _hookCanceled = null;
            _hookNm = null;
        }

        private static void AttachManagerHooks(EHS.Interactables.NpcChallengeManager nm)
        {
            try
            {
                if (_hookNm == nm) return;
                DetachManagerHooks();
                _hookNm = nm;

                System.Action<EHS.Interactables.NpcChallengeController> started = c =>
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
                System.Action<EHS.Interactables.NpcChallengeController, double, bool> completed = (c, time, flag) =>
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
                System.Action<EHS.Interactables.NpcChallengeController, EHS.Interactables.NpcChallengeEndReason> canceled = (c, reason) =>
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

                _hookStarted = started;
                nm.add_ChallengeStarted(_hookStarted);
                _hookCompleted = completed;
                nm.add_ChallengeCompleted(_hookCompleted);
                _hookCanceled = canceled;
                nm.add_ChallengeCanceled(_hookCanceled);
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
                    SceneChanges.RememberTransform(zt);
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
                SceneChanges.RememberTransform(t);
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
                    var body = rb[i];
                    SceneChanges.Remember(body, "velocity", () => body.velocity, value => body.velocity = value);
                    SceneChanges.Remember(body, "angularVelocity", () => body.angularVelocity, value => body.angularVelocity = value);
                    SceneChanges.Remember(body, "isKinematic", () => body.isKinematic, value => body.isKinematic = value);
                    body.isKinematic = true;
                    body.velocity = UnityEngine.Vector3.zero;
                    body.angularVelocity = UnityEngine.Vector3.zero;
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
            try { gate = DemoGate.DemoSelected(); } catch { }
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

        internal static void Release()
        {
            if (!_setByUs) return;
            var manager = GetManager();
            if (manager != null) manager.SetBlockedByStreamerEffects(false);
            _setByUs = false;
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
        private const int TargetCoins = 10;
        private const int TargetChallenges = 5;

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
                try { demo = DemoGate.DemoSelected(); } catch { }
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

        // The config-selected map must be the demo one. The managers are
        // scene objects, so they only exist once a map scene is loaded;
        // on the story map the config check above is already false, so
        // its managers are never reached. v1.1.0: shared with the other
        // modules via DemoGate.
        private static bool GateOpen()
        {
            bool open = false;
            try { open = DemoGate.DemoSelected(); } catch { }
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
            try
            {
                var manager = _coins;
                SceneChanges.Remember(manager, "collectibleCoins", () => manager.collectibleCoins,
                    value => manager.collectibleCoins = value);
                manager.collectibleCoins = keep;
            }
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
                try { SceneChanges.SetActive(c.gameObject, false); } catch { }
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
            try
            {
                var manager = _chall;
                SceneChanges.Remember(manager, "challenges", () => manager.challenges,
                    value => manager.challenges = value);
                manager.challenges = keep;
            }
            catch (Exception e) { Warn("challenge assign: " + e.Message); return false; }
            Plugin.Logger.LogInfo("Counters: challenge trim applied (nearest " + TargetChallenges + " boxes"
                + (starForced ? ", star forced in" : "") + gap + "): kept [" + kept + "] trimmed [" + trimmed + "]");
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
                try { SceneChanges.SetActive(c.gameObject, false); } catch { }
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

        internal static void RefreshNativeHud()
        {
            if (_coins != null)
                _coins.collectibleCoinsCanvasController?.UpdateCoinText(_coins.CoinsCollected, _coins.TotalCoins);
            if (_chall != null)
                _chall.challengesCanvasController?.UpdateChallengeText(_chall.CompletedChallengesThisRun, _chall.TotalChallenges);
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
                            coinTotal = total;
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
                if (!DemoGate.DemoSelected()) return;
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

}
