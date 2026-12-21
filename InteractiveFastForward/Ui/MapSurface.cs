using System;
using System.Collections.Generic;
using Game;
using HarmonyLib;
using Helpers;
using Model;
using UI.Map;
using UI.Windows;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace InteractiveFastForward.Ui
{
    /// <summary>
    /// The full-screen map. It borrows the game's map camera (the one the map window uses), points it at a screen-sized
    /// render texture, and shows that texture through the game's own map composite shader on a canvas that sits below
    /// all other UI. Handles pan (drag), smooth zoom (scroll), clicking map icons, and following a loco.
    /// </summary>
    internal enum ViewMode
    {
        FollowAll,
        FollowOne,
        Free
    }

    internal class MapSurface : MonoBehaviour, IPointerDownHandler, IDragHandler, IEndDragHandler, IPointerClickHandler,
        IPointerEnterHandler, IPointerExitHandler
    {
        private static readonly AccessTools.FieldRef<MapWindow, Shader> CompositeShader =
            AccessTools.FieldRefAccess<MapWindow, Shader>("compositeShader");

        private const float ZoomHalfLife = 0.06f;
        private const float FollowRate = 5f;
        private const float FitPadding = 1.35f;
        private const float ZoomOutRate = 3f;
        private const float ZoomInRate = 0.8f;
        /// <summary>Ignore framing changes smaller than this fraction of the current zoom.</summary>
        private const float ZoomDeadZone = 0.08f;
        private const float FitMinHalfHeight = 450f;
        /// <summary>
        /// Follow-all never zooms out past this half-height (metres). When the locos are spread wider than that, it frames
        /// one group that fits (the one closest to the camera) instead of splitting the difference and showing empty map
        /// between them.
        /// </summary>
        private const float FitMaxHalfHeight = 4000f;
        /// <summary>The game's own zoom-out limit (MapBuilder clamps orthographicSize to this times windowSizeFactor).</summary>
        private const float GameMaxOrthoSize = 10000f;

        private readonly List<BaseLocomotive> _frameLocos = new List<BaseLocomotive>();
        private readonly List<Vector2> _framePoints = new List<Vector2>();
        private readonly HashSet<BaseLocomotive> _framedGroup = new HashSet<BaseLocomotive>();

        /// <summary>
        /// Where the 3D camera was (game x, z) when fast forward started. When the locos are too spread out to frame them all,
        /// follow-all frames the group around the loco closest to this point (author, 2026-12-20, playthrough 1; the camera, not the player, 2026-12-21).
        /// </summary>
        private Vector2? _cameraPoint;
        /// <summary>The loco the framed group is built around, kept until another one is clearly closer to the camera.</summary>
        private BaseLocomotive _anchor;
        /// <summary>A new loco takes over as the anchor only when it is closer than this fraction of the old one's distance...</summary>
        private const float AnchorSwitchRatio = 0.8f;
        /// <summary>...and closer by at least this many metres, so two locos at similar distances don't make the view hop.</summary>
        private const float AnchorSwitchMargin = 500f;

        /// <summary>Name of the game's camera view cone on the map (a Map-layer object beside the main camera).</summary>
        private const string ViewIndicatorName = "Map View Indicator";
        /// <summary>Renderers of the camera view cone this surface switched off, to switch back on at release.</summary>
        private readonly List<Renderer> _hiddenIndicators = new List<Renderer>();

        private RawImage _image;
        private Material _material;
        private RenderTexture _rt;

        private MapBuilder _builder;
        private bool _acquired;
        private RenderTexture _savedTarget;
        private float _savedSizeFactor;
        private Vector3 _savedPosition;
        private float _savedOrthoSize;

        private bool _pointerOver;
        private bool _dragging;
        private Vector2 _downScreen;
        private Vector3 _cameraAtDown;
        private float _zoomVelocity;
        private bool _zoomSettling = true;
        private Vector2 _zoomAnchor;

        public ViewMode Mode { get; private set; } = ViewMode.FollowAll;

        /// <summary>The loco tracked in <see cref="ViewMode.FollowOne"/>.</summary>
        public BaseLocomotive Target { get; private set; }

        /// <summary>Locos framed by <see cref="ViewMode.FollowAll"/>.</summary>
        public Func<IReadOnlyList<BaseLocomotive>> Locos { get; set; }

        /// <summary>Screen pixels on the left covered by the status card; framing keeps locos out from under it.</summary>
        public float LeftInsetPixels { get; set; }

        public event Action ModeChanged;

        public bool IsAcquired => _acquired;

        public void Init(RawImage image)
        {
            _image = image;
            _image.color = Color.white;
            _image.raycastTarget = true;
            _image.enabled = false; // an empty RawImage draws solid white; stay hidden until there is a map texture
        }

        public bool Acquire(Vector3? centerGamePosition)
        {
            if (_acquired) return true;
            _builder = MapBuilder.Shared;
            if (_builder == null || _builder.mapCamera == null)
            {
                Loader.LogError("MapBuilder not found; staying in 3D view");
                return false;
            }
            Camera cam = _builder.mapCamera;
            _savedTarget = cam.targetTexture;
            _savedSizeFactor = _builder.windowSizeFactor;
            _savedPosition = cam.transform.localPosition;
            _savedOrthoSize = cam.orthographicSize;

            EnsureMaterial();
            EnsureRenderTexture();
            _builder.SetVisible(true);
            _builder.Rebuild();
            if (centerGamePosition.HasValue) _builder.SetMapCenter(centerGamePosition.Value);
            _builder.Zoom(0f, new Vector2(0.5f, 0.5f)); // refresh icon/line scale for the new size
            _cameraPoint = CameraPoint();
            _anchor = null;
            HideViewIndicator();
            _image.enabled = true;
            _acquired = true;
            return true;
        }

        private static Vector2? CameraPoint()
        {
            try
            {
                // The 3D view's own camera, wherever it is: the player's eyes, an orbit or overhead camera, or the fly
                // camera (author, 2026-12-21: "where the camera was when FF started, not the player"). CameraSelector's
                // CurrentCameraPosition is the camera container, which for the orbit and overhead cameras is the point
                // they circle, not the camera. The main camera may already be switched off here, so it is found by tag.
                GameObject main = GameObject.FindWithTag("MainCamera");
                if (main == null) return null;
                Vector3 p = WorldTransformer.WorldToGame(main.transform.position);
                return new Vector2(p.x, p.z);
            }
            catch (Exception ex)
            {
                Loader.LogError($"Camera position unavailable: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Switch off the camera view cone the map draws where the player is looking (author, 2026-12-20, playthrough 1).
        /// During fast forward the player isn't looking anywhere, and the cone sits over the trains. The game has no code
        /// for it; it is a scene object named "Map View Indicator" next to the main camera, so it is found by name, plus
        /// any other Map-layer renderer under the main camera. Only renderers are switched off, so nothing that moves or
        /// owns it notices.
        /// </summary>
        private void HideViewIndicator()
        {
            try
            {
                var found = new HashSet<Renderer>();
                GameObject named = GameObject.Find(ViewIndicatorName);
                if (named != null)
                    foreach (Renderer r in named.GetComponentsInChildren<Renderer>()) found.Add(r);
                GameObject mainCamera = GameObject.FindWithTag("MainCamera");
                if (mainCamera != null)
                {
                    int mapLayer = Layers.Map;
                    foreach (Renderer r in mainCamera.GetComponentsInChildren<Renderer>())
                        if (r.gameObject.layer == mapLayer) found.Add(r);
                }
                foreach (Renderer r in found)
                {
                    if (r == null || !r.enabled) continue;
                    r.enabled = false;
                    _hiddenIndicators.Add(r);
                }
                if (_hiddenIndicators.Count == 0) Loader.Log("No camera view cone found to hide on the map");
            }
            catch (Exception ex)
            {
                Loader.LogError($"Hiding the camera view cone: {ex.Message}");
            }
        }

        private void ShowViewIndicator()
        {
            foreach (Renderer r in _hiddenIndicators)
                if (r != null) r.enabled = true;
            _hiddenIndicators.Clear();
        }

        public void Release()
        {
            if (!_acquired) return;
            _acquired = false;
            _zoomVelocity = 0f;
            _dragging = false;
            _anchor = null;
            ShowViewIndicator();
            try
            {
                Camera cam = _builder != null ? _builder.mapCamera : null;
                if (cam != null)
                {
                    cam.targetTexture = _savedTarget;
                    cam.transform.localPosition = _savedPosition;
                    cam.orthographicSize = _savedOrthoSize;
                    _builder.windowSizeFactor = _savedSizeFactor;
                    _builder.Zoom(0f, new Vector2(0.5f, 0.5f));
                    if (!MapWindowShown()) _builder.SetVisible(false);
                }
            }
            catch (Exception ex)
            {
                Loader.LogError($"Restoring map camera: {ex}");
            }
            if (_image != null)
            {
                _image.enabled = false;
                _image.texture = null;
            }
            if (_rt != null)
            {
                _rt.Release();
                Destroy(_rt);
                _rt = null;
            }
        }

        private void EnsureMaterial()
        {
            if (_material != null) return;
            try
            {
                MapWindow window = WindowManager.Shared?.GetWindow<MapWindow>();
                Shader shader = window != null ? CompositeShader(window) : null;
                if (shader != null)
                {
                    _material = new Material(shader) { hideFlags = HideFlags.DontSave };
                    _image.material = _material;
                }
            }
            catch (Exception ex)
            {
                Loader.LogError($"Map composite shader unavailable, using plain image: {ex.Message}");
            }
        }

        private void EnsureRenderTexture()
        {
            int w = Mathf.Max(64, Screen.width), h = Mathf.Max(64, Screen.height);
            if (_rt != null && _rt.width == w && _rt.height == h) return;
            if (_rt != null)
            {
                _rt.Release();
                Destroy(_rt);
            }
            _rt = new RenderTexture(w, h, 16) { name = "InteractiveFastForwardMap" };
            _image.texture = _rt;
            _builder.mapCamera.targetTexture = _rt;
            // MapWindow uses min(width, height) / 500 in canvas units; match it so zoom limits and icon sizes feel the same.
            _builder.windowSizeFactor = Mathf.Min(w, h) / Mathf.Max(0.01f, Preferences.GraphicsCanvasScale) / 500f;
        }

        private static bool MapWindowShown()
        {
            try
            {
                MapWindow window = WindowManager.Shared?.GetWindow<MapWindow>();
                return window != null && window.GetComponent<Window>().IsShown;
            }
            catch
            {
                return false;
            }
        }

        private void Update()
        {
            if (!_acquired || _builder == null) return;
            Camera cam = _builder.mapCamera;
            if (cam == null) return;

            // The map window's close callback (or anything else) may hide the map; keep it on while we own it.
            if (!cam.gameObject.activeSelf) _builder.SetVisible(true);
            EnsureRenderTexture();
            if (cam.targetTexture != _rt) cam.targetTexture = _rt;

            float dt = Time.unscaledDeltaTime;

            if (_pointerOver)
            {
                float scroll = Input.mouseScrollDelta.y;
                if (Mathf.Abs(scroll) > 0.001f)
                {
                    _zoomVelocity -= scroll;
                    // Zooming while following one loco keeps it in place; zooming the framed-all view hands control to the player.
                    if (Mode == ViewMode.FollowAll) SetMode(ViewMode.Free);
                    _zoomAnchor = Mode == ViewMode.FollowOne ? FocusViewport() : ViewportMouse();
                }
            }
            if (Mathf.Abs(_zoomVelocity) > 0.0001f)
            {
                float step = _zoomVelocity * (1f - Mathf.Exp(-Mathf.Log(2f) / ZoomHalfLife * dt));
                _zoomVelocity -= step;
                _builder.Zoom(step, _zoomAnchor);
            }
            else
            {
                _zoomVelocity = 0f;
            }

            if (!_dragging) UpdateFollow(cam, dt);
        }

        private void UpdateFollow(Camera cam, float dt)
        {
            if (Mode == ViewMode.Free) return;
            float k = 1f - Mathf.Exp(-FollowRate * dt);
            float aspect = Mathf.Max(0.1f, cam.aspect);
            float inset = Mathf.Clamp01(LeftInsetPixels / Mathf.Max(1, Screen.width));
            Vector3 current = cam.transform.localPosition;

            if (Mode == ViewMode.FollowOne)
            {
                if (Target == null)
                {
                    SetMode(ViewMode.FollowAll);
                    return;
                }
                Vector3 p = Target.GetCenterPosition();
                Vector3 desired = new Vector3(p.x - inset * cam.orthographicSize * aspect, current.y, p.z);
                cam.transform.localPosition = Vector3.Lerp(current, desired, k);
                return;
            }

            if (!TryFrameAll(cam, out float targetSize, out Vector2 mid)) return;
            // Zoom out promptly so nobody leaves the frame; zoom in slowly; ignore small changes so the view stays calm.
            float currentSize = cam.orthographicSize;
            bool zoomingOut = targetSize > currentSize;
            if (zoomingOut) _zoomSettling = true;
            float gap = Mathf.Abs(targetSize - currentSize) / Mathf.Max(1f, currentSize);
            if (gap > ZoomDeadZone) _zoomSettling = true;
            if (_zoomSettling)
            {
                float rate = zoomingOut ? ZoomOutRate : ZoomInRate;
                float newSize = Mathf.Lerp(currentSize, targetSize, 1f - Mathf.Exp(-rate * dt));
                float delta = (newSize - currentSize) / Mathf.Max(0.001f, Mathf.Sqrt(currentSize) * 5f);
                if (Mathf.Abs(delta) > 0.00001f) _builder.Zoom(delta, new Vector2(0.5f, 0.5f)); // via Zoom so icons rescale
                if (gap < 0.01f) _zoomSettling = false; // arrived; small drift is ignored until it exceeds the dead zone
            }
            float size = cam.orthographicSize;
            Vector3 center = new Vector3(mid.x - inset * size * aspect, current.y, mid.y);
            cam.transform.localPosition = Vector3.Lerp(cam.transform.localPosition, center, k);
        }

        /// <summary>
        /// Follow-all framing: the zoom (orthographic half-height) that fits the locos in the area right of the card, and
        /// the middle of their bounding box (game x, z). If fitting them all would zoom out past the limit, it frames the
        /// group closest to the camera that fits within the limit instead (or, with no camera position, the largest).
        /// </summary>
        private bool TryFrameAll(Camera cam, out float size, out Vector2 mid)
        {
            size = 0f;
            mid = Vector2.zero;
            IReadOnlyList<BaseLocomotive> locos = Locos?.Invoke();
            if (locos == null) return false;
            _frameLocos.Clear();
            _framePoints.Clear();
            foreach (BaseLocomotive loco in locos)
            {
                if (loco == null) continue;
                Vector3 p = loco.GetCenterPosition();
                _frameLocos.Add(loco);
                _framePoints.Add(new Vector2(p.x, p.z));
            }
            int n = _framePoints.Count;
            if (n == 0) return false;

            float aspect = Mathf.Max(0.1f, cam.aspect);
            float inset = Mathf.Clamp01(LeftInsetPixels / Mathf.Max(1, Screen.width));
            // Width of the visible area right of the card, per unit of half-height.
            float widthPerSize = 2f * aspect * Mathf.Max(0.05f, 1f - inset);
            float maxSize = Mathf.Max(FitMinHalfHeight, Mathf.Min(FitMaxHalfHeight, GameMaxOrthoSize * _builder.windowSizeFactor));

            Rect bounds = Bounds(float.NegativeInfinity, float.NegativeInfinity, float.PositiveInfinity, float.PositiveInfinity, out _, out _);
            if (SizeFor(bounds) > maxSize)
            {
                // Too spread out to frame them all: slide a box of the widest allowed framing over the locos and keep the
                // placement that holds the most. A best box can always be shifted until its left edge touches one loco
                // and its bottom edge another, so trying every loco's x against every loco's z covers every grouping.
                // When the camera's position is known, only boxes holding the loco closest to the camera count, so the
                // view shows the group nearest where the camera was (author, 2026-12-20, playthrough 1). Shifting a box
                // that way never pushes the anchor out, since the anchor is itself one of the locos the edges stop at.
                int anchor = PickAnchor();
                Vector2 anchorPoint = anchor >= 0 ? _framePoints[anchor] : Vector2.zero;
                float boxW = maxSize * widthPerSize / FitPadding;
                float boxH = 2f * maxSize / FitPadding;
                int bestCount = 0, bestOverlap = -1;
                float bestArea = float.MaxValue;
                Rect best = default;
                for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    float left = _framePoints[i].x, bottom = _framePoints[j].y;
                    if (anchor >= 0 && (anchorPoint.x < left || anchorPoint.x > left + boxW ||
                                        anchorPoint.y < bottom || anchorPoint.y > bottom + boxH)) continue;
                    Rect r = Bounds(left, bottom, left + boxW, bottom + boxH, out int count, out int overlap);
                    if (count == 0) continue;
                    float area = r.width * r.height;
                    // Most locos wins; ties go to the group already on screen (so the view doesn't hop between equal
                    // groups), then to the tightest group.
                    bool better = count > bestCount
                                  || (count == bestCount && overlap > bestOverlap)
                                  || (count == bestCount && overlap == bestOverlap && area < bestArea);
                    if (!better) continue;
                    bestCount = count;
                    bestOverlap = overlap;
                    bestArea = area;
                    best = r;
                }
                bounds = best;
            }

            // Remember who is framed, to break future ties in their favour.
            _framedGroup.Clear();
            for (int k = 0; k < n; k++)
                if (Contains(bounds, _framePoints[k])) _framedGroup.Add(_frameLocos[k]);

            size = Mathf.Min(SizeFor(bounds), maxSize);
            mid = bounds.center;
            return true;

            float SizeFor(Rect b) =>
                Mathf.Max(FitMinHalfHeight, b.height * 0.5f * FitPadding, b.width * FitPadding / widthPerSize);
        }

        /// <summary>
        /// Index in the frame lists of the loco closest to the camera, or -1 when the camera's position is unknown. The
        /// previous anchor stays while it is listed unless another loco is clearly closer.
        /// </summary>
        private int PickAnchor()
        {
            if (!_cameraPoint.HasValue) return -1;
            Vector2 eye = _cameraPoint.Value;
            int closest = -1, previous = -1;
            float closestDist = float.MaxValue;
            for (int k = 0; k < _framePoints.Count; k++)
            {
                float d = Vector2.Distance(eye, _framePoints[k]);
                if (d < closestDist)
                {
                    closestDist = d;
                    closest = k;
                }
                if (_frameLocos[k] == _anchor) previous = k;
            }
            if (previous >= 0 && previous != closest)
            {
                float previousDist = Vector2.Distance(eye, _framePoints[previous]);
                bool clearlyCloser = closestDist < previousDist * AnchorSwitchRatio && previousDist - closestDist > AnchorSwitchMargin;
                if (!clearlyCloser) closest = previous;
            }
            _anchor = closest >= 0 ? _frameLocos[closest] : null;
            return closest;
        }

        private static bool Contains(Rect r, Vector2 p) => p.x >= r.xMin && p.x <= r.xMax && p.y >= r.yMin && p.y <= r.yMax;

        /// <summary>
        /// Bounding box of the locos inside [left, right] x [bottom, top] (game x, z), how many there are, and how many of
        /// them are in the group framed last time.
        /// </summary>
        private Rect Bounds(float left, float bottom, float right, float top, out int count, out int overlap)
        {
            count = overlap = 0;
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            for (int k = 0; k < _framePoints.Count; k++)
            {
                Vector2 p = _framePoints[k];
                if (p.x < left || p.x > right || p.y < bottom || p.y > top) continue;
                count++;
                if (_framedGroup.Contains(_frameLocos[k])) overlap++;
                minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
                minZ = Mathf.Min(minZ, p.y); maxZ = Mathf.Max(maxZ, p.y);
            }
            return count > 0 ? Rect.MinMaxRect(minX, minZ, maxX, maxZ) : default;
        }

        /// <summary>
        /// Jump straight to the current view mode's framing, with no easing. Used behind the loading cover so the map
        /// appears already in place instead of starting from the map window's last zoom and gliding over.
        /// </summary>
        public void SnapToFraming()
        {
            if (!_acquired || _builder == null || _builder.mapCamera == null) return;
            Camera cam = _builder.mapCamera;
            float aspect = Mathf.Max(0.1f, cam.aspect);
            float inset = Mathf.Clamp01(LeftInsetPixels / Mathf.Max(1, Screen.width));
            Vector2 mid;
            if (Mode == ViewMode.FollowOne && Target != null)
            {
                Vector3 p = Target.GetCenterPosition();
                mid = new Vector2(p.x, p.z);
            }
            else if (Mode == ViewMode.FollowAll && TryFrameAll(cam, out float size, out mid))
            {
                // MapBuilder.Zoom maps delta to size + delta * sqrt(size) * 5, so this lands exactly on the target
                // (within its zoom limits) and rescales icons and lines on the way.
                float current = cam.orthographicSize;
                _builder.Zoom((size - current) / Mathf.Max(0.001f, Mathf.Sqrt(current) * 5f), new Vector2(0.5f, 0.5f));
            }
            else
            {
                return;
            }
            Vector3 pos = cam.transform.localPosition;
            cam.transform.localPosition = new Vector3(mid.x - inset * cam.orthographicSize * aspect, pos.y, mid.y);
            _zoomVelocity = 0f;
            _zoomSettling = false;
        }

        /// <summary>Viewport point at the middle of the area right of the card.</summary>
        private Vector2 FocusViewport() =>
            new Vector2(0.5f + 0.5f * Mathf.Clamp01(LeftInsetPixels / Mathf.Max(1, Screen.width)), 0.5f);

        public void SetMode(ViewMode mode, BaseLocomotive target = null)
        {
            if (mode == Mode && target == Target) return;
            Mode = mode;
            Target = mode == ViewMode.FollowOne ? target : null;
            _zoomSettling = true;
            ModeChanged?.Invoke();
        }

        private static Vector2 ViewportMouse() =>
            new Vector2(Input.mousePosition.x / Mathf.Max(1, Screen.width), Input.mousePosition.y / Mathf.Max(1, Screen.height));

        public void OnPointerEnter(PointerEventData eventData) => _pointerOver = true;

        public void OnPointerExit(PointerEventData eventData) => _pointerOver = false;

        public void OnPointerDown(PointerEventData eventData)
        {
            if (!_acquired) return;
            _downScreen = eventData.position;
            _cameraAtDown = _builder.mapCamera.transform.localPosition;
            _dragging = false;
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (!_acquired) return;
            Vector2 delta = eventData.position - _downScreen;
            if (!_dragging && delta.magnitude > 3f)
            {
                _dragging = true;
                if (Mode != ViewMode.Free) SetMode(ViewMode.Free);
            }
            if (!_dragging) return;
            Camera cam = _builder.mapCamera;
            float worldPerPixel = cam.orthographicSize * 2f / Mathf.Max(1, Screen.height);
            cam.transform.localPosition = _cameraAtDown + new Vector3(-delta.x, 0f, -delta.y) * worldPerPixel;
        }

        public void OnEndDrag(PointerEventData eventData) => _dragging = false;

        public void OnPointerClick(PointerEventData eventData)
        {
            if (!_acquired || eventData.dragging || (eventData.position - _downScreen).magnitude > 3f) return;
            Camera cam = _builder.mapCamera;
            Vector2 vp = new Vector2(eventData.position.x / Mathf.Max(1, Screen.width), eventData.position.y / Mathf.Max(1, Screen.height));
            Ray ray = cam.ViewportPointToRay(new Vector3(vp.x, vp.y, 0f));
            if (Physics.Raycast(ray, out RaycastHit hit, cam.transform.position.y, 1 << Layers.Map))
            {
                hit.collider.transform.GetComponentInParent<IMapClickable>()?.Click();
            }
        }

        private void OnDestroy()
        {
            Release();
            if (_material != null) Destroy(_material);
        }
    }
}
