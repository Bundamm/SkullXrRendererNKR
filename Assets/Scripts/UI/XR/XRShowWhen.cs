using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Pokazuje wskazany obiekt tylko wtedy, gdy spełniony jest warunek (np. rząd „Confirm / Cancel”
    /// tylko przy oczekującym potwierdzeniu, wynik Inspect tylko przy narzędziu Inspect).
    /// Komponent stoi na obiekcie, który ZAWSZE jest aktywny (np. rodzic), a chowa i pokazuje Target.
    /// </summary>
    public class XRShowWhen : MonoBehaviour
    {
        public XRShowCondition condition = XRShowCondition.PendingConfirm;

        [Tooltip("Obiekt do pokazywania i chowania. Nie może to być obiekt z tym komponentem.")]
        public GameObject target;

        [Tooltip("Odwraca warunek.")]
        public bool invert = false;

        private void Update()
        {
            if (target == null || target == gameObject) return;
            bool show = Evaluate(condition) != invert;
            if (target.activeSelf != show) target.SetActive(show);
        }

        public static bool Evaluate(XRShowCondition condition)
        {
            var ui = HoloLensUIController.Instance;
            var session = ui != null ? ui.session : null;
            if (session == null) return false;
            var tool = session.ToolMode;
            switch (condition)
            {
                case XRShowCondition.PendingConfirm: return ui.PendingConfirm != XRAction.None;
                case XRShowCondition.NoPendingConfirm: return ui.PendingConfirm == XRAction.None;
                case XRShowCondition.HasPickedStructure: return session.HasPickedIsland;
                case XRShowCondition.ToolIsInspect: return tool == Helpers.ToolMode.Inspect;
                case XRShowCondition.ToolIsBrush:
                    return tool == Helpers.ToolMode.Cut || tool == Helpers.ToolMode.RemoveIsland || tool == Helpers.ToolMode.TunnelCut;
                case XRShowCondition.Busy: return session.IsBusy;
                case XRShowCondition.NotBusy: return !session.IsBusy;
                case XRShowCondition.ClipEnabled: return session.ClipPlaneEnabled;
                case XRShowCondition.VoiceEnabled: return ui.VoiceEnabled;
                default: return false;
            }
        }
    }
}
