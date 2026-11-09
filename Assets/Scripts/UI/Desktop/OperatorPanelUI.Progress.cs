using SkullXrRendererNKR.App;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SkullXrRendererNKR.UI.Desktop
{
    /// <summary>
    /// Wskaźnik długiej operacji w LEWYM DOLNYM rogu widoku 3D (panel stoi po prawej): wypełniający
    /// się pierścień, po prawej od niego nazwa operacji z procentem, pod nią przycisk Cancel.
    /// Pojawia się dopiero, gdy operacja trwa dłużej niż LongOperation.ShowDelaySeconds — krótkie
    /// kliknięcia nie migają. Odpowiednik w goglach: UI.XR.OperationIndicatorXR.
    /// </summary>
    public partial class OperatorPanelUI
    {
        private const float ProgressRingSize = 44f;

        private GameObject _progressRoot;
        private Image _progressFill;
        private TextMeshProUGUI _progressLabel;
        private Button _progressCancel;
        private float _progressShown;
        private float _progressOpStart = -1f;

        private void BuildProgressIndicator()
        {
            var box = DesktopUIFactory.CreatePanel(_canvas.transform, "OperationProgress",
                                                   new Color(0.05f, 0.05f, 0.06f, 0.75f));
            var boxRect = (RectTransform)box.transform;
            boxRect.anchorMin = new Vector2(0f, 0f);
            boxRect.anchorMax = new Vector2(0f, 0f);
            boxRect.pivot = new Vector2(0f, 0f);
            boxRect.anchoredPosition = new Vector2(12f, 12f);
            boxRect.sizeDelta = new Vector2(340f, 72f);
            _progressRoot = box.gameObject;

            var track = DesktopUIFactory.CreatePanel(box.transform, "RingTrack", Color.white);
            var trackRect = (RectTransform)track.transform;
            trackRect.anchorMin = trackRect.anchorMax = new Vector2(0f, 0.5f);
            trackRect.pivot = new Vector2(0f, 0.5f);
            trackRect.anchoredPosition = new Vector2(14f, 0f);
            trackRect.sizeDelta = new Vector2(ProgressRingSize, ProgressRingSize);

            _progressFill = DesktopUIFactory.CreatePanel(track.transform, "RingFill", Color.white);
            DesktopUIFactory.Stretch((RectTransform)_progressFill.transform);
            OperationIndicatorGraphics.SetupRing(track, _progressFill);

            float textLeft = 14f + ProgressRingSize + 12f;
            _progressLabel = DesktopUIFactory.CreateText(box.transform, "", 15f, FontStyles.Normal,
                                                         TextAlignmentOptions.Left);
            _progressLabel.raycastTarget = false;
            _progressLabel.enableWordWrapping = false;
            _progressLabel.overflowMode = TextOverflowModes.Ellipsis;
            var labelRect = (RectTransform)_progressLabel.transform;
            labelRect.anchorMin = new Vector2(0f, 1f);
            labelRect.anchorMax = new Vector2(1f, 1f);
            labelRect.pivot = new Vector2(0f, 1f);
            labelRect.offsetMin = new Vector2(textLeft, -34f);
            labelRect.offsetMax = new Vector2(-10f, -8f);

            _progressCancel = DesktopUIFactory.CreateButton(box.transform, "Cancel", LongOperation.RequestCancel,
                                                            DesktopUIFactory.Palette.PanelAlt, 26f);
            DesktopUIFactory.AddTooltip(_progressCancel,
                "Stop the operation and return to the state from before it started.");
            var cancelRect = (RectTransform)_progressCancel.transform;
            cancelRect.anchorMin = cancelRect.anchorMax = new Vector2(0f, 0f);
            cancelRect.pivot = new Vector2(0f, 0f);
            cancelRect.anchoredPosition = new Vector2(textLeft, 8f);
            cancelRect.sizeDelta = new Vector2(96f, 26f);
            _progressCancel.GetComponentInChildren<TextMeshProUGUI>().fontSize = 13f;

            _progressRoot.SetActive(false);
        }

        private void UpdateProgressIndicator()
        {
            if (_progressRoot == null) return;

            bool visible = LongOperation.IsVisible;

            // Zasłona panelu blokuje kliknięcia od pierwszej klatki operacji (HandleBusyChanged), ale
            // przyciemnia się dopiero razem z pojawieniem się wskaźnika — inaczej każde szybkie
            // kliknięcie mrugałoby całym panelem.
            if (_busyOverlay != null && _busyOverlay.gameObject.activeSelf)
            {
                var c = _busyOverlay.color;
                float alpha = visible ? 0.55f : 0f;
                if (!Mathf.Approximately(c.a, alpha)) _busyOverlay.color = new Color(c.r, c.g, c.b, alpha);
            }

            if (_progressRoot.activeSelf != visible) _progressRoot.SetActive(visible);
            if (!visible) return;

            if (!Mathf.Approximately(_progressOpStart, LongOperation.StartTime))
            {
                _progressOpStart = LongOperation.StartTime;
                _progressShown = 0f;
            }

            _progressShown = OperationIndicatorGraphics.Smooth(_progressShown, Time.unscaledDeltaTime);
            _progressFill.fillAmount = _progressShown;
            _progressLabel.text = LongOperation.Describe(_progressShown);

            bool canCancel = LongOperation.CanCancel;
            if (_progressCancel.gameObject.activeSelf != canCancel) _progressCancel.gameObject.SetActive(canCancel);
        }
    }
}
