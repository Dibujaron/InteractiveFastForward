using System;
using System.Linq;
using UI;
using UnityEngine;

namespace InteractiveFastForward.Ui
{
    /// <summary>
    /// Icons. The eye prefers the game's own sprite (sprite library first, then any loaded sprite named like "eye"), so the
    /// follow buttons match the rest of the game. If none is found it draws one in the same thin-line style.
    /// </summary>
    internal static class Icons
    {
        private static Sprite _eye;
        private static Sprite _frameAll;
        private static bool _searched;

        public static Sprite Eye
        {
            get
            {
                if (_eye != null) return _eye;
                if (!_searched)
                {
                    _searched = true;
                    _eye = FindGameSprite();
                }
                if (_eye == null) _eye = DrawEye(48);
                return _eye;
            }
        }

        private static Sprite _arc;

        /// <summary>A 270-degree ring with rounded ends, for the loading spinner.</summary>
        public static Sprite Arc => _arc ? _arc : (_arc = DrawArc(64));

                /// <summary>Four corner brackets: "fit everything in view".</summary>
        public static Sprite FrameAll => _frameAll ? _frameAll : (_frameAll = DrawFrame(48));

        private static Sprite FindGameSprite()
        {
            try
            {
                Sprite roster = FromEngineRoster();
                if (roster != null) return roster;
                foreach (string name in new[] { "Eye", "eye", "Visible", "Follow", "Watch" })
                {
                    if (SpriteLibrary.TryGet(name, out Sprite s) && s != null)
                    {
                        Loader.Log($"Eye icon: sprite library \"{name}\"");
                        return s;
                    }
                }
                Sprite[] candidates = Resources.FindObjectsOfTypeAll<Sprite>()
                    .Where(s => s != null && s.name.IndexOf("eye", StringComparison.OrdinalIgnoreCase) >= 0
                                && s.name.IndexOf("key", StringComparison.OrdinalIgnoreCase) < 0)
                    .ToArray();
                if (candidates.Length > 0)
                {
                    Loader.Log("Eye icon candidates: " + string.Join(", ", candidates.Select(s => $"{s.name} ({s.rect.width}x{s.rect.height})")));
                    // Prefer an exact-ish name and a reasonably sized icon.
                    Sprite best = candidates
                        .OrderBy(s => s.name.Equals("eye", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .ThenBy(s => Mathf.Abs(s.rect.width - 64f))
                        .First();
                    Loader.Log($"Eye icon: using loaded sprite \"{best.name}\"");
                    return best;
                }
                Loader.Log("Eye icon: no game sprite found, drawing one");
            }
            catch (Exception ex)
            {
                Loader.LogError($"Eye icon lookup failed: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// The Engine Roster's follow button (wired to <c>EngineRosterRow.ActionJumpTo</c>) shows the eye. Its sprite only lives
        /// in the row prefab, so find a row (loaded prefab or live instance) and take the icon from that button.
        /// </summary>
        private static Sprite FromEngineRoster()
        {
            foreach (UI.EngineRoster.EngineRosterRow row in Resources.FindObjectsOfTypeAll<UI.EngineRoster.EngineRosterRow>())
            {
                if (row == null) continue;
                foreach (UnityEngine.UI.Button button in row.GetComponentsInChildren<UnityEngine.UI.Button>(true))
                {
                    var onClick = button.onClick;
                    bool isFollow = false;
                    for (int i = 0; i < onClick.GetPersistentEventCount(); i++)
                    {
                        if (onClick.GetPersistentMethodName(i) == "ActionJumpTo") isFollow = true;
                    }
                    if (!isFollow) continue;
                    // The button has a background sprite plus the icon. Take the icon: skip anything that looks like a
                    // background/frame, and prefer the most deeply nested image.
                    var images = button.GetComponentsInChildren<UnityEngine.UI.Image>(true)
                        .Where(i => i.sprite != null)
                        .ToList();
                    Loader.Log("Eye icon: follow button images: " + string.Join(", ", images.Select(i => $"{i.gameObject.name}={i.sprite.name}")));
                    UnityEngine.UI.Image icon = images
                        .Where(i => !LooksLikeBackground(i.sprite.name) && !LooksLikeBackground(i.gameObject.name))
                        .OrderByDescending(i => Depth(i.transform, button.transform))
                        .FirstOrDefault();
                    if (icon != null)
                    {
                        Loader.Log($"Eye icon: Engine Roster follow button sprite \"{icon.sprite.name}\"");
                        return icon.sprite;
                    }
                }
            }
            return null;
        }

        private static bool LooksLikeBackground(string name) =>
            name.IndexOf("Background", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Button", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Frame", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("UISprite", StringComparison.OrdinalIgnoreCase) >= 0;

        private static int Depth(Transform t, Transform root)
        {
            int d = 0;
            for (; t != null && t != root; t = t.parent) d++;
            return d;
        }

        private delegate float Field(float x, float y);

        /// <summary>Renders a signed-distance-ish coverage function into a white, antialiased sprite.</summary>
        private static Sprite Render(int size, Field coverage, string name)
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
                // Normalized coords in [-1, 1], y up.
                float nx = (x + 0.5f) / size * 2f - 1f;
                float ny = (y + 0.5f) / size * 2f - 1f;
                px[y * size + x] = new Color32(255, 255, 255, (byte)(Mathf.Clamp01(coverage(nx, ny)) * 255));
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            Sprite sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = name;
            sprite.hideFlags = HideFlags.DontSave;
            return sprite;
        }

        private static Sprite DrawEye(int size)
        {
            float px = 2f / size; // one pixel in normalized units
            const float stroke = 0.085f;
            return Render(size, (x, y) =>
            {
                // Almond outline: two circular arcs meeting at the corners (|x| = 0.9).
                const float r = 1.05f, c = 0.62f; // radius and vertical offset of the arc centers
                float dTop = Mathf.Abs(Mathf.Sqrt(x * x + (y + c) * (y + c)) - r);
                float dBot = Mathf.Abs(Mathf.Sqrt(x * x + (y - c) * (y - c)) - r);
                float lid = Mathf.Abs(x) <= 0.92f ? Mathf.Min(y >= 0 ? dTop : 99f, y <= 0 ? dBot : 99f) : 99f;
                float outline = Mathf.Clamp01((stroke - lid) / px + 0.5f);
                // Pupil: solid disc.
                float pupil = Mathf.Clamp01((0.27f - Mathf.Sqrt(x * x + y * y)) / px + 0.5f);
                return Mathf.Max(outline, pupil);
            }, "IFF Eye");
        }

        private static Sprite DrawArc(int size)
        {
            float px = 2f / size;
            const float radius = 0.78f, stroke = 0.11f, gapDegrees = 90f;
            // The arc runs from angle 0 (pointing right) counter-clockwise for 360 - gap degrees.
            float sweep = (360f - gapDegrees) * Mathf.Deg2Rad;
            Vector2 capA = new Vector2(radius, 0f);
            Vector2 capB = new Vector2(Mathf.Cos(sweep), Mathf.Sin(sweep)) * radius;
            return Render(size, (x, y) =>
            {
                float angle = Mathf.Atan2(y, x);
                if (angle < 0f) angle += 2f * Mathf.PI;
                float d;
                if (angle <= sweep) d = Mathf.Abs(Mathf.Sqrt(x * x + y * y) - radius);
                else d = Mathf.Min(Vector2.Distance(new Vector2(x, y), capA), Vector2.Distance(new Vector2(x, y), capB));
                return Mathf.Clamp01((stroke - d) / px + 0.5f);
            }, "IFF Arc");
        }

                private static Sprite DrawFrame(int size)
        {
            float px = 2f / size;
            const float stroke = 0.075f, extent = 0.78f, arm = 0.34f;
            return Render(size, (x, y) =>
            {
                float ax = Mathf.Abs(x), ay = Mathf.Abs(y);
                // Horizontal and vertical arms of each corner bracket.
                float h = (ax >= extent - arm && ax <= extent + stroke) ? Mathf.Abs(ay - extent) : 99f;
                float v = (ay >= extent - arm && ay <= extent + stroke) ? Mathf.Abs(ax - extent) : 99f;
                float d = Mathf.Min(h, v);
                float bracket = Mathf.Clamp01((stroke - d) / px + 0.5f);
                float dot = Mathf.Clamp01((0.14f - Mathf.Sqrt(x * x + y * y)) / px + 0.5f);
                return Mathf.Max(bracket, dot);
            }, "IFF FrameAll");
        }
    }
}
