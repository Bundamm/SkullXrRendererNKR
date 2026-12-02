using MixedReality.Toolkit;
using MixedReality.Toolkit.UX;
using TMPro;
using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Przycisk UI w goglach. Dodaj do dowolnego przycisku MRTK3 (PressableButton) i wybierz z listy,
    /// co ma robić (Action). Kod przycisku nie zna — przycisk można skopiować (Ctrl+D), przenieść
    /// albo usunąć w prefabie, a akcja zostaje ta sama.
    ///
    /// • Przełączniki (np. Lock all, Voice, narzędzia) same pokazują stan wciśnięcia.
    /// • „Auto Label” podmienia napis na zależny od stanu (np. „Undo: Cut brush”, „Unlock all”).
    ///   Wyłącz, jeśli wolisz własny napis z prefabu.
    /// • W trakcie długiej operacji przycisk jest nieaktywny (poza Cancel, Voice, Lock, panelem).
    /// </summary>
    [RequireComponent(typeof(PressableButton))]
    public class XRActionButton : MonoBehaviour
    {
        [Tooltip("Co robi przycisk.")]
        public XRAction action = XRAction.None;

        [Tooltip("Napis zależny od stanu (np. co cofnie Undo, Lock/Unlock). Wyłącz, żeby zostawić napis z prefabu.")]
        public bool autoLabel = true;

        private PressableButton _button;
        private TMP_Text _label;
        private bool _syncing;

        private void Awake()
        {
            _button = GetComponent<PressableButton>();
            _label = FindLabel(gameObject);
            _button.OnClicked.AddListener(HandleClicked);
        }

        private void OnEnable()
        {
            var ui = HoloLensUIController.Instance;
            if (ui != null) ui.OnStateChanged += Refresh;
            Refresh();
        }

        private void OnDisable()
        {
            var ui = HoloLensUIController.Instance;
            if (ui != null) ui.OnStateChanged -= Refresh;
        }

        private void Start() => Refresh();

        private void HandleClicked()
        {
            if (_syncing) return;
            var ui = HoloLensUIController.Instance;
            if (ui == null)
            {
                Debug.LogWarning("[XRActionButton] Brak HoloLensUIController w scenie — przycisk nic nie zrobi.");
                return;
            }
            ui.Execute(action);
            Refresh();
        }

        private float _nextPoll;

        private void Update()
        {
            // Część stanu (np. historia cofania, gotowość wolumenu) nie ma zdarzenia w kontrolerze —
            // tanio odpytujemy kilka razy na sekundę.
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + 0.25f;
            Refresh();
        }

        public void Refresh()
        {
            var ui = HoloLensUIController.Instance;
            if (ui == null || _button == null) return;

            bool? toggled = ui.GetToggleState(action);
            if (toggled.HasValue)
            {
                // Przełącznik: przycisk sam z siebie się nie przełącza (ToggleType.Button), stan
                // ustawiamy z prawdziwego stanu aplikacji — dzięki temu zgadza się też po zmianie z PC.
                _syncing = true;
                if (_button.ToggleMode != StatefulInteractable.ToggleType.Toggle)
                    _button.ToggleMode = StatefulInteractable.ToggleType.Toggle;
                if (_button.IsToggled != toggled.Value) _button.ForceSetToggled(toggled.Value, false);
                _syncing = false;
            }

            bool busy = ui.session != null && ui.session.IsBusy;
            bool enabledNow = !busy || HoloLensUIController.IsAllowedWhileBusy(action);
            if (_button.enabled != enabledNow) _button.enabled = enabledNow;
            if (_label != null) _label.alpha = enabledNow ? 1f : 0.35f;

            if (autoLabel && _label != null)
            {
                string dynamicLabel = ui.GetDynamicLabel(action);
                if (dynamicLabel != null && _label.text != dynamicLabel) _label.text = dynamicLabel;
            }
        }

        /// <summary>
        /// Napis przycisku MRTK. Pomija pole ikony (UIButtonFontIcon — font z samymi ikonami; wpisany tam
        /// tekst dawał „□”) i bierze pierwszy aktywny napis, a gdy żaden nie jest aktywny — pierwszy w ogóle.
        /// </summary>
        public static TMP_Text FindLabel(GameObject button)
        {
            TMP_Text fallback = null;
            foreach (var text in button.GetComponentsInChildren<TMP_Text>(true))
            {
                if (text.gameObject.name.IndexOf("Icon", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (text.gameObject.activeInHierarchy) return text;
                if (fallback == null) fallback = text;
            }
            return fallback;
        }
    }
}
