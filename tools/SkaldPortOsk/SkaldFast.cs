using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace SkaldPort
{
    /// <summary>
    /// Fast native ARM64 NEON software blitter and rendering helpers for SKALD.
    /// Automatically falls back to unsafe managed pointer loops if libskald_fast.so
    /// is not available.
    /// </summary>
    public static unsafe class SkaldFast
    {
        private const string NativeLib = "skald_fast";

        private static readonly bool _useNative;
        private static int[] _compressScratch = new int[65536];

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int skald_fast_version();

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_color_in_tile(uint* dst, int dstLen, int dstW, int x, int y, float level);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_apply_overlay_full(uint* src, int srcLen, int* comp, int compLen, uint* dst, int dstLen);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_apply_overlay_xy(uint* src, int srcW, int srcH, int srcLen, int* comp, int compLen, uint overlayColor, int x, int y, uint* dst, int dstW, int dstH, int dstLen);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_apply_underlay_full(uint* src, int srcLen, int* comp, int compLen, uint* dst, int dstLen);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_apply_underlay_xy(uint* src, int srcW, int srcH, int srcLen, int* comp, int compLen, uint overlayColor, int x, int y, uint* dst, int dstW, int dstH, int dstLen);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_apply_night_overlay(uint* src, int srcLen, int* comp, int compLen, uint* dst, int dstLen);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_apply_overlay_additive_xy(uint* src, int srcW, int srcH, int srcLen, int* comp, int compLen, int x, int y, uint* dst, int dstW, int dstH, int dstLen);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_copy_opaque(uint* src, int srcLen, int* comp, int compLen, uint* dst, int dstLen);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int skald_compress(uint* src, int srcLen, int* outRuns, int outCap);

        [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void skald_make_outline(uint* src, int srcW, int srcH, int srcLen, uint outlineColor, uint* dst, int dstLen);

        static SkaldFast()
        {
            if (string.Equals(Environment.GetEnvironmentVariable("SKALD_FAST_NATIVE"), "0", StringComparison.Ordinal))
            {
                _useNative = false;
                Console.WriteLine("[SkaldFast] native blitter disabled via SKALD_FAST_NATIVE=0 (using managed fallback)");
                return;
            }
            try
            {
                int v = skald_fast_version();
                _useNative = (v > 0);
                Console.WriteLine("[SkaldFast] native ARM64 NEON blitter active (v" + v + ")");
            }
            catch (Exception ex)
            {
                _useNative = false;
                Console.WriteLine("[SkaldFast] native blitter unavailable (" + ex.GetType().Name + "), using managed fallback");
            }
        }

        private static uint PackColor(Color32 c)
        {
            return (uint)c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24);
        }

        public static Texture2D CreateOutputTexture2D()
        {
            // Disable mipmaps (mipChain=false): SKALD is 1:1 point-sampled pixel art
            // and previously rebuilt 9 CPU mip levels on every Texture2D.Apply().
            var tex = new Texture2D(480, 270, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Point;
            return tex;
        }

        public static void BakeTexture2D(Texture2D target, Color32[] colors)
        {
            if (target == null || colors == null)
                return;
            target.SetPixels32(colors);
            target.Apply(false, false);
        }

        public static void EnsureSprite(SpriteRenderer sr, Texture2D tex)
        {
            if (sr == null || tex == null)
                return;
            var cur = sr.sprite;
            if (cur != null && cur.texture == tex)
                return;
            if (cur != null)
                UnityEngine.Object.Destroy(cur);
            sr.sprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f,
                0u,
                SpriteMeshType.FullRect);
        }

        public static void ColorInTile(Color32[] dst, int dstW, int x, int y, float level)
        {
            if (dst == null || dst.Length == 0 || dstW <= 0)
                return;
            if (_useNative)
            {
                fixed (Color32* pDst = dst)
                {
                    skald_color_in_tile((uint*)pDst, dst.Length, dstW, x, y, level);
                }
                return;
            }
            ColorInTileManaged(dst, dstW, x, y, level);
        }

        public static void ApplyOverlayFull(Color32[] src, int[] comp, Color32[] dst)
        {
            if (src == null || dst == null || src.Length == 0 || dst.Length == 0)
                return;
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                fixed (int* pComp = comp)
                {
                    skald_apply_overlay_full((uint*)pSrc, src.Length, pComp, comp != null ? comp.Length : 0, (uint*)pDst, dst.Length);
                }
                return;
            }
            ApplyOverlayFullManaged(src, comp, dst);
        }

        public static void ApplyOverlayXY(Color32[] src, int srcW, int srcH, int[] comp, Color32 overlayColor, int x, int y, Color32[] dst, int dstW, int dstH)
        {
            if (src == null || dst == null || src.Length == 0 || dst.Length == 0)
                return;
            uint packed = PackColor(overlayColor);
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                fixed (int* pComp = comp)
                {
                    skald_apply_overlay_xy((uint*)pSrc, srcW, srcH, src.Length, pComp, comp != null ? comp.Length : 0, packed, x, y, (uint*)pDst, dstW, dstH, dst.Length);
                }
                return;
            }
            ApplyOverlayXYManaged(src, srcW, srcH, comp, packed, x, y, dst, dstW, dstH);
        }

        public static void ApplyUnderlayFull(Color32[] src, int[] comp, Color32[] dst)
        {
            if (src == null || dst == null || src.Length == 0 || dst.Length == 0)
                return;
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                fixed (int* pComp = comp)
                {
                    skald_apply_underlay_full((uint*)pSrc, src.Length, pComp, comp != null ? comp.Length : 0, (uint*)pDst, dst.Length);
                }
                return;
            }
            ApplyUnderlayFullManaged(src, comp, dst);
        }

        public static void ApplyUnderlayXY(Color32[] src, int srcW, int srcH, int[] comp, Color32 overlayColor, int x, int y, Color32[] dst, int dstW, int dstH)
        {
            if (src == null || dst == null || src.Length == 0 || dst.Length == 0)
                return;
            uint packed = PackColor(overlayColor);
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                fixed (int* pComp = comp)
                {
                    skald_apply_underlay_xy((uint*)pSrc, srcW, srcH, src.Length, pComp, comp != null ? comp.Length : 0, packed, x, y, (uint*)pDst, dstW, dstH, dst.Length);
                }
                return;
            }
            ApplyUnderlayXYManaged(src, srcW, srcH, comp, packed, x, y, dst, dstW, dstH);
        }

        public static void ApplyNightOverlay(Color32[] src, int[] comp, Color32[] dst)
        {
            if (src == null || dst == null || src.Length == 0 || dst.Length == 0)
                return;
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                fixed (int* pComp = comp)
                {
                    skald_apply_night_overlay((uint*)pSrc, src.Length, pComp, comp != null ? comp.Length : 0, (uint*)pDst, dst.Length);
                }
                return;
            }
            ApplyNightOverlayManaged(src, comp, dst);
        }

        public static void ApplyOverlayAdditiveXY(Color32[] src, int srcW, int srcH, int[] comp, int x, int y, Color32[] dst, int dstW, int dstH)
        {
            if (src == null || dst == null || src.Length == 0 || dst.Length == 0)
                return;
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                fixed (int* pComp = comp)
                {
                    skald_apply_overlay_additive_xy((uint*)pSrc, srcW, srcH, src.Length, pComp, comp != null ? comp.Length : 0, x, y, (uint*)pDst, dstW, dstH, dst.Length);
                }
                return;
            }
            ApplyOverlayAdditiveXYManaged(src, srcW, srcH, comp, x, y, dst, dstW, dstH);
        }

        public static void CopyOpaque(Color32[] src, int[] comp, Color32[] dst)
        {
            if (dst == null || dst.Length == 0)
                return;
            if (src == null || src.Length == 0)
            {
                Array.Clear(dst, 0, dst.Length);
                return;
            }
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                fixed (int* pComp = comp)
                {
                    skald_copy_opaque((uint*)pSrc, src.Length, pComp, comp != null ? comp.Length : 0, (uint*)pDst, dst.Length);
                }
                return;
            }
            Array.Clear(dst, 0, dst.Length);
            ApplyOverlayFullManaged(src, comp, dst);
        }

        public static int[] Compress(Color32[] src)
        {
            if (src == null || src.Length == 0)
                return new int[0];
            if (_useNative)
            {
                while (true)
                {
                    int n;
                    fixed (Color32* pSrc = src)
                    fixed (int* pOut = _compressScratch)
                    {
                        n = skald_compress((uint*)pSrc, src.Length, pOut, _compressScratch.Length);
                    }
                    if (n >= 0)
                    {
                        var res = new int[n];
                        if (n > 0)
                            Array.Copy(_compressScratch, 0, res, 0, n);
                        return res;
                    }
                    _compressScratch = new int[_compressScratch.Length * 2];
                }
            }
            return CompressManaged(src);
        }

        public static void MakeOutline(Color32[] src, int srcW, int srcH, Color32 outlineColor, Color32[] dst)
        {
            if (src == null || dst == null || srcW <= 0 || srcH <= 0)
                return;
            uint packed = PackColor(outlineColor);
            if (_useNative)
            {
                fixed (Color32* pSrc = src)
                fixed (Color32* pDst = dst)
                {
                    skald_make_outline((uint*)pSrc, srcW, srcH, src.Length, packed, (uint*)pDst, dst.Length);
                }
                return;
            }
            MakeOutlineManaged(src, srcW, srcH, packed, dst);
        }

        /* ======================== Managed unsafe fallbacks ======================== */

        private static readonly byte[][] _managedLut = new byte[257][];

        private static byte[] GetManagedLut(int idx)
        {
            if (idx < 0) idx = 0; else if (idx > 256) idx = 256;
            var t = _managedLut[idx];
            if (t == null)
            {
                t = new byte[256];
                float s = idx * (1.0f / 256.0f);
                for (int c = 1; c < 256; c++)
                {
                    float v = c * s;
                    if (v > 255f) v = 255f;
                    t[c] = (byte)v;
                }
                _managedLut[idx] = t;
            }
            return t;
        }

        private static void ColorInTileManaged(Color32[] dst, int dstW, int x, int y, float level)
        {
            int rIdx = (int)((0.1f + 0.9f * level) * 256.0f + 0.5f);
            int bIdx = (int)((0.7f + 0.3f * level) * 256.0f + 0.5f);
            byte[] rg = GetManagedLut(rIdx);
            byte[] bl = GetManagedLut(bIdx);
            int len = dst.Length;
            int baseIdx = (y - 2) * dstW + (x - 2);
            fixed (Color32* pDst0 = dst)
            fixed (byte* pRg = rg)
            fixed (byte* pBl = bl)
            {
                uint* pDst = (uint*)pDst0;
                for (int i = 0; i < 18; i++)
                {
                    bool iEven = (i & 1) == 0;
                    int idx = baseIdx + i;
                    for (int j = 0; j < 18; j++, idx += dstW)
                    {
                        bool jEven = (j & 1) == 0;
                        if ((!iEven && j == 0) || (iEven && j == 1) || (iEven && j == 16) || (!iEven && j == 17) ||
                            (!jEven && i == 0) || (jEven && i == 1) || (jEven && i == 16) || (!jEven && i == 17))
                            continue;
                        if (idx >= len) return;
                        if (idx < 0) continue;
                        uint px = pDst[idx];
                        pDst[idx] = (px & 0xFF000000u) | pRg[px & 0xFFu] | ((uint)pRg[(px >> 8) & 0xFFu] << 8) | ((uint)pBl[(px >> 16) & 0xFFu] << 16);
                    }
                }
            }
        }

        private static void ApplyOverlayFullManaged(Color32[] src, int[] comp, Color32[] dst)
        {
            int limit = src.Length < dst.Length ? src.Length : dst.Length;
            if (comp != null)
            {
                for (int k = 0; k + 1 < comp.Length; k += 2)
                {
                    int s = comp[k]; int e = comp[k + 1];
                    if (s < 0) s = 0;
                    if (s >= limit) return;
                    bool stop = e > limit;
                    if (stop) e = limit;
                    if (e > s) Array.Copy(src, s, dst, s, e - s);
                    if (stop) return;
                }
                return;
            }
            fixed (Color32* pS0 = src)
            fixed (Color32* pD0 = dst)
            {
                uint* pS = (uint*)pS0; uint* pD = (uint*)pD0;
                for (int i = 0; i < limit; i++)
                {
                    uint s = pS[i];
                    if ((s & 0xFF000000u) != 0) pD[i] = s;
                }
            }
        }

        private static void ApplyOverlayXYManaged(Color32[] src, int srcW, int srcH, int[] comp, uint tint, int x, int y, Color32[] dst, int dstW, int dstH)
        {
            if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
            int sx0 = x < 0 ? -x : 0;
            int sx1 = x + srcW > dstW ? dstW - x : srcW;
            int sy0 = y < 0 ? -y : 0;
            int sy1 = y + srcH > dstH ? dstH - y : srcH;
            int maxSrcH = src.Length / srcW;
            if (sy1 > maxSrcH) sy1 = maxSrcH;
            while (sy1 > sy0 && (y + sy1 - 1) * dstW + (x + sx1 - 1) >= dst.Length) sy1--;
            if (sx0 >= sx1 || sy0 >= sy1) return;
            bool useTint = (tint & 0xFF000000u) != 0;
            fixed (Color32* pS0 = src)
            fixed (Color32* pD0 = dst)
            {
                uint* pS = (uint*)pS0; uint* pD = (uint*)pD0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    uint* sr = pS + sy * srcW + sx0;
                    uint* dr = pD + (y + sy) * dstW + (x + sx0);
                    int n = sx1 - sx0;
                    for (int i = 0; i < n; i++)
                    {
                        uint s = sr[i];
                        if ((s & 0xFF000000u) != 0) dr[i] = useTint ? tint : s;
                    }
                }
            }
        }

        private static void ApplyUnderlayFullManaged(Color32[] src, int[] comp, Color32[] dst)
        {
            int limit = src.Length < dst.Length ? src.Length : dst.Length;
            fixed (Color32* pS0 = src)
            fixed (Color32* pD0 = dst)
            {
                uint* pS = (uint*)pS0; uint* pD = (uint*)pD0;
                for (int i = 0; i < limit; i++)
                {
                    uint s = pS[i];
                    if ((s & 0xFF000000u) != 0 && (pD[i] & 0xFF000000u) == 0) pD[i] = s;
                }
            }
        }

        private static void ApplyUnderlayXYManaged(Color32[] src, int srcW, int srcH, int[] comp, uint tint, int x, int y, Color32[] dst, int dstW, int dstH)
        {
            if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
            int sx0 = x < 0 ? -x : 0;
            int sx1 = x + srcW > dstW ? dstW - x : srcW;
            int sy0 = y < 0 ? -y : 0;
            int sy1 = y + srcH > dstH ? dstH - y : srcH;
            int maxSrcH = src.Length / srcW;
            if (sy1 > maxSrcH) sy1 = maxSrcH;
            while (sy1 > sy0 && (y + sy1 - 1) * dstW + (x + sx1 - 1) >= dst.Length) sy1--;
            if (sx0 >= sx1 || sy0 >= sy1) return;
            bool useTint = (tint & 0xFF000000u) != 0;
            fixed (Color32* pS0 = src)
            fixed (Color32* pD0 = dst)
            {
                uint* pS = (uint*)pS0; uint* pD = (uint*)pD0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    uint* sr = pS + sy * srcW + sx0;
                    uint* dr = pD + (y + sy) * dstW + (x + sx0);
                    int n = sx1 - sx0;
                    for (int i = 0; i < n; i++)
                    {
                        uint s = sr[i];
                        if ((s & 0xFF000000u) != 0 && (dr[i] & 0xFF000000u) == 0) dr[i] = useTint ? tint : s;
                    }
                }
            }
        }

        private static void ApplyNightOverlayManaged(Color32[] src, int[] comp, Color32[] dst)
        {
            int limit = src.Length < dst.Length ? src.Length : dst.Length;
            fixed (Color32* pS0 = src)
            fixed (Color32* pD0 = dst)
            {
                uint* pS = (uint*)pS0; uint* pD = (uint*)pD0;
                for (int i = 0; i < limit; i++)
                {
                    uint s = pS[i]; uint d = pD[i];
                    if ((s & 0xFF000000u) != 0 && (d & 0xFF000000u) != 0 && (d & 0x00FFFFFFu) != 0)
                        pD[i] = s;
                }
            }
        }

        private static void ApplyOverlayAdditiveXYManaged(Color32[] src, int srcW, int srcH, int[] comp, int x, int y, Color32[] dst, int dstW, int dstH)
        {
            if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
            int sx0 = x < 0 ? -x : 0;
            int sx1 = x + srcW > dstW ? dstW - x : srcW;
            int sy0 = y < 0 ? -y : 0;
            int sy1 = y + srcH > dstH ? dstH - y : srcH;
            int maxSrcH = src.Length / srcW;
            if (sy1 > maxSrcH) sy1 = maxSrcH;
            while (sy1 > sy0 && (y + sy1 - 1) * dstW + (x + sx1 - 1) >= dst.Length) sy1--;
            if (sx0 >= sx1 || sy0 >= sy1) return;
            fixed (Color32* pS0 = src)
            fixed (Color32* pD0 = dst)
            {
                uint* pS = (uint*)pS0; uint* pD = (uint*)pD0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    uint* sr = pS + sy * srcW + sx0;
                    uint* dr = pD + (y + sy) * dstW + (x + sx0);
                    int n = sx1 - sx0;
                    for (int i = 0; i < n; i++)
                    {
                        uint s = sr[i]; uint d = dr[i];
                        if ((s & 0xFF000000u) != 0 && (d & 0xFF000000u) != 0 && (d & 0x00FFFFFFu) != 0)
                        {
                            uint r = (d & 0xFFu) + (s & 0xFFu); if (r > 255u) r = 255u;
                            uint g = ((d >> 8) & 0xFFu) + ((s >> 8) & 0xFFu); if (g > 255u) g = 255u;
                            uint b = ((d >> 16) & 0xFFu) + ((s >> 16) & 0xFFu); if (b > 255u) b = 255u;
                            dr[i] = (d & 0xFF000000u) | r | (g << 8) | (b << 16);
                        }
                    }
                }
            }
        }

        private static int[] CompressManaged(Color32[] src)
        {
            int count = 0;
            int len = src.Length;
            fixed (Color32* pS0 = src)
            {
                uint* pS = (uint*)pS0;
                int i = 0;
                while (i < len)
                {
                    while (i < len && (pS[i] & 0xFF000000u) == 0) i++;
                    if (i >= len) break;
                    int s = i;
                    while (i < len && (pS[i] & 0xFF000000u) != 0) i++;
                    if (count + 2 > _compressScratch.Length)
                    {
                        var bigger = new int[_compressScratch.Length * 2];
                        Array.Copy(_compressScratch, 0, bigger, 0, count);
                        _compressScratch = bigger;
                    }
                    _compressScratch[count++] = s;
                    _compressScratch[count++] = i;
                }
            }
            var res = new int[count];
            if (count > 0) Array.Copy(_compressScratch, 0, res, 0, count);
            return res;
        }

        private static void MakeOutlineManaged(Color32[] src, int srcW, int srcH, uint outlineColor, Color32[] dst)
        {
            int dstW = srcW + 2;
            int dstH = srcH + 2;
            if (src.Length < srcW * srcH || dst.Length < dstW * dstH) return;
            Array.Clear(dst, 0, dstW * dstH);
            fixed (Color32* pS0 = src)
            fixed (Color32* pD0 = dst)
            {
                uint* pS = (uint*)pS0; uint* pD = (uint*)pD0;
                for (int sy = 0; sy < srcH; sy++)
                {
                    uint* sr = pS + sy * srcW;
                    uint* dA = pD + sy * dstW + 1;
                    uint* dC = pD + (sy + 1) * dstW + 1;
                    uint* dB = pD + (sy + 2) * dstW + 1;
                    for (int sx = 0; sx < srcW; sx++)
                    {
                        if ((sr[sx] & 0xFF000000u) == 0) continue;
                        if (sy == 0 || (pS[(sy - 1) * srcW + sx] & 0xFF000000u) == 0) dA[sx] = outlineColor;
                        if (sy == srcH - 1 || (pS[(sy + 1) * srcW + sx] & 0xFF000000u) == 0) dB[sx] = outlineColor;
                        if (sx == 0 || (sr[sx - 1] & 0xFF000000u) == 0) dC[sx - 1] = outlineColor;
                        if (sx == srcW - 1 || (sr[sx + 1] & 0xFF000000u) == 0) dC[sx + 1] = outlineColor;
                    }
                }
            }
        }
    }
}
