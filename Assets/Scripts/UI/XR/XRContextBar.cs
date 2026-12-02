using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Pasek przy wskazanej strukturze (Set aside, Move to bin, Show all, etykieta ID). Pojawia się po
    /// wskazaniu struktury narzędziem Pick, obok wskazanego miejsca na modelu, odsunięty trochę w stronę
    /// użytkownika, i znika po zmianie narzędzia albo gdy nic nie jest wskazane (ustalenia z Tomaszem).
    /// Podąża za modelem, gdy ten jest przesuwany. Set aside i Move to bin pytają o potwierdzenie
    /// (rząd Confirm / Cancel z komponentem XRShowWhen).
    /// </summary>
    public class XRContextBar : MonoBehaviour
    {
        [Tooltip("Zawartość paska (dziecko) — pokazywana i chowana. Ten obiekt zostaje aktywny.")]
        public GameObject content;

        [Tooltip("O ile metrów pasek jest wysunięty od powierzchni w stronę użytkownika.")]
        public float towardsUser = 0.08f;

        [Tooltip("O ile metrów pasek jest nad wskazanym miejscem.")]
        public float above = 0.06f;

        [Tooltip("Jak szybko pasek dogania nowe miejsce (większe = szybciej).")]
        public float followSharpness = 10f;

        private bool _wasVisible;

        private void LateUpdate()
        {
            var ui = HoloLensUIController.Instance;
            var session = ui != null ? ui.session : null;
            var picker = session != null ? session.volumePicker : null;
            var cam = Camera.main;

            bool visible = session != null && picker != null && cam != null &&
                           session.ToolMode == Helpers.ToolMode.Picker &&
                           session.HasPickedIsland &&
                           picker.TryGetPickAnchor(out _);

            if (content != null && content.activeSelf != visible) content.SetActive(visible);
            if (!visible)
            {
                _wasVisible = false;
                return;
            }

            picker.TryGetPickAnchor(out Vector3 anchor);
            Vector3 toUser = (cam.transform.position - anchor).normalized;
            Vector3 goal = anchor + toUser * towardsUser + Vector3.up * above;
            Quaternion facing = Quaternion.LookRotation(goal - cam.transform.position, Vector3.up);

            if (!_wasVisible)
            {
                transform.SetPositionAndRotation(goal, facing);
                _wasVisible = true;
            }
            else
            {
                float t = 1f - Mathf.Exp(-followSharpness * Time.deltaTime);
                transform.SetPositionAndRotation(Vector3.Lerp(transform.position, goal, t),
                                                 Quaternion.Slerp(transform.rotation, facing, t));
            }
        }
    }
}
