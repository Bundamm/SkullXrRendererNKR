using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Helpers
{
    /// <summary>
    /// Progowanie HU + opcjonalny filtr właściciela — pierwszy przebieg segmentacji, po jednym
    /// niezależnym wokselu na wywołanie, więc trywialnie równoległy. Był zwykłą pętlą `for` na puli
    /// wątków: jeden rdzeń, bez wektoryzacji, przy ~100 mln wokseli to setki milisekund samego
    /// przemiatania pamięci na starcie KAŻDEJ regeneracji maski.
    /// </summary>
    [BurstCompile]
    public struct ThresholdMaskJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<short> volumeHu;
        // Pusty, gdy filtr właściciela nieaktywny — Burst nie znosi pól NativeArray bez przypisania,
        // więc wywołujący podstawia atrapę o długości 1 i zeruje hasOwnerFilter.
        [ReadOnly] public NativeArray<byte> pieceOwnerMask;
        [WriteOnly] public NativeArray<byte> outMask;

        public float thresholdHU;
        public byte requiredOwnerId;
        public byte hasOwnerFilter;

        public void Execute(int i)
        {
            if (hasOwnerFilter != 0 && pieceOwnerMask[i] != requiredOwnerId)
            {
                outMask[i] = 0;
                return;
            }
            outMask[i] = volumeHu[i] >= thresholdHU ? (byte)255 : (byte)0;
        }
    }

    /// <summary>
    /// Zerowanie bufora. Osobne, konkretne typy zamiast generyka, bo Burst kompiluje wyłącznie
    /// domknięte typy jobów. Zastępuje ręczne pętle `for (i) array[i] = default` po całym wolumenie,
    /// wykonywane po dwa razy na każdą regenerację maski.
    /// </summary>
    [BurstCompile]
    public struct ClearByteJob : IJobParallelFor
    {
        [WriteOnly] public NativeArray<byte> target;
        public void Execute(int i) => target[i] = 0;
    }

    [BurstCompile]
    public struct ClearIntJob : IJobParallelFor
    {
        [WriteOnly] public NativeArray<int> target;
        public void Execute(int i) => target[i] = 0;
    }

    /// <summary>
    /// Separowalny filtr MIN (erozja, isDilate=false) / MAX (dylatacja, isDilate=true) — jeden przebieg
    /// (X, Y albo Z, wybrany przez `axis`) z 3-przebiegowego separowalnego filtra pudełkowego.
    /// Zrównoleglony PO WIERSZU (każdy wiersz wzdłuż skanowanej osi jest niezależny od pozostałych),
    /// dlatego `output` wymaga [NativeDisableParallelForRestriction] — piszemy (i czytamy) wiele indeksów
    /// na wywołanie Execute (rozproszonych po `output` wg `baseIdx + p*stride`), ale zbiory indeksów
    /// między wierszami nigdy się nie pokrywają (rozłączne wiersze), więc jest to bezpieczne.
    ///
    /// 2026-11-09: czas NIEZALEŻNY od promienia. Zamiast sprawdzać całe okno [p-r, p+r] dla każdego
    /// woksela (O(r) na woksel), dwa przejścia po wierszu liczą odległość do najbliższego "decydującego"
    /// woksela (0 dla erozji, 255 dla dylatacji) z lewej i z prawej. Wynik jest identyczny jak dawniej:
    /// erozja daje 0, gdy w oknie jest 0 albo okno wychodzi poza brzeg (brzeg = "nic"); dylatacja daje 255,
    /// gdy w oknie (w granicach wolumenu) jest 255. Równoważność sprawdzona na losowych danych
    /// (/mnt/project-files/optymalizacja/07-ccl-erozja/eqtest.py).
    /// </summary>
    [BurstCompile]
    public struct SeparableMinMaxJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> input;
        // Nie [WriteOnly]: drugie przejście czyta odległość zapisaną tu przez pierwsze.
        [NativeDisableParallelForRestriction] public NativeArray<byte> output;
        public int w, h, d;
        public int radius;
        public int axis; // 0 = przebieg X, 1 = przebieg Y, 2 = przebieg Z
        public bool isDilate;

        public void Execute(int rowId)
        {
            int wh = w * h;
            int baseIdx, stride, scanLen;

            if (axis == 0)
            {
                int z = rowId / h;
                int y = rowId % h;
                baseIdx = z * wh + y * w;
                stride = 1;
                scanLen = w;
            }
            else if (axis == 1)
            {
                int z = rowId / w;
                int x = rowId % w;
                baseIdx = z * wh + x;
                stride = w;
                scanLen = h;
            }
            else
            {
                int y = rowId / w;
                int x = rowId % w;
                baseIdx = y * w + x;
                stride = wh;
                scanLen = d;
            }

            // Odległość trzymamy w bajcie (nasycona na 255), więc promień musi być mniejszy — suwaki
            // w aplikacji kończą się na 10. Większy promień: stara, wolniejsza ścieżka (ten sam wynik).
            if (radius >= 255) { ExecuteWindowed(baseIdx, stride, scanLen); return; }

            byte decisive = isDilate ? (byte)255 : (byte)0;
            const int Far = 1 << 20;

            // Przejście 1 (w przód): odległość do najbliższego decydującego woksela po lewej. Dla erozji
            // pozycja -1 (poza brzegiem) liczy się jak 0; dla dylatacji poza brzegiem nie ma nic.
            int last = isDilate ? -Far : -1;
            for (int p = 0; p < scanLen; p++)
            {
                int idx = baseIdx + p * stride;
                if (input[idx] == decisive) last = p;
                output[idx] = (byte)math.min(p - last, 255);
            }

            // Przejście 2 (wstecz): to samo z prawej, potem decyzja z mniejszej z obu odległości.
            int next = isDilate ? Far : scanLen;
            for (int p = scanLen - 1; p >= 0; p--)
            {
                int idx = baseIdx + p * stride;
                if (input[idx] == decisive) next = p;
                bool near = math.min((int)output[idx], next - p) <= radius;
                output[idx] = isDilate ? (near ? (byte)255 : (byte)0) : (near ? (byte)0 : (byte)255);
            }
        }

        // Dawna implementacja (O(r) na woksel) — tylko dla promienia >= 255.
        private void ExecuteWindowed(int baseIdx, int stride, int scanLen)
        {
            byte fillVal = isDilate ? (byte)0 : (byte)255;
            for (int p = 0; p < scanLen; p++)
            {
                byte val = fillVal;
                for (int off = -radius; off <= radius; off++)
                {
                    int np = p + off;
                    if (np >= 0 && np < scanLen)
                    {
                        byte s = input[baseIdx + np * stride];
                        if (isDilate) { if (s == 255) { val = 255; break; } }
                        else { if (s == 0) { val = 0; break; } }
                    }
                    else
                    {
                        // Erozja: woksel poza brzegiem wymusza wynik 0 (brzeg = "nic"). Dylatacja: poza
                        // brzegiem jest po prostu pomijany.
                        if (!isDilate) { val = 0; break; }
                    }
                }
                output[baseIdx + p * stride] = val;
            }
        }
    }

    /// <summary>
    /// Raster-scan + union-find (kompresja ścieżek, iteracyjna) — PIERWSZY z dwóch przebiegów CCL.
    /// Przypisuje każdemu wokselowi maski TYMCZASOWĄ etykietę (root unii, nie zawsze jeszcze finalny
    /// skompresowany korzeń — dokładnie jak w oryginalnym jednowątkowym kodzie, stąd nadal potrzebny
    /// DRUGI przebieg, w zwykłym C# w VolumeMorphology.LabelComponentsAsync, budujący Dictionary
    /// rozmiarów wysp — Dictionary nie jest Burst-legalny, więc zostaje poza tym jobem).
    /// Jednowątkowy (IJob, nie IJobParallelFor) — union-find ma sekwencyjne zależności między
    /// sąsiadującymi wokselami, nie jest to trywialnie zrównoleglane bez zmiany algorytmu.
    /// </summary>
    [BurstCompile]
    public struct UnionFindLabelJob : IJob
    {
        [ReadOnly] public NativeArray<byte> mask;
        public NativeArray<int> labels;
        public NativeArray<int> uf;
        public int w, h, d;
        public int startingLabel;

        public void Execute()
        {
            int wh = w * h;

            // NativeArray jest uchwytem do pamięci natywnej — kopiowanie do lokalnej zmiennej nie
            // kopiuje danych, tylko pozwala lokalnej funkcji UFFind() uniknąć niedozwolonego dostępu
            // do 'this' wewnątrz struct.
            var ufLocal = uf;

            int UFFind(int x)
            {
                while (ufLocal[x] != x) { ufLocal[x] = ufLocal[ufLocal[x]]; x = ufLocal[x]; }
                return x;
            }

            int nextProvisional = startingLabel;

            // Inicjalizujemy tylko wymaganą początkową pulę wysp (indeksy < startingLabel — patrz
            // komentarz w oryginalnym LabelComponentsAsync o "self-mapping" niższych etykiet).
            for (int k = 0; k < nextProvisional; k++) ufLocal[k] = k;

            for (int z = 0; z < d; z++)
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = z * wh + y * w + x;
                if (mask[i] == 0 || labels[i] != 0) continue;

                int minLabel = 0;

                if (x > 0)
                {
                    int ni = i - 1;
                    if (mask[ni] != 0 && labels[ni] >= startingLabel)
                        minLabel = UFFind(labels[ni]);
                }
                if (y > 0)
                {
                    int ni = i - w;
                    if (mask[ni] != 0 && labels[ni] >= startingLabel)
                    {
                        int nl = UFFind(labels[ni]);
                        if (minLabel == 0) minLabel = nl;
                        else { int ml = UFFind(minLabel); if (ml != nl) ufLocal[ml] = nl; minLabel = nl; }
                    }
                }
                if (z > 0)
                {
                    int ni = i - wh;
                    if (mask[ni] != 0 && labels[ni] >= startingLabel)
                    {
                        int nl = UFFind(labels[ni]);
                        if (minLabel == 0) minLabel = nl;
                        else { int ml = UFFind(minLabel); if (ml != nl) ufLocal[ml] = nl; minLabel = nl; }
                    }
                }

                if (minLabel == 0)
                {
                    ufLocal[nextProvisional] = nextProvisional;
                    labels[i] = nextProvisional++;
                }
                else
                {
                    labels[i] = minLabel;
                }
            }
        }
    }

    /// <summary>
    /// DRUGI przebieg CCL (2026-11-09): zamienia tymczasowe etykiety z UnionFindLabelJob na finalne,
    /// kolejne numery (od startingLabel, w kolejności pierwszego wystąpienia w rastrze — dokładnie jak
    /// dawna wersja w zwykłym C#) i liczy rozmiar każdej wyspy. Dawniej robił to Dictionary w C# na
    /// wątku tła, po ~180 mln wokseli; Dictionary nie jest Burst-legalny, więc tu numer finalny jest
    /// zapisywany WPROST w tablicy union-find korzenia, jako liczba ujemna (-final - 1). Korzeń to
    /// węzeł, dla którego uf[x] == x (jeszcze nie odwiedzony) albo uf[x] &lt; 0 (już ma numer).
    /// Równoważność ze starą wersją sprawdzona na losowych danych (eqtest.py, patrz SeparableMinMaxJob).
    /// </summary>
    [BurstCompile]
    public struct ResolveLabelsJob : IJob
    {
        [ReadOnly] public NativeArray<byte> mask;
        public NativeArray<int> labels;
        public NativeArray<int> uf;
        public int startingLabel;
        // sizes[k] = rozmiar wyspy o numerze startingLabel + k.
        public NativeList<int> sizes;

        public void Execute()
        {
            var ufLocal = uf;
            int len = labels.Length;
            int finalNext = startingLabel;

            for (int i = 0; i < len; i++)
            {
                if (mask[i] == 0) continue;
                int l = labels[i];
                if (l < startingLabel) continue;

                // Szukanie korzenia z kompresją ścieżki (połowienie), ale BEZ przepinania na węzeł z
                // zakodowanym numerem — wtedy zwykły węzeł udawałby korzeń.
                int x = l;
                while (true)
                {
                    int p = ufLocal[x];
                    if (p < 0 || p == x) break;
                    int gp = ufLocal[p];
                    if (gp >= 0) ufLocal[x] = gp;
                    x = p;
                }

                if (ufLocal[x] == x)
                {
                    ufLocal[x] = -finalNext - 1;
                    sizes.Add(0);
                    finalNext++;
                }

                int final = -ufLocal[x] - 1;
                labels[i] = final;
                sizes[final - startingLabel] = sizes[final - startingLabel] + 1;
            }
        }
    }

    /// <summary>
    /// Kolejka kubełkowa ("dial" Dijkstra) — geodezyjne odtwarzanie etykiet (DilateLabelsAsync,
    /// useMaskFilter=true, 26-połączenie) albo rozszerzanie w tło bez progu (ExpandLabelsAsync,
    /// useMaskFilter=false, 6-połączenie). Jednowątkowy IJob — buckety muszą być przetwarzane w ściśle
    /// rosnącej kolejności odległości, to nie jest trywialnie zrównoleglane.
    ///
    /// WAŻNE — dlaczego arena (NativeList) zamiast jednego wskaźnika `next` na woksel: TEN SAM woksel
    /// może zostać wypchnięty do kolejki WIELOKROTNIE (relaksacja Dijkstry — pierwsze wepchnięcie do
    /// dalekiego kubełka, później krótsza ścieżka wpycha go do bliższego), a stary wpis zostaje w swoim
    /// kubełku jako "duch" (pomijany przez `dist[idx]!=b`). Jeden wskaźnik `next` PER WOKSEL nie mógłby
    /// tego wyrazić — drugie wepchnięcie nadpisałoby wskaźnik używany przez łańcuch PIERWSZEGO kubełka,
    /// urywając go w połowie. Arena (dwie równoległe, rosnące NativeList: który-woksel + wskaźnik-na-
    /// -następny-slot-W-TEJ-ARENIE) daje każdemu wepchnięciu WŁASNY, nigdy niekolidujący slot — dokładnie
    /// odwzorowuje semantykę oryginalnego `List&lt;int&gt;[] buckets` (gdzie duplikaty są zwykłymi,
    /// osobnymi wpisami listy).
    /// </summary>
    [BurstCompile]
    public struct BucketDilateJob : IJob
    {
        public NativeArray<int> labels;
        [ReadOnly] public NativeArray<byte> originalThresholdMask; // nieużywane gdy useMaskFilter=false (przekazać dowolną istniejącą tablicę)
        public NativeArray<ushort> dist;
        [ReadOnly] public NativeArray<int> dx;
        [ReadOnly] public NativeArray<int> dy;
        [ReadOnly] public NativeArray<int> dz;
        [ReadOnly] public NativeArray<int> costs;
        public int neighborCount;
        public int w, h, d;
        public int maxDist;
        public bool useMaskFilter;

        // Bucket head/tail przechowują INDEKS W ARENIE (nie indeks woksela) — patrz komentarz przy typie.
        public NativeArray<int> bucketHead;
        public NativeArray<int> bucketTail;
        public NativeList<int> arenaVoxel;
        public NativeList<int> arenaNext;

        public void Execute()
        {
            int len = w * h * d;
            int wh = w * h;

            // NativeArray/NativeList są uchwytami do pamięci natywnej — kopiowanie do lokalnych
            // zmiennych nie kopiuje danych, tylko pozwala lokalnej funkcji Push() uniknąć
            // niedozwolonego dostępu do 'this' wewnątrz struct.
            var bucketHeadLocal = bucketHead;
            var bucketTailLocal = bucketTail;
            var arenaVoxelLocal = arenaVoxel;
            var arenaNextLocal = arenaNext;

            for (int i = 0; i <= maxDist; i++) { bucketHeadLocal[i] = -1; bucketTailLocal[i] = -1; }

            void Push(int voxelIdx, int bucket)
            {
                int slot = arenaVoxelLocal.Length;
                arenaVoxelLocal.Add(voxelIdx);
                arenaNextLocal.Add(-1);
                if (bucketHeadLocal[bucket] == -1) { bucketHeadLocal[bucket] = slot; bucketTailLocal[bucket] = slot; }
                else { arenaNextLocal[bucketTailLocal[bucket]] = slot; bucketTailLocal[bucket] = slot; }
            }

            for (int i = 0; i < len; i++)
            {
                if (labels[i] > 0)
                {
                    dist[i] = 0;
                    int z = i / wh, rem = i % wh, y = rem / w, x = rem % w;
                    bool boundary;
                    if (useMaskFilter)
                    {
                        boundary =
                            (x > 0   && labels[i-1]  == 0 && originalThresholdMask[i-1]  == 255) ||
                            (x < w-1 && labels[i+1]  == 0 && originalThresholdMask[i+1]  == 255) ||
                            (y > 0   && labels[i-w]  == 0 && originalThresholdMask[i-w]  == 255) ||
                            (y < h-1 && labels[i+w]  == 0 && originalThresholdMask[i+w]  == 255) ||
                            (z > 0   && labels[i-wh] == 0 && originalThresholdMask[i-wh] == 255) ||
                            (z < d-1 && labels[i+wh] == 0 && originalThresholdMask[i+wh] == 255);
                    }
                    else
                    {
                        boundary =
                            (x > 0   && labels[i-1]  == 0) ||
                            (x < w-1 && labels[i+1]  == 0) ||
                            (y > 0   && labels[i-w]  == 0) ||
                            (y < h-1 && labels[i+w]  == 0) ||
                            (z > 0   && labels[i-wh] == 0) ||
                            (z < d-1 && labels[i+wh] == 0);
                    }
                    if (boundary) Push(i, 0);
                }
                else
                {
                    dist[i] = ushort.MaxValue;
                }
            }

            for (int b = 0; b <= maxDist; b++)
            {
                int slot = bucketHeadLocal[b];
                while (slot != -1)
                {
                    int idx = arenaVoxelLocal[slot];
                    // Wpis "duch" — patrz komentarz przy typie i oryginalny komentarz w VolumeMorphology.cs.
                    if (dist[idx] == b)
                    {
                        int currentLabel = labels[idx];
                        int iz = idx / wh, irem = idx % wh, iy = irem / w, ix = irem % w;

                        // SZYBKA ŚCIEŻKA (2026-11-09) dla woksela, którego WSZYSCY sąsiedzi leżą w wolumenie
                        // (praktycznie każdy — skan ma margines powietrza): bez sprawdzania granic przy
                        // każdym z 26 sąsiadów i bez przeliczania (x,y,z) → indeks. Ta sama kolejność
                        // sąsiadów i te same warunki co w ścieżce ogólnej niżej, więc wynik jest identyczny.
                        if (ix > 0 && ix < w - 1 && iy > 0 && iy < h - 1 && iz > 0 && iz < d - 1)
                        {
                            for (int dir = 0; dir < neighborCount; dir++)
                            {
                                int nIdx = idx + dz[dir] * wh + dy[dir] * w + dx[dir];
                                if (useMaskFilter && originalThresholdMask[nIdx] != 255) continue;
                                int newDist = math.min((int)ushort.MaxValue, b + costs[dir]);
                                if (newDist <= maxDist && newDist < dist[nIdx])
                                {
                                    labels[nIdx] = currentLabel;
                                    dist[nIdx] = (ushort)newDist;
                                    Push(nIdx, newDist);
                                }
                            }
                            slot = arenaNextLocal[slot];
                            continue;
                        }

                        for (int dir = 0; dir < neighborCount; dir++)
                        {
                            int nx = ix + dx[dir];
                            int ny = iy + dy[dir];
                            int nz = iz + dz[dir];

                            if (nx >= 0 && nx < w && ny >= 0 && ny < h && nz >= 0 && nz < d)
                            {
                                int nIdx = nz * wh + ny * w + nx;
                                if (!useMaskFilter || originalThresholdMask[nIdx] == 255)
                                {
                                    int newDist = math.min((int)ushort.MaxValue, b + costs[dir]);
                                    if (newDist <= maxDist && newDist < dist[nIdx])
                                    {
                                        labels[nIdx] = currentLabel;
                                        dist[nIdx] = (ushort)newDist;
                                        Push(nIdx, newDist);
                                    }
                                }
                            }
                        }
                    }
                    slot = arenaNextLocal[slot];
                }
            }
        }
    }

    // =====================================================================================
    // Joby dodane przy optymalizacji Pickera / Remove Island (2026-11-04). Zastępują zwykłe pętle
    // `for` po całym wolumenie (~180 mln wokseli), które szły jednym rdzeniem i bez Bursta — samo
    // progowanie w FindComponentContainingSeedAsync trwało tak ~1,4 s.
    // =====================================================================================

    /// <summary>
    /// Skrót (FNV-1a, 64 bit) jednego kawałka tablicy HU. Kawałki liczone równolegle, potem łączone
    /// w VolumeMorphology. Służy do wykrycia, czy dane wejściowe zmieniły się od ostatniego kliknięcia —
    /// bez śledzenia wszystkich miejsc w kodzie, które modyfikują wolumen albo maskę własności.
    /// </summary>
    [BurstCompile]
    public struct HashShortChunksJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<short> data;
        public int len;
        public int chunkSize;
        [WriteOnly] public NativeArray<ulong> hashes;

        public void Execute(int c)
        {
            int start = c * chunkSize;
            int end = math.min(start + chunkSize, len);
            ulong h = 14695981039346656037UL ^ (ulong)c;
            for (int i = start; i < end; i++) { h ^= (ushort)data[i]; h *= 1099511628211UL; }
            hashes[c] = h;
        }
    }

    /// <summary>Jak HashShortChunksJob, dla maski bajtowej (pieceOwnerMask).</summary>
    [BurstCompile]
    public struct HashByteChunksJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> data;
        public int len;
        public int chunkSize;
        [WriteOnly] public NativeArray<ulong> hashes;

        public void Execute(int c)
        {
            int start = c * chunkSize;
            int end = math.min(start + chunkSize, len);
            ulong h = 14695981039346656037UL ^ (ulong)c;
            for (int i = start; i < end; i++) { h ^= data[i]; h *= 1099511628211UL; }
            hashes[c] = h;
        }
    }

    /// <summary>
    /// Klasyfikacja każdego woksela po erozji + CCL + odtworzeniu (FindComponentContainingSeedAsync):
    /// 0 = brak materiału, 1 = główna struktura (woksel PRZETRWAŁ erozję — rdzeń), 2 = główna struktura
    /// (woksel zjedzony przez erozję, przypisany dopiero przy odtwarzaniu), 3 = wszystko inne.
    /// Wynik nie zależy od klikniętego punktu, więc można go zapamiętać i użyć przy kolejnych kliknięciach.
    /// </summary>
    [BurstCompile]
    public struct ClassifySeedRegionsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> presence;
        [ReadOnly] public NativeArray<byte> core;
        [ReadOnly] public NativeArray<int> labels;
        public int largestLabel;
        [WriteOnly] public NativeArray<byte> outClass;

        public void Execute(int i)
        {
            if (presence[i] == 0) { outClass[i] = 0; return; }
            if (labels[i] == largestLabel) outClass[i] = core[i] != 0 ? (byte)1 : (byte)2;
            else outClass[i] = 3;
        }
    }

    /// <summary>output[i] = 255, gdy input[i] == value, inaczej 0.</summary>
    [BurstCompile]
    public struct ByteEqualsMaskJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> input;
        public byte value;
        [WriteOnly] public NativeArray<byte> output;
        public void Execute(int i) => output[i] = input[i] == value ? (byte)255 : (byte)0;
    }

    /// <summary>output[i] = 255, gdy labels[i] == label, inaczej 0.</summary>
    [BurstCompile]
    public struct SelectLabelJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> labels;
        public int label;
        [WriteOnly] public NativeArray<byte> output;
        public void Execute(int i) => output[i] = labels[i] == label ? (byte)255 : (byte)0;
    }

    [BurstCompile]
    public struct CopyByteJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> input;
        [WriteOnly] public NativeArray<byte> output;
        public void Execute(int i) => output[i] = input[i];
    }

    /// <summary>Resztki po odtworzeniu (GenerateMaskAsync): materiał bez żadnej etykiety.</summary>
    [BurstCompile]
    public struct ResidueMaskJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> presence;
        [ReadOnly] public NativeArray<int> labels;
        [WriteOnly] public NativeArray<byte> output;
        public void Execute(int i) => output[i] = (presence[i] == 255 && labels[i] == 0) ? (byte)255 : (byte)0;
    }

    /// <summary>Etykiety int → bajt (0..255) do tekstury maski (GenerateMaskAsync).</summary>
    [BurstCompile]
    public struct LabelsToBytesJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> labels;
        [WriteOnly] public NativeArray<byte> output;
        public void Execute(int i) => output[i] = (byte)math.clamp(labels[i], 0, 255);
    }

    /// <summary>
    /// Wpisuje doraźną etykietę akcesorium do maskLabels (LoadDicomData.PickAccessoryIslandAt) i liczy
    /// zaznaczone woksele. Dotąd była to pętla po całym wolumenie NA WĄTKU GŁÓWNYM — obraz stawał na
    /// czas jej trwania. Jednowątkowy IJob, bo liczy sumę; z Burstem to ułamek sekundy, i to w tle.
    /// </summary>
    [BurstCompile]
    public struct ApplyPreviewLabelJob : IJob
    {
        [ReadOnly] public NativeArray<byte> selection;
        public NativeArray<byte> maskLabels;
        public byte previewLabel;
        [WriteOnly] public NativeArray<int> count; // długość 1

        public void Execute()
        {
            int n = 0;
            int len = maskLabels.Length;
            for (int i = 0; i < len; i++)
            {
                if (selection[i] == 255) { maskLabels[i] = previewLabel; n++; }
                else if (maskLabels[i] == previewLabel) maskLabels[i] = 0;
            }
            count[0] = n;
        }
    }
}
