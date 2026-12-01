using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Model;
using Model.Ops;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace InteractiveFastForward.Ui
{
    /// <summary>Hover/click handling for a rounded background, used for buttons and loco rows.</summary>
    internal class Clickable : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler, IPointerClickHandler
    {
        public Image Background;
        public Color Normal;
        public Color Hover;
        public Action OnClick;
        private bool _over;

        public void SetColors(Color normal, Color hover)
        {
            Normal = normal;
            Hover = hover;
            if (Background != null) Background.color = _over ? Hover : Normal;
        }

        public void OnPointerEnter(PointerEventData e)
        {
            _over = true;
            if (Background != null) Background.color = Hover;
        }

        public void OnPointerExit(PointerEventData e)
        {
            _over = false;
            if (Background != null) Background.color = Normal;
        }

        public void OnPointerClick(PointerEventData e)
        {
            if (e.button == PointerEventData.InputButton.Left) OnClick?.Invoke();
        }
    }

    /// <summary>
    /// The status card in the top-left corner: a live clock with the speed multiplier, one row per waypoint loco with a
    /// follow (eye) button and a progress bar, a "Follow all" toggle, and a clickable Esc hint.
    /// </summary>
    internal class Hud
    {
        private const float CardWidth = 300f;
        private const float Margin = 16f;
        private const float RowRefreshSeconds = 0.25f;

        private readonly RectTransform _card;
        private readonly TextMeshProUGUI _multiplier;
        private readonly TextMeshProUGUI _clock;
        private readonly TextMeshProUGUI _day;
        private readonly RectTransform _rowsParent;
        private readonly TextMeshProUGUI _emptyLabel;
        private readonly Clickable _followAll;
        private readonly Image _followAllIcon;
        private readonly TextMeshProUGUI _followAllText;

        private readonly List<Row> _rows = new List<Row>();
        private readonly Dictionary<BaseLocomotive, float> _startDistance = new Dictionary<BaseLocomotive, float>();
        private float _shownMultiplier;
        private float _nextRowRefresh;

        public Action StopRequested;
        public Action FollowAllRequested;
        public Action<BaseLocomotive> FollowRequested;

        /// <summary>Screen pixels covered on the left (card plus margins).</summary>
        public float CoverWidthPixels(float canvasScale) => (CardWidth + Margin * 2f) * canvasScale;

        private class Row
        {
            public BaseLocomotive Loco;
            public GameObject Root;
            public Clickable Click;
            public Image Accent;
            public TextMeshProUGUI Name;
            public TextMeshProUGUI Speed;
            public TextMeshProUGUI Detail;
            public Clickable Eye;
            public Image EyeIcon;
            public RectTransform Fill;
        }

        public Hud(Transform canvas)
        {
            _card = Theme.Rect("Card", canvas);
            _card.anchorMin = _card.anchorMax = new Vector2(0f, 1f);
            _card.pivot = new Vector2(0f, 1f);
            _card.anchoredPosition = new Vector2(Margin, -Margin);
            Image bg = Theme.Background(_card.gameObject, Theme.Panel, Theme.Rounded, raycast: true);
            Shadow shadow = _card.gameObject.AddComponent<Shadow>();
            shadow.effectColor = new Color(0f, 0f, 0f, 0.35f);
            shadow.effectDistance = new Vector2(0f, -3f);
            Outline outline = _card.gameObject.AddComponent<Outline>();
            outline.effectColor = Theme.PanelEdge;
            outline.effectDistance = new Vector2(1f, -1f);

            VerticalLayoutGroup v = _card.gameObject.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(16, 16, 14, 12);
            v.spacing = 8f;
            v.childControlWidth = v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;
            ContentSizeFitter fit = _card.gameObject.AddComponent<ContentSizeFitter>();
            fit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            _card.sizeDelta = new Vector2(CardWidth, 0f);

            // Header: FAST FORWARD ........ ×42
            RectTransform header = HRow(_card, "Header", 0f);
            TextMeshProUGUI title = Theme.Label(header, "Title", 11f, Theme.TextDim, FontStyles.Bold);
            title.text = "FAST FORWARD";
            title.characterSpacing = 8f;
            Theme.Layout(title, flexibleWidth: 1f);
            _multiplier = Theme.Label(header, "Multiplier", 13f, Theme.Accent, FontStyles.Bold, TextAlignmentOptions.Right);
            Theme.Layout(_multiplier, minWidth: 48f);

            // Clock: 22:45  Day 12
            RectTransform clockRow = HRow(_card, "Clock", 8f);
            clockRow.GetComponent<HorizontalLayoutGroup>().childAlignment = TextAnchor.LowerLeft;
            _clock = Theme.Label(clockRow, "Time", 36f, Theme.Text);
            _clock.margin = new Vector4(0f, -4f, 0f, -6f);
            _day = Theme.Label(clockRow, "Day", 12f, Theme.TextDim);
            _day.margin = new Vector4(0f, 0f, 0f, 4f);
            Theme.Layout(_day, flexibleWidth: 1f);

            Theme.Divider1px(_card);

            // Section header: LOCOMOTIVES ........ [frame] Follow all
            RectTransform section = HRow(_card, "Section", 0f);
            TextMeshProUGUI locos = Theme.Label(section, "Label", 10f, Theme.TextFaint, FontStyles.Bold);
            locos.text = "LOCOMOTIVES";
            locos.characterSpacing = 8f;
            Theme.Layout(locos, flexibleWidth: 1f);
            (_followAll, _followAllIcon, _followAllText) = Pill(section, Icons.FrameAll, "Follow all", () => FollowAllRequested?.Invoke());

            _rowsParent = Theme.Rect("Rows", _card);
            VerticalLayoutGroup rv = _rowsParent.gameObject.AddComponent<VerticalLayoutGroup>();
            rv.spacing = 2f;
            rv.childControlWidth = rv.childControlHeight = true;
            rv.childForceExpandWidth = true;
            rv.childForceExpandHeight = false;
            rv.padding = new RectOffset(-8, -8, 0, 0); // let row hover backgrounds bleed into the card padding
            _emptyLabel = Theme.Label(_rowsParent, "Empty", 12f, Theme.TextFaint);
            _emptyLabel.text = "No waypoint locomotives";
            _emptyLabel.margin = new Vector4(8f, 0f, 8f, 0f);

            Theme.Divider1px(_card);

            // Footer: [Esc] Stop ........ drag · scroll hint
            RectTransform footer = HRow(_card, "Footer", 6f);
            KeyHint(footer, "Esc", "Stop", () => StopRequested?.Invoke());
            RectTransform spacer = Theme.Rect("Spacer", footer);
            Theme.Layout(spacer, flexibleWidth: 1f);
            TextMeshProUGUI tip = Theme.Label(footer, "Tip", 10.5f, Theme.TextFaint, FontStyles.Normal, TextAlignmentOptions.Right);
            tip.text = "Drag to pan · Scroll to zoom";
        }

        public void Reset()
        {
            _startDistance.Clear();
            _shownMultiplier = Time.timeScale;
            _nextRowRefresh = 0f;
        }

        public void Refresh(IReadOnlyList<BaseLocomotive> locos, MapSurface surface)
        {
            _shownMultiplier = Mathf.Lerp(_shownMultiplier, Time.timeScale, 1f - Mathf.Exp(-6f * Time.unscaledDeltaTime));
            _multiplier.text = $"×{Mathf.RoundToInt(_shownMultiplier)}";
            GameDateTime now = TimeWeather.Now;
            _clock.text = now.TimeString();
            _day.text = now.DayString();

            bool followAll = surface.Mode == ViewMode.FollowAll;
            Color pillColor = followAll ? Theme.Accent : Theme.TextDim;
            _followAllIcon.color = pillColor;
            _followAllText.color = pillColor;

            if (Time.unscaledTime < _nextRowRefresh) return;
            _nextRowRefresh = Time.unscaledTime + RowRefreshSeconds;

            List<BaseLocomotive> list = locos?.Where(l => l != null).ToList() ?? new List<BaseLocomotive>();
            while (_rows.Count < list.Count) _rows.Add(BuildRow());
            for (int i = 0; i < _rows.Count; i++)
            {
                Row row = _rows[i];
                bool used = i < list.Count;
                row.Root.SetActive(used);
                if (!used) continue;
                row.Loco = list[i];
                Populate(row, surface);
            }
            _emptyLabel.gameObject.SetActive(list.Count == 0);
        }

        private void Populate(Row row, MapSurface surface)
        {
            BaseLocomotive loco = row.Loco;
            row.Name.text = loco.DisplayName;
            if (loco.IsStopped(1f))
            {
                row.Speed.text = "Stopped";
                row.Speed.color = Theme.TextDim;
            }
            else
            {
                row.Speed.text = $"{Mathf.Abs(loco.velocity) * 2.23694f:F0} <size=75%><color=#{ColorUtility.ToHtmlStringRGB(Theme.TextDim)}>mph</color></size>";
                row.Speed.color = Theme.Text;
            }

            float? remaining = loco.AutoEngineerPlanner?.RemainingWaypointDistance;
            var parts = new List<string>(2);
            if (remaining.HasValue) parts.Add(Units.DistanceText(remaining.Value) + " to go");
            string area = OpsController.Shared?.ClosestAreaForGamePosition(loco.GetCenterPosition())?.name;
            if (!string.IsNullOrEmpty(area)) parts.Add(area);
            row.Detail.text = parts.Count > 0 ? string.Join("  ·  ", parts) : "—";

            float progress = 0f;
            if (remaining.HasValue)
            {
                if (!_startDistance.TryGetValue(loco, out float start) || remaining.Value > start)
                {
                    start = remaining.Value;
                    _startDistance[loco] = start;
                }
                progress = start > 1f ? 1f - remaining.Value / start : 1f;
            }
            row.Fill.anchorMax = new Vector2(Mathf.Clamp01(progress), 1f);

            bool following = surface.Mode == ViewMode.FollowOne && surface.Target == loco;
            row.Accent.enabled = following;
            row.EyeIcon.color = following ? Theme.Accent : Theme.TextDim;
            row.Eye.SetColors(following ? new Color(Theme.Accent.r, Theme.Accent.g, Theme.Accent.b, 0.16f) : Color.clear, Theme.KeyCapHover);
        }

        private Row BuildRow()
        {
            Row row = new Row();
            RectTransform root = Theme.Rect("Row", _rowsParent);
            row.Root = root.gameObject;
            Image bg = Theme.Background(row.Root, Color.clear, Theme.RoundedSmall, raycast: true);
            row.Click = row.Root.AddComponent<Clickable>();
            row.Click.Background = bg;
            row.Click.SetColors(Color.clear, Theme.RowHover);
            row.Click.OnClick = () => { if (row.Loco != null) FollowRequested?.Invoke(row.Loco); };

            VerticalLayoutGroup v = row.Root.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(8, 6, 6, 7);
            v.spacing = 2f;
            v.childControlWidth = v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;

            // Following indicator: a slim accent bar on the left edge (ignored by layout).
            RectTransform accent = Theme.Rect("Accent", root);
            accent.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            accent.anchorMin = new Vector2(0f, 0f);
            accent.anchorMax = new Vector2(0f, 1f);
            accent.pivot = new Vector2(0f, 0.5f);
            accent.sizeDelta = new Vector2(2f, -10f);
            accent.anchoredPosition = new Vector2(1f, 0f);
            row.Accent = Theme.Background(accent.gameObject, Theme.Accent);

            RectTransform line = HRow(root, "Line", 6f);
            line.GetComponent<HorizontalLayoutGroup>().childAlignment = TextAnchor.MiddleLeft;
            row.Name = Theme.Label(line, "Name", 14f, Theme.Text, FontStyles.Bold);
            Theme.Layout(row.Name, flexibleWidth: 1f);
            row.Speed = Theme.Label(line, "Speed", 13f, Theme.Text, FontStyles.Normal, TextAlignmentOptions.Right);
            Theme.Layout(row.Speed, minWidth: 60f);

            RectTransform eye = Theme.Rect("Follow", line);
            LayoutElement eyeLe = eye.gameObject.AddComponent<LayoutElement>();
            eyeLe.preferredWidth = eyeLe.minWidth = 24f;
            eyeLe.preferredHeight = eyeLe.minHeight = 22f;
            Image eyeBg = Theme.Background(eye.gameObject, Color.clear, Theme.RoundedSmall, raycast: true);
            row.Eye = eye.gameObject.AddComponent<Clickable>();
            row.Eye.Background = eyeBg;
            row.Eye.SetColors(Color.clear, Theme.KeyCapHover);
            row.Eye.OnClick = () => { if (row.Loco != null) FollowRequested?.Invoke(row.Loco); };
            RectTransform icon = Theme.Rect("Icon", eye);
            icon.anchorMin = icon.anchorMax = new Vector2(0.5f, 0.5f);
            icon.sizeDelta = new Vector2(16f, 16f);
            row.EyeIcon = icon.gameObject.AddComponent<Image>();
            row.EyeIcon.sprite = Icons.Eye;
            row.EyeIcon.preserveAspect = true;
            row.EyeIcon.raycastTarget = false;

            row.Detail = Theme.Label(root, "Detail", 11.5f, Theme.TextDim);

            RectTransform track = Theme.Rect("Progress", root);
            LayoutElement trackLe = track.gameObject.AddComponent<LayoutElement>();
            trackLe.preferredHeight = 2f;
            trackLe.flexibleWidth = 1f;
            Theme.Background(track.gameObject, Theme.Track);
            RectTransform fill = Theme.Rect("Fill", track);
            fill.anchorMin = Vector2.zero;
            fill.anchorMax = new Vector2(0f, 1f);
            fill.offsetMin = fill.offsetMax = Vector2.zero;
            Theme.Background(fill.gameObject, new Color(Theme.Accent.r, Theme.Accent.g, Theme.Accent.b, 0.85f));
            row.Fill = fill;

            _emptyLabel.transform.SetAsLastSibling();
            return row;
        }

        private static RectTransform HRow(Transform parent, string name, float spacing)
        {
            RectTransform rt = Theme.Rect(name, parent);
            HorizontalLayoutGroup h = rt.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.spacing = spacing;
            h.childAlignment = TextAnchor.MiddleLeft;
            h.childControlWidth = h.childControlHeight = true;
            h.childForceExpandWidth = false;
            h.childForceExpandHeight = false;
            return rt;
        }

        /// <summary>Small rounded button with an icon and a label.</summary>
        private static (Clickable, Image, TextMeshProUGUI) Pill(Transform parent, Sprite sprite, string text, Action onClick)
        {
            RectTransform rt = HRow(parent, "Pill", 5f);
            HorizontalLayoutGroup h = rt.GetComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(7, 9, 3, 3);
            Image bg = Theme.Background(rt.gameObject, Theme.KeyCap, Theme.RoundedSmall, raycast: true);
            Clickable c = rt.gameObject.AddComponent<Clickable>();
            c.Background = bg;
            c.SetColors(Theme.KeyCap, Theme.KeyCapHover);
            c.OnClick = onClick;
            RectTransform iconRt = Theme.Rect("Icon", rt);
            LayoutElement le = iconRt.gameObject.AddComponent<LayoutElement>();
            le.preferredWidth = le.minWidth = 12f;
            le.preferredHeight = le.minHeight = 12f;
            Image icon = iconRt.gameObject.AddComponent<Image>();
            icon.sprite = sprite;
            icon.preserveAspect = true;
            icon.raycastTarget = false;
            TextMeshProUGUI label = Theme.Label(rt, "Label", 11f, Theme.TextDim);
            label.text = text;
            return (c, icon, label);
        }

        /// <summary>Keycap chip plus a label, clickable as a whole. Returns the label so it can change.</summary>
        private static TextMeshProUGUI KeyHint(Transform parent, string key, string text, Action onClick)
        {
            RectTransform rt = HRow(parent, "Hint " + key, 6f);
            HorizontalLayoutGroup h = rt.GetComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(2, 6, 2, 2);
            Image bg = Theme.Background(rt.gameObject, Color.clear, Theme.RoundedSmall, raycast: true);
            Clickable c = rt.gameObject.AddComponent<Clickable>();
            c.Background = bg;
            c.SetColors(Color.clear, Theme.RowHover);
            c.OnClick = onClick;

            RectTransform cap = HRow(rt, "Key", 0f);
            cap.GetComponent<HorizontalLayoutGroup>().padding = new RectOffset(6, 6, 1, 2);
            Theme.Background(cap.gameObject, Theme.KeyCap, Theme.RoundedSmall);
            Theme.Layout(cap, minWidth: 22f);
            TextMeshProUGUI keyText = Theme.Label(cap, "Text", 10.5f, Theme.Text, FontStyles.Bold, TextAlignmentOptions.Center);
            keyText.text = key;
            Theme.Layout(keyText, flexibleWidth: 1f);

            TextMeshProUGUI label = Theme.Label(rt, "Label", 11.5f, Theme.TextDim);
            label.text = text;
            return label;
        }
    }
}
