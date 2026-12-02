using MixedReality.Toolkit.UX;
using SkullXrRendererNKR.App;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Wskaźnik długiej operacji w goglach: mała grupa w LEWYM DOLNYM rogu pola widzenia, która
    /// łagodnie podąża za głową. Pierścień wypełnia się wraz z postępem, po jego prawej stronie jest
    /// nazwa operacji z procentem, a pod nią duży przycisk Cancel. Odpowiednik na monitorze:
    /// OperatorPanelUI.Progress.cs — oba czytają z App.LongOperation, więc pokazują to samo.
    ///
    /// Decyzje:
    /// • Pokazywany tylko przy aktywnych goglach (XRSettings.isDeviceActive). Bez gogli ten sam
    ///   obraz widać na monitorze, gdzie jest już własny wskaźnik w rogu widoku 3D.
    /// • Rysowany NAD modelem (ZTest Always) — model bywa bliżej niż wskaźnik i by go zasłonił.
    /// • Gdy promień dłoni najedzie na Cancel, wskaźnik przestaje podążać za głową, żeby przycisk
    ///   nie uciekał spod promienia w chwili naciskania.
    /// • Przycisk Cancel to klon przycisku MRTK z menu na dłoni (ta sama interakcja, dźwięk i styl,
    ///   patrz HandMenuController), powiększony do 80x40 mm, żeby łatwo było w niego trafić.
    /// • Tworzy się sam po wczytaniu sceny (Bootstrap), gdy w scenie jest menu na dłoni — nie
    ///   wymaga zmian w scenie.
    /// </summary>
    public class OperationIndicatorXR : MonoBehaviour
    {
        [Header("Placement (relative to the head)")]
        [Tooltip("Distance from the eyes in metres.")]
        public float distance = 1.0f;

        [Tooltip("Horizontal angle of the indicator centre in degrees (negative = left). HoloLens 2 sees about ±21° horizontally.")]
        public float yawOffsetDegrees = -11f;

        [Tooltip("Vertical angle of the indicator centre in degrees (negative = down). HoloLens 2 sees about ±14° vertically.")]
        public float pitchOffsetDegrees = -8f;

        [Tooltip("How quickly the indicator catches up with head movement. Lower = lazier.")]
        public float followSharpness = 4f;

        [Header("Size (millimetres)")]
        public float ringDiameterMM = 36f;
        public Vector2 cancelButtonSizeMM = new Vector2(80f, 40f);
        public float labelWidthMM = 150f;
        public float labelFontSizeMM = 11f;

        [Header("References")]
        [Tooltip("MRTK button to clone for Cancel. Empty = first button found in the hand menu.")]
        public GameObject buttonTemplate;

        [Tooltip("Show the indicator also without a headset (testing in the Editor).")]
        public bool showWithoutHeadset = false;

        private const float GapMM = 8f;

        private GameObject _content;
        private Image _fill;
        private TextMeshProUGUI _label;
        private PressableButton _cancelButton;
        private float _shown;
        private float _opStart = -1f;
        private bool _wasVisible;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (FindObjectOfType<OperationIndicatorXR>(true) != null) return;

            // Wzorzec przycisku Cancel: ze starego menu na dłoni, a gdy go nie ma — z nowego UI w goglach
            // (dowolny przycisk z XRActionButton; sam komponent akcji jest z kopii usuwany w BuildCancel).
            GameObject template = null;
            var handMenu = FindObjectOfType<HandMenuController>(true);
            if (handMenu != null)
            {
                template = handMenu.buttonTemplate;
                if (template == null)
                {
                    var button = handMenu.GetComponentInChildren<PressableButton>(true);
                    if (button != null) template = button.gameObject;
                }
            }
            if (template == null)
            {
                var actionButton = FindObjectOfType<XRActionButton>(true);
                if (actionButton != null) template = actionButton.gameObject;
            }
            if (template == null) return;

            var go = new GameObject("OperationIndicatorXR");
            var indicator = go.AddComponent<OperationIndicatorXR>();
            indicator.buttonTemplate = template;
        }

        private void Start()
        {
            Build();
        }

        // ------------------------------------------------------------------
        #region Budowa

        private void Build()
        {
            float height = Mathf.Max(ringDiameterMM, 24f + 4f + cancelButtonSizeMM.y);
            float width = ringDiameterMM + GapMM + labelWidthMM;

            _content = new GameObject("Content", typeof(RectTransform), typeof(Canvas));
            _content.transform.SetParent(transform, false);

            var canvas = _content.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            // Te same kanały co Canvas menu na dłoni — bez nich zaokrąglone tła przycisku MRTK
            // (shadery Graphics Tools) rysują się błędnie.
            canvas.additionalShaderChannels = AdditionalCanvasShaderChannels.TexCoord1 |
                                              AdditionalCanvasShaderChannels.TexCoord2 |
                                              AdditionalCanvasShaderChannels.TexCoord3 |
                                              AdditionalCanvasShaderChannels.Normal |
                                              AdditionalCanvasShaderChannels.Tangent;
            // Wyższa kolejność niż model w tej samej warstwie sortowania: rysowany po nim, czyli na wierzchu.
            canvas.sortingOrder = 500;

            var root = (RectTransform)_content.transform;
            root.sizeDelta = new Vector2(width, height);
            // 1 jednostka Canvasu = 1 mm, jak w Canvasie menu na dłoni MRTK.
            root.localScale = Vector3.one * 0.001f;

            var onTop = new Material(Canvas.GetDefaultCanvasMaterial()) { name = "OperationIndicatorOnTop" };
            onTop.SetInt("unity_GUIZTestMode", (int)CompareFunction.Always);

            var track = CreateImage(root, "RingTrack");
            var trackRect = track.rectTransform;
            trackRect.anchorMin = trackRect.anchorMax = new Vector2(0f, 0.5f);
            trackRect.pivot = new Vector2(0f, 0.5f);
            trackRect.anchoredPosition = Vector2.zero;
            trackRect.sizeDelta = new Vector2(ringDiameterMM, ringDiameterMM);

            _fill = CreateImage(trackRect, "RingFill");
            var fillRect = _fill.rectTransform;
            fillRect.anchorMin = Vector2.zero;
            fillRect.anchorMax = Vector2.one;
            fillRect.offsetMin = fillRect.offsetMax = Vector2.zero;

            OperationIndicatorGraphics.SetupRing(track, _fill);
            track.material = onTop;
            _fill.material = onTop;

            float textLeft = ringDiameterMM + GapMM;
            var labelGo = new GameObject("Label", typeof(RectTransform));
            labelGo.transform.SetParent(root, false);
            _label = labelGo.AddComponent<TextMeshProUGUI>();
            _label.raycastTarget = false;
            _label.enableWordWrapping = false;
            _label.enableAutoSizing = true;
            _label.fontSizeMax = labelFontSizeMM;
            _label.fontSizeMin = labelFontSizeMM * 0.7f;
            _label.alignment = TextAlignmentOptions.Left;
            _label.color = Color.white;
            var labelRect = (RectTransform)labelGo.transform;
            labelRect.anchorMin = labelRect.anchorMax = new Vector2(0f, 1f);
            labelRect.pivot = new Vector2(0f, 1f);
            labelRect.anchoredPosition = new Vector2(textLeft, 0f);
            labelRect.sizeDelta = new Vector2(labelWidthMM, 24f);
            // fontMaterial tworzy kopię materiału fontu tylko dla tego napisu.
            _label.fontMaterial.SetFloat("unity_GUIZTestMode", (float)CompareFunction.Always);

            BuildCancelButton(root, textLeft);

            _content.SetActive(false);
        }

        private static Image CreateImage(Transform parent, string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return go.AddComponent<Image>();
        }

        private void BuildCancelButton(RectTransform root, float left)
        {
            if (buttonTemplate == null)
            {
                Debug.LogWarning("[OperationIndicatorXR] Brak przycisku-wzorca MRTK — w goglach nie będzie przycisku Cancel. " +
                                 "Wskaż Button Template w Inspektorze albo dodaj menu na dłoni do sceny.");
                return;
            }

            var go = Instantiate(buttonTemplate, root, false);
            go.name = "Btn_Cancel";
            // Kopia przycisku z nowego UI niosłaby jego akcję (np. Undo) — Cancel ma robić tylko Cancel.
            foreach (var action in go.GetComponentsInChildren<XRActionButton>(true)) DestroyImmediate(action);
            go.SetActive(true);

            if (go.transform is RectTransform rect)
            {
                rect.anchorMin = rect.anchorMax = new Vector2(0f, 0f);
                rect.pivot = new Vector2(0f, 0f);
                rect.anchoredPosition = new Vector2(left, 0f);
                rect.sizeDelta = cancelButtonSizeMM;
                rect.localScale = Vector3.one;
                rect.localRotation = Quaternion.identity;
                var p = rect.localPosition;
                rect.localPosition = new Vector3(p.x, p.y, 0f);
            }

            _cancelButton = go.GetComponent<PressableButton>();
            if (_cancelButton != null)
            {
                _cancelButton.ToggleMode = MixedReality.Toolkit.StatefulInteractable.ToggleType.Button;
                // Wzorzec stoi w scenie z własnymi podpięciami (patrz HandMenuController.ClearPersistentListeners).
                for (int i = 0; i < _cancelButton.OnClicked.GetPersistentEventCount(); i++)
                    _cancelButton.OnClicked.SetPersistentListenerState(i, UnityEventCallState.Off);
                _cancelButton.OnClicked.RemoveAllListeners();
                _cancelButton.OnClicked.AddListener(LongOperation.RequestCancel);
            }

            var label = go.GetComponentInChildren<TMP_Text>(true);
            if (label != null) label.text = "Cancel";
        }

        #endregion

        // ------------------------------------------------------------------

        private void LateUpdate()
        {
            if (_content == null) return;

            var cam = Camera.main;
            bool visible = cam != null && LongOperation.IsVisible &&
                           (showWithoutHeadset || UnityEngine.XR.XRSettings.isDeviceActive);

            if (_content.activeSelf != visible) _content.SetActive(visible);
            if (!visible)
            {
                _wasVisible = false;
                return;
            }

            ComputeTargetPose(cam.transform, out Vector3 position, out Quaternion rotation);
            bool holdStill = _cancelButton != null && _cancelButton.isHovered;
            if (!_wasVisible)
            {
                // Pojawia się od razu na miejscu, a nie „przylatuje” z miejsca, gdzie zniknął ostatnio.
                transform.SetPositionAndRotation(position, rotation);
            }
            else if (!holdStill)
            {
                float t = 1f - Mathf.Exp(-followSharpness * Time.unscaledDeltaTime);
                transform.SetPositionAndRotation(Vector3.Lerp(transform.position, position, t),
                                                 Quaternion.Slerp(transform.rotation, rotation, t));
            }
            _wasVisible = true;

            if (!Mathf.Approximately(_opStart, LongOperation.StartTime))
            {
                _opStart = LongOperation.StartTime;
                _shown = 0f;
            }

            _shown = OperationIndicatorGraphics.Smooth(_shown, Time.unscaledDeltaTime);
            _fill.fillAmount = _shown;
            _label.text = LongOperation.Describe(_shown);

            if (_cancelButton != null)
            {
                bool canCancel = LongOperation.CanCancel;
                if (_cancelButton.gameObject.activeSelf != canCancel) _cancelButton.gameObject.SetActive(canCancel);
            }
        }

        /// <summary>
        /// Punkt w stałym kierunku względem głowy, bez przechyłu na boki (roll) — przechylona głowa
        /// nie przechyla napisu. Grupa jest zwrócona przodem do oczu.
        /// </summary>
        private void ComputeTargetPose(Transform head, out Vector3 position, out Quaternion rotation)
        {
            Vector3 forward = head.forward;
            Quaternion level = Mathf.Abs(Vector3.Dot(forward, Vector3.up)) > 0.98f
                ? Quaternion.LookRotation(forward, head.up)
                : Quaternion.LookRotation(forward, Vector3.up);

            // Dodatni kąt X w Unity pochyla w dół, więc ujemny pitchOffsetDegrees (= w dół) trzeba odwrócić.
            Quaternion offset = Quaternion.Euler(-pitchOffsetDegrees, yawOffsetDegrees, 0f);
            Vector3 direction = level * offset * Vector3.forward;

            position = head.position + direction * distance;
            rotation = Quaternion.LookRotation(direction, level * Vector3.up);
        }
    }
}
