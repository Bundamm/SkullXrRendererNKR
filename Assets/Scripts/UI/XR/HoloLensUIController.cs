using System;
using Cysharp.Threading.Tasks;
using SkullXrRendererNKR.App;
using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Jedno miejsce, które WYKONUJE akcje UI w goglach. Przyciski (XRActionButton), suwaki
    /// (XRValueSlider), listy (XRDynamicList), komendy głosowe (XRVoiceCommands) i pasek przy
    /// strukturze (XRContextBar) same niczego nie robią — tylko wołają ten komponent. Dzięki temu
    /// przycisk można dowolnie przenieść, skopiować albo usunąć w prefabie, a zachowanie zostaje to samo.
    ///
    /// Wszystko idzie przez App.VolumeSession — tę samą sesję co panel PC, więc obie warstwy zawsze
    /// pokazują ten sam stan.
    ///
    /// Stan trzymany tutaj (a nie w sesji), bo dotyczy wyłącznie gogli:
    /// • czy głos słucha (Voice), • oczekujące potwierdzenie (Set aside / Move to bin),
    /// • aktywny suwak (dla głosu „more / less”), • ostatni wynik Inspect, • near menu (widoczne, przypięte).
    /// </summary>
    [DisallowMultipleComponent]
    public class HoloLensUIController : MonoBehaviour
    {
        public static HoloLensUIController Instance { get; private set; }

        [Tooltip("Sesja aplikacji. Puste = znajdź automatycznie.")]
        public VolumeSession session;

        [Tooltip("Near menu (panel z zakładkami). Puste = znajdź obiekt z komponentem XRNearMenu.")]
        public XRNearMenu nearMenu;

        [Tooltip("Głos słucha od startu (normalnie wyłączone — włącza się przyciskiem Voice).")]
        public bool voiceEnabledOnStart = false;

        /// <summary>Zmienił się dowolny stan, który pokazują przyciski-przełączniki i teksty.</summary>
        public event Action OnStateChanged;

        public bool VoiceEnabled { get; private set; }
        /// <summary>Wspólny tryb Fine (przełącznik w nagłówku panelu): suwaki bez własnego przycisku Fine biorą go stąd.</summary>
        public bool FineMode { get; private set; }
        public XRAction PendingConfirm { get; private set; } = XRAction.None;
        public string LastInspectReport { get; private set; } = "Pinch the model to read the density there.";
        public XRValueSlider ActiveSlider { get; private set; }

        private void Awake()
        {
            Instance = this;
            if (session == null) session = VolumeSession.Instance;
            if (session == null) session = FindObjectOfType<VolumeSession>();
            if (nearMenu == null) nearMenu = FindObjectOfType<XRNearMenu>(true);
            VoiceEnabled = voiceEnabledOnStart;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void OnEnable()
        {
            if (session == null) return;
            session.OnInspectReport += HandleInspectReport;
            session.OnToolModeChanged += HandleToolChanged;
            session.OnLockChanged += RaiseStateChanged;
            session.OnRenderSettingsChanged += RaiseStateChanged;
            session.OnSegmentationSettingsChanged += RaiseStateChanged;
            session.OnBusyChanged += HandleBusyChanged;
        }

        private void OnDisable()
        {
            if (session == null) return;
            session.OnInspectReport -= HandleInspectReport;
            session.OnToolModeChanged -= HandleToolChanged;
            session.OnLockChanged -= RaiseStateChanged;
            session.OnRenderSettingsChanged -= RaiseStateChanged;
            session.OnSegmentationSettingsChanged -= RaiseStateChanged;
            session.OnBusyChanged -= HandleBusyChanged;
        }

        private void HandleInspectReport(string report)
        {
            LastInspectReport = report;
            RaiseStateChanged();
        }

        private void HandleToolChanged(Helpers.ToolMode mode)
        {
            // Zmiana narzędzia unieważnia pytanie „na pewno?” — dotyczyło wskazania sprzed zmiany.
            PendingConfirm = XRAction.None;
            RaiseStateChanged();
        }

        private void HandleBusyChanged(bool busy) => RaiseStateChanged();

        public void RaiseStateChanged() => OnStateChanged?.Invoke();

        // ------------------------------------------------------------------
        #region Akcje

        /// <summary>Wykonuje akcję. Zwraca false, gdy w tej chwili nie dało się jej wykonać.</summary>
        public bool Execute(XRAction action)
        {
            if (session == null) return false;

            // W trakcie długiej operacji działają tylko akcje, które jej nie dotykają (patrz IsAllowedWhileBusy).
            if (session.IsBusy && !IsAllowedWhileBusy(action)) return false;

            switch (action)
            {
                case XRAction.ToolMove: session.ToolMode = Helpers.ToolMode.Move; break;
                case XRAction.ToolPick: session.ToolMode = Helpers.ToolMode.Picker; break;
                case XRAction.ToolCut: session.ToolMode = Helpers.ToolMode.Cut; break;
                case XRAction.ToolRestore: session.ToolMode = Helpers.ToolMode.RemoveIsland; break;
                case XRAction.ToolRemoveObject: session.ToolMode = Helpers.ToolMode.RemoveObject; break;
                case XRAction.ToolTunnel: session.ToolMode = Helpers.ToolMode.TunnelCut; break;
                case XRAction.ToolInspect: session.ToolMode = Helpers.ToolMode.Inspect; break;

                case XRAction.Undo: session.UndoLastEditAsync().Forget(); break;
                case XRAction.UndoAllCuts: session.ResetCutsAsync().Forget(); break;
                case XRAction.ShowAll: session.ShowWholeVolume(); break;
                case XRAction.Recalculate: session.GenerateMaskAsync().Forget(); break;

                case XRAction.SetAside:
                case XRAction.MoveToBin:
                    // Obie akcje zabierają strukturę z modelu — najpierw pytamy (ustalenie z Tomaszem).
                    if (!session.HasPickedIsland) return false;
                    PendingConfirm = action;
                    break;
                case XRAction.Confirm:
                    return ConfirmPending();
                case XRAction.CancelConfirm:
                    PendingConfirm = XRAction.None;
                    break;

                case XRAction.IslandPrevious: StepIsland(-1); break;
                case XRAction.IslandNext: StepIsland(1); break;
                case XRAction.CancelOperation:
                    if (PendingConfirm != XRAction.None) PendingConfirm = XRAction.None;
                    else LongOperation.RequestCancel();
                    break;

                case XRAction.LockAll: session.LockAll = !session.LockAll; break;
                case XRAction.Voice: VoiceEnabled = !VoiceEnabled; break;
                case XRAction.TogglePanel: if (nearMenu != null) nearMenu.Toggle(); break;
                case XRAction.PinPanel: if (nearMenu != null) nearMenu.SetPinned(!nearMenu.IsPinned); break;
                case XRAction.ResetModelPosition: session.ResetModelPosition(); break;

                case XRAction.ClipEnabled: session.ClipPlaneEnabled = !session.ClipPlaneEnabled; break;
                case XRAction.ClipAxisNext: session.ClipPlaneAxis = (session.ClipPlaneAxis + 1) % 3; break;
                case XRAction.ClipCenter:
                    session.ClipPlaneOffset = 0f;
                    session.ClipPlanePitch = 0f;
                    session.ClipPlaneYaw = 0f;
                    break;
                case XRAction.SoftTissue: session.MorphKeepBackground = !session.MorphKeepBackground; break;
                case XRAction.InvertSelection: session.MorphNegateMask = !session.MorphNegateMask; break;
                case XRAction.EmptySpaceSkipping: session.EmptySpaceSkipping = !session.EmptySpaceSkipping; break;
                case XRAction.QualityAuto: session.RaymarchQuality = LoadDicomData.RaymarchQuality.Auto; break;
                case XRAction.QualityHigh: session.RaymarchQuality = LoadDicomData.RaymarchQuality.High; break;
                case XRAction.QualityMedium: session.RaymarchQuality = LoadDicomData.RaymarchQuality.Medium; break;
                case XRAction.QualityLow: session.RaymarchQuality = LoadDicomData.RaymarchQuality.Low; break;
                case XRAction.VesselColorsReset: session.ResetVesselColors(); break;
                case XRAction.FineMode: FineMode = !FineMode; break;

                default: return false;
            }

            RaiseStateChanged();
            return true;
        }

        private bool ConfirmPending()
        {
            var action = PendingConfirm;
            PendingConfirm = XRAction.None;
            RaiseStateChanged();
            if (!session.HasPickedIsland) return false;
            if (action == XRAction.SetAside) { session.ExtractPickedIslandAsync().Forget(); return true; }
            if (action == XRAction.MoveToBin) { session.DeletePickedIslandAsync().Forget(); return true; }
            return false;
        }

        /// <summary>
        /// Co wolno w trakcie długiej operacji: przerwać ją, przełączyć widok menu, głos i blokadę
        /// położenia (przesuwanie modelu w trakcie operacji jest dozwolone, więc i blokada).
        /// </summary>
        public static bool IsAllowedWhileBusy(XRAction action) =>
            action == XRAction.CancelOperation || action == XRAction.TogglePanel || action == XRAction.PinPanel ||
            action == XRAction.Voice || action == XRAction.LockAll || action == XRAction.CancelConfirm ||
            action == XRAction.FineMode;

        /// <summary>
        /// Czy przełącznik jest teraz „włączony” — dla przycisków-przełączników i podświetlenia
        /// aktywnego narzędzia. Dla akcji, które nie są stanem, zwraca null.
        /// </summary>
        public bool? GetToggleState(XRAction action)
        {
            if (session == null) return null;
            switch (action)
            {
                case XRAction.ToolMove: return session.ToolMode == Helpers.ToolMode.Move;
                case XRAction.ToolPick: return session.ToolMode == Helpers.ToolMode.Picker;
                case XRAction.ToolCut: return session.ToolMode == Helpers.ToolMode.Cut;
                case XRAction.ToolRestore: return session.ToolMode == Helpers.ToolMode.RemoveIsland;
                case XRAction.ToolRemoveObject: return session.ToolMode == Helpers.ToolMode.RemoveObject;
                case XRAction.ToolTunnel: return session.ToolMode == Helpers.ToolMode.TunnelCut;
                case XRAction.ToolInspect: return session.ToolMode == Helpers.ToolMode.Inspect;
                case XRAction.LockAll: return session.LockAll;
                case XRAction.Voice: return VoiceEnabled;
                case XRAction.TogglePanel: return nearMenu != null && nearMenu.IsOpen;
                case XRAction.PinPanel: return nearMenu != null && nearMenu.IsPinned;
                case XRAction.ClipEnabled: return session.ClipPlaneEnabled;
                case XRAction.SoftTissue: return session.MorphKeepBackground;
                case XRAction.InvertSelection: return session.MorphNegateMask;
                case XRAction.EmptySpaceSkipping: return session.EmptySpaceSkipping;
                case XRAction.QualityAuto: return session.RaymarchQuality == LoadDicomData.RaymarchQuality.Auto;
                case XRAction.QualityHigh: return session.RaymarchQuality == LoadDicomData.RaymarchQuality.High;
                case XRAction.QualityMedium: return session.RaymarchQuality == LoadDicomData.RaymarchQuality.Medium;
                case XRAction.QualityLow: return session.RaymarchQuality == LoadDicomData.RaymarchQuality.Low;
                case XRAction.FineMode: return FineMode;
                default: return null;
            }
        }

        /// <summary>Etykieta zależna od stanu (np. co cofnie Undo); null = zostaw etykietę z prefabu.</summary>
        public string GetDynamicLabel(XRAction action)
        {
            if (session == null) return null;
            switch (action)
            {
                case XRAction.Undo: return session.CanUndo ? "Undo: " + session.NextUndoLabel : "Nothing to undo";
                case XRAction.ClipAxisNext: return "Axis: " + ClipAxisName(session.ClipPlaneAxis);
                case XRAction.LockAll: return session.LockAll ? "Unlock all" : "Lock all";
                case XRAction.Voice: return VoiceEnabled ? "Voice on" : "Voice off";
                case XRAction.TogglePanel: return nearMenu != null && nearMenu.IsOpen ? "Close panel" : "Open panel";
                case XRAction.PinPanel: return nearMenu != null && nearMenu.IsPinned ? "Pinned" : "Follow";
                default: return null;
            }
        }

        public static string ClipAxisName(int axis) => axis switch
        {
            0 => "left-right",
            2 => "front-back",
            _ => "up-down"
        };

        /// <summary>Kolejna / poprzednia istniejąca wyspa — tak samo jak przyciski „&lt; &gt;” na PC.</summary>
        public void StepIsland(int direction)
        {
            int from = session.IsolatedIslandId;
            if (from <= 0 || session.IsAccessoryIsolated) from = direction > 0 ? 0 : MaxIslandId + 1;
            for (int id = from + direction; id >= 1 && id <= MaxIslandId; id += direction)
            {
                if (session.IslandVolumeCm3(id) <= 0f) continue;
                session.IsolateIslandAsync(id).Forget();
                return;
            }
        }

        public const int MaxIslandId = 254;

        #endregion

        // ------------------------------------------------------------------
        #region Wartości suwaków

        /// <summary>Domyślny zakres i krok − / + — te same zakresy co suwaki w panelu PC.</summary>
        public static void GetDefaultRange(XRValue value, out float min, out float max, out float step, out string format)
        {
            format = "0";
            switch (value)
            {
                case XRValue.BrushSize: min = 0.5f; max = 25f; step = 0.5f; format = "0.0' mm'"; break;
                case XRValue.CutThreshold: min = -1000f; max = 1000f; step = 10f; format = "0' HU'"; break;
                case XRValue.MaxCutDepth: min = 1f; max = 50f; step = 1f; format = "0' mm'"; break;
                case XRValue.WindowCenter: min = -1000f; max = 2000f; step = 10f; format = "0' HU'"; break;
                case XRValue.WindowWidth: min = 1f; max = 6000f; step = 10f; format = "0' HU'"; break;
                case XRValue.WindowLower: min = -2000f; max = 4000f; step = 10f; format = "0' HU'"; break;
                case XRValue.WindowUpper: min = -1000f; max = 5000f; step = 10f; format = "0' HU'"; break;
                case XRValue.VesselHueLow: min = 0f; max = 1f; step = 0.01f; format = "0.00"; break;
                case XRValue.VesselHueHigh: min = 0f; max = 1f; step = 0.01f; format = "0.00"; break;
                case XRValue.ClipPosition: min = -1f; max = 1f; step = 0.02f; format = "0.00"; break;
                case XRValue.ClipTilt: min = -90f; max = 90f; step = 5f; format = "0'°'"; break;
                case XRValue.ClipRotation: min = -180f; max = 180f; step = 5f; format = "0'°'"; break;
                case XRValue.SurfaceThreshold: min = 0.01f; max = 0.99f; step = 0.01f; format = "0.00"; break;
                case XRValue.VisibleMaterial: min = -500f; max = 500f; step = 5f; format = "0' HU'"; break;
                case XRValue.BoneThreshold: min = -200f; max = 1500f; step = 10f; format = "0' HU'"; break;
                case XRValue.SeparationRadius: min = 0f; max = 10f; step = 1f; break;
                case XRValue.EdgeExpansion: min = 0f; max = 10f; step = 1f; break;
                default: min = 0f; max = 1f; step = 0.1f; break;
            }
        }

        /// <summary>Nazwa wartości po angielsku — dla tekstu aktywnego suwaka i domyślnej etykiety.</summary>
        public static string GetValueName(XRValue value) => value switch
        {
            XRValue.BrushSize => "Brush size",
            XRValue.CutThreshold => "Cut density threshold",
            XRValue.MaxCutDepth => "Max cut depth",
            XRValue.WindowCenter => "Window center",
            XRValue.WindowWidth => "Window width",
            XRValue.WindowLower => "Lower bound",
            XRValue.WindowUpper => "Upper bound",
            XRValue.VesselHueLow => "Lower density hue",
            XRValue.VesselHueHigh => "Higher density hue",
            XRValue.ClipPosition => "Clip position",
            XRValue.ClipTilt => "Clip tilt",
            XRValue.ClipRotation => "Clip rotation",
            XRValue.SurfaceThreshold => "Surface threshold",
            XRValue.VisibleMaterial => "Visible material",
            XRValue.BoneThreshold => "Bone threshold",
            XRValue.SeparationRadius => "Separation radius",
            XRValue.EdgeExpansion => "Edge expansion",
            _ => value.ToString()
        };

        /// <summary>Czy wartość jest liczbą całkowitą (promienie morfologii).</summary>
        public static bool IsInteger(XRValue value) =>
            value == XRValue.SeparationRadius || value == XRValue.EdgeExpansion;

        public float GetValue(XRValue value)
        {
            if (session == null) return 0f;
            switch (value)
            {
                case XRValue.BrushSize: return session.BrushRadiusMM;
                case XRValue.CutThreshold: return session.CutThresholdHU;
                case XRValue.MaxCutDepth: return session.MaxCutDepthMM;
                case XRValue.WindowCenter: return session.WindowCenterHU;
                case XRValue.WindowWidth: return session.WindowWidthHU;
                case XRValue.WindowLower: return session.WindowCenterHU - session.WindowWidthHU / 2f;
                case XRValue.WindowUpper: return session.WindowCenterHU + session.WindowWidthHU / 2f;
                case XRValue.VesselHueLow: return session.VesselHueLow;
                case XRValue.VesselHueHigh: return session.VesselHueHigh;
                case XRValue.ClipPosition: return session.ClipPlaneOffset;
                case XRValue.ClipTilt: return session.ClipPlanePitch;
                case XRValue.ClipRotation: return session.ClipPlaneYaw;
                case XRValue.SurfaceThreshold: return session.SurfaceThreshold;
                case XRValue.VisibleMaterial: return session.VisibleMaterialThresholdHU;
                case XRValue.BoneThreshold: return session.MorphThresholdHU;
                case XRValue.SeparationRadius: return session.MorphErosionRadius;
                case XRValue.EdgeExpansion: return session.MorphExpandRadius;
                default: return 0f;
            }
        }

        public void SetValue(XRValue value, float v)
        {
            if (session == null || session.IsBusy) return;
            switch (value)
            {
                case XRValue.BrushSize: session.BrushRadiusMM = v; break;
                case XRValue.CutThreshold: session.CutThresholdHU = v; break;
                case XRValue.MaxCutDepth: session.MaxCutDepthMM = v; break;
                case XRValue.WindowCenter: session.WindowCenterHU = v; break;
                case XRValue.WindowWidth: session.WindowWidthHU = v; break;
                case XRValue.WindowLower: SetWindowBounds(v, null); break;
                case XRValue.WindowUpper: SetWindowBounds(null, v); break;
                case XRValue.VesselHueLow: session.VesselHueLow = v; break;
                case XRValue.VesselHueHigh: session.VesselHueHigh = v; break;
                case XRValue.ClipPosition: session.ClipPlaneOffset = v; break;
                case XRValue.ClipTilt: session.ClipPlanePitch = v; break;
                case XRValue.ClipRotation: session.ClipPlaneYaw = v; break;
                case XRValue.SurfaceThreshold: session.SurfaceThreshold = v; break;
                case XRValue.VisibleMaterial: session.VisibleMaterialThresholdHU = v; break;
                case XRValue.BoneThreshold: session.MorphThresholdHU = v; break;
                case XRValue.SeparationRadius: session.MorphErosionRadius = Mathf.RoundToInt(v); break;
                case XRValue.EdgeExpansion: session.MorphExpandRadius = Mathf.RoundToInt(v); break;
            }
        }

        /// <summary>To samo przeliczenie granic okna na środek i szerokość co w panelu PC (SetWindowBounds).</summary>
        private void SetWindowBounds(float? low, float? high)
        {
            float currentLow = session.WindowCenterHU - session.WindowWidthHU / 2f;
            float currentHigh = session.WindowCenterHU + session.WindowWidthHU / 2f;
            float lo = low ?? currentLow;
            float hi = high ?? currentHigh;
            if (hi - lo < 1f)
            {
                if (low.HasValue) lo = hi - 1f;
                else hi = lo + 1f;
            }
            float width = Mathf.Clamp(hi - lo, 1f, 6000f);
            float center = Mathf.Clamp(low.HasValue ? hi - width / 2f : lo + width / 2f, -1000f, 2000f);
            session.WindowWidthHU = width;
            session.WindowCenterHU = center;
        }

        /// <summary>Suwak, którym ostatnio sterowano — jego zmieniają komendy głosowe „more / less”.</summary>
        public void SetActiveSlider(XRValueSlider slider)
        {
            if (ActiveSlider == slider) return;
            ActiveSlider = slider;
            RaiseStateChanged();
        }

        #endregion
    }
}
