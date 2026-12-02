using MixedReality.Toolkit;
using MixedReality.Toolkit.UX;
using TMPro;
using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Suwak UI w goglach. Dodaj do suwaka MRTK3 (Slider, np. z prefabu CanvasSlider) i wybierz z listy,
    /// którą wartość ustawia (Value). Opcjonalnie podepnij przyciski − / + / Fine i teksty.
    ///
    /// Precyzja (ustalenia z Tomaszem):
    /// • − / + zmieniają wartość o jeden krok (Step).
    /// • Fine: gdy włączony, ten sam ruch dłoni przesuwa wartość „Fine Factor” razy mniej
    ///   (domyślnie 5×) — drżenie ręki prawie nie zmienia wartości.
    /// • Głos „more / less” zmienia o krok wartość suwaka, którym ostatnio sterowano.
    ///
    /// Suwak MRTK pracuje zawsze w zakresie 0..1, a przeliczenie na prawdziwy zakres robi ten skrypt.
    /// Powód: MRTK3 (4.0.0-pre.1, Slider.OnSelectEntered) zapamiętuje przy chwyceniu wartość w jednostkach
    /// suwaka, a potem dodaje do niej ruch dłoni jak do wartości 0..1 — przy zakresie innym niż 0..1
    /// suwak skakał przy chwyceniu.
    /// </summary>
    [RequireComponent(typeof(Slider))]
    public class XRValueSlider : MonoBehaviour
    {
        [Tooltip("Którą wartość ustawia suwak.")]
        public XRValue value = XRValue.None;

        [Tooltip("Zakres i krok jak na suwaku w panelu PC. Wyłącz, żeby ustawić własne poniżej.")]
        public bool useDefaultRange = true;
        public float min = 0f;
        public float max = 1f;
        [Tooltip("O ile zmieniają wartość przyciski − / + i głos „more / less”.")]
        public float step = 0.1f;

        [Tooltip("Ile razy wolniej zmienia się wartość w trybie Fine.")]
        [Range(2f, 20f)] public float fineFactor = 5f;

        [Header("Opcjonalne elementy (puste = brak)")]
        [Tooltip("Napis z nazwą suwaka. Uzupełniany nazwą wartości, gdy jest pusty.")]
        public TMP_Text nameText;
        [Tooltip("Napis z aktualną wartością, np. „5.0 mm”.")]
        public TMP_Text valueText;
        public PressableButton minusButton;
        public PressableButton plusButton;
        [Tooltip("Przełącznik trybu Fine.")]
        public PressableButton fineButton;

        private Slider _slider;
        private bool _suppress;
        private bool _fineAnchored;
        private float _fineBase, _fineRawStart;
        private float _nextSync;
        private string _format = "0";

        // Własny przycisk Fine (jeśli podpięty) ma pierwszeństwo; bez niego działa wspólny Fine z nagłówka panelu.
        public bool FineMode => fineButton != null
            ? fineButton.IsToggled
            : HoloLensUIController.Instance != null && HoloLensUIController.Instance.FineMode;
        public string DisplayName => HoloLensUIController.GetValueName(value);

        private void Awake()
        {
            _slider = GetComponent<Slider>();
            ApplyRange();

            _slider.MinValue = 0f;
            _slider.MaxValue = 1f;
            _slider.UseSliderStepDivisions = false;
            _slider.OnValueUpdated.AddListener(HandleSliderMoved);
            _slider.selectEntered.AddListener(_ =>
            {
                _fineAnchored = false;
                HoloLensUIController.Instance?.SetActiveSlider(this);
            });

            if (minusButton != null) minusButton.OnClicked.AddListener(() => Step(-1));
            if (plusButton != null) plusButton.OnClicked.AddListener(() => Step(1));
            if (fineButton != null) fineButton.ToggleMode = StatefulInteractable.ToggleType.Toggle;

            if (nameText != null && string.IsNullOrWhiteSpace(nameText.text)) nameText.text = DisplayName;
        }

        private void ApplyRange()
        {
            HoloLensUIController.GetDefaultRange(value, out float dMin, out float dMax, out float dStep, out _format);
            if (useDefaultRange)
            {
                min = dMin;
                max = dMax;
                step = dStep;
            }
        }

        private void OnEnable() => SyncFromApp();

        private void Update()
        {
            if (Time.unscaledTime < _nextSync) return;
            _nextSync = Time.unscaledTime + 0.2f;
            SyncFromApp();
        }

        /// <summary>
        /// Odświeża pozycję suwaka z aplikacji (wartość mogła zmienić się na PC albo głosem). W trakcie
        /// chwytania nie ruszamy suwaka — przeskoczyłby spod palca.
        /// </summary>
        private void SyncFromApp()
        {
            var ui = HoloLensUIController.Instance;
            if (ui == null || _slider == null) return;

            bool busy = ui.session != null && ui.session.IsBusy;
            if (_slider.enabled == busy) _slider.enabled = !busy;
            if (minusButton != null && minusButton.enabled == busy) minusButton.enabled = !busy;
            if (plusButton != null && plusButton.enabled == busy) plusButton.enabled = !busy;

            float current = ui.GetValue(value);
            if (!_slider.isSelected)
            {
                _suppress = true;
                _slider.Value = ToNormalized(current);
                _suppress = false;
            }
            UpdateValueText(current);
        }

        private void HandleSliderMoved(SliderEventData data)
        {
            // MRTK Slider.Start() wysyła OnValueUpdated z wartością z prefabu (bez ruchu dłoni).
            // Bez tego warunku każdy suwak przy pierwszym pokazaniu nadpisywał ustawienie aplikacji
            // (kolor naczyń, okno gęstości, progi). Wartość zmienia tylko chwyt; − / + idą przez Step().
            if (_suppress || _slider == null || !_slider.isSelected) return;
            var ui = HoloLensUIController.Instance;
            if (ui == null) return;
            ui.SetActiveSlider(this);

            float normalized = data.NewValue;
            if (FineMode && _slider.isSelected)
            {
                if (!_fineAnchored)
                {
                    // Pierwsza klatka chwytu: punkt odniesienia to wartość SPRZED chwytu, a nie miejsce,
                    // w które MRTK „przeskoczył” suwak pod palec.
                    _fineAnchored = true;
                    _fineRawStart = data.NewValue;
                    _fineBase = ToNormalized(ui.GetValue(value));
                }
                normalized = Mathf.Clamp01(_fineBase + (data.NewValue - _fineRawStart) / fineFactor);
                _suppress = true;
                _slider.Value = normalized;
                _suppress = false;
            }

            float real = FromNormalized(normalized);
            ui.SetValue(value, real);
            UpdateValueText(ui.GetValue(value));
        }

        /// <summary>Zmiana o jeden krok (przyciski − / + i głos „more / less”).</summary>
        public void Step(int direction)
        {
            var ui = HoloLensUIController.Instance;
            if (ui == null) return;
            ui.SetActiveSlider(this);
            float next = Mathf.Clamp(ui.GetValue(value) + direction * step, min, max);
            if (HoloLensUIController.IsInteger(value)) next = Mathf.Round(next);
            ui.SetValue(value, next);
            SyncFromApp();
        }

        private float ToNormalized(float real) =>
            Mathf.Approximately(max, min) ? 0f : Mathf.Clamp01((real - min) / (max - min));

        private float FromNormalized(float normalized)
        {
            float real = min + normalized * (max - min);
            return HoloLensUIController.IsInteger(value) ? Mathf.Round(real) : real;
        }

        public string FormatValue(float real) => real.ToString(_format, System.Globalization.CultureInfo.InvariantCulture);

        public string CurrentValueText =>
            HoloLensUIController.Instance != null ? FormatValue(HoloLensUIController.Instance.GetValue(value)) : "";

        private void UpdateValueText(float real)
        {
            if (valueText == null) return;
            string text = FormatValue(real);
            if (valueText.text != text) valueText.text = text;
        }
    }
}
