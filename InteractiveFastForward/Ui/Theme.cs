using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace InteractiveFastForward.Ui
{
    /// <summary>
    /// Colors, sprites and small factory helpers. The palette follows the game's own panels (warm charcoal with off-white
    /// and tan text) so the overlay feels native, just tidier.
    /// </summary>
    internal static class Theme
    {
        public static readonly Color Panel = new Color32(26, 25, 21, 232);
        public static readonly Color PanelEdge = new Color32(255, 244, 214, 18);
        public static readonly Color Divider = new Color32(255, 244, 214, 22);
        public static readonly Color Text = new Color32(238, 232, 216, 255);
        public static readonly Color TextDim = new Color32(166, 158, 138, 255);
        public static readonly Color TextFaint = new Color32(120, 114, 98, 255);
        public static readonly Color Accent = new Color32(232, 172, 76, 255);
        public static readonly Color KeyCap = new Color32(255, 244, 214, 26);
        public static readonly Color KeyCapHover = new Color32(255, 244, 214, 48);
        public static readonly Color RowHover = new Color32(255, 244, 214, 12);
        public static readonly Color Track = new Color32(255, 244, 214, 20);
        public static readonly Color MapBackdrop = new Color32(30, 30, 26, 255);

        private static Sprite _rounded;
        private static Sprite _roundedSmall;
        private static TMP_FontAsset _font;

        /// <summary>9-sliced rounded rectangle, generated once.</summary>
        public static Sprite Rounded => _rounded ? _rounded : (_rounded = MakeRounded(64, 10));
        public static Sprite RoundedSmall => _roundedSmall ? _roundedSmall : (_roundedSmall = MakeRounded(32, 5));

        public static TMP_FontAsset Font
        {
            get
            {
                if (_font != null) return _font;
                _font = GameUiFont();
                if (_font == null) _font = TMP_Settings.defaultFontAsset;
                if (_font == null) _font = Resources.FindObjectsOfTypeAll<TMP_FontAsset>().FirstOrDefault();
                return _font;
            }
        }

        /// <summary>The font the game's own windows use, read from a live UI label (TMP's default is a stock fallback font).</summary>
        private static TMP_FontAsset GameUiFont()
        {
            try
            {
                UI.Map.MapWindow map = UI.Windows.WindowManager.Shared?.GetWindow<UI.Map.MapWindow>();
                TMP_FontAsset font = map != null ? map.GetComponent<UI.Windows.Window>()?.titleLabel?.font : null;
                if (font == null)
                {
                    // Any text under the window manager will do.
                    TMP_Text any = UI.Windows.WindowManager.Shared?.GetComponentInChildren<TMP_Text>(true);
                    font = any != null ? any.font : null;
                }
                if (font != null) Loader.Log($"UI font: {font.name}");
                return font;
            }
            catch (System.Exception ex)
            {
                Loader.LogError($"Game UI font lookup failed: {ex.Message}");
                return null;
            }
        }

        public static float Ease(float t)
        {
            t = Mathf.Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        public static RectTransform Rect(string name, Transform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return (RectTransform)go.transform;
        }

        public static Image Background(GameObject go, Color color, Sprite sprite = null, bool raycast = false)
        {
            Image image = go.AddComponent<Image>();
            image.sprite = sprite;
            image.type = sprite != null ? Image.Type.Sliced : Image.Type.Simple;
            image.color = color;
            image.raycastTarget = raycast;
            return image;
        }

        public static TextMeshProUGUI Label(Transform parent, string name, float size, Color color,
            FontStyles style = FontStyles.Normal, TextAlignmentOptions align = TextAlignmentOptions.Left)
        {
            RectTransform rt = Rect(name, parent);
            TextMeshProUGUI text = rt.gameObject.AddComponent<TextMeshProUGUI>();
            if (Font != null) text.font = Font;
            text.fontSize = size;
            text.color = color;
            text.fontStyle = style;
            text.alignment = align;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.richText = true;
            text.raycastTarget = false;
            return text;
        }

        public static LayoutElement Layout(Component c, float minWidth = -1, float preferredHeight = -1, float flexibleWidth = -1)
        {
            LayoutElement le = c.gameObject.GetComponent<LayoutElement>();
            if (le == null) le = c.gameObject.AddComponent<LayoutElement>();
            le.minWidth = minWidth;
            le.preferredHeight = preferredHeight;
            le.flexibleWidth = flexibleWidth;
            return le;
        }

        public static RectTransform Divider1px(Transform parent)
        {
            RectTransform rt = Rect("Divider", parent);
            Background(rt.gameObject, Divider);
            LayoutElement le = rt.gameObject.AddComponent<LayoutElement>();
            le.preferredHeight = 1f;
            le.flexibleWidth = 1f;
            return rt;
        }

        private static Sprite MakeRounded(int size, int radius)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave
            };
            Color32[] px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                // Distance outside the rounded-rect corner circle, antialiased over ~1px.
                float cx = Mathf.Clamp(x + 0.5f, radius, size - radius);
                float cy = Mathf.Clamp(y + 0.5f, radius, size - radius);
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(cx, cy));
                float a = Mathf.Clamp01(radius - d + 0.5f);
                px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255));
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            Sprite sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0,
                SpriteMeshType.FullRect, new Vector4(radius + 1, radius + 1, radius + 1, radius + 1));
            sprite.hideFlags = HideFlags.DontSave;
            return sprite;
        }
    }
}
