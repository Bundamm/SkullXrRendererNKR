using System.Collections.Generic;
using System.Text;
using Cysharp.Threading.Tasks;
using MixedReality.Toolkit;
using MixedReality.Toolkit.UX;
using SkullXrRendererNKR.App;
using TMPro;
using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Lista, która zmienia się w trakcie pracy (wszystkie ID wysp, obiekty, historia Undo, presety).
    /// Wiersze powstają z wiersza-wzorca (Row Template), który stylujesz sam w prefabie — kod tylko go
    /// kopiuje i wpisuje napis. Długie listy są dzielone na strony (przyciski &lt; &gt;) zamiast przewijania,
    /// bo przewijanie dłonią w powietrzu jest mało precyzyjne.
    /// </summary>
    public class XRDynamicList : MonoBehaviour
    {
        public XRListKind kind = XRListKind.Islands;

        [Tooltip("Wiersz-wzorzec: obiekt z PressableButton. Może być schowany (nieaktywny) — kopie są włączane.")]
        public GameObject rowTemplate;

        [Tooltip("Gdzie wstawiać wiersze (obiekt z Grid/Vertical Layout Group). Puste = ten obiekt.")]
        public Transform content;

        [Tooltip("Ile wierszy na stronie.")]
        [Min(1)] public int rowsPerPage = 12;

        [Header("Strony (opcjonalnie)")]
        public PressableButton previousPageButton;
        public PressableButton nextPageButton;
        public TMP_Text pageText;

        [Tooltip("Napis, gdy lista jest pusta. Opcjonalny.")]
        public TMP_Text emptyText;

        private readonly List<GameObject> _rows = new List<GameObject>();
        private string _signature;
        private int _page;
        private float _nextPoll;

        private VolumeSession Session => HoloLensUIController.Instance != null ? HoloLensUIController.Instance.session : null;

        private void Awake()
        {
            if (content == null) content = transform;
            if (rowTemplate != null && rowTemplate.transform.parent == content) rowTemplate.SetActive(false);
            if (previousPageButton != null) previousPageButton.OnClicked.AddListener(() => ChangePage(-1));
            if (nextPageButton != null) nextPageButton.OnClicked.AddListener(() => ChangePage(1));
        }

        private void OnEnable() => _signature = null;

        private void Update()
        {
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + 0.3f;
            var session = Session;
            if (session == null || rowTemplate == null) return;

            string signature = BuildSignature(session);
            if (signature == _signature) return;
            _signature = signature;
            Rebuild(session);
        }

        private void ChangePage(int delta)
        {
            _page += delta;
            _signature = null; // wymusza przebudowę w najbliższym odpytaniu
            _nextPoll = 0f;
        }

        // ------------------------------------------------------------------

        private struct Entry
        {
            public string Label;
            public string Meta;   // druga, mniejsza linia (np. objętość, stan obiektu); może być pusta
            public bool Toggled;
            public bool Interactable;
            public System.Action OnClick;
            public Helpers.VolumeRenderTarget Target; // tylko Objects
        }

        private List<Entry> CollectEntries(VolumeSession session)
        {
            var entries = new List<Entry>();
            switch (kind)
            {
                case XRListKind.Islands:
                    for (int id = 1; id <= HoloLensUIController.MaxIslandId; id++)
                    {
                        float volume = session.IslandVolumeCm3(id);
                        if (volume <= 0f) continue;
                        int captured = id;
                        entries.Add(new Entry
                        {
                            Label = $"Island {id}",
                            Meta = $"{volume:0.##} cm³",
                            Toggled = id == session.IsolatedIslandId && !session.IsAccessoryIsolated,
                            Interactable = true,
                            OnClick = () => session.IsolateIslandAsync(captured).Forget()
                        });
                    }
                    break;

                case XRListKind.Objects:
                    foreach (var target in session.Targets)
                    {
                        var captured = target;
                        entries.Add(new Entry
                        {
                            Label = target.DisplayName,
                            Meta = (target.Visible ? "Visible" : "Hidden") + (target.Locked ? " · locked" : ""),
                            Toggled = target.Visible,
                            Interactable = true,
                            OnClick = () => session.SetTargetVisible(captured, !captured.Visible),
                            Target = target
                        });
                    }
                    break;

                case XRListKind.UndoHistory:
                    foreach (var label in session.UndoStepLabels)
                        entries.Add(new Entry { Label = label, Interactable = false });
                    break;

                case XRListKind.WorkspacePresets:
                    foreach (var preset in session.FullPresets.All)
                    {
                        var captured = preset;
                        entries.Add(new Entry { Label = preset.Name, Interactable = true, OnClick = () => session.ApplyFullPreset(captured) });
                    }
                    break;
                case XRListKind.WindowPresets:
                    foreach (var preset in session.WindowPresets.All)
                    {
                        var captured = preset;
                        entries.Add(new Entry { Label = preset.Name, Interactable = true, OnClick = () => session.ApplyWindowPreset(captured) });
                    }
                    break;
                case XRListKind.VesselPresets:
                    foreach (var preset in session.VesselPresets.All)
                    {
                        var captured = preset;
                        entries.Add(new Entry { Label = preset.Name, Interactable = true, OnClick = () => session.ApplyVesselPreset(captured) });
                    }
                    break;
            }
            return entries;
        }

        private string BuildSignature(VolumeSession session)
        {
            var sb = new StringBuilder();
            sb.Append(_page).Append('|').Append(session.IsBusy).Append('|');
            switch (kind)
            {
                case XRListKind.Islands:
                    sb.Append(session.MaskLabelsVersion).Append('|').Append(session.IsolatedIslandId).Append('|').Append(session.IsAccessoryIsolated);
                    break;
                case XRListKind.Objects:
                    sb.Append(session.LockAll);
                    foreach (var t in session.Targets)
                        sb.Append(t.DisplayName).Append(t.Visible).Append(t.Locked).Append(session.IsBinAligned(t)).Append(';');
                    break;
                default:
                    foreach (var entry in CollectEntries(session)) sb.Append(entry.Label).Append(';');
                    break;
            }
            return sb.ToString();
        }

        private void Rebuild(VolumeSession session)
        {
            foreach (var row in _rows) if (row != null) Destroy(row);
            _rows.Clear();

            var entries = CollectEntries(session);
            int pageCount = Mathf.Max(1, Mathf.CeilToInt(entries.Count / (float)rowsPerPage));
            _page = Mathf.Clamp(_page, 0, pageCount - 1);

            if (pageText != null) pageText.text = pageCount > 1 ? $"{_page + 1} / {pageCount}" : "";
            if (previousPageButton != null) previousPageButton.gameObject.SetActive(pageCount > 1);
            if (nextPageButton != null) nextPageButton.gameObject.SetActive(pageCount > 1);
            if (emptyText != null) emptyText.gameObject.SetActive(entries.Count == 0);

            bool busy = session.IsBusy;
            int start = _page * rowsPerPage;
            int end = Mathf.Min(entries.Count, start + rowsPerPage);
            for (int i = start; i < end; i++)
                _rows.Add(CreateRow(entries[i], session, busy));
        }

        private GameObject CreateRow(Entry entry, VolumeSession session, bool busy)
        {
            var row = Instantiate(rowTemplate, content);
            row.name = "Row_" + entry.Label.Replace('\n', ' ');
            row.SetActive(true);

            var button = FindMainButton(row);
            if (button != null)
            {
                SetLabel(button.gameObject, FormatLabel(entry), button.gameObject);
                button.ToggleMode = StatefulInteractable.ToggleType.Toggle;
                button.ForceSetToggled(entry.Toggled, false);
                button.enabled = entry.Interactable && !busy;
                var onClick = entry.OnClick;
                if (onClick != null)
                    button.OnClicked.AddListener(() =>
                    {
                        onClick();
                        _signature = null; // pokaż nowy stan od razu
                        _nextPoll = 0f;
                    });
            }

            foreach (var part in row.GetComponentsInChildren<XRRowPart>(true))
                SetupPart(part, entry, session, busy);

            return row;
        }

        private void SetupPart(XRRowPart part, Entry entry, VolumeSession session, bool busy)
        {
            var partButton = part.GetComponent<PressableButton>();
            var target = entry.Target;
            if (target == null || partButton == null)
            {
                part.gameObject.SetActive(false);
                return;
            }

            switch (part.part)
            {
                case XRRowPart.Part.Lock:
                    partButton.ToggleMode = StatefulInteractable.ToggleType.Toggle;
                    partButton.ForceSetToggled(target.Locked, false);
                    SetLabel(part.gameObject, target.Locked ? "Locked" : "Lock", part.gameObject);
                    partButton.OnClicked.AddListener(() =>
                    {
                        session.SetTargetLocked(target, !target.Locked);
                        _signature = null;
                        _nextPoll = 0f;
                    });
                    break;

                case XRRowPart.Part.Align:
                    // Nałożenie dotyczy wyłącznie koszy — w innych wierszach przycisk znika.
                    if (!target.IsCutBin)
                    {
                        part.gameObject.SetActive(false);
                        return;
                    }
                    SetLabel(part.gameObject, session.IsBinAligned(target) ? "Move away" : "Overlay", part.gameObject);
                    partButton.OnClicked.AddListener(() =>
                    {
                        session.SetBinAligned(target, !session.IsBinAligned(target));
                        _signature = null;
                        _nextPoll = 0f;
                    });
                    break;
            }
            partButton.enabled = !busy;
        }

        /// <summary>Wiersz jak „List item” z przykładów MRTK3: nagłówek, a pod nim mniejszy, przygaszony meta tekst.</summary>
        private static string FormatLabel(Entry entry) =>
            string.IsNullOrEmpty(entry.Meta) ? entry.Label : $"{entry.Label}\n<size=70%><alpha=#99>{entry.Meta}</size>";

        /// <summary>
        /// Główny przycisk wiersza: PressableButton na samym wierszu, a gdy wiersz jest tylko pojemnikiem —
        /// pierwszy przycisk w środku, który nie jest częścią (XRRowPart).
        /// </summary>
        private static PressableButton FindMainButton(GameObject row)
        {
            var own = row.GetComponent<PressableButton>();
            if (own != null) return own;
            foreach (var candidate in row.GetComponentsInChildren<PressableButton>(true))
                if (candidate.GetComponent<XRRowPart>() == null) return candidate;
            return null;
        }

        /// <summary>
        /// Wpisuje napis w przycisk: pomija pole ikony i napisy należące do innych przycisków w wierszu,
        /// a z pozostałych bierze pierwszy AKTYWNY (przycisk MRTK ma też schowany, zapasowy napis).
        /// </summary>
        private static void SetLabel(GameObject root, string text, GameObject owner)
        {
            TMP_Text fallback = null;
            foreach (var label in root.GetComponentsInChildren<TMP_Text>(true))
            {
                if (label.gameObject.name.IndexOf("Icon", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var nearestButton = label.GetComponentInParent<PressableButton>(true);
                if (nearestButton != null && nearestButton.gameObject != owner) continue;
                if (label.gameObject.activeSelf) { label.text = text; return; }
                if (fallback == null) fallback = label;
            }
            if (fallback != null) fallback.text = text;
        }
    }
}
