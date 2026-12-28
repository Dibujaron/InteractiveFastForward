using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using HarmonyLib;
using InteractiveFastForward.Patches;
using Model;
using UI;
using UI.Map;
using UI.Windows;
using UnityEngine;
using UnityEngine.UI;

namespace InteractiveFastForward.Ui
{
    /// <summary>
    /// Owns everything shown during fast forward: the full-screen map (below all game UI) and the status card (above it).
    /// The 3D camera is off while the map covers the screen, so fast forward runs as fast as under the stock gray screen.
    ///
    /// Transitions are staged so their hitches happen out of sight:
    ///   Start: a solid cover with a spinner fades in, then the 3D camera turns off and the map is built behind the cover.
    ///          After a few clean frames the cover dissolves to reveal the map.
    ///   End:   the 3D camera turns back on underneath the still-opaque map. Once frames settle (or after a short cap),
    ///          the map fades away.
    /// Fade steps are capped per frame, so a long frame pauses a fade instead of skipping it.
    /// </summary>
    internal class Overlay : MonoBehaviour
    {
        private const float FadeSeconds = 0.3f;
        private const float CoverInSeconds = 0.18f;
        private const float RevealSeconds = 0.35f;
        private const float MaxFadeStep = 1f / 30f;   // seconds of fade progress allowed per frame
        private const int WarmFrames = 3;             // frames rendered into the map texture before revealing it
        private const float SettleFrameSeconds = 1f / 25f;
        private const int SettleFramesNeeded = 3;
        private const float SettleMaxSeconds = 1f;

        private enum Phase
        {
            Idle,
            CoverIn,    // cover + spinner fading in over the 3D view
            Preparing,  // camera off; building the map behind the cover
            Revealing,  // cover dissolving to show the map
            Live,
            Settling,   // FF over; 3D camera back on under the opaque map, waiting for smooth frames
            FadingOut
        }

        /// <summary>
        /// The game drops a loco from its waypoint list for a moment while it moves between waypoints. Keep showing it (and
        /// framing it) this long after it was last listed, so the map doesn't reframe and the card rows don't blink.
        /// </summary>
        private const float LingerSeconds = 6f;

        /// <summary>The game's FastForwardSession.StopSecondsBeforeArrival.</summary>
        private const float ArrivalSeconds = 3f;

        private static readonly AccessTools.FieldRef<FastForwardSession, List<BaseLocomotive>> WaypointLocos =
            AccessTools.FieldRefAccess<FastForwardSession, List<BaseLocomotive>>("_waypointLocomotives");

        private static Overlay _instance;

        private FastForwardSession _session;
        private Canvas _mapCanvas;
        private CanvasGroup _mapGroup;
        private MapSurface _surface;
        private Canvas _hudCanvas;
        private CanvasScaler _hudScaler;
        private CanvasGroup _hudGroup;
        private Hud _hud;

        private Image _cover;
        private CanvasGroup _spinnerGroup;
        private RectTransform _spinnerArc;

        private Phase _phase = Phase.Idle;
        private float _mapAlpha, _coverAlpha, _spinnerAlpha, _hudAlpha;
        private int _phaseFrames;
        private float _phaseStart;
        private int _smoothFrames;
        private Camera _mainCamera;
        private GameObject _backdrop;
        private bool _reopenMapWindow;
        private readonly List<BaseLocomotive> _shown = new List<BaseLocomotive>();
        private readonly Dictionary<BaseLocomotive, float> _lastListed = new Dictionary<BaseLocomotive, float>();

        public static bool IsActive => _instance != null && _instance._session != null;

        // ---- Public entry points (called from patches) ----

        public static void Begin(FastForwardSession session)
        {
            try
            {
                Ensure()._Begin(session);
            }
            catch (Exception ex)
            {
                Loader.LogError($"Begin failed: {ex}");
            }
        }

        public static void End()
        {
            try
            {
                if (_instance != null) _instance._End();
            }
            catch (Exception ex)
            {
                Loader.LogError($"End failed: {ex}");
            }
        }

        /// <summary>
        /// Follow a loco on the map (from the Engine Roster's follow button). Returns false when the overlay isn't up, so
        /// the caller lets the game handle it as usual.
        /// </summary>
        public static bool Follow(BaseLocomotive loco)
        {
            if (!IsActive || loco == null || _instance._surface == null) return false;
            try
            {
                _instance._surface.SetMode(ViewMode.FollowOne, loco);
                return true;
            }
            catch (Exception ex)
            {
                Loader.LogError($"Follow failed: {ex}");
                return false;
            }
        }

        public static void Shutdown()
        {
            if (_instance == null) return;
            IconSmoother.End();
            _instance.RestoreMainCamera();
            _instance._surface?.Release();
            Destroy(_instance.gameObject);
            _instance = null;
        }

        // ---- Lifecycle ----

        private static Overlay Ensure()
        {
            if (_instance != null) return _instance;
            GameObject go = new GameObject("InteractiveFastForward");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<Overlay>();
            _instance.Build();
            return _instance;
        }

        private void Build()
        {
            // Map: full screen, below every game canvas.
            GameObject mapGo = new GameObject("MapCanvas", typeof(RectTransform));
            mapGo.transform.SetParent(transform, false);
            _mapCanvas = mapGo.AddComponent<Canvas>();
            _mapCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _mapCanvas.sortingOrder = -1000;
            mapGo.AddComponent<GraphicRaycaster>();
            _mapGroup = mapGo.AddComponent<CanvasGroup>();
            RectTransform imageRt = Theme.Rect("Map", mapGo.transform);
            imageRt.anchorMin = Vector2.zero;
            imageRt.anchorMax = Vector2.one;
            imageRt.offsetMin = imageRt.offsetMax = Vector2.zero;
            RawImage image = imageRt.gameObject.AddComponent<RawImage>();
            _surface = imageRt.gameObject.AddComponent<MapSurface>();
            _surface.Init(image);
            _surface.Locos = () => _shown;

            // Cover: solid map-colored layer above the map image, hides the map until it is built.
            RectTransform coverRt = Theme.Rect("Cover", mapGo.transform);
            coverRt.anchorMin = Vector2.zero;
            coverRt.anchorMax = Vector2.one;
            coverRt.offsetMin = coverRt.offsetMax = Vector2.zero;
            _cover = Theme.Background(coverRt.gameObject, Theme.MapBackdrop);

            BuildSpinner(mapGo.transform);
            mapGo.SetActive(false);

            // Status card: above game UI, at the game's UI scale.
            GameObject hudGo = new GameObject("HudCanvas", typeof(RectTransform));
            hudGo.transform.SetParent(transform, false);
            _hudCanvas = hudGo.AddComponent<Canvas>();
            _hudCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _hudCanvas.sortingOrder = 600;
            _hudScaler = hudGo.AddComponent<CanvasScaler>();
            _hudScaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            hudGo.AddComponent<GraphicRaycaster>();
            _hudGroup = hudGo.AddComponent<CanvasGroup>();
            _hud = new Hud(hudGo.transform)
            {
                StopRequested = () => _session?.Stop(),
                FollowAllRequested = () => _surface.SetMode(_surface.Mode == ViewMode.FollowAll ? ViewMode.Free : ViewMode.FollowAll),
                FollowRequested = OnFollowRequested
            };
            hudGo.SetActive(false);
        }

        /// <summary>Centered rounded tile with a rotating accent arc.</summary>
        private void BuildSpinner(Transform parent)
        {
            RectTransform pill = Theme.Rect("Spinner", parent);
            pill.anchorMin = pill.anchorMax = new Vector2(0.5f, 0.5f);
            pill.pivot = new Vector2(0.5f, 0.5f);
            _spinnerGroup = pill.gameObject.AddComponent<CanvasGroup>();
            _spinnerGroup.blocksRaycasts = false;
            Theme.Background(pill.gameObject, Theme.Panel, Theme.Rounded);
            HorizontalLayoutGroup h = pill.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(13, 13, 13, 13);
            h.spacing = 10f;
            h.childAlignment = TextAnchor.MiddleLeft;
            h.childControlWidth = h.childControlHeight = true;
            h.childForceExpandWidth = h.childForceExpandHeight = false;
            ContentSizeFitter fit = pill.gameObject.AddComponent<ContentSizeFitter>();
            fit.horizontalFit = fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            RectTransform slot = Theme.Rect("Slot", pill);
            LayoutElement le = slot.gameObject.AddComponent<LayoutElement>();
            le.preferredWidth = le.minWidth = 28f;
            le.preferredHeight = le.minHeight = 28f;
            _spinnerArc = Theme.Rect("Arc", slot);
            _spinnerArc.anchorMin = Vector2.zero;
            _spinnerArc.anchorMax = Vector2.one;
            _spinnerArc.offsetMin = _spinnerArc.offsetMax = Vector2.zero;
            Image arc = _spinnerArc.gameObject.AddComponent<Image>();
            arc.sprite = Icons.Arc;
            arc.color = Theme.Accent;
            arc.raycastTarget = false;
        }

        private void SetPhase(Phase phase)
        {
            _phase = phase;
            _phaseFrames = 0;
            _phaseStart = Time.unscaledTime;
            _smoothFrames = 0;
        }

        private void _Begin(FastForwardSession session)
        {
            _session = session;
            _shown.Clear();
            _lastListed.Clear();
            UpdateShownLocos();
            IconSmoother.Begin();
            _hud.Reset();
            _hudScaler.scaleFactor = CanvasScale;
            _hudCanvas.gameObject.SetActive(true);

            MapWindow window = FindMapWindow(out Window chrome);
            if (chrome != null && chrome.IsShown)
            {
                _reopenMapWindow = true;
                chrome.CloseWindow();
            }

            _surface.BeginRun(); // the camera's spot now, while it is still on; the loco to frame is chosen once from it
            _surface.SetMode(ViewMode.FollowAll);

            _spinnerGroup.transform.localScale = Vector3.one * CanvasScale;
            _mapCanvas.gameObject.SetActive(true);
            if (_surface.IsAcquired)
            {
                // Restarted while the previous session was still fading out: the map is ready, just bring it back.
                SetPhase(Phase.Live);
            }
            else
            {
                _coverAlpha = 1f;
                _spinnerAlpha = 1f;
                SetPhase(Phase.CoverIn);
            }
        }

        private void _End()
        {
            if (_session == null) return;
            BaseLocomotive arrived = ArrivedLoco();
            _session = null;
            IconSmoother.End();
            RestoreMainCamera(); // 3D warms up underneath the still-opaque map
            if (arrived != null) ShowInWorld(arrived);
            SetPhase(_mapAlpha > 0f ? Phase.Settling : Phase.FadingOut);
        }

        /// <summary>
        /// The loco whose arrival at its last waypoint ended this fast forward, or null when something else did (Esc, a
        /// notice, a deadlock). The game stops within <see cref="ArrivalSeconds"/> of an arrival, or when no loco has a
        /// waypoint left; a loco with more stops in Waypoint Queue hasn't finished.
        /// </summary>
        private BaseLocomotive ArrivedLoco()
        {
            List<BaseLocomotive> listed = WaypointLocos(_session);
            if (listed == null) return null;
            BaseLocomotive arrived = null;
            float soonest = ArrivalSeconds;
            foreach (BaseLocomotive loco in listed)
            {
                float? remaining = loco != null ? loco.AutoEngineerPlanner?.RemainingWaypointDistance : null;
                if (!remaining.HasValue || Wpq.HasNextWaypoint(loco)) continue;
                float speed = Mathf.Abs(loco.velocity);
                if (speed <= 0.1f || remaining.Value / speed >= soonest) continue;
                soonest = remaining.Value / speed;
                arrived = loco;
            }
            if (arrived != null || listed.Count > 0) return arrived;

            // None has a waypoint left: the one that had one last. Work still queued means the player stopped it instead.
            if (_shown.Any(loco => loco != null && Wpq.HasPendingWork(loco))) return null;
            return _shown.Where(loco => loco != null).OrderByDescending(loco => _lastListed[loco]).FirstOrDefault();
        }

        /// <summary>Put the 3D view over a loco (author, 2026-12-22: "we should tp the view to that loco").</summary>
        private static void ShowInWorld(BaseLocomotive loco)
        {
            try
            {
                if (loco.IsInBardo || CameraSelector.shared == null) return;
                CameraSelector.shared.ZoomToCar(loco);
                Loader.Log($"{loco.DisplayName} reached its last waypoint; view moved to it");
            }
            catch (Exception ex)
            {
                Loader.LogError($"Moving the view to {loco.DisplayName}: {ex.Message}");
            }
        }

        private bool AcquireMap()
        {
            BaseLocomotive lead = _shown.FirstOrDefault();
            Vector3? center = lead != null ? lead.GetCenterPosition() : (Vector3?)null;
            return _surface.IsAcquired || _surface.Acquire(center);
        }

        private void OnFollowRequested(BaseLocomotive loco)
        {
            if (loco == null) return;
            bool already = _surface.Mode == ViewMode.FollowOne && _surface.Target == loco;
            _surface.SetMode(already ? ViewMode.FollowAll : ViewMode.FollowOne, loco);
        }

        /// <summary>The session's waypoint locos, plus any that were listed within the last <see cref="LingerSeconds"/>, in stable order.</summary>
        private void UpdateShownLocos()
        {
            float now = Time.unscaledTime;
            foreach (BaseLocomotive loco in CurrentLocos())
            {
                if (loco == null) continue;
                if (!_lastListed.ContainsKey(loco)) _shown.Add(loco);
                _lastListed[loco] = now;
            }
            _shown.RemoveAll(loco => loco == null || now - _lastListed[loco] > LingerSeconds);
            foreach (BaseLocomotive gone in _lastListed.Keys.Where(l => l == null || !_shown.Contains(l)).ToList())
            {
                _lastListed.Remove(gone);
            }
        }

        private IReadOnlyList<BaseLocomotive> CurrentLocos()
        {
            if (_session == null) return Array.Empty<BaseLocomotive>();
            List<BaseLocomotive> list = WaypointLocos(_session);
            if (list == null) return Array.Empty<BaseLocomotive>();
            // Locos paused between Waypoint Queue stops are off the game's list, but fast forward is still waiting on them.
            List<BaseLocomotive> held = WaypointQueueGrace.HeldLocos(list).ToList();
            return held.Count == 0 ? list : list.Concat(held).ToList();
        }

        private static float CanvasScale
        {
            get
            {
                try
                {
                    return Mathf.Max(0.25f, Preferences.GraphicsCanvasScale);
                }
                catch
                {
                    return 1f;
                }
            }
        }

        private static MapWindow FindMapWindow(out Window chrome)
        {
            chrome = null;
            try
            {
                MapWindow window = WindowManager.Shared?.GetWindow<MapWindow>();
                if (window != null) chrome = window.GetComponent<Window>();
                return window;
            }
            catch
            {
                return null;
            }
        }

        // ---- Main camera handoff ----

        private void DisableMainCamera()
        {
            if (_mainCamera != null) return;
            Camera cam = Camera.main;
            if (cam == null) return;
            _mainCamera = cam;
            _mainCamera.enabled = false;
            if (_backdrop == null)
            {
                // Nothing else clears the screen once the main camera is off.
                _backdrop = new GameObject("InteractiveFastForwardBackdrop");
                _backdrop.transform.SetParent(transform, false);
                Camera b = _backdrop.AddComponent<Camera>();
                b.clearFlags = CameraClearFlags.SolidColor;
                b.backgroundColor = Theme.MapBackdrop;
                b.cullingMask = 0;
                b.depth = -100f;
                b.useOcclusionCulling = false;
            }
        }

        private void RestoreMainCamera()
        {
            if (_mainCamera != null) _mainCamera.enabled = true;
            _mainCamera = null;
            if (_backdrop != null) Destroy(_backdrop);
            _backdrop = null;
        }

        // ---- Per frame ----

        private static float Approach(float value, float target, float seconds)
        {
            float step = Mathf.Min(Time.unscaledDeltaTime, MaxFadeStep) / Mathf.Max(0.001f, seconds);
            return Mathf.MoveTowards(value, target, step);
        }

        private void Update()
        {
            _phaseFrames++;
            float dt = Time.unscaledDeltaTime;
            if (_spinnerAlpha > 0f) _spinnerArc.localRotation = Quaternion.Euler(0f, 0f, -Time.unscaledTime * 400f);

            switch (_phase)
            {
                case Phase.CoverIn:
                    _mapAlpha = Approach(_mapAlpha, 1f, CoverInSeconds);
                    if (_mapAlpha >= 1f)
                    {
                        DisableMainCamera();
                        SetPhase(Phase.Preparing);
                    }
                    break;

                case Phase.Preparing:
                    // Frame 1 shows the covered screen with the spinner; build on frame 2 so that frame is already up.
                    if (_phaseFrames == 2 && !AcquireMap())
                    {
                        // No map available: drop the cover and show the 3D view instead of a blank screen.
                        RestoreMainCamera();
                        SetPhase(Phase.FadingOut);
                        break;
                    }
                    if (_phaseFrames == 2)
                    {
                        // Frame the locos now, behind the cover, so the map is revealed already in place.
                        _surface.LeftInsetPixels = _hud.CoverWidthPixels(CanvasScale);
                        _surface.SnapToFraming();
                    }
                    if (_phaseFrames >= 2 + WarmFrames) SetPhase(Phase.Revealing);
                    break;

                case Phase.Revealing:
                    _coverAlpha = Approach(_coverAlpha, 0f, RevealSeconds);
                    _spinnerAlpha = Approach(_spinnerAlpha, 0f, RevealSeconds * 0.6f);
                    _hudAlpha = Approach(_hudAlpha, 1f, RevealSeconds);
                    if (_coverAlpha <= 0f) SetPhase(Phase.Live);
                    break;

                case Phase.Live:
                    _mapAlpha = Approach(_mapAlpha, 1f, FadeSeconds);
                    _coverAlpha = Approach(_coverAlpha, 0f, FadeSeconds);
                    _spinnerAlpha = Approach(_spinnerAlpha, 0f, FadeSeconds);
                    _hudAlpha = Approach(_hudAlpha, 1f, FadeSeconds);
                    if (_mapAlpha >= 1f) DisableMainCamera();
                    break;

                case Phase.Settling:
                    _smoothFrames = dt <= SettleFrameSeconds ? _smoothFrames + 1 : 0;
                    if (_smoothFrames >= SettleFramesNeeded || Time.unscaledTime - _phaseStart >= SettleMaxSeconds)
                    {
                        SetPhase(Phase.FadingOut);
                    }
                    break;

                case Phase.FadingOut:
                    _mapAlpha = Approach(_mapAlpha, 0f, FadeSeconds);
                    _hudAlpha = Approach(_hudAlpha, 0f, FadeSeconds);
                    if (_mapAlpha <= 0f && _hudAlpha <= 0f)
                    {
                        _surface.Release();
                        _mapCanvas.gameObject.SetActive(false);
                        _hudCanvas.gameObject.SetActive(false);
                        SetPhase(Phase.Idle);
                        if (_reopenMapWindow)
                        {
                            _reopenMapWindow = false;
                            MapWindow.Show();
                        }
                    }
                    break;
            }

            _mapGroup.alpha = Theme.Ease(_mapAlpha);
            _cover.color = new Color(Theme.MapBackdrop.r, Theme.MapBackdrop.g, Theme.MapBackdrop.b, Theme.Ease(_coverAlpha));
            _cover.raycastTarget = _coverAlpha > 0.01f;
            _spinnerGroup.alpha = Theme.Ease(_spinnerAlpha);
            _hudGroup.alpha = Theme.Ease(_hudAlpha);
            _mapGroup.blocksRaycasts = _phase == Phase.Live || _phase == Phase.Revealing;
            _hudGroup.blocksRaycasts = _phase == Phase.Live;

            if (_session == null) return;

            // The map window was opened some other way (e.g. a toolbar button) during fast forward: close it again.
            FindMapWindow(out Window chrome);
            if (chrome != null && chrome.IsShown) chrome.CloseWindow();

            _hudScaler.scaleFactor = CanvasScale;
            _surface.LeftInsetPixels = _hud.CoverWidthPixels(_hudScaler.scaleFactor);
            UpdateShownLocos();
            _hud.Refresh(_shown, _surface);
        }

        private void LateUpdate()
        {
            if (_session != null) IconSmoother.Tick();
            // Silent until the map starts to fade away; the sound then comes back together with the 3D view.
            bool silent = _session != null || _phase == Phase.Settling;
            SoundFade.Apply(Approach(SoundFade.Level, silent ? 0f : 1f, silent ? CoverInSeconds : FadeSeconds));
        }

        private void OnDestroy()
        {
            RestoreMainCamera();
            SoundFade.Apply(1f);
            if (_instance == this) _instance = null;
        }
    }
}
