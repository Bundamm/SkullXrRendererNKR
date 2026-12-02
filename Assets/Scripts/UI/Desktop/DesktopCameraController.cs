using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace SkullXrRendererNKR.UI.Desktop
{
    /// <summary>
    /// Kamera na PC (bez gogli), sterowana jak widok sceny w edytorze Unity:
    /// • prawy przycisk + ruch myszy — rozglądanie się (obrót kamery w miejscu),
    /// • prawy przycisk + W/S/A/D — lot do przodu/tyłu/w bok, Q/E — w dół/w górę, Shift — szybciej,
    /// • środkowy przycisk + ruch myszy — przesunięcie widoku (pan),
    /// • kółko — przybliżenie/oddalenie wzdłuż kierunku patrzenia (Ctrl + kółko w narzędziu Move
    ///   należy do skalowania modelu, patrz VolumePicker.HandleMouseMove).
    /// Celowo NIE krąży wokół jednego modelu: model rozpada się na kilka obiektów, które trzeba móc
    /// oglądać osobno, a orbita wokół jednego punktu by w tym przeszkadzała.
    ///
    /// Decyzje:
    /// • Działa tylko bez aktywnych gogli (XRSettings.isDeviceActive). Przy Holographic Remoting kamerą
    ///   steruje głowa; osobna kamera operatora jest na późniejszej liście.
    /// • Przesuwa cały rig XR (XROrigin), a nie samą kamerę — kamerę ustawia TrackedPoseDriver i przy
    ///   podłączeniu gogli nadpisałby jej położenie. Gdy gogle się włączą, rig wraca do pozycji
    ///   startowej, żeby głowa nie zaczynała w miejscu, do którego doleciała kamera na PC.
    /// • W/S/A/D działają tylko z wciśniętym prawym przyciskiem — tak jak w Unity — więc nie gryzą się
    ///   z pisaniem w polach tekstowych panelu (nazwa presetu, adres IP).
    /// • Naciśnięcie nad panelem operatora nie zaczyna ruchu kamery, a kółko nad panelem przewija panel.
    /// • Tworzy się sam po wczytaniu sceny (Bootstrap) — nie wymaga zmian w scenie.
    /// </summary>
    public class DesktopCameraController : MonoBehaviour
    {
        [Tooltip("Stopnie obrotu kamery na piksel ruchu myszy (prawy przycisk).")]
        public float lookDegreesPerPixel = 0.15f;

        [Tooltip("Prędkość lotu W/S/A/D/Q/E w metrach na sekundę.")]
        public float flySpeed = 1.0f;

        [Tooltip("Mnożnik prędkości lotu z wciśniętym Shift.")]
        public float fastMultiplier = 3f;

        [Tooltip("Metry przesunięcia widoku na piksel ruchu myszy (środkowy przycisk).")]
        public float panMetersPerPixel = 0.002f;

        [Tooltip("Metry przybliżenia na jeden ząbek kółka.")]
        public float zoomMetersPerNotch = 0.1f;

        private Camera _camera;
        private Transform _rig;
        private Vector3 _rigStartPosition;
        private Quaternion _rigStartRotation;
        private bool _looking, _panning;
        private bool _wasXrActive;
        private readonly List<RaycastResult> _uiHits = new List<RaycastResult>();
        private static DesktopCameraController s_instance;

        /// <summary>Kamera wraca do pozycji startowej (przycisk „Reset camera” w panelu, klawisz Home).</summary>
        public static void ResetCamera()
        {
            if (s_instance == null || s_instance._rig == null) return;
            s_instance._rig.SetPositionAndRotation(s_instance._rigStartPosition, s_instance._rigStartRotation);
            s_instance._looking = s_instance._panning = false;
        }

        private void Awake() => s_instance = this;

        private void OnDestroy()
        {
            if (s_instance == this) s_instance = null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (FindObjectOfType<DesktopCameraController>(true) != null) return;
            if (Camera.main == null) return;
            new GameObject("DesktopCameraController").AddComponent<DesktopCameraController>();
        }

        private void Start()
        {
            _camera = Camera.main;
            if (_camera == null) { enabled = false; return; }
            _rig = FindRig(_camera.transform);
            _rigStartPosition = _rig.position;
            _rigStartRotation = _rig.rotation;
        }

        /// <summary>
        /// Rig XR rozpoznany po nazwie typu (XROrigin), żeby nie wiązać skryptu z assembly XR Core
        /// Utilities. Bez rigu (np. zwykła kamera w innej scenie) ruszamy samą kamerą.
        /// </summary>
        private static Transform FindRig(Transform camera)
        {
            for (var t = camera; t != null; t = t.parent)
                foreach (var component in t.GetComponents<MonoBehaviour>())
                    if (component != null && component.GetType().Name == "XROrigin")
                        return t;
            return camera;
        }

        private void Update()
        {
            bool xrActive = UnityEngine.XR.XRSettings.isDeviceActive;
            if (xrActive)
            {
                if (!_wasXrActive)
                {
                    _rig.SetPositionAndRotation(_rigStartPosition, _rigStartRotation);
                    _looking = _panning = false;
                }
                _wasXrActive = true;
                return;
            }
            _wasXrActive = false;

            var mouse = Mouse.current;
            if (mouse == null) return;
            var keyboard = Keyboard.current;

            // Home = reset kamery, ale nie w trakcie pisania w polu tekstowym panelu.
            if (keyboard != null && keyboard.homeKey.wasPressedThisFrame && !IsTypingInField())
            {
                ResetCamera();
                return;
            }

            if (mouse.rightButton.wasPressedThisFrame && !IsPointerOverUI(mouse)) _looking = true;
            if (!mouse.rightButton.isPressed) _looking = false;
            if (mouse.middleButton.wasPressedThisFrame && !IsPointerOverUI(mouse)) _panning = true;
            if (!mouse.middleButton.isPressed) _panning = false;

            Transform cam = _camera.transform;
            Vector2 delta = mouse.delta.ReadValue();

            if (_looking)
            {
                // Obrót wokół pozycji kamery: odchylenie wokół pionu świata, pochylenie wokół osi
                // „w prawo” kamery — tak jak w widoku sceny, bez przechylania horyzontu.
                _rig.RotateAround(cam.position, Vector3.up, delta.x * lookDegreesPerPixel);
                _rig.RotateAround(cam.position, cam.right, -delta.y * lookDegreesPerPixel);

                if (keyboard != null)
                {
                    Vector3 move = Vector3.zero;
                    if (keyboard.wKey.isPressed) move += cam.forward;
                    if (keyboard.sKey.isPressed) move -= cam.forward;
                    if (keyboard.dKey.isPressed) move += cam.right;
                    if (keyboard.aKey.isPressed) move -= cam.right;
                    if (keyboard.eKey.isPressed) move += Vector3.up;
                    if (keyboard.qKey.isPressed) move -= Vector3.up;
                    float speed = flySpeed * (keyboard.shiftKey.isPressed ? fastMultiplier : 1f);
                    if (move.sqrMagnitude > 0f) _rig.position += move.normalized * speed * Time.unscaledDeltaTime;
                }
            }
            else if (_panning)
            {
                _rig.position += (-cam.right * delta.x - cam.up * delta.y) * panMetersPerPixel;
            }

            float scroll = mouse.scroll.ReadValue().y;
            bool ctrl = keyboard != null && keyboard.ctrlKey.isPressed;
            if (Mathf.Abs(scroll) > 0.01f && !ctrl && !IsPointerOverUI(mouse))
            {
                // Windows zgłasza zwykle 120 jednostek na ząbek, część konfiguracji ±1 — patrz
                // VolumePicker.HandleMouseMove, ta sama zasada.
                float notches = Mathf.Sign(scroll) * Mathf.Max(1f, Mathf.Abs(scroll) / 120f);
                _rig.position += cam.forward * notches * zoomMetersPerNotch;
            }
        }

        private static bool IsTypingInField()
        {
            var selected = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            return selected != null && selected.GetComponent<TMPro.TMP_InputField>() != null;
        }

        private bool IsPointerOverUI(Mouse mouse)
        {
            var eventSystem = EventSystem.current;
            if (eventSystem == null) return false;
            var data = new PointerEventData(eventSystem) { position = mouse.position.ReadValue() };
            _uiHits.Clear();
            eventSystem.RaycastAll(data, _uiHits);
            int uiLayer = LayerMask.NameToLayer("UI");
            for (int i = 0; i < _uiHits.Count; i++)
                if (_uiHits[i].gameObject.layer == uiLayer) return true;
            return false;
        }
    }
}
