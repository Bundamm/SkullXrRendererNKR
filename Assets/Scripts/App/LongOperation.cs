using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace SkullXrRendererNKR.App
{
    /// <summary>
    /// Jedno, wspólne źródło prawdy o tym, że trwa długa operacja (wczytywanie, segmentacja, Picker,
    /// kosz, wydzielanie…), ile z niej już zrobiono i czy da się ją przerwać. Z tego czytają OBA
    /// wskaźniki postępu (róg widoku 3D na monitorze i róg pola widzenia w goglach), blokada panelu,
    /// blokada menu na dłoni i blokada kliknięć w model.
    ///
    /// Dlaczego osobna klasa, a nie sama flaga VolumeSession.IsBusy: część ciężkich operacji startuje
    /// kliknięciem w model (VolumePicker → LoadDicomData) i omijała sesję — panel się wtedy nie
    /// blokował, a w goglach dało się odpalić drugą ciężką operację w trakcie pierwszej.
    ///
    /// Model użycia:
    /// • Operację otwiera TryBegin (miejsce, gdzie zaczyna się akcja użytkownika) i zamyka Dispose.
    /// • Kod wewnątrz dzieli pracę na etapy: Stage(od, do) w skali 0..1 BIEŻĄCEGO zakresu. Sub(od, do)
    ///   otwiera zakres zagnieżdżony — np. przeliczenie struktur wewnątrz „Do kosza” wypełnia tylko
    ///   swoją część pierścienia, a nie cały od zera.
    /// • W obrębie etapu wskaźnik „pełznie” sam (patrz Progress), więc pierścień rośnie płynnie także
    ///   wtedy, gdy etap nie raportuje postępu (np. jeden duży job Burst).
    /// • Przerwanie: RequestCancel unieważnia Token; operacja sprawdza go na granicach etapów, cofa
    ///   to, co zdążyła zmienić, i rzuca OperationCanceledException.
    ///
    /// Wszystko wołane z wątku głównego (kontynuacje UniTask wracają na wątek główny).
    /// </summary>
    public static class LongOperation
    {
        /// <summary>Wskaźnik pojawia się dopiero po tylu sekundach — krótkie operacje nie migają.</summary>
        public const float ShowDelaySeconds = 0.3f;

        // Stała czasowa „pełzania” w obrębie etapu. Po 1,5 s etap jest wypełniony w ~57%, po 3 s
        // w ~78%, a nigdy nie przekracza CreepLimit — resztę dopełnia dopiero przejście do kolejnego etapu.
        private const float CreepTimeConstant = 1.5f;
        private const float CreepLimit = 0.9f;

        public sealed class Scope : IDisposable
        {
            internal readonly float From, To;
            internal float StageFrom, StageTo;
            internal bool Disposed;
            internal bool Cancelled;

            internal Scope(float from, float to)
            {
                From = from; To = to;
                // Domyślny etap = cały zakres. Bez tego zakres, w którym nikt nie wywołał Stage(),
                // miał szerokość zero: pierścień stał na 0%, a zakres zagnieżdżony (BeginOrJoin)
                // dziedziczył od rodzica pusty przedział [0, 0] i też niczego nie wypełniał.
                StageFrom = from; StageTo = to;
            }

            /// <summary>
            /// Oznacza, że operacja zakończyła się PRZERWANIEM (stan przywrócony) — pasek stanu pokaże
            /// „Cancelled.” zamiast „Done.”. Wołane w catch(OperationCanceledException) korzenia.
            /// </summary>
            public void MarkCancelled() => Cancelled = true;

            public void Dispose() => End(this);
        }

        private static readonly List<Scope> s_stack = new List<Scope>();
        private static CancellationTokenSource s_cts;
        private static bool s_cancellable;
        private static Func<bool> s_canCancelNow;

        // Postęp w skali całej operacji (0..1).
        private static float s_stageFrom, s_stageTo, s_stageStartTime, s_reported;

        public static bool IsRunning => s_stack.Count > 0;

        /// <summary>
        /// Przy wyłączonym Reload Domain (Enter Play Mode Options) stan statyczny przeżywa wyjście
        /// z Play — operacja przerwana wyjściem blokowałaby wtedy cały następny Play.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            s_stack.Clear();
            s_cts?.Dispose();
            s_cts = null;
            s_cancellable = false;
            s_canCancelNow = null;
            s_stageFrom = s_stageTo = s_stageStartTime = s_reported = 0f;
            Label = null;
            IsCancelling = false;
            LastWasCancelled = false;
            StartTime = 0f;
            OnRunningChanged = null;
        }

        /// <summary>Nazwa operacji do pokazania użytkownikowi, np. „Calculating structures…”.</summary>
        public static string Label { get; private set; }

        /// <summary>Kliknięto Cancel, a operacja jeszcze dochodzi do najbliższej granicy etapu.</summary>
        public static bool IsCancelling { get; private set; }

        /// <summary>Czy OSTATNIA zakończona operacja została przerwana (a nie dokończona).</summary>
        public static bool LastWasCancelled { get; private set; }

        /// <summary>Czas startu bieżącej operacji (Time.realtimeSinceStartup).</summary>
        public static float StartTime { get; private set; }

        /// <summary>Czy wskaźnik ma być już widoczny (operacja trwa dłużej niż ShowDelaySeconds).</summary>
        public static bool IsVisible => IsRunning && Time.realtimeSinceStartup - StartTime >= ShowDelaySeconds;

        /// <summary>
        /// Czy przycisk Cancel ma sens W TEJ CHWILI. Fałsz dla operacji nieprzerywalnych (Undo,
        /// Undo all cuts), w trakcie samego przerywania i wtedy, gdy operacja zgłosiła, że nie umie
        /// już wrócić do stanu sprzed kliknięcia (np. zmiana była za duża dla historii cofania).
        /// </summary>
        public static bool CanCancel =>
            IsRunning && s_cancellable && !IsCancelling && (s_canCancelNow == null || s_canCancelNow());

        /// <summary>Token bieżącej operacji (CancellationToken.None, gdy nic nie trwa).</summary>
        public static CancellationToken Token => s_cts != null ? s_cts.Token : CancellationToken.None;

        /// <summary>true = operacja się zaczęła, false = skończyła (także przerwana).</summary>
        public static event Action<bool> OnRunningChanged;

        /// <summary>
        /// Postęp 0..1 do narysowania: większy z (a) ostatnio zgłoszonego i (b) „pełzania” w obrębie
        /// bieżącego etapu. Wyliczany z czasu przy każdym odczycie — wskaźniki odpytują go co klatkę.
        /// </summary>
        public static float Progress
        {
            get
            {
                if (!IsRunning) return 0f;
                float t = Mathf.Max(0f, Time.realtimeSinceStartup - s_stageStartTime);
                float creep = CreepLimit * (1f - Mathf.Exp(-t / CreepTimeConstant));
                float crept = s_stageFrom + (s_stageTo - s_stageFrom) * creep;
                return Mathf.Clamp01(Mathf.Max(s_reported, crept));
            }
        }

        /// <summary>
        /// Rozpoczyna operację. Zwraca false (i nic nie robi), gdy trwa już inna — wywołujący ma
        /// wtedy zrezygnować, zamiast dokładać drugą ciężką operację na te same bufory.
        /// </summary>
        public static bool TryBegin(string label, out Scope scope, bool cancellable = true)
        {
            scope = null;
            if (IsRunning) return false;

            scope = new Scope(0f, 1f);
            s_stack.Add(scope);
            s_cts = new CancellationTokenSource();
            s_cancellable = cancellable;
            s_canCancelNow = null;
            Label = string.IsNullOrEmpty(label) ? "Working…" : label;
            IsCancelling = false;
            StartTime = Time.realtimeSinceStartup;
            s_stageFrom = s_reported = 0f;
            s_stageTo = 1f;
            s_stageStartTime = StartTime;

            OnRunningChanged?.Invoke(true);
            return true;
        }

        /// <summary>
        /// Zakres zagnieżdżony: wypełnia bieżący etap rodzica. Gdy nic nie trwa (np. wywołanie z menu
        /// kontekstowego w Edytorze), zaczyna samodzielną operację o podanej nazwie.
        /// </summary>
        public static Scope BeginOrJoin(string labelIfNew)
        {
            if (!IsRunning)
            {
                // Samodzielne wywołanie (menu kontekstowe w Edytorze) nie ma kodu, który umiałby
                // cofnąć zmiany po przerwaniu — dlatego bez przycisku Cancel.
                TryBegin(labelIfNew, out var root, cancellable: false);
                return root;
            }

            var parent = s_stack[s_stack.Count - 1];
            var child = new Scope(parent.StageFrom, parent.StageTo);
            s_stack.Add(child);
            // Dziecko startuje z etapem „cały swój zakres” — pełznie, dopóki samo nie wywoła Stage().
            s_reported = Mathf.Max(s_reported, Progress);
            s_stageFrom = Mathf.Max(child.StageFrom, s_reported);
            s_stageTo = Mathf.Max(child.StageTo, s_stageFrom);
            s_stageStartTime = Time.realtimeSinceStartup;
            return child;
        }

        /// <summary>Stage(od, do), a potem zakres zagnieżdżony dokładnie na ten etap.</summary>
        public static Scope Sub(float from, float to)
        {
            Stage(from, to);
            return BeginOrJoin(null);
        }

        /// <summary>
        /// Przejście do kolejnego etapu bieżącego zakresu. od/do w skali 0..1 tego zakresu (np. etap
        /// zajmujący typowo 60% czasu: Stage(0.25f, 0.85f)).
        /// </summary>
        public static void Stage(float from, float to)
        {
            if (!IsRunning) return;
            var top = s_stack[s_stack.Count - 1];
            top.StageFrom = Mathf.Lerp(top.From, top.To, Mathf.Clamp01(from));
            top.StageTo = Mathf.Lerp(top.From, top.To, Mathf.Clamp01(Mathf.Max(from, to)));

            // Pierścień nie cofa się: nowy etap startuje najwyżej tam, dokąd już doszedł poprzedni.
            s_reported = Mathf.Max(s_reported, Progress);
            s_stageFrom = Mathf.Max(top.StageFrom, s_reported);
            s_stageTo = Mathf.Max(top.StageTo, s_stageFrom);
            s_stageStartTime = Time.realtimeSinceStartup;
        }

        /// <summary>Faktyczny postęp WEWNĄTRZ bieżącego etapu (0..1), gdy etap go zna (np. warstwy DICOM).</summary>
        public static void Report(float fractionOfStage)
        {
            if (!IsRunning) return;
            float value = s_stageFrom + (s_stageTo - s_stageFrom) * Mathf.Clamp01(fractionOfStage);
            s_reported = Mathf.Max(s_reported, value);
        }

        /// <summary>
        /// Operacja zgłasza, czy W TEJ CHWILI umie wrócić do stanu sprzed kliknięcia — sprawdzane na
        /// bieżąco przy rysowaniu przycisku Cancel.
        /// </summary>
        public static void SetCanCancel(Func<bool> canCancelNow)
        {
            if (IsRunning) s_canCancelNow = canCancelNow;
        }

        /// <summary>Przycisk Cancel. Operacja przerwie się na najbliższej granicy etapu.</summary>
        public static void RequestCancel()
        {
            if (!CanCancel) return;
            IsCancelling = true;
            Debug.Log($"[LongOperation] Przerywanie „{Label}” na żądanie użytkownika…");
            s_cts.Cancel();
        }

        private static void End(Scope scope)
        {
            if (scope.Disposed) return;
            scope.Disposed = true;

            int index = s_stack.IndexOf(scope);
            if (index < 0) return;

            if (index > 0)
            {
                // Koniec zakresu zagnieżdżonego: jego etap jest skończony, więc pierścień staje na jego końcu.
                s_stack.RemoveRange(index, s_stack.Count - index);
                s_reported = Mathf.Max(s_reported, scope.To);
                // Rodzic dalej pełznie po reszcie SWOJEGO bieżącego etapu (zamiast stanąć w miejscu).
                var parent = s_stack[s_stack.Count - 1];
                s_stageFrom = s_reported;
                s_stageTo = Mathf.Max(parent.StageTo, s_stageFrom);
                s_stageStartTime = Time.realtimeSinceStartup;
                return;
            }

            s_stack.Clear();
            LastWasCancelled = scope.Cancelled;
            s_cts?.Dispose();
            s_cts = null;
            s_canCancelNow = null;
            IsCancelling = false;
            Label = null;
            OnRunningChanged?.Invoke(false);
        }

        /// <summary>
        /// Tekst obok pierścienia — wspólny dla monitora i gogli, żeby obie warstwy mówiły to samo.
        /// Wielokropek z nazwy operacji wypada, bo za nią stoi procent: „Calculating structures 60%”.
        /// </summary>
        public static string Describe(float shownProgress)
        {
            if (!IsRunning) return string.Empty;
            if (IsCancelling) return "Cancelling…";
            string name = (Label ?? string.Empty).TrimEnd('…', '.', ' ');
            return $"{name} {Mathf.FloorToInt(Mathf.Clamp01(shownProgress) * 100f)}%";
        }
    }
}
