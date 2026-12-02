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
            _image.enabled = true;
            _acquired = true;
            return true;
        }

        public void Release()
        {
            if (!_acquired) return;
            _acquired = false;
            _zoomVelocity = 0f;
            _dragging = false;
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
        /// Follow-all framing: the zoom (orthographic half-height) that fits every loco in the area right of the card, and
        /// the middle of their bounding box (game x, z).
        /// </summary>
        private bool TryFrameAll(Camera cam, out float size, out Vector2 mid)
        {
            size = 0f;
            mid = Vector2.zero;
            IReadOnlyList<BaseLocomotive> locos = Locos?.Invoke();
            if (locos == null) return false;
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            int n = 0;
            foreach (BaseLocomotive loco in locos)
            {
                if (loco == null) continue;
                Vector3 p = loco.GetCenterPosition();
                minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
                minZ = Mathf.Min(minZ, p.z); maxZ = Mathf.Max(maxZ, p.z);
                n++;
            }
            if (n == 0) return false;
            float aspect = Mathf.Max(0.1f, cam.aspect);
            float inset = Mathf.Clamp01(LeftInsetPixels / Mathf.Max(1, Screen.width));
            float halfW = (maxX - minX) * 0.5f * FitPadding;
            float halfH = (maxZ - minZ) * 0.5f * FitPadding;
            size = Mathf.Max(FitMinHalfHeight, halfH, halfW / (aspect * (1f - inset)));
            mid = new Vector2((minX + maxX) * 0.5f, (minZ + maxZ) * 0.5f);
            return true;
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
