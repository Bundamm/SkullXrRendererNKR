using TMPro;
using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Napis pokazujący stan aplikacji (np. wynik Inspect, wskazaną strukturę, co cofnie Undo).
    /// Dodaj do dowolnego TextMeshPro i wybierz źródło z listy (Source).
    /// </summary>
    [RequireComponent(typeof(TMP_Text))]
    public class XRStatusText : MonoBehaviour
    {
        public XRStatusSource source = XRStatusSource.StatusMessage;

        [Tooltip("Tekst przed wartością, np. „Tool: ”. Może być pusty.")]
        public string prefix = "";

        private TMP_Text _text;
        private float _next;

        private void Awake() => _text = GetComponent<TMP_Text>();

        private void Update()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.2f;
            string value = prefix + Read(source);
            if (_text.text != value) _text.text = value;
        }

        public static string Read(XRStatusSource source)
        {
            var ui = HoloLensUIController.Instance;
            var session = ui != null ? ui.session : null;
            if (session == null) return "";

            switch (source)
            {
                case XRStatusSource.InspectResult: return ui.LastInspectReport;
                case XRStatusSource.PickedStructure:
                {
                    if (!session.HasPickedIsland) return "Nothing selected";
                    int id = session.IsolatedIslandId;
                    string owner = session.PickedIslandOwner?.DisplayName ?? "object";
                    float volume = session.PickedIslandVolumeCm3;
                    string idText = id > 0 && !session.IsAccessoryIsolated ? $"ID {id}" : "Accessory";
                    return volume > 0f ? $"{idText} on {owner}, ~{volume:0.0} cm³" : $"{idText} on {owner}";
                }
                case XRStatusSource.UndoNext: return session.CanUndo ? "Undo: " + session.NextUndoLabel : "Nothing to undo";
                case XRStatusSource.StatusMessage: return session.StatusMessage;
                case XRStatusSource.IsolatedIsland:
                    if (session.IsAccessoryIsolated) return "Showing: selected accessory";
                    return session.IsolatedIslandId > 0 ? $"Showing: ID {session.IsolatedIslandId}" : "Showing: everything";
                case XRStatusSource.ClipAxis: return "Axis: " + HoloLensUIController.ClipAxisName(session.ClipPlaneAxis);
                case XRStatusSource.PendingConfirm:
                    return ui.PendingConfirm == XRAction.SetAside ? "Set this structure aside?"
                         : ui.PendingConfirm == XRAction.MoveToBin ? "Move this structure to the bin?"
                         : "";
                case XRStatusSource.ActiveSlider:
                    return ui.ActiveSlider != null ? $"{ui.ActiveSlider.DisplayName}: {ui.ActiveSlider.CurrentValueText}" : "";
                case XRStatusSource.ActiveTool:
                    return session.ToolMode switch
                    {
                        Helpers.ToolMode.Move => "Move",
                        Helpers.ToolMode.Picker => "Pick",
                        Helpers.ToolMode.Cut => "Cut",
                        Helpers.ToolMode.RemoveIsland => "Restore",
                        Helpers.ToolMode.RemoveObject => "Remove object",
                        Helpers.ToolMode.TunnelCut => "Tunnel",
                        Helpers.ToolMode.Inspect => "Inspect",
                        _ => session.ToolMode.ToString()
                    };
                default: return "";
            }
        }
    }
}
