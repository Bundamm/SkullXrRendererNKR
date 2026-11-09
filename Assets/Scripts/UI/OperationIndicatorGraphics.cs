using SkullXrRendererNKR.App;
using UnityEngine;
using UnityEngine.UI;

namespace SkullXrRendererNKR.UI
{
    /// <summary>
    /// Wspólny wygląd i zachowanie pierścienia postępu — ten sam na monitorze (OperatorPanelUI) i
    /// w goglach (OperationIndicatorXR), żeby obie warstwy wyglądały i liczyły dokładnie tak samo.
    /// </summary>
    public static class OperationIndicatorGraphics
    {
        public static readonly Color RingColor = new Color(0.24f, 0.52f, 0.85f, 1f);
        public static readonly Color TrackColor = new Color(1f, 1f, 1f, 0.18f);

        private static Sprite s_ring;

        /// <summary>
        /// Pierścień generowany w kodzie (wygładzone krawędzie), żeby nie dokładać do projektu
        /// osobnego pliku graficznego. Jeden na całą aplikację.
        /// </summary>
        public static Sprite RingSprite
        {
            get
            {
                if (s_ring != null) return s_ring;

                const int size = 128;
                const float outer = size * 0.5f - 1f;
                const float thickness = 14f;
                var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
                {
                    name = "OperationRing",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.DontSave
                };

                var pixels = new Color32[size * size];
                float c = (size - 1) * 0.5f;
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c));
                        // Krycie 1 wewnątrz pierścienia, liniowe wygaszenie na 1 px przy obu krawędziach.
                        float a = Mathf.Clamp01(outer - d + 0.5f) * Mathf.Clamp01(d - (outer - thickness) + 0.5f);
                        pixels[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                    }
                }
                tex.SetPixels32(pixels);
                tex.Apply(false, true);

                s_ring = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
                s_ring.name = "OperationRing";
                s_ring.hideFlags = HideFlags.DontSave;
                return s_ring;
            }
        }

        /// <summary>Tło pierścienia (pełny, przygaszony okrąg) i wypełnienie (część radialna od góry, zgodnie z zegarem).</summary>
        public static void SetupRing(Image track, Image fill)
        {
            track.sprite = RingSprite;
            track.color = TrackColor;
            track.raycastTarget = false;

            fill.sprite = RingSprite;
            fill.color = RingColor;
            fill.raycastTarget = false;
            fill.type = Image.Type.Filled;
            fill.fillMethod = Image.FillMethod.Radial360;
            fill.fillOrigin = (int)Image.Origin360.Top;
            fill.fillClockwise = true;
            fill.fillAmount = 0f;
        }

        /// <summary>
        /// Płynne dojście wyświetlanej wartości do postępu operacji. Skoki między etapami są
        /// wygładzane, a pierścień nigdy się nie cofa (z wyjątkiem startu nowej operacji).
        /// </summary>
        public static float Smooth(float shown, float deltaTime)
        {
            float target = LongOperation.Progress;
            if (target < shown) return shown;
            return Mathf.Lerp(shown, target, 1f - Mathf.Exp(-deltaTime * 8f));
        }
    }
}
