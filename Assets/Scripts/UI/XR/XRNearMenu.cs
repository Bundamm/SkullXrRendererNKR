using MixedReality.Toolkit.SpatialManipulation;
using SkullXrRendererNKR.App;
using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Near menu (panel z zakładkami) w goglach: otwieranie i zamykanie, przypinanie (Pinned = stoi
    /// w miejscu, Follow = łagodnie podąża za głową) i blokada Lock all.
    ///
    /// • Otwarcie stawia panel przed użytkownikiem (odległość i przesunięcie w Inspektorze) — panel
    ///   otwarty gdzieś za plecami byłby nie do znalezienia.
    /// • Lock all: panel zostaje przypięty i nie da się go chwycić za belkę (ObjectManipulator), tak jak
    ///   modele. Po odblokowaniu wraca wybór użytkownika (Pinned / Follow).
    /// • Podążanie realizuje solver RadialView z prefabu MRTK3 NearMenuBase — tu jest tylko włączany
    ///   i wyłączany.
    /// </summary>
    [DisallowMultipleComponent]
    public class XRNearMenu : MonoBehaviour
    {
        [Tooltip("Panel otwarty przy starcie aplikacji.")]
        public bool openOnStart = false;

        [Tooltip("Przy otwarciu panel jest przypięty (stoi w miejscu). Wyłącz, jeśli ma od razu podążać za głową.")]
        public bool startPinned = true;

        [Tooltip("Odległość panelu od oczu przy otwarciu (metry).")]
        public float openDistance = 0.5f;

        [Tooltip("Przesunięcie przy otwarciu względem środka widoku (metry): x w prawo, y w górę. Domyślnie w lewo i w dół, żeby nie zasłaniał modelu.")]
        public Vector2 openOffset = new Vector2(-0.15f, -0.08f);

        private RadialView _follow;
        private SolverHandler _solverHandler;
        private ObjectManipulator _grab;
        private bool _userPinned;
        private VolumeSession _session;

        public bool IsOpen => gameObject.activeSelf;
        public bool IsPinned => _userPinned || IsLocked;
        private bool IsLocked => _session != null && _session.LockAll;

        private void Awake()
        {
            _follow = GetComponentInChildren<RadialView>(true);
            _solverHandler = GetComponentInChildren<SolverHandler>(true);
            _grab = GetComponentInChildren<ObjectManipulator>(true);
            _session = VolumeSession.Instance != null ? VolumeSession.Instance : FindObjectOfType<VolumeSession>();
            _userPinned = startPinned;
        }

        private void Start()
        {
            if (_session != null) _session.OnLockChanged += ApplyState;
            ApplyState();
            if (openOnStart) Open();
            else gameObject.SetActive(false);
        }

        private void OnDestroy()
        {
            if (_session != null) _session.OnLockChanged -= ApplyState;
        }

        public void Toggle()
        {
            if (IsOpen) Close();
            else Open();
        }

        public void Open()
        {
            var cam = Camera.main;
            // Pod Lock all panel też ma stać tam, gdzie go zostawiono — nie przestawiamy go przy otwarciu.
            if (cam != null && !IsLocked)
            {
                Transform head = cam.transform;
                Vector3 forward = Vector3.ProjectOnPlane(head.forward, Vector3.up).normalized;
                if (forward.sqrMagnitude < 0.001f) forward = head.forward;
                Vector3 right = Vector3.Cross(Vector3.up, forward);
                transform.position = head.position + forward * openDistance + right * openOffset.x + Vector3.up * openOffset.y;
                transform.rotation = Quaternion.LookRotation(transform.position - head.position, Vector3.up);
            }
            gameObject.SetActive(true);
            ApplyState();
            HoloLensUIController.Instance?.RaiseStateChanged();
        }

        public void Close()
        {
            gameObject.SetActive(false);
            HoloLensUIController.Instance?.RaiseStateChanged();
        }

        public void SetPinned(bool pinned)
        {
            _userPinned = pinned;
            ApplyState();
            HoloLensUIController.Instance?.RaiseStateChanged();
        }

        private void ApplyState()
        {
            bool follow = !IsPinned;
            if (_follow != null) _follow.enabled = follow;
            if (_solverHandler != null) _solverHandler.enabled = follow;
            if (_grab != null) _grab.enabled = !IsLocked;
        }
    }
}
