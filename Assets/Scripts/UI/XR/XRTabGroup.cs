using System;
using System.Collections.Generic;
using MixedReality.Toolkit;
using MixedReality.Toolkit.UX;
using UnityEngine;

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Zakładki near menu: lista par „przycisk zakładki → strona”. Kliknięcie przycisku pokazuje jego
    /// stronę i chowa pozostałe. Nową zakładkę dodajesz, dopisując parę w Inspektorze (+).
    /// </summary>
    public class XRTabGroup : MonoBehaviour
    {
        [Serializable]
        public class Tab
        {
            [Tooltip("Przycisk zakładki (MRTK PressableButton).")]
            public PressableButton button;
            [Tooltip("Strona pokazywana po kliknięciu (dowolny obiekt).")]
            public GameObject page;
        }

        public List<Tab> tabs = new List<Tab>();

        [Tooltip("Która zakładka jest otwarta przy starcie (licząc od 0).")]
        public int startTab = 0;

        public int CurrentTab { get; private set; } = -1;

        private void Awake()
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                int captured = i;
                var button = tabs[i].button;
                if (button == null) continue;
                button.ToggleMode = StatefulInteractable.ToggleType.Toggle;
                button.OnClicked.AddListener(() => Show(captured));
            }
        }

        private void Start() => Show(Mathf.Clamp(startTab, 0, Mathf.Max(0, tabs.Count - 1)));

        public void Show(int index)
        {
            CurrentTab = index;
            for (int i = 0; i < tabs.Count; i++)
            {
                bool active = i == index;
                if (tabs[i].page != null && tabs[i].page.activeSelf != active) tabs[i].page.SetActive(active);
                // Wciśnięta zostaje tylko otwarta zakładka — także gdy kliknięto ją drugi raz.
                if (tabs[i].button != null) tabs[i].button.ForceSetToggled(active, false);
            }
        }
    }
}
