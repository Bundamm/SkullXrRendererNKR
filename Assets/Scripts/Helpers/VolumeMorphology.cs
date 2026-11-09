using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Cysharp.Threading.Tasks;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Helpers
{
    public static class VolumeMorphology
    {
        // Cache statyczny, by zlikwidować 9 GB alokacji pamięci podczas malowania.
        // NativeArray (nie zarządzane byte[]/int[]/ushort[]) — potrzebne, żeby te bufory mogły być polami
        // jobów Burst. W przeciwieństwie do zarządzanych tablic (sprzątanych przez GC), NativeArray z
        // Allocator.Persistent WYMAGA jawnego Dispose() — patrz EnsureArrays/DisposeStaticBuffers.
        private static int s_cachedLen = -1;
        private static NativeArray<byte> s_origMask;
        private static NativeArray<byte> s_erodedMask;
        private static NativeArray<byte> s_temp1;
        private static NativeArray<byte> s_temp2;
        private static NativeArray<int> s_labels;
        private static NativeArray<byte> s_residueMask;
        // ushort (nie byte): odległość geodezyjna w DilateLabelsAsync/ExpandLabelsAsync bywa liczona bez
        // ograniczenia promienia (patrz FindComponentContainingSeedAsync) — byte nasycałby się na 255 i
        // odtwarzanie etykiet urywałoby się w połowie długiego, cienkiego fragmentu (efekt "poszarpania").
        private static NativeArray<ushort> s_dist;
        private static NativeArray<int> s_uf;

        // Chroni dostęp do powyższych tablic statycznych — GenerateMaskAsync i FindComponentContainingSeedAsync
        // współdzielą te same bufory, żeby uniknąć drugiej, ~kilkusetmegabajtowej alokacji
        // dla tej samej operacji. Bez tej blokady, wywołanie ich w tym samym momencie nadpisywałoby
        // sobie nawzajem dane w trakcie liczenia. Semafor asynchroniczny — nie jest przywiązany do wątku,
        // więc nadal poprawnie serializuje dostęp mimo że wnętrze korzysta teraz z JobHandle.Schedule()
        // zamiast Task.Run (harmonogramowanie/Complete() Joba i tak musi zajść na wątku głównym).
        private static readonly System.Threading.SemaphoreSlim s_gate = new System.Threading.SemaphoreSlim(1, 1);

        private static void EnsureArrays(int len)
        {
            // Zmiana rozmiaru wolumenu = wszystko od nowa (łącznie z pamięcią podręczną Pickera).
            if (s_cachedLen != len) { DisposeStaticBuffers(); s_cachedLen = len; }

            // Każdy bufor osobno i BEZ zerowania (UninitializedMemory): każdy z nich jest w całości
            // zapisywany przed odczytem (progowanie, filtry, BucketDilate) albo jawnie czyszczony
            // (ClearInts przed CCL). Domyślne zerowanie 15 bajtów/woksel (~2,7 GB przy 512x512x684)
            // kosztowało ok. 1,5 s na KAŻDE kliknięcie, zanim cokolwiek się policzyło. Bufory
            // trzymane przez pamięć podręczną Pickera (s_labels, s_residueMask) mogą już istnieć.
            // IsCreated (a nie sama długość): przy wyłączonym "Reload Domain" pola statyczne przeżywają
            // między sesjami Play, a poprzednia sesja mogła je zdisponować w OnDestroy.
            const NativeArrayOptions U = NativeArrayOptions.UninitializedMemory;
            if (!s_origMask.IsCreated)    s_origMask    = new NativeArray<byte>(len, Allocator.Persistent, U);
            if (!s_erodedMask.IsCreated)  s_erodedMask  = new NativeArray<byte>(len, Allocator.Persistent, U);
            if (!s_temp1.IsCreated)       s_temp1       = new NativeArray<byte>(len, Allocator.Persistent, U);
            if (!s_temp2.IsCreated)       s_temp2       = new NativeArray<byte>(len, Allocator.Persistent, U);
            if (!s_labels.IsCreated)      s_labels      = new NativeArray<int>(len, Allocator.Persistent, U);
            if (!s_residueMask.IsCreated) s_residueMask = new NativeArray<byte>(len, Allocator.Persistent, U);
            if (!s_dist.IsCreated)        s_dist        = new NativeArray<ushort>(len, Allocator.Persistent, U);
            // Rozmiar tablicy UF na stałe na maksymalną możliwą liczbę wysp (len + 1) —
            // zlikwiduje to problem wywołujący Array.Resize i całkowicie zniweluje GC Spikes.
            if (!s_uf.IsCreated)          s_uf          = new NativeArray<int>(len + 1, Allocator.Persistent, U);
        }

        /// <summary>
        /// Zwalnia WSZYSTKIE bufory statyczne, łącznie z pamięcią podręczną Pickera (NativeArray z
        /// Allocator.Persistent NIE są sprzątane przez GC — brak Dispose() = wyciek pamięci natywnej).
        /// Wołane z EnsureArrays przy zmianie rozmiaru wolumenu, z LoadDicomData.OnDestroy() przy
        /// zniszczeniu obiektu sceny, ORAZ (dodatkowa siatka bezpieczeństwa w Editorze) z
        /// AssemblyReloadEvents.beforeAssemblyReload — patrz Assets/Editor/VolumeMorphologyEditorCleanup.cs.
        /// </summary>
        public static void DisposeStaticBuffers()
        {
            InvalidateSeedCache();
            DisposeScratch(keepSeedCache: false);
            s_cachedLen = -1;
        }

        private static void DisposeScratch(bool keepSeedCache)
        {
            if (s_origMask.IsCreated) s_origMask.Dispose();
            if (s_erodedMask.IsCreated) s_erodedMask.Dispose();
            if (s_temp1.IsCreated) s_temp1.Dispose();
            if (s_temp2.IsCreated) s_temp2.Dispose();
            if (s_dist.IsCreated) s_dist.Dispose();
            if (s_uf.IsCreated) s_uf.Dispose();
            if (keepSeedCache) return;
            if (s_labels.IsCreated) s_labels.Dispose();
            if (s_residueMask.IsCreated) s_residueMask.Dispose();
        }

        /// <summary>
        /// Gdy true, bufory robocze są zwalniane po KAŻDEJ operacji zamiast wisieć w pamięci do końca
        /// sesji. To 15 bajtów na woksel (5 masek bajtowych + s_labels int + s_dist ushort + s_uf int) —
        /// przy skanie 512x512x400 ok. 1,6 GB trzymane bezczynnie między operacjami, co na urządzeniu
        /// klasy HoloLens (~4 GB RAM na wszystko) jest nie do utrzymania. Kosztem jest ponowna alokacja
        /// przy następnej operacji; alokacja pamięci natywnej jest tania w porównaniu z samą morfologią
        /// (sekundy), więc na sprzęcie XR to opłacalna zamiana. Wyłącz na desktopie, jeśli wolisz
        /// oszczędzić alokacje kosztem stale zajętej pamięci. Pamięć podręczna Pickera (niżej) jest
        /// od tego niezależna: gdy włączona, s_labels i s_residueMask zostają mimo to.
        /// </summary>
        public static bool ReleaseScratchAfterUse = true;

        private static void ReleaseScratchIfRequested()
        {
            if (ReleaseScratchAfterUse) DisposeScratch(keepSeedCache: s_seedCacheValid);
        }

        // ---------------------------------------------------------------------------------------
        // PAMIĘĆ PODRĘCZNA PICKERA / REMOVE ISLAND
        // Erozja + CCL + odtwarzanie w FindComponentContainingSeedAsync NIE zależą od klikniętego
        // punktu, tylko od danych (HU, maska własności) i ustawień (próg, promień). Dotąd liczono je od
        // zera przy KAŻDYM kliknięciu (~11 s na skanie 512x512x684). Teraz wynik jest zapamiętywany
        // i kolejne kliknięcia w niezmienione dane kosztują ułamek sekundy:
        //   s_residueMask = klasa woksela (patrz ClassifySeedRegionsJob: 0 brak, 1/2 główna struktura, 3 reszta),
        //   s_labels      = numer spójnej składowej "reszty" (drugi CCL, bez erozji) — liczony leniwie,
        //                   dopiero przy pierwszym kliknięciu poza główną strukturą.
        // Zmiana danych wykrywana jest skrótem (hash) HU i maski własności, liczonym przy każdym
        // wywołaniu (kilkadziesiąt ms) — dzięki temu nie trzeba pilnować każdego miejsca, które
        // modyfikuje wolumen (Cut, kosz, cofanie, wydzielanie...). GenerateMaskAsync używa tych samych
        // buforów, więc unieważnia pamięć podręczną.
        // Koszt: 5 bajtów/woksel trzymane między kliknięciami (~0,9 GB przy 512x512x684). Domyślnie
        // włączone tylko przy >= 12 GB RAM (decyzja przy pierwszym użyciu, patrz CacheSeedQueries).
        // ---------------------------------------------------------------------------------------
        /// <summary>null = zdecyduj przy pierwszym użyciu po ilości RAM; true/false wymusza.</summary>
        public static bool? CacheSeedQueries = null;
        private static bool s_seedCacheValid;
        private static bool s_seedCacheRemainderValid;
        private static ulong s_seedCacheKey;
        private static int s_seedCacheMainSize;
        private static Dictionary<int, int> s_seedCacheRemainderSizes;

        private static void InvalidateSeedCache()
        {
            s_seedCacheValid = false;
            s_seedCacheRemainderValid = false;
            s_seedCacheRemainderSizes = null;
        }

        private const int HashChunk = 1 << 20;

        private static async UniTask<ulong> ComputeSeedCacheKeyAsync(NativeArray<short> volumeHu, NativeArray<byte> pieceOwnerMask,
            bool hasOwnerFilter, int len, int width, int height, int depth, float thresholdHU, byte requiredOwnerId,
            int separationRadius, int srz, float pixelSpacing, float sliceThickness)
        {
            int nChunks = (len + HashChunk - 1) / HashChunk;
            var hv = new NativeArray<ulong>(nChunks, Allocator.Persistent);
            var ho = new NativeArray<ulong>(hasOwnerFilter ? nChunks : 1, Allocator.Persistent);
            try
            {
                JobHandle h1 = new HashShortChunksJob { data = volumeHu, len = len, chunkSize = HashChunk, hashes = hv }.Schedule(nChunks, 1);
                JobHandle h2 = hasOwnerFilter
                    ? new HashByteChunksJob { data = pieceOwnerMask, len = len, chunkSize = HashChunk, hashes = ho }.Schedule(nChunks, 1)
                    : default;
                await JobHandle.CombineDependencies(h1, h2).ToUniTask(PlayerLoopTiming.Update);
                return CombineKey(hv, ho, hasOwnerFilter, width, height, depth, thresholdHU, requiredOwnerId,
                                  separationRadius, srz, pixelSpacing, sliceThickness);
            }
            finally
            {
                hv.Dispose();
                ho.Dispose();
            }
        }

        private static ulong CombineKey(NativeArray<ulong> hv, NativeArray<ulong> ho, bool hasOwnerFilter, int width, int height, int depth,
            float thresholdHU, byte requiredOwnerId, int separationRadius, int srz, float pixelSpacing, float sliceThickness)
        {
            ulong h = 14695981039346656037UL;
            void Mix(ulong v) { h ^= v; h *= 1099511628211UL; }
            for (int i = 0; i < hv.Length; i++) Mix(hv[i]);
            if (hasOwnerFilter) for (int i = 0; i < ho.Length; i++) Mix(ho[i]);
            Mix((ulong)width); Mix((ulong)height); Mix((ulong)depth);
            Mix(hasOwnerFilter ? 1UL : 0UL); Mix(requiredOwnerId);
            Mix(math.asuint(thresholdHU)); Mix((ulong)separationRadius); Mix((ulong)srz);
            Mix(math.asuint(pixelSpacing)); Mix(math.asuint(sliceThickness));
            return h;
        }

        private static string DescribeSeedClass(byte c) => c switch
        {
            0 => "brak materiału (poniżej progu obecności)",
            1 => "główna struktura — woksel PRZETRWAŁ erozję (rdzeń)",
            2 => "główna struktura — woksel zjedzony przez erozję, przypisany dopiero przy odtwarzaniu",
            _ => "poza główną strukturą"
        };

        /// <summary>
        /// Zerowanie bufora Burstem zamiast pętli po elemencie. Wołane po całym wolumenie na starcie
        /// każdej regeneracji maski, więc różnica jest odczuwalna, mimo że to "tylko" zapis zer.
        /// </summary>
        /// Świadomie ASYNCHRONICZNE (await), nie .Complete(): zerowanie stumilionowego bufora to nawet
        /// przy Burście dziesiątki milisekund ruchu pamięci, a zablokowanie na nie wątku głównego
        /// dałoby dokładnie to zacięcie klatki, które staramy się usunąć.
        private static async UniTask ClearBytes(NativeArray<byte> array, int len)
        {
            await new ClearByteJob { target = array }.Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);
        }

        private static async UniTask ClearInts(NativeArray<int> array, int len)
        {
            await new ClearIntJob { target = array }.Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);
        }

        /// <param name="pieceOwnerMask">
        /// Opcjonalny, trwały mask własności (patrz LoadDicomData.pieceOwnerMask/VolumeObjectManager) —
        /// gdy podany, próg obecności materiału dodatkowo wymaga pieceOwnerMask[i] == requiredOwnerId.
        /// Zastępuje dawny osobny parametr userCuts — "wycięty" to teraz po prostu "należący do innego
        /// właściciela (zwykle Kosza)", więc filtr własności w zupełności to pokrywa: main-body segmentacja
        /// (requiredOwnerId=0) poprawnie NIE liczy schowanych do Kosza wokseli jako część głównej struktury.
        /// </param>
        /// <param name="ct">
        /// Przerwanie (przycisk Cancel). Sprawdzane na granicach faz, NAJPÓŹNIEJ przed zapisem do
        /// outLabels — do tego miejsca metoda pisze wyłącznie po własnych buforach roboczych, więc
        /// przerwanie zostawia outLabels i dotychczasową maskę na GPU dokładnie takie, jakie były.
        /// </param>
        /// <param name="onStage">
        /// Postęp dla wskaźnika: (od, do) w skali 0..1 dla każdej fazy. Proporcje odpowiadają
        /// zmierzonym czasom faz (odtwarzanie to ponad połowa całości), żeby pierścień rósł równo.
        /// </param>
        public static async UniTask<(Texture3D mask, string stats, int[] labelSizesById)> GenerateMaskAsync(NativeArray<short> volumeHu, NativeArray<byte> outLabels, int width, int height, int depth, float thresholdHU, int erosionRadius, int expandRadius = 0, float pixelSpacing = 1f, float sliceThickness = 1f,
            NativeArray<byte> pieceOwnerMask = default, byte requiredOwnerId = 0,
            System.Threading.CancellationToken ct = default, System.Action<float, float> onStage = null)
        {
            // Blokada współdzielonych buforów statycznych — patrz komentarz przy s_gate. Rzut przy
            // anulowaniu następuje PRZED wejściem w try, więc semafor nie zostaje zajęty ani zwolniony.
            await s_gate.WaitAsync(ct);
            try
            {
            var swTotal = System.Diagnostics.Stopwatch.StartNew();
            int len = width * height * depth;
            // GenerateMaskAsync nadpisuje s_labels i s_residueMask — pamięć podręczna Pickera przestaje
            // być aktualna.
            InvalidateSeedCache();
            EnsureArrays(len);

            // s_origMask zapisuje w całości progowanie niżej; s_labels musi być wyzerowany przed CCL.
            onStage?.Invoke(0f, 0.05f);
            await ClearInts(s_labels, len);

            bool hasOwnerFilter = pieceOwnerMask.IsCreated;

            Debug.Log($"[Morphology] 1/5: Thresholding at {thresholdHU} HU...");
            var swPhase = System.Diagnostics.Stopwatch.StartNew();
            // Burst + równolegle po wokselu zamiast jednowątkowej pętli na puli wątków. Atrapa o
            // długości 1 dla nieużywanego filtru: Burst wymaga, żeby każde pole NativeArray joba było
            // przypisane, nawet jeśli gałąź go nie czyta.
            var ownerFilterArray = hasOwnerFilter ? pieceOwnerMask : new NativeArray<byte>(1, Allocator.TempJob);
            try
            {
                var thresholdJob = new ThresholdMaskJob
                {
                    volumeHu        = volumeHu,
                    pieceOwnerMask  = ownerFilterArray,
                    outMask         = s_origMask,
                    thresholdHU     = thresholdHU,
                    requiredOwnerId = requiredOwnerId,
                    hasOwnerFilter  = (byte)(hasOwnerFilter ? 1 : 0)
                };
                await thresholdJob.Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);
            }
            finally
            {
                if (!hasOwnerFilter) ownerFilterArray.Dispose();
            }

            ct.ThrowIfCancellationRequested();

            NativeArray<byte> erodedMask = s_origMask;
            if (erosionRadius > 0)
            {
                onStage?.Invoke(0.05f, 0.20f);
                Debug.Log($"[Morphology] 2/5: Erosion (Radius: {erosionRadius})...");
                swPhase.Restart();
                int rz = 0;
                if (sliceThickness > 0.001f && pixelSpacing > 0.001f)
                    rz = Mathf.RoundToInt(erosionRadius * (pixelSpacing / sliceThickness));
                rz = Mathf.Clamp(rz, 1, erosionRadius); // Dolna granica 1: przy grubych warstwach promień w Z zaokrągliłby się do zera, czyniąc przebieg Z no-opem.
                await ErodeSeparableAsync(s_origMask, s_erodedMask, s_temp1, s_temp2, width, height, depth, erosionRadius, rz);
                erodedMask = s_erodedMask;
                Debug.Log($"[Morphology] Erosion: {swPhase.ElapsedMilliseconds} ms");
            }

            ct.ThrowIfCancellationRequested();

            onStage?.Invoke(0.20f, 0.25f);
            Debug.Log("[Morphology] 3/5: Connected Component Labeling (Thick structures)...");
            swPhase.Restart();
            var thickSizes = await LabelComponentsAsync(erodedMask, s_labels, width, height, depth, 1);
            int nextLabel = 1 + thickSizes.Count;
            Debug.Log($"[Morphology] CCL: {swPhase.ElapsedMilliseconds} ms");

            if (erosionRadius > 0)
            {
                // BEZ limitu promienia (jak w FindComponentContainingSeedAsync) — capowanie na
                // erosionRadius amputowało fizycznie ciągłe, ale lokalnie cieńsze niż 2*erosionRadius
                // fragmenty (np. łuk jarzmowy, przegroda nosowa): erozja usuwała je z rdzenia na całej
                // długości, a odtwarzanie w promieniu erosionRadius sięgało tylko do nasady — reszta
                // trafiała do osobnego przebiegu CCL niżej jako "residue" i dostawała INNĄ etykietę niż
                // reszta tej samej kości ("poszarpanie"). Odtwarzanie bez limitu przypisuje każdy obecny
                // woksel etykiecie geodezyjnie NAJBLIŻSZEGO ocalałego rdzenia — nie psuje separacji
                // faktycznie różnych obiektów (jeśli erozja przecięła cienki mostek, obie strony i tak
                // dostały różne etykiety na etapie CCL PRZED tym odtwarzaniem, więc odtwarzanie bez
                // limitu tylko dzieli sam mostek między nie, nie łączy ich z powrotem).
                int unlimitedRadius = width + height + depth; // maxDist = *10 w DilateLabelsAsync, z zapasem ponad przekątną wolumenu
                ct.ThrowIfCancellationRequested();
                onStage?.Invoke(0.25f, 0.85f);
                Debug.Log("[Morphology] 4/5: Dilation (Restoring boundaries, unlimited geodesic distance)...");
                swPhase.Restart();
                await DilateLabelsAsync(s_labels, s_origMask, s_dist, width, height, depth, unlimitedRadius, pixelSpacing, sliceThickness);
                Debug.Log($"[Morphology] Dilation: {swPhase.ElapsedMilliseconds} ms");

                ct.ThrowIfCancellationRequested();
                onStage?.Invoke(0.85f, 0.92f);
                Debug.Log("[Morphology] 4.2/5: Identifying and labeling Residue (fully-eroded, genuinely separate thin objects)...");
                await new ResidueMaskJob { presence = s_origMask, labels = s_labels, output = s_residueMask }
                    .Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);

                var residueSizes = await LabelComponentsAsync(s_residueMask, s_labels, width, height, depth, nextLabel);

                foreach (var kv in residueSizes)
                {
                    thickSizes[kv.Key] = kv.Value;
                }
            }

            ct.ThrowIfCancellationRequested();
            onStage?.Invoke(0.92f, 0.95f);
            Debug.Log("[Morphology] 4.3/5: Sorting and remapping all labels...");
            var (stats, labelSizesById) = await RemapLabelsAsync(s_labels, thickSizes, thresholdHU);
            Debug.Log(stats);

            if (expandRadius > 0)
            {
                ct.ThrowIfCancellationRequested();
                onStage?.Invoke(0.95f, 0.97f);
                Debug.Log($"[Morphology] 4.5/5: Expanding labels into background (Radius: {expandRadius})...");
                await ExpandLabelsAsync(s_labels, s_dist, width, height, depth, expandRadius, pixelSpacing, sliceThickness);
            }

            // OSTATNI moment na przerwanie: od następnej linii piszemy do outLabels (maskLabels
            // wywołującego), a częściowo nadpisanych etykiet nie dałoby się już wycofać.
            ct.ThrowIfCancellationRequested();
            onStage?.Invoke(0.97f, 1f);
            Debug.Log("[Morphology] 5/5: Building Texture3D...");
            Texture3D tex = new Texture3D(width, height, depth, TextureFormat.R8, false)
            {
                // Nie zapisujemy do sceny — to maska policzona z danych pacjenta; patrz komentarz
                // przy _volumeTexture w LoadDicomData.
                hideFlags = HideFlags.DontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point
            };

            await new LabelsToBytesJob { labels = s_labels, output = outLabels }
                .Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);

            tex.SetPixelData(outLabels, 0);
            tex.Apply(false, true);

            Debug.Log($"[Morphology] Mask Generation Complete! Total: {swTotal.ElapsedMilliseconds} ms");
            return (tex, stats, labelSizesById);
            }
            finally
            {
                // Bufory robocze zwalniamy PRZED oddaniem semafora — inaczej kolejna operacja mogłaby
                // wejść i zacząć alokować w chwili, gdy tę pamięć dopiero zwalniamy, czyli dokładnie
                // w szczycie zużycia, którego chcemy uniknąć.
                ReleaseScratchIfRequested();
                s_gate.Release();
            }
        }

        /// <summary>
        /// Znajduje CAŁY topologicznie połączony komponent zawierający podany seedIndex.
        /// thresholdHU to WYŁĄCZNIE próg OBECNOŚCI materiału (co w ogóle jest "czymś" a nie powietrzem —
        /// wywołujący powinien tu podawać stałą blisko powietrza, NIE dobieraną per przypadek wartość).
        /// Cała topologiczna separacja "co dotyka czego przez samą skórę" jest robiona GEOMETRYCZNIE,
        /// odległością, nie progiem gęstości: parametr `separationRadius` (>0) ERODUJE maskę obecności o
        /// ten promień PRZED CCL — cienkie mostki (skóra między głową a maseczką/poduszką) znikają
        /// całkowicie i obiekty się rozdzielają, podczas gdy fizycznie grube obiekty (czaszka, sama
        /// poduszka, sam rdzeń maseczki) przetrwają erozję i zostaną jednym komponentem.
        ///
        /// WAŻNE: erozja służy WYŁĄCZNIE do jednej decyzji binarnej — "czy seed dotyka głównej struktury,
        /// czy nie" (isMainBody). Ta sama erozja, użyta do WYKROJENIA kształtu znalezionego obiektu,
        /// fałszywie rozdzielałaby jeden fizyczny, ale lokalnie CIENKI przedmiot (np. wygięty łuk
        /// poduszki, wąski fragment maseczki przy nosie) na kilka osobnych komponentów — usuwałoby się
        /// wtedy tylko kawałek trafiony klikiem, reszta zostawała jako "poświata". Dlatego po ustaleniu
        /// isMainBody metoda ODTWARZA pełne terytorium głównej struktury (DilateLabelsAsync, geodezyjnie,
        /// BEZ limitu odległości — bezpieczne, bo i tak nigdy nie przekroczy prawdziwej przerwy w masce
        /// obecności), a WSZYSTKO pozostałe (`s_origMask` minus terytorium głównej struktury) trafia do
        /// DRUGIEGO przebiegu CCL — tym razem BEZ ŻADNEJ erozji, na prawdziwej, nieuszkodzonej geometrii —
        /// więc jeden fizycznie ciągły akcesorium (choćby najcieńszy w niektórych miejscach) zawsze wraca
        /// jako JEDEN kompletny komponent, a różne, faktycznie nie stykające się ze sobą akcesoria (np.
        /// poduszka i maseczka) zostają poprawnie rozróżnione.
        /// isMainBody = true oznacza, że seed leży w głównej strukturze — wywołujący powinien wtedy
        /// odmówić usunięcia/izolacji (do przycinania głównej struktury służy Cut).
        /// </summary>
        /// <param name="pieceOwnerMask">
        /// Opcjonalny, trwały mask własności (patrz LoadDicomData.pieceOwnerMask/VolumeObjectManager) —
        /// gdy podany (IsCreated==true), maska obecności materiału dodatkowo wymaga
        /// pieceOwnerMask[i] == requiredOwnerId. Dzięki temu cięcie/pick na już wydzielonym obiekcie
        /// NIGDY nie "sięga" do wokseli innego obiektu (głównego wolumenu albo innego kawałka), nawet
        /// jeśli fizycznie stykają się we współrzędnych oryginalnego skanu — bez tego dwa wydzielone
        /// (i np. przesunięte tak, że znów się dotykają) obiekty mogłyby się przypadkiem "posklejać"
        /// przy dalszym cięciu. Domyślnie (mask nie podany) zachowanie identyczne jak dawniej — cała
        /// objętość liczy się jako jeden właściciel, tak jak przy głównym wolumenie.
        /// </param>
        public static async UniTask<(NativeArray<byte> mask, bool isMainBody)> FindComponentContainingSeedAsync(
            NativeArray<short> volumeHu, int width, int height, int depth, float thresholdHU, int seedIndex,
            int expandRadius = 0, float pixelSpacing = 1f, float sliceThickness = 1f, int separationRadius = 0,
            NativeArray<byte> pieceOwnerMask = default, byte requiredOwnerId = 0,
            System.Threading.CancellationToken ct = default, float protectAboveHU = float.PositiveInfinity,
            System.Action<float, float> onStage = null)
        {
            // Anulowanie działa TAKŻE w kolejce na semaforze i to jest tu najważniejsze: operacja trwa
            // sekundy, więc kolejne kliknięcia Pickerem ustawiały się w kolejce i każde odrabiało pełną
            // robotę po kolei, choć liczył się już tylko wynik ostatniego. Rzut z WaitAsync następuje
            // PRZED wejściem w try, więc semafor nie zostaje wtedy zajęty ani (błędnie) zwolniony.
            await s_gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var swTotal = System.Diagnostics.Stopwatch.StartNew();
                var swPhase = System.Diagnostics.Stopwatch.StartNew();
                int len = width * height * depth;
                bool hasOwnerFilter = pieceOwnerMask.IsCreated;

                // Wołane z wątku głównego (przed pierwszym await), więc SystemInfo jest tu bezpieczne.
                if (CacheSeedQueries == null) CacheSeedQueries = SystemInfo.systemMemorySize >= 12000;
                bool useCache = CacheSeedQueries.Value;

                int srz = 0;
                if (separationRadius > 0)
                {
                    if (sliceThickness > 0.001f && pixelSpacing > 0.001f)
                        srz = Mathf.RoundToInt(separationRadius * (pixelSpacing / sliceThickness));
                    srz = Mathf.Clamp(srz, 1, separationRadius);
                }

                ulong key = 0;
                if (useCache)
                {
                    onStage?.Invoke(0f, 0.05f);
                    key = await ComputeSeedCacheKeyAsync(volumeHu, pieceOwnerMask, hasOwnerFilter, len, width, height, depth,
                        thresholdHU, requiredOwnerId, separationRadius, srz, pixelSpacing, sliceThickness);
                    Debug.Log($"[Morphology] Cache check: {swPhase.ElapsedMilliseconds} ms");
                }
                bool cacheHit = useCache && s_seedCacheValid && s_cachedLen == len && s_seedCacheKey == key
                                && s_labels.IsCreated && s_residueMask.IsCreated;

                EnsureArrays(len);

                if (!cacheHit)
                {
                    InvalidateSeedCache();

                    // Proporcje etapów odpowiadają zmierzonym czasom (odtwarzanie to największa część).
                    onStage?.Invoke(0.05f, 0.10f);
                    swPhase.Restart();
                    // Burst + równolegle (ThresholdMaskJob) zamiast jednowątkowej pętli — patrz MorphologyJobs.
                    var ownerFilterArray = hasOwnerFilter ? pieceOwnerMask : new NativeArray<byte>(1, Allocator.Persistent);
                    try
                    {
                        await new ThresholdMaskJob
                        {
                            volumeHu        = volumeHu,
                            pieceOwnerMask  = ownerFilterArray,
                            outMask         = s_origMask,
                            thresholdHU     = thresholdHU,
                            requiredOwnerId = requiredOwnerId,
                            hasOwnerFilter  = (byte)(hasOwnerFilter ? 1 : 0)
                        }.Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);
                    }
                    finally
                    {
                        if (!hasOwnerFilter) ownerFilterArray.Dispose();
                    }
                    Debug.Log($"[Morphology] Threshold: {swPhase.ElapsedMilliseconds} ms");

                    // s_origMask od teraz to OSTATECZNA maska "obecności materiału" — musi
                    // przetrwać nietknięta aż do DilateLabelsAsync niżej, więc erozja pisze do s_erodedMask,
                    // NIE nadpisuje s_origMask.
                    NativeArray<byte> connectivityMask = s_origMask;
                    if (separationRadius > 0)
                    {
                        onStage?.Invoke(0.10f, 0.30f);
                        swPhase.Restart();
                        await ErodeSeparableAsync(s_origMask, s_erodedMask, s_temp1, s_temp2, width, height, depth, separationRadius, srz);
                        connectivityMask = s_erodedMask;
                        Debug.Log($"[Morphology] Separation erosion: {swPhase.ElapsedMilliseconds} ms");
                    }

                    // Kontrole między fazami — każda z nich to osobne sekundy pracy, więc sprawdzenie tutaj
                    // przerywa nieaktualne kliknięcie najpóźniej po zakończeniu bieżącej fazy.
                    ct.ThrowIfCancellationRequested();

                    onStage?.Invoke(0.30f, 0.40f);
                    swPhase.Restart();
                    await ClearInts(s_labels, len);
                    var sizes = await LabelComponentsAsync(connectivityMask, s_labels, width, height, depth, 1);
                    Debug.Log($"[Morphology] CCL: {swPhase.ElapsedMilliseconds} ms");
                    ct.ThrowIfCancellationRequested();

                    // Największy komponent (na ZEROWANEJ erozją masce) = "główna struktura" (czaszka +
                    // przylegająca tkanka). Remove Island celowo NIE usuwa jej po kliknięciu — to narzędzie
                    // do zdejmowania odstających fragmentów, nie do przycinania głównego obiektu (od tego jest Cut).
                    int largestLabel = 0, largestSize = -1;
                    foreach (var kv in sizes)
                        if (kv.Value > largestSize) { largestLabel = kv.Key; largestSize = kv.Value; }

                    if (separationRadius > 0)
                    {
                        // Odtwarzamy etykiety z powrotem do PEŁNEGO zasięgu sprzed erozji — geodezyjnie, w
                        // obrębie s_origMask, CELOWO BEZ limitu odległości (patrz komentarz przy metodzie):
                        // "unlimitedRadius" tylko po to, żeby DilateLabelsAsync w ogóle nie ucinał zasięgu —
                        // realną granicą i tak jest s_origMask (prawdziwa przerwa = powietrze).
                        int unlimitedRadius = (width + height + depth); // maxDist = *10 w DilateLabelsAsync, z zapasem ponad przekątną wolumenu
                        onStage?.Invoke(0.40f, 0.85f);
                        swPhase.Restart();
                        await DilateLabelsAsync(s_labels, s_origMask, s_dist, width, height, depth, unlimitedRadius, pixelSpacing, sliceThickness);
                        Debug.Log($"[Morphology] Dilation (restore): {swPhase.ElapsedMilliseconds} ms");
                    }
                    ct.ThrowIfCancellationRequested();

                    onStage?.Invoke(0.85f, 0.88f);
                    // s_labels przypisuje teraz KAŻDEMU obecnemu wokselowi etykietę geodezyjnie NAJBLIŻSZEGO
                    // ocalałego po erozji rdzenia. Zapisujemy z tego tylko klasę woksela (główna struktura
                    // czy nie) — kształt obiektu i tak bierzemy z drugiego CCL bez erozji, patrz niżej.
                    await new ClassifySeedRegionsJob
                    {
                        presence = s_origMask, core = connectivityMask, labels = s_labels,
                        largestLabel = largestLabel, outClass = s_residueMask
                    }.Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);

                    s_seedCacheMainSize = largestSize;
                    s_seedCacheKey = key;
                    s_seedCacheValid = true; // s_residueMask gotowy; s_labels (reszta) jeszcze nie
                }
                else
                {
                    Debug.Log("[Morphology] Dane bez zmian od ostatniego kliknięcia — używam zapamiętanej erozji/CCL/odtworzenia.");
                }

                onStage?.Invoke(0.88f, 1f);
                bool seedValid = seedIndex >= 0 && seedIndex < len;
                byte seedClass = seedValid ? s_residueMask[seedIndex] : (byte)0;

                // Diagnostyka nieprecyzyjnego Pickera (2026-11-04): czy kliknięty woksel w ogóle przekracza
                // próg obecności i czy "główną strukturą" jest dlatego, że sam przetrwał erozję, czy dopiero
                // dlatego, że odtwarzanie przypisało go do najbliższego rdzenia (np. cienki środek maseczki,
                // który erozja zjadła w całości, a najbliższym ocalałym rdzeniem okazała się twarz).
                Debug.Log($"[Morphology] Seed {seedIndex}: HU={(seedValid ? volumeHu[seedIndex] : (short)0)}, " +
                          $"próg obecności {thresholdHU} HU, promień separacji {separationRadius}/{srz} → {DescribeSeedClass(seedClass)}.");

                // PRZYCIĄGANIE DO SĄSIEDNIEGO AKCESORIUM. Cienki środek maseczki (np. ~4 HU) erozja zjada w
                // całości, a odtwarzanie przypisuje go do najbliższego rdzenia, czyli twarzy — klik w środek
                // dawał "główną strukturę", choć klik w brzeg tej samej maseczki zaznaczał ją w całości
                // (razem z tym środkiem, bo drugi CCL bez erozji widzi maseczkę jako jedną całość). Kształtu
                // zaznaczenia NIE zmieniamy (ograniczanie terytorium twarzy fragmentowało maseczkę na wyspy),
                // poprawiamy tylko decyzję: gdy kliknięty woksel nie przetrwał erozji, jest rzadszy niż kość
                // (protectAboveHU, czyli Morph Threshold HU), a tuż obok leży osobny obiekt — bierzemy ten obiekt.
                // Kość nigdy nie jest przyciągana, więc główna struktura pozostaje chroniona tak jak dotąd.
                if (seedClass == 2 && separationRadius > 0 && volumeHu[seedIndex] < protectAboveHU)
                {
                    float zRatio = (pixelSpacing > 0.001f && sliceThickness > 0.001f) ? sliceThickness / pixelSpacing : 1f;
                    int snapRadius = Mathf.Max(3, Mathf.RoundToInt(separationRadius * SeedSnapRadiusFactor));
                    // Test wstępny bez etykiet: jeśli w zasięgu nie ma ŻADNEGO materiału poza główną strukturą,
                    // nie liczymy drugiego CCL (sekundy — zwłaszcza na HL2, gdzie nie ma pamięci podręcznej).
                    int snapped = -1;
                    if (FindNearbyAccessoryVoxel(seedIndex, width, height, depth, snapRadius, zRatio, checkIslandSize: false) >= 0)
                    {
                        await EnsureRemainderLabelsAsync(len, width, height, depth);
                        ct.ThrowIfCancellationRequested();
                        snapped = FindNearbyAccessoryVoxel(seedIndex, width, height, depth, snapRadius, zRatio);
                    }
                    if (snapped >= 0)
                    {
                        Debug.Log($"[Morphology] Klik przyciągnięty do sąsiedniego obiektu: woksel {snapped} " +
                                  $"(wyspa {s_labels[snapped]}, {s_seedCacheRemainderSizes[s_labels[snapped]]} wokseli, promień szukania {snapRadius} vox).");
                        seedIndex = snapped;
                        seedClass = 3;
                    }
                    else
                    {
                        Debug.Log($"[Morphology] Brak osobnego obiektu w promieniu {snapRadius} vox — zostaje główna struktura.");
                    }
                }

                bool seedInPresenceMask = seedClass != 0;
                bool isMainBody = seedClass == 1 || seedClass == 2;

                var result = new NativeArray<byte>(len, Allocator.Persistent);
                try
                {

                if (seedInPresenceMask && !isMainBody)
                {
                    ct.ThrowIfCancellationRequested();
                    // DRUGI przebieg CCL, TYM RAZEM BEZ ŻADNEJ EROZJI: bierzemy "wszystko oprócz
                    // terytorium głównej struktury" (klasa 3) i liczymy spójne składowe na PRAWDZIWEJ,
                    // nieuszkodzonej geometrii. Fizycznie ciągły obiekt (choćby miejscami bardzo cienki —
                    // łuk poduszki, wąski fragment maseczki przy nosie) zawsze wraca jako JEDEN kompletny
                    // komponent, bo tu nic go już nie eroduje; różne, faktycznie nie stykające się akcesoria
                    // nadal wychodzą jako osobne komponenty. Wynik nie zależy od klikniętego punktu, więc
                    // liczymy go raz i zapamiętujemy.
                    await EnsureRemainderLabelsAsync(len, width, height, depth);
                    ct.ThrowIfCancellationRequested();

                    int seedLabel = s_labels[seedIndex];
                    int seedSize = s_seedCacheRemainderSizes.TryGetValue(seedLabel, out int sz) ? sz : 0;
                    Debug.Log($"[Morphology] Połączony obiekt od klikniętego punktu (próg {thresholdHU} HU): {seedSize} wokseli (główna struktura: {s_seedCacheMainSize} wokseli).");

                    await new SelectLabelJob { labels = s_labels, label = seedLabel, output = result }
                        .Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);

                    // ROZSZERZENIE maski TEGO obiektu (jak Morph Expand Radius w głównym potoku) —
                    // zamiata cienki, niskogęstościowy "fringe" bezpośrednio wokół usuwanego obiektu,
                    // który nigdy nie przekracza nawet niskiego thresholdHU, więc CCL go nigdy nie złapie
                    // jako część tej samej wyspy, a mimo to fizycznie do niej przylega i renderuje się
                    // jako resztkowa poświata po wycięciu samego rdzenia.
                    if (expandRadius > 0)
                    {
                        int erz = 0;
                        if (sliceThickness > 0.001f && pixelSpacing > 0.001f)
                            erz = Mathf.RoundToInt(expandRadius * (pixelSpacing / sliceThickness));
                        // Dolna granica 1 — patrz komentarz przy analogicznym przeliczeniu w GenerateMaskAsync.
                        erz = Mathf.Clamp(erz, 1, expandRadius);

                        // s_origMask/s_erodedMask/s_temp* to tylko bufory robocze — klasa i etykiety
                        // (pamięć podręczna) siedzą w s_residueMask i s_labels, więc nic tu nie psujemy.
                        await new CopyByteJob { input = result, output = s_erodedMask }
                            .Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);
                        await DilateSeparableAsync(s_erodedMask, s_origMask, s_temp1, s_temp2, width, height, depth, expandRadius, erz);
                        await new CopyByteJob { input = s_origMask, output = result }
                            .Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);
                    }
                }
                else if (isMainBody)
                {
                    Debug.LogWarning($"[Morphology] Kliknięty punkt należy do GŁÓWNEJ struktury ({s_seedCacheMainSize} wokseli) — Remove Island jej nie usuwa. Użyj narzędzia Cut, jeśli chcesz przyciąć fragment głównego obiektu.");
                }
                else
                {
                    Debug.LogWarning($"[Morphology] Klikany punkt nie ma żadnej połączonej struktury przy progu {thresholdHU} HU.");
                }

                Debug.Log($"[Morphology] FindComponentContainingSeedAsync total: {swTotal.ElapsedMilliseconds} ms");
                return (result, isMainBody);

                }
                catch (System.OperationCanceledException)
                {
                    // Bufor wyniku jest alokowany PRZED tą sekcją, a jest to pamięć natywna, której GC
                    // nie posprząta — anulowanie w połowie drugiego CCL wyciekłoby cały wolumen bajtów.
                    result.Dispose();
                    throw;
                }
            }
            catch (System.OperationCanceledException)
            {
                // Przerwane w połowie liczenia (s_labels / s_residueMask mogą być w stanie pośrednim).
                // Flagi ważności ustawiamy dopiero po skończonych fazach, ale ostrożnie: przerwanie
                // drugiego CCL zostawia s_labels w połowie, więc tę część unieważniamy.
                s_seedCacheRemainderValid = false;
                throw;
            }
            finally
            {
                // Bez pamięci podręcznej (mało RAM, np. HoloLens) nic nie zatrzymujemy między kliknięciami.
                if (CacheSeedQueries != true) InvalidateSeedCache();
                // Bufory robocze zwalniamy PRZED oddaniem semafora — inaczej kolejna operacja mogłaby
                // wejść i zacząć alokować w chwili, gdy tę pamięć dopiero zwalniamy, czyli dokładnie
                // w szczycie zużycia, którego chcemy uniknąć.
                ReleaseScratchIfRequested();
                s_gate.Release();
            }
        }

        /// <summary>
        /// Drugi CCL (bez erozji) na wszystkim poza główną strukturą (klasa 3) — liczony raz na dane
        /// wejściowe i zapamiętywany (s_labels + s_seedCacheRemainderSizes).
        /// </summary>
        private static async UniTask EnsureRemainderLabelsAsync(int len, int width, int height, int depth)
        {
            if (s_seedCacheRemainderValid) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await new ByteEqualsMaskJob { input = s_residueMask, value = 3, output = s_erodedMask } // reużywamy jako bufor remainderMask
                .Schedule(len, 4096).ToUniTask(PlayerLoopTiming.Update);
            await ClearInts(s_labels, len); // reużywamy pod wynik drugiego CCL
            s_seedCacheRemainderSizes = await LabelComponentsAsync(s_erodedMask, s_labels, width, height, depth, 1);
            s_seedCacheRemainderValid = true;
            Debug.Log($"[Morphology] CCL (remainder): {sw.ElapsedMilliseconds} ms");
        }

        /// <summary>
        /// Promień "przyciągania" kliku do sąsiedniego akcesorium, w wielokrotnościach promienia separacji.
        /// Patrz FindNearbyAccessoryVoxel.
        /// </summary>
        public static float SeedSnapRadiusFactor = 2f;
        /// <summary>Najmniejsza wyspa, do której wolno przyciągnąć klik (żeby nie łapać drobin szumu przy skórze).</summary>
        public static int SeedSnapMinComponentVoxels = 2000;

        /// <summary>
        /// Najbliższy (w mm-owej metryce, z osobną skalą osi Z) woksel klasy 3 należący do wyspy co
        /// najmniej SeedSnapMinComponentVoxels, w kuli o promieniu radiusXY wokseli wokół seeda; -1 gdy brak.
        /// Przeszukuje tylko małe sąsiedztwo (rzędu tysięcy wokseli), więc koszt jest pomijalny także na HL2.
        /// </summary>
        /// <param name="checkIslandSize">false = test wstępny przed drugim CCL (etykiety jeszcze nie istnieją):
        /// wystarczy jakikolwiek woksel klasy 3 w zasięgu.</param>
        private static int FindNearbyAccessoryVoxel(int seedIndex, int w, int h, int d, int radiusXY, float zRatio, bool checkIslandSize = true)
        {
            int wh = w * h;
            int sz = seedIndex / wh, rem = seedIndex % wh, sy = rem / w, sx = rem % w;
            int rz = Mathf.Max(1, Mathf.CeilToInt(radiusXY / Mathf.Max(zRatio, 0.01f)));
            float maxD2 = radiusXY * (float)radiusXY;
            int best = -1;
            float bestD2 = float.MaxValue;
            for (int z = Mathf.Max(0, sz - rz); z <= Mathf.Min(d - 1, sz + rz); z++)
            {
                float dz = (z - sz) * zRatio;
                for (int y = Mathf.Max(0, sy - radiusXY); y <= Mathf.Min(h - 1, sy + radiusXY); y++)
                {
                    int dy = y - sy;
                    for (int x = Mathf.Max(0, sx - radiusXY); x <= Mathf.Min(w - 1, sx + radiusXY); x++)
                    {
                        int dx = x - sx;
                        float d2 = dx * dx + dy * dy + dz * dz;
                        if (d2 > maxD2 || d2 >= bestD2) continue;
                        int i = z * wh + y * w + x;
                        if (s_residueMask[i] != 3) continue;
                        if (!checkIslandSize) return i;
                        if (!s_seedCacheRemainderSizes.TryGetValue(s_labels[i], out int size) || size < SeedSnapMinComponentVoxels) continue;
                        best = i;
                        bestD2 = d2;
                    }
                }
            }
            return best;
        }

        private static async UniTask ErodeSeparableAsync(NativeArray<byte> input, NativeArray<byte> output, NativeArray<byte> temp1, NativeArray<byte> temp2, int w, int h, int d, int radius, int rz)
        {
            await RunSeparableFilterAsync(input, output, temp1, temp2, w, h, d, radius, rz, isDilate: false);
        }

        /// <summary>
        /// Odbicie lustrzane ErodeSeparableAsync — filtr MAX zamiast MIN (separowalny, 3 przebiegi).
        /// Woksel poza brzegiem wolumenu NIE wymusza wyniku (w przeciwieństwie do erozji, gdzie
        /// brzeg = 0) — po prostu jest pomijany, więc dylatacja nie "obcina" brzegów wolumenu.
        /// </summary>
        private static async UniTask DilateSeparableAsync(NativeArray<byte> input, NativeArray<byte> output, NativeArray<byte> temp1, NativeArray<byte> temp2, int w, int h, int d, int radius, int rz)
        {
            await RunSeparableFilterAsync(input, output, temp1, temp2, w, h, d, radius, rz, isDilate: true);
        }

        /// <summary>
        /// 3 przebiegi (X, Y, Z) SeparableMinMaxJob — każdy zrównoleglony IJobParallelFor po wierszu,
        /// zamiast dawnego jednowątkowego Task.Run z zagnieżdżoną potrójną pętlą. Pierwsze dwa przebiegi
        /// (X, Y) używają izotropowego `radius`, trzeci (Z) używa `rz` (osobna skala dla anizotropowych
        /// skanów) — dokładnie jak w oryginale.
        /// </summary>
        private static async UniTask RunSeparableFilterAsync(NativeArray<byte> input, NativeArray<byte> output, NativeArray<byte> temp1, NativeArray<byte> temp2, int w, int h, int d, int radius, int rz, bool isDilate)
        {
            var passX = new SeparableMinMaxJob { input = input, output = temp1, w = w, h = h, d = d, radius = radius, axis = 0, isDilate = isDilate };
            await passX.Schedule(d * h, 64).ToUniTask(PlayerLoopTiming.Update);

            var passY = new SeparableMinMaxJob { input = temp1, output = temp2, w = w, h = h, d = d, radius = radius, axis = 1, isDilate = isDilate };
            await passY.Schedule(d * w, 64).ToUniTask(PlayerLoopTiming.Update);

            var passZ = new SeparableMinMaxJob { input = temp2, output = output, w = w, h = h, d = d, radius = rz, axis = 2, isDilate = isDilate };
            await passZ.Schedule(h * w, 64).ToUniTask(PlayerLoopTiming.Update);
        }

        /// <summary>
        /// CCL w dwóch przebiegach, oba w Burście: PIERWSZY (UnionFindLabelJob, jednowątkowy — union-find
        /// ma sekwencyjne zależności) liczy raster-scan + union-find, DRUGI (ResolveLabelsJob) zamienia
        /// korzenie na finalne, kolejne etykiety i liczy rozmiary wysp. Drugi przebieg był dawniej zwykłym
        /// C# z Dictionary po całym wolumenie — w logu CCL trwał 2,9 s. Wynik (etykiety i rozmiary) jest
        /// identyczny jak dawniej.
        /// </summary>
        private static async UniTask<Dictionary<int, int>> LabelComponentsAsync(NativeArray<byte> mask, NativeArray<int> labels, int w, int h, int d, int startingLabel)
        {
            var sizes = new NativeList<int>(Allocator.Persistent);
            try
            {
                var label = new UnionFindLabelJob { mask = mask, labels = labels, uf = s_uf, w = w, h = h, d = d, startingLabel = startingLabel }.Schedule();
                var resolve = new ResolveLabelsJob { mask = mask, labels = labels, uf = s_uf, startingLabel = startingLabel, sizes = sizes }.Schedule(label);
                await resolve.ToUniTask(PlayerLoopTiming.Update);

                // Liczba wysp, nie wokseli — to zwykle tysiące, więc słownik tutaj nic nie kosztuje.
                var labelSizes = new Dictionary<int, int>(sizes.Length);
                for (int k = 0; k < sizes.Length; k++) labelSizes[startingLabel + k] = sizes[k];
                return labelSizes;
            }
            finally
            {
                sizes.Dispose();
            }
        }

        private static async UniTask<(string stats, int[] labelSizesById)> RemapLabelsAsync(NativeArray<int> labels, Dictionary<int, int> labelSizes, float thresholdHU)
        {
            return await UniTask.RunOnThreadPool(() =>
            {
                var finalSizes = new int[255]; // indeks = finalna etykieta (1..254), 0 = nieużywane
                if (labelSizes.Count == 0) return ("No islands found.", finalSizes);

                var sorted = labelSizes.OrderByDescending(kv => kv.Value).ToList();
                int maxKey = labelSizes.Keys.Max();
                int[] remap = new int[maxKey + 1];

                // Etykieta to pojedynczy bajt (1..254 realne wyspy, 0=tło, 255=zarezerwowane pod
                // AccessoryPreviewLabel) — gdy wysp jest więcej niż mieści się unikalnych etykiet, NIE
                // wolno przydzielać nadmiarowym etykiety 0 ("tło"): stają się wtedy niewidoczne dla
                // Pickera/RemoveIsland i wyglądają jak dziura w segmentacji. Zamiast tego łączymy
                // WSZYSTKIE nadmiarowe, najmniejsze wyspy we wspólną etykietę resztkową 254 — nadal
                // wyizolowalną (choć nie pojedynczo), zamiast znikać bez śladu.
                const int OverflowLabel = 254;
                int newLabel = 1;
                int overflowIslandCount = 0;
                foreach (var kv in sorted)
                {
                    if (newLabel < OverflowLabel)
                    {
                        remap[kv.Key] = newLabel;
                        finalSizes[newLabel] = kv.Value;
                        newLabel++;
                    }
                    else
                    {
                        remap[kv.Key] = OverflowLabel;
                        finalSizes[OverflowLabel] += kv.Value;
                        overflowIslandCount++;
                    }
                }

                int len = labels.Length;
                for (int i = 0; i < len; i++)
                {
                    if (labels[i] > 0 && labels[i] <= maxKey)
                    {
                        labels[i] = remap[labels[i]];
                    }
                }

                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                // Pełna lista wysp z objętościami jest w panelu (Visible structure) — tu tylko liczba.
                sb.AppendLine($"Found {sorted.Count} islands.");

                // Setki/tysiące wysp niemal zawsze oznaczają, że Threshold HU jest ustawiony za nisko
                // (łapie tkankę miękką zamiast samej kości) — segmentacja staje się szumem, a Pick/
                // RemoveIsland trafiają w losowe drobne fragmenty zamiast w zamierzoną strukturę.
                // Kość zbita to zwykle 300-800+ HU — tkanka miękka/woda to 0-80 HU.
                if (overflowIslandCount > 0)
                {
                    sb.AppendLine($"Note: the {overflowIslandCount} smallest islands were merged into ID {OverflowLabel} " +
                        $"({finalSizes[OverflowLabel]} voxels), there are only {OverflowLabel - 1} separate IDs.");
                }

                if (sorted.Count > 500)
                {
                    Debug.LogWarning($"[Morphology] UWAGA: znaleziono {sorted.Count} wysp przy Threshold HU = {thresholdHU} — to bardzo dużo. " +
                        "Prawdopodobnie próg jest wciąż za nisko i segmentacja łapie tkankę miękką " +
                        "zamiast samej kości (kość zbita to zwykle 300-800+ HU). Przy tak dużej fragmentacji Pick/RemoveIsland " +
                        "będą trafiać w losowe drobne wyspy zamiast w zamierzoną strukturę. Spróbuj podnieść próg jeszcze wyżej (np. 300-350) " +
                        "i sprawdź czy liczba wysp spada do rzędu dziesiątek — kilka tysięcy nawet przy 'dobrym' progu bywa nienormalne, " +
                        "część fragmentacji (zęby, drobne kostki) jest naturalna, ale nie na taką skalę.");
                }

                return (sb.ToString(), finalSizes);
            });
        }

        /// <summary>
        /// Odbudowuje etykiety w wokselach usuniętych przez erozję, licząc dla każdego z nich
        /// GEODEZYJNIE najbliższe źródło (26-połączenie, koszt kroku ~proporcjonalny do fizycznej
        /// odległości, z osobną skalą dla osi Z przy anizotropowych skanach). BucketDilateJob (Burst,
        /// jednowątkowy — kolejka kubełkowa musi być przetwarzana w ściśle rosnącej kolejności odległości)
        /// zastępuje dawny zachłanny stos LIFO, który finalizował etykietę PIERWSZEJ ścieżki DFS
        /// niezależnie od jej realnej długości.
        /// </summary>
        private static async UniTask DilateLabelsAsync(NativeArray<int> labels, NativeArray<byte> originalThresholdMask, NativeArray<ushort> dist, int w, int h, int d, int radius, float px, float pz)
        {
            await RunBucketDilateAsync(labels, originalThresholdMask, dist, w, h, d, radius, px, pz, useMaskFilter: true, neighborCount: 26);
        }

        private static async UniTask ExpandLabelsAsync(NativeArray<int> labels, NativeArray<ushort> dist, int w, int h, int d, int radius, float px, float pz)
        {
            // Brak filtra po originalThresholdMask jest CELOWY — to narzędzie ma prawo "wjechać" w
            // dowolne tło (Morph Expand Radius rozszerza etykiety w głąb tła bez progu gęstości).
            // Dummy o rozmiarze 1: pole jest wymagane przez BucketDilateJob, ale nieużywane gdy useMaskFilter=false.
            var dummyMask = new NativeArray<byte>(1, Allocator.Persistent);
            try
            {
                await RunBucketDilateAsync(labels, dummyMask, dist, w, h, d, radius, px, pz, useMaskFilter: false, neighborCount: 6);
            }
            finally
            {
                dummyMask.Dispose();
            }
        }

        private static async UniTask RunBucketDilateAsync(NativeArray<int> labels, NativeArray<byte> originalThresholdMask, NativeArray<ushort> dist, int w, int h, int d, int radius, float px, float pz, bool useMaskFilter, int neighborCount)
        {
            float zRatio = (px > 0.001f && pz > 0.001f) ? (pz / px) : 1f;

            // Allocator.Persistent, nie TempJob: ten job jest await'owany przez UniTask przez wiele
            // klatek (Dilation potrafi trwać >1s), a TempJob ma twardy 4-klatkowy limit życia
            // egzekwowany przez system bezpieczeństwa Unity — po jego przekroczeniu silnik sam
            // wymusza usunięcie alokacji i zgłasza to jako "leak", mimo że Dispose() niżej i tak
            // zawsze się wykonuje (try/finally). Persistent nie ma takiego limitu.
            NativeArray<int> dx, dy, dz, costs;
            if (neighborCount == 26)
            {
                dx = new NativeArray<int>(26, Allocator.Persistent);
                dy = new NativeArray<int>(26, Allocator.Persistent);
                dz = new NativeArray<int>(26, Allocator.Persistent);
                costs = new NativeArray<int>(26, Allocator.Persistent);
                int idx26 = 0;
                for (int i = -1; i <= 1; i++)
                for (int j = -1; j <= 1; j++)
                for (int k = -1; k <= 1; k++)
                {
                    if (i == 0 && j == 0 && k == 0) continue;
                    dx[idx26] = i; dy[idx26] = j; dz[idx26] = k;
                    // Min. 1: przy skrajnej anizotropii (bardzo cienkie warstwy) koszt kroku
                    // czysto w XY mógłby się zaokrąglić do 0, co dawałoby "darmowy" ruch.
                    costs[idx26] = Mathf.Max(1, Mathf.RoundToInt(Mathf.Sqrt(i * i * 100 + j * j * 100 + k * k * 100 * zRatio * zRatio)));
                    idx26++;
                }
            }
            else
            {
                dx = new NativeArray<int>(new[] { 1, -1, 0, 0, 0, 0 }, Allocator.Persistent);
                dy = new NativeArray<int>(new[] { 0, 0, 1, -1, 0, 0 }, Allocator.Persistent);
                dz = new NativeArray<int>(new[] { 0, 0, 0, 0, 1, -1 }, Allocator.Persistent);
                // Min. 1 — patrz komentarz przy costs w gałęzi 26-połączenia (skrajna anizotropia mogłaby
                // dać "darmowy" krok w Z, co zaburzałoby geodezyjną kolejność w kolejce kubełkowej).
                int zCost = Mathf.Max(1, Mathf.RoundToInt(10 * zRatio));
                costs = new NativeArray<int>(new[] { 10, 10, 10, 10, zCost, zCost }, Allocator.Persistent);
            }

            int maxDist = radius * 10;
            var bucketHead = new NativeArray<int>(maxDist + 1, Allocator.Persistent);
            var bucketTail = new NativeArray<int>(maxDist + 1, Allocator.Persistent);
            // Pojemność z góry zamiast wielokrotnego podwajania i kopiowania listy w trakcie odtwarzania.
            // Pełna (1/8 wolumenu, max 32 mln wpisów = 128 MB na listę) tylko dla odtwarzania po erozji
            // (26 sąsiadów, dużo wpisów) i tylko przy >= 12 GB RAM; rozszerzanie etykiet (6 sąsiadów) i
            // urządzenia z małą pamięcią (HL2) dostają 1/64. Gdy zabraknie, lista i tak urośnie sama.
            bool bigReserve = neighborCount == 26 && SystemInfo.systemMemorySize >= 12000;
            int arenaCapacity = Mathf.Clamp(w * h * d / (bigReserve ? 8 : 64), 1024, 32 * 1024 * 1024);
            var arenaVoxel = new NativeList<int>(arenaCapacity, Allocator.Persistent);
            var arenaNext = new NativeList<int>(arenaCapacity, Allocator.Persistent);

            try
            {
                var job = new BucketDilateJob
                {
                    labels = labels,
                    originalThresholdMask = originalThresholdMask,
                    dist = dist,
                    dx = dx, dy = dy, dz = dz, costs = costs,
                    neighborCount = neighborCount,
                    w = w, h = h, d = d,
                    maxDist = maxDist,
                    useMaskFilter = useMaskFilter,
                    bucketHead = bucketHead,
                    bucketTail = bucketTail,
                    arenaVoxel = arenaVoxel,
                    arenaNext = arenaNext
                };
                await job.Schedule().ToUniTask(PlayerLoopTiming.Update);
            }
            finally
            {
                dx.Dispose(); dy.Dispose(); dz.Dispose(); costs.Dispose();
                bucketHead.Dispose(); bucketTail.Dispose();
                arenaVoxel.Dispose(); arenaNext.Dispose();
            }
        }
    }
}
