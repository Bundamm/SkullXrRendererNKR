using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_WSA
using UnityEngine.Windows.Speech;
#endif

namespace SkullXrRendererNKR.UI.XR
{
    /// <summary>
    /// Komendy głosowe po angielsku. Słuchają TYLKO, gdy w hand menu włączony jest przycisk Voice
    /// (ustalenie z Tomaszem: bez słowa wywołującego, za to z przyciskiem mikrofonu — rozmowy na sali
    /// nie mogą niczego uruchomić).
    ///
    /// Działa przez Unity KeywordRecognizer. Przy Holographic Remoting rozpoznawanie odbywa się
    /// w goglach (mikrofon HoloLens 2) — obsługę dodał Microsoft Mixed Reality OpenXR Plugin, więc
    /// nie trzeba instalować paczki MRTK Windows Speech. Język rozpoznawania gogle biorą z ustawień
    /// regionalnych PC w chwili łączenia — RemotingConnectionManager przełącza je na ten moment na en-US.
    ///
    /// Lista komend (nazwy przycisków, „see it, say it”):
    /// move / pick / cut / restore / remove / tunnel / inspect (+ opcjonalnie „tool” na końcu),
    /// undo, show all, lock, unlock, set aside, trash, confirm, cancel, open panel, close panel,
    /// recalculate, island one … island ninety nine, next island, previous island, more, less.
    /// </summary>
    public class XRVoiceCommands : MonoBehaviour
    {
        [Tooltip("Pewność rozpoznania. Wyżej = mniej fałszywych trafień, ale częściej trzeba powtórzyć.")]
        public int confidence = 1; // 0 = High, 1 = Medium, 2 = Low (jak ConfidenceLevel)

        [Tooltip("Najwyższy numer wyspy, który da się wywołać głosem („island ninety nine”).")]
        [Range(10, 99)] public int maxSpokenIsland = 99;

        private readonly Dictionary<string, System.Action> _commands = new Dictionary<string, System.Action>();

#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_WSA
        private KeywordRecognizer _recognizer;
#endif

        private void Start()
        {
            BuildCommands();
        }

        private void BuildCommands()
        {
            void Act(string phrase, XRAction action) =>
                _commands[phrase] = () => HoloLensUIController.Instance?.Execute(action);

            Act("move", XRAction.ToolMove); Act("move tool", XRAction.ToolMove);
            Act("pick", XRAction.ToolPick); Act("pick tool", XRAction.ToolPick);
            Act("cut", XRAction.ToolCut); Act("cut tool", XRAction.ToolCut);
            Act("restore", XRAction.ToolRestore); Act("restore tool", XRAction.ToolRestore);
            Act("remove", XRAction.ToolRemoveObject); Act("remove tool", XRAction.ToolRemoveObject);
            Act("tunnel", XRAction.ToolTunnel); Act("tunnel tool", XRAction.ToolTunnel);
            Act("inspect", XRAction.ToolInspect); Act("inspect tool", XRAction.ToolInspect);

            Act("undo", XRAction.Undo);
            Act("show all", XRAction.ShowAll);
            Act("recalculate", XRAction.Recalculate);
            Act("set aside", XRAction.SetAside);
            Act("trash", XRAction.MoveToBin);
            Act("move to bin", XRAction.MoveToBin);
            Act("confirm", XRAction.Confirm);
            Act("cancel", XRAction.CancelOperation);
            Act("next island", XRAction.IslandNext);
            Act("previous island", XRAction.IslandPrevious);
            Act("reset position", XRAction.ResetModelPosition);

            _commands["lock"] = () => SetLock(true);
            _commands["lock all"] = () => SetLock(true);
            _commands["unlock"] = () => SetLock(false);
            _commands["unlock all"] = () => SetLock(false);
            _commands["open panel"] = () => SetPanel(true);
            _commands["close panel"] = () => SetPanel(false);
            _commands["more"] = () => StepActiveSlider(1);
            _commands["less"] = () => StepActiveSlider(-1);

            for (int id = 1; id <= maxSpokenIsland; id++)
            {
                int captured = id;
                _commands["island " + NumberToWords(id)] = () =>
                {
                    var session = HoloLensUIController.Instance?.session;
                    if (session != null && !session.IsBusy) session.IsolateIslandAsync(captured).Forget();
                };
            }
        }

        private static void SetLock(bool locked)
        {
            var session = HoloLensUIController.Instance?.session;
            if (session != null) session.LockAll = locked;
        }

        private static void SetPanel(bool open)
        {
            var menu = HoloLensUIController.Instance?.nearMenu;
            if (menu == null) return;
            if (open) menu.Open();
            else menu.Close();
        }

        private static void StepActiveSlider(int direction)
        {
            var slider = HoloLensUIController.Instance?.ActiveSlider;
            if (slider != null) slider.Step(direction);
        }

        private void Update()
        {
            var ui = HoloLensUIController.Instance;
            bool shouldListen = ui != null && ui.VoiceEnabled && isActiveAndEnabled;
#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_WSA
            if (shouldListen && _recognizer == null) StartRecognizer();
            else if (!shouldListen && _recognizer != null) StopRecognizer();
#endif
        }

        private void OnDisable()
        {
#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_WSA
            StopRecognizer();
#endif
        }

#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_WSA
        private void StartRecognizer()
        {
            if (_commands.Count == 0) BuildCommands();
            try
            {
                var phrases = new string[_commands.Count];
                _commands.Keys.CopyTo(phrases, 0);
                _recognizer = new KeywordRecognizer(phrases, (ConfidenceLevel)Mathf.Clamp(confidence, 0, 2));
                _recognizer.OnPhraseRecognized += HandlePhrase;
                _recognizer.Start();
                Debug.Log($"[XRVoiceCommands] Słucham ({phrases.Length} komend).");
            }
            catch (System.Exception e)
            {
                // Np. brak mikrofonu albo rozpoznawania mowy w systemie — UI działa dalej bez głosu.
                Debug.LogWarning($"[XRVoiceCommands] Nie udało się uruchomić rozpoznawania mowy: {e.Message}");
                StopRecognizer();
                if (HoloLensUIController.Instance != null && HoloLensUIController.Instance.VoiceEnabled)
                    HoloLensUIController.Instance.Execute(XRAction.Voice); // wyłącz przełącznik — głos nie działa
            }
        }

        private void StopRecognizer()
        {
            if (_recognizer == null) return;
            _recognizer.OnPhraseRecognized -= HandlePhrase;
            if (_recognizer.IsRunning) _recognizer.Stop();
            _recognizer.Dispose();
            _recognizer = null;
        }

        private void HandlePhrase(PhraseRecognizedEventArgs args)
        {
            Debug.Log($"[XRVoiceCommands] Rozpoznano: „{args.text}” ({args.confidence}).");
            if (_commands.TryGetValue(args.text, out var command)) command();
        }
#endif

        /// <summary>1..99 słownie po angielsku — rozpoznawanie lepiej radzi sobie ze słowami niż cyframi.</summary>
        public static string NumberToWords(int n)
        {
            string[] ones = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine",
                              "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen",
                              "seventeen", "eighteen", "nineteen" };
            string[] tens = { "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };
            if (n < 20) return ones[n];
            return n % 10 == 0 ? tens[n / 10] : tens[n / 10] + " " + ones[n % 10];
        }
    }
}
