using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Część wiersza listy (XRDynamicList), którą kod rozpoznaje w wierszu-wzorcu: dodatkowe przyciski
    /// w wierszu obiektu. Główny przycisk wiersza to PressableButton na samym wierszu-wzorcu.
    /// </summary>
    public class XRRowPart : MonoBehaviour
    {
        public enum Part
        {
            Lock = 0,    // Objects: blokada położenia tego obiektu
            Align = 1,   // Objects: nałóż kosz na źródło / odsuń (tylko kosze)
        }

        public Part part = Part.Lock;
    }
}
