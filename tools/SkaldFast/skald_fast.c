/*
 * libskald_fast.so - ARM64 NEON software blitter & lighting accelerator for
 * SKALD: Against the Black Priory (PortMaster ARM64 port).
 *
 * Implements bit-exact native replacements for SKALD's hot CPU pixel loops
 * (DarknessControl.colorInTile, TextureData.applyOverlay/Underlay/Addative/
 * NightOverlay/compress/copyToTarget, and ImageOutlineDrawer.getOutline).
 *
 * SPDX-License-Identifier: MIT
 */

#include <stdint.h>
#include <stddef.h>
#include <string.h>

#if defined(__ARM_NEON) || defined(__aarch64__)
#include <arm_neon.h>
#define SKALD_NEON 1
#else
#define SKALD_NEON 0
#endif

#if defined(__GNUC__)
#define SKALD_EXPORT __attribute__((visibility("default")))
#else
#define SKALD_EXPORT
#endif

SKALD_EXPORT int skald_fast_version(void) {
    return 1;
}

/* ============================================================================
 * 1. DarknessControl.colorInTile (18x18 checkerboard-dithered tile darkening)
 * ============================================================================ */

static uint8_t g_scale_lut[257][256];
static uint8_t g_scale_lut_ready[257];

static inline const uint8_t *get_scale_lut(int idx) {
    if (idx < 0) idx = 0;
    else if (idx > 256) idx = 256;
    if (!g_scale_lut_ready[idx]) {
        float s = (float)idx * (1.0f / 256.0f);
        g_scale_lut[idx][0] = 0;
        for (int c = 1; c < 256; c++) {
            float v = (float)c * s;
            if (v < 0.0f) v = 0.0f;
            else if (v > 255.0f) v = 255.0f;
            g_scale_lut[idx][c] = (uint8_t)v;
        }
        g_scale_lut_ready[idx] = 1;
    }
    return g_scale_lut[idx];
}

/* Exact 18x18 dither mask derived from MapIllustrator/DarknessControl.colorInTile IL:
 *   j=0:      i in {0,2,4,6,8,10,12,14}
 *   j=1:      i in {1,3,5,7,9,11,13,15}
 *   j=2..15 even: i in {0, 2..15, 17}
 *   j=2..15 odd:  i in {1..16}
 *   j=16:     i in {3,5,7,9,11,13,15,17}
 *   j=17:     i in {2,4,6,8,10,12,14,16}
 */
static inline void darken_pixel(uint32_t *p, const uint8_t *rg, const uint8_t *bl) {
    uint32_t px = *p;
    uint32_t r = rg[px & 0xFFu];
    uint32_t g = rg[(px >> 8) & 0xFFu];
    uint32_t b = bl[(px >> 16) & 0xFFu];
    *p = (px & 0xFF000000u) | r | (g << 8) | (b << 16);
}

static const uint8_t kRow0[8]  = { 0, 2, 4, 6, 8, 10, 12, 14 };
static const uint8_t kRow1[8]  = { 1, 3, 5, 7, 9, 11, 13, 15 };
static const uint8_t kRow16[8] = { 3, 5, 7, 9, 11, 13, 15, 17 };
static const uint8_t kRow17[8] = { 2, 4, 6, 8, 10, 12, 14, 16 };

SKALD_EXPORT void skald_color_in_tile(uint32_t *dst, int dstLen, int dstW, int x, int y, float level) {
    if (!dst || dstLen <= 0 || dstW <= 0) return;

    float rScale = 0.1f + 0.9f * level;
    float bScale = 0.7f + 0.3f * level;
    int rIdx = (int)(rScale * 256.0f + 0.5f);
    int bIdx = (int)(bScale * 256.0f + 0.5f);
    const uint8_t *rg = get_scale_lut(rIdx);
    const uint8_t *bl = get_scale_lut(bIdx);

    int base = (y - 2) * dstW + (x - 2);
    if (base >= 0 && base + 17 * dstW + 17 < dstLen) {
        /* Fast interior path: zero per-pixel bounds checks, contiguous row order */
        uint32_t *row;

        row = dst + base;
        for (int k = 0; k < 8; k++) darken_pixel(row + kRow0[k], rg, bl);

        row = dst + base + dstW;
        for (int k = 0; k < 8; k++) darken_pixel(row + kRow1[k], rg, bl);

        for (int j = 2; j <= 15; j++) {
            row = dst + base + j * dstW;
            if ((j & 1) == 0) {
                darken_pixel(row, rg, bl);
                for (int i = 2; i <= 15; i++) darken_pixel(row + i, rg, bl);
                darken_pixel(row + 17, rg, bl);
            } else {
                for (int i = 1; i <= 16; i++) darken_pixel(row + i, rg, bl);
            }
        }

        row = dst + base + 16 * dstW;
        for (int k = 0; k < 8; k++) darken_pixel(row + kRow16[k], rg, bl);

        row = dst + base + 17 * dstW;
        for (int k = 0; k < 8; k++) darken_pixel(row + kRow17[k], rg, bl);
        return;
    }

    /* Edge tile fallback with exact bounds checking matching original loop */
    for (int i = 0; i < 18; i++) {
        int iEven = ((i & 1) == 0);
        int idx = base + i;
        for (int j = 0; j < 18; j++, idx += dstW) {
            int jEven = ((j & 1) == 0);
            if ((!iEven && j == 0) || (iEven && j == 1) || (iEven && j == 16) || (!iEven && j == 17) ||
                (!jEven && i == 0) || (jEven && i == 1) || (jEven && i == 16) || (!jEven && i == 17))
                continue;
            if (idx >= dstLen) return;
            if (idx < 0) continue;
            darken_pixel(dst + idx, rg, bl);
        }
    }
}

/* ============================================================================
 * 2. NEON / scalar row helpers
 * ============================================================================ */

static inline void overlay_span_uncompressed(const uint32_t *src, uint32_t *dst, int n) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t m = vtstq_u32(s, alphaMask);
        vst1q_u32(dst + i, vbslq_u32(m, s, d));
    }
#endif
    for (; i < n; i++) {
        uint32_t s = src[i];
        if (s & 0xFF000000u) dst[i] = s;
    }
}

static inline void overlay_span_tint(const uint32_t *src, uint32_t *dst, int n, uint32_t tint) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t tVec = vdupq_n_u32(tint);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t m = vtstq_u32(s, alphaMask);
        vst1q_u32(dst + i, vbslq_u32(m, tVec, d));
    }
#endif
    for (; i < n; i++) {
        if (src[i] & 0xFF000000u) dst[i] = tint;
    }
}

static inline void fill_u32(uint32_t *dst, int n, uint32_t val) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t v = vdupq_n_u32(val);
    for (; i + 4 <= n; i += 4) vst1q_u32(dst + i, v);
#endif
    for (; i < n; i++) dst[i] = val;
}

static inline void underlay_span_opaque_src(const uint32_t *src, uint32_t *dst, int n) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t zero = vdupq_n_u32(0);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t dstTrans = vceqq_u32(vandq_u32(d, alphaMask), zero);
        vst1q_u32(dst + i, vbslq_u32(dstTrans, s, d));
    }
#endif
    for (; i < n; i++) {
        if ((dst[i] & 0xFF000000u) == 0) dst[i] = src[i];
    }
}

static inline void underlay_span_opaque_src_tint(uint32_t *dst, int n, uint32_t tint) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t zero = vdupq_n_u32(0);
    uint32x4_t tVec = vdupq_n_u32(tint);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t dstTrans = vceqq_u32(vandq_u32(d, alphaMask), zero);
        vst1q_u32(dst + i, vbslq_u32(dstTrans, tVec, d));
    }
#endif
    for (; i < n; i++) {
        if ((dst[i] & 0xFF000000u) == 0) dst[i] = tint;
    }
}

static inline void underlay_span_uncompressed(const uint32_t *src, uint32_t *dst, int n, int useTint, uint32_t tint) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t zero = vdupq_n_u32(0);
    uint32x4_t tVec = vdupq_n_u32(tint);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t srcOp = vtstq_u32(s, alphaMask);
        uint32x4_t dstTr = vceqq_u32(vandq_u32(d, alphaMask), zero);
        uint32x4_t m = vandq_u32(srcOp, dstTr);
        vst1q_u32(dst + i, vbslq_u32(m, useTint ? tVec : s, d));
    }
#endif
    for (; i < n; i++) {
        if ((src[i] & 0xFF000000u) != 0 && (dst[i] & 0xFF000000u) == 0)
            dst[i] = useTint ? tint : src[i];
    }
}

static inline void night_span_opaque_src(const uint32_t *src, uint32_t *dst, int n) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t rgbMask = vdupq_n_u32(0x00FFFFFFu);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t m = vandq_u32(vtstq_u32(d, alphaMask), vtstq_u32(d, rgbMask));
        vst1q_u32(dst + i, vbslq_u32(m, s, d));
    }
#endif
    for (; i < n; i++) {
        uint32_t d = dst[i];
        if ((d & 0xFF000000u) != 0 && (d & 0x00FFFFFFu) != 0) dst[i] = src[i];
    }
}

static inline void night_span_uncompressed(const uint32_t *src, uint32_t *dst, int n) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t rgbMask = vdupq_n_u32(0x00FFFFFFu);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t m = vandq_u32(vtstq_u32(s, alphaMask),
                                 vandq_u32(vtstq_u32(d, alphaMask), vtstq_u32(d, rgbMask)));
        vst1q_u32(dst + i, vbslq_u32(m, s, d));
    }
#endif
    for (; i < n; i++) {
        uint32_t s = src[i];
        uint32_t d = dst[i];
        if ((s & 0xFF000000u) != 0 && (d & 0xFF000000u) != 0 && (d & 0x00FFFFFFu) != 0)
            dst[i] = s;
    }
}

static inline void additive_span_opaque_src(const uint32_t *src, uint32_t *dst, int n) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t rgbMask = vdupq_n_u32(0x00FFFFFFu);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t m = vandq_u32(vtstq_u32(d, alphaMask), vtstq_u32(d, rgbMask));
        uint32x4_t sRgb = vandq_u32(s, rgbMask);
        uint32x4_t added = vreinterpretq_u32_u8(vqaddq_u8(vreinterpretq_u8_u32(d), vreinterpretq_u8_u32(sRgb)));
        vst1q_u32(dst + i, vbslq_u32(m, added, d));
    }
#endif
    for (; i < n; i++) {
        uint32_t d = dst[i];
        if ((d & 0xFF000000u) != 0 && (d & 0x00FFFFFFu) != 0) {
            uint32_t s = src[i];
            uint32_t r = (d & 0xFFu) + (s & 0xFFu); if (r > 255u) r = 255u;
            uint32_t g = ((d >> 8) & 0xFFu) + ((s >> 8) & 0xFFu); if (g > 255u) g = 255u;
            uint32_t b = ((d >> 16) & 0xFFu) + ((s >> 16) & 0xFFu); if (b > 255u) b = 255u;
            dst[i] = (d & 0xFF000000u) | r | (g << 8) | (b << 16);
        }
    }
}

static inline void additive_span_uncompressed(const uint32_t *src, uint32_t *dst, int n) {
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    uint32x4_t rgbMask = vdupq_n_u32(0x00FFFFFFu);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t d = vld1q_u32(dst + i);
        uint32x4_t m = vandq_u32(vtstq_u32(s, alphaMask),
                                 vandq_u32(vtstq_u32(d, alphaMask), vtstq_u32(d, rgbMask)));
        uint32x4_t sRgb = vandq_u32(s, rgbMask);
        uint32x4_t added = vreinterpretq_u32_u8(vqaddq_u8(vreinterpretq_u8_u32(d), vreinterpretq_u8_u32(sRgb)));
        vst1q_u32(dst + i, vbslq_u32(m, added, d));
    }
#endif
    for (; i < n; i++) {
        uint32_t s = src[i];
        uint32_t d = dst[i];
        if ((s & 0xFF000000u) != 0 && (d & 0xFF000000u) != 0 && (d & 0x00FFFFFFu) != 0) {
            uint32_t r = (d & 0xFFu) + (s & 0xFFu); if (r > 255u) r = 255u;
            uint32_t g = ((d >> 8) & 0xFFu) + ((s >> 8) & 0xFFu); if (g > 255u) g = 255u;
            uint32_t b = ((d >> 16) & 0xFFu) + ((s >> 16) & 0xFFu); if (b > 255u) b = 255u;
            dst[i] = (d & 0xFF000000u) | r | (g << 8) | (b << 16);
        }
    }
}

/* ============================================================================
 * 3. TextureData.applyOverlay(TextureData target)
 * ============================================================================ */

SKALD_EXPORT void skald_apply_overlay_full(
    const uint32_t *src, int srcLen,
    const int32_t *comp, int compLen,
    uint32_t *dst, int dstLen)
{
    if (!src || !dst || srcLen <= 0 || dstLen <= 0) return;
    if (comp) {
        int limit = srcLen < dstLen ? srcLen : dstLen;
        for (int k = 0; k + 1 < compLen; k += 2) {
            int s = comp[k];
            int e = comp[k + 1];
            if (s < 0) s = 0;
            if (s >= limit) return;
            int stop = 0;
            if (e > limit) { e = limit; stop = 1; }
            if (e > s) memcpy(dst + s, src + s, (size_t)(e - s) * 4u);
            if (stop) return;
        }
        return;
    }
    int n = srcLen < dstLen ? srcLen : dstLen;
    overlay_span_uncompressed(src, dst, n);
}

/* ============================================================================
 * 4. TextureData.applyOverlay(int x, int y, TextureData target)
 * ============================================================================ */

SKALD_EXPORT void skald_apply_overlay_xy(
    const uint32_t *src, int srcW, int srcH, int srcLen,
    const int32_t *comp, int compLen,
    uint32_t overlayColor,
    int x, int y,
    uint32_t *dst, int dstW, int dstH, int dstLen)
{
    if (!src || !dst || srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
    if (x >= dstW || y >= dstH || x + srcW <= 0 || y + srcH <= 0) return;

    int sx0 = x < 0 ? -x : 0;
    int sx1 = x + srcW > dstW ? dstW - x : srcW;
    int sy0 = y < 0 ? -y : 0;
    int sy1 = y + srcH > dstH ? dstH - y : srcH;
    if (sx0 >= sx1 || sy0 >= sy1) return;

    int maxSrcH = srcLen / srcW;
    if (sy1 > maxSrcH) sy1 = maxSrcH;
    while (sy1 > sy0 && (y + sy1 - 1) * dstW + (x + sx1 - 1) >= dstLen) sy1--;
    if (sy0 >= sy1) return;

    int useTint = ((overlayColor & 0xFF000000u) != 0);

    if (comp) {
        int minIdx = sy0 * srcW;
        int maxIdx = sy1 * srcW;
        if (maxIdx > srcLen) maxIdx = srcLen;
        for (int k = 0; k + 1 < compLen; k += 2) {
            int s = comp[k];
            int e = comp[k + 1];
            if (e <= minIdx) continue;
            if (s >= maxIdx) break;
            if (s < minIdx) s = minIdx;
            if (e > maxIdx) e = maxIdx;
            int sy = s / srcW;
            int sx = s - sy * srcW;
            while (s < e) {
                int rowRem = srcW - sx;
                int runRem = e - s;
                int span = rowRem < runRem ? rowRem : runRem;
                int c0 = sx > sx0 ? sx : sx0;
                int c1 = (sx + span) < sx1 ? (sx + span) : sx1;
                if (c0 < c1) {
                    int len = c1 - c0;
                    uint32_t *dp = dst + (y + sy) * dstW + (x + c0);
                    if (useTint) fill_u32(dp, len, overlayColor);
                    else memcpy(dp, src + s + (c0 - sx), (size_t)len * 4u);
                }
                s += span;
                sx = 0;
                sy++;
            }
        }
        return;
    }

    int rowW = sx1 - sx0;
    for (int sy = sy0; sy < sy1; sy++) {
        const uint32_t *sp = src + sy * srcW + sx0;
        uint32_t *dp = dst + (y + sy) * dstW + (x + sx0);
        if (useTint) overlay_span_tint(sp, dp, rowW, overlayColor);
        else overlay_span_uncompressed(sp, dp, rowW);
    }
}

/* ============================================================================
 * 5. TextureData.applyUnderlay (both overloads)
 * ============================================================================ */

SKALD_EXPORT void skald_apply_underlay_full(
    const uint32_t *src, int srcLen,
    const int32_t *comp, int compLen,
    uint32_t *dst, int dstLen)
{
    if (!src || !dst || srcLen <= 0 || dstLen <= 0) return;
    int limit = srcLen < dstLen ? srcLen : dstLen;
    if (comp) {
        for (int k = 0; k + 1 < compLen; k += 2) {
            int s = comp[k];
            int e = comp[k + 1];
            if (s < 0) s = 0;
            if (s >= limit) return;
            int stop = 0;
            if (e > limit) { e = limit; stop = 1; }
            if (e > s) underlay_span_opaque_src(src + s, dst + s, e - s);
            if (stop) return;
        }
        return;
    }
    underlay_span_uncompressed(src, dst, limit, 0, 0);
}

SKALD_EXPORT void skald_apply_underlay_xy(
    const uint32_t *src, int srcW, int srcH, int srcLen,
    const int32_t *comp, int compLen,
    uint32_t overlayColor,
    int x, int y,
    uint32_t *dst, int dstW, int dstH, int dstLen)
{
    if (!src || !dst || srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
    if (x >= dstW || y >= dstH || x + srcW <= 0 || y + srcH <= 0) return;

    int sx0 = x < 0 ? -x : 0;
    int sx1 = x + srcW > dstW ? dstW - x : srcW;
    int sy0 = y < 0 ? -y : 0;
    int sy1 = y + srcH > dstH ? dstH - y : srcH;
    int maxSrcH = srcLen / srcW;
    if (sy1 > maxSrcH) sy1 = maxSrcH;
    while (sy1 > sy0 && (y + sy1 - 1) * dstW + (x + sx1 - 1) >= dstLen) sy1--;
    if (sx0 >= sx1 || sy0 >= sy1) return;

    int useTint = ((overlayColor & 0xFF000000u) != 0);

    if (comp) {
        int minIdx = sy0 * srcW;
        int maxIdx = sy1 * srcW;
        if (maxIdx > srcLen) maxIdx = srcLen;
        for (int k = 0; k + 1 < compLen; k += 2) {
            int s = comp[k];
            int e = comp[k + 1];
            if (e <= minIdx) continue;
            if (s >= maxIdx) break;
            if (s < minIdx) s = minIdx;
            if (e > maxIdx) e = maxIdx;
            int sy = s / srcW;
            int sx = s - sy * srcW;
            while (s < e) {
                int rowRem = srcW - sx;
                int runRem = e - s;
                int span = rowRem < runRem ? rowRem : runRem;
                int c0 = sx > sx0 ? sx : sx0;
                int c1 = (sx + span) < sx1 ? (sx + span) : sx1;
                if (c0 < c1) {
                    int len = c1 - c0;
                    uint32_t *dp = dst + (y + sy) * dstW + (x + c0);
                    if (useTint) underlay_span_opaque_src_tint(dp, len, overlayColor);
                    else underlay_span_opaque_src(src + s + (c0 - sx), dp, len);
                }
                s += span;
                sx = 0;
                sy++;
            }
        }
        return;
    }

    int rowW = sx1 - sx0;
    for (int sy = sy0; sy < sy1; sy++) {
        underlay_span_uncompressed(src + sy * srcW + sx0, dst + (y + sy) * dstW + (x + sx0), rowW, useTint, overlayColor);
    }
}

/* ============================================================================
 * 6. TextureData.applyNightOverlay(TextureData target)
 * ============================================================================ */

SKALD_EXPORT void skald_apply_night_overlay(
    const uint32_t *src, int srcLen,
    const int32_t *comp, int compLen,
    uint32_t *dst, int dstLen)
{
    if (!src || !dst || srcLen <= 0 || dstLen <= 0) return;
    int limit = srcLen < dstLen ? srcLen : dstLen;
    if (comp) {
        for (int k = 0; k + 1 < compLen; k += 2) {
            int s = comp[k];
            int e = comp[k + 1];
            if (s < 0) s = 0;
            if (s >= limit) return;
            int stop = 0;
            if (e > limit) { e = limit; stop = 1; }
            if (e > s) night_span_opaque_src(src + s, dst + s, e - s);
            if (stop) return;
        }
        return;
    }
    night_span_uncompressed(src, dst, limit);
}

/* ============================================================================
 * 7. TextureData.applyOverlayAddative(int x, int y, TextureData target)
 * ============================================================================ */

SKALD_EXPORT void skald_apply_overlay_additive_xy(
    const uint32_t *src, int srcW, int srcH, int srcLen,
    const int32_t *comp, int compLen,
    int x, int y,
    uint32_t *dst, int dstW, int dstH, int dstLen)
{
    if (!src || !dst || srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
    if (x >= dstW || y >= dstH || x + srcW <= 0 || y + srcH <= 0) return;

    int sx0 = x < 0 ? -x : 0;
    int sx1 = x + srcW > dstW ? dstW - x : srcW;
    int sy0 = y < 0 ? -y : 0;
    int sy1 = y + srcH > dstH ? dstH - y : srcH;
    int maxSrcH = srcLen / srcW;
    if (sy1 > maxSrcH) sy1 = maxSrcH;
    while (sy1 > sy0 && (y + sy1 - 1) * dstW + (x + sx1 - 1) >= dstLen) sy1--;
    if (sx0 >= sx1 || sy0 >= sy1) return;

    if (comp) {
        int minIdx = sy0 * srcW;
        int maxIdx = sy1 * srcW;
        if (maxIdx > srcLen) maxIdx = srcLen;
        for (int k = 0; k + 1 < compLen; k += 2) {
            int s = comp[k];
            int e = comp[k + 1];
            if (e <= minIdx) continue;
            if (s >= maxIdx) break;
            if (s < minIdx) s = minIdx;
            if (e > maxIdx) e = maxIdx;
            int sy = s / srcW;
            int sx = s - sy * srcW;
            while (s < e) {
                int rowRem = srcW - sx;
                int runRem = e - s;
                int span = rowRem < runRem ? rowRem : runRem;
                int c0 = sx > sx0 ? sx : sx0;
                int c1 = (sx + span) < sx1 ? (sx + span) : sx1;
                if (c0 < c1) {
                    additive_span_opaque_src(src + s + (c0 - sx), dst + (y + sy) * dstW + (x + c0), c1 - c0);
                }
                s += span;
                sx = 0;
                sy++;
            }
        }
        return;
    }

    int rowW = sx1 - sx0;
    for (int sy = sy0; sy < sy1; sy++) {
        additive_span_uncompressed(src + sy * srcW + sx0, dst + (y + sy) * dstW + (x + sx0), rowW);
    }
}

/* ============================================================================
 * 8. TextureData.copyToTarget single-pass opaque copy
 * ============================================================================ */

SKALD_EXPORT void skald_copy_opaque(
    const uint32_t *src, int srcLen,
    const int32_t *comp, int compLen,
    uint32_t *dst, int dstLen)
{
    if (!dst || dstLen <= 0) return;
    if (!src || srcLen <= 0) {
        memset(dst, 0, (size_t)dstLen * 4u);
        return;
    }
    if (comp) {
        memset(dst, 0, (size_t)dstLen * 4u);
        int limit = srcLen < dstLen ? srcLen : dstLen;
        for (int k = 0; k + 1 < compLen; k += 2) {
            int s = comp[k];
            int e = comp[k + 1];
            if (s < 0) s = 0;
            if (s >= limit) return;
            int stop = 0;
            if (e > limit) { e = limit; stop = 1; }
            if (e > s) memcpy(dst + s, src + s, (size_t)(e - s) * 4u);
            if (stop) return;
        }
        return;
    }
    int n = srcLen < dstLen ? srcLen : dstLen;
    int i = 0;
#if SKALD_NEON
    uint32x4_t alphaMask = vdupq_n_u32(0xFF000000u);
    for (; i + 4 <= n; i += 4) {
        uint32x4_t s = vld1q_u32(src + i);
        uint32x4_t m = vtstq_u32(s, alphaMask);
        vst1q_u32(dst + i, vandq_u32(s, m));
    }
#endif
    for (; i < n; i++) {
        uint32_t s = src[i];
        dst[i] = (s & 0xFF000000u) ? s : 0u;
    }
    if (dstLen > n) {
        memset(dst + n, 0, (size_t)(dstLen - n) * 4u);
    }
}

/* ============================================================================
 * 9. TextureData.compress (build [start, end) opaque RLE offset pairs)
 * ============================================================================ */

SKALD_EXPORT int skald_compress(const uint32_t *src, int srcLen, int32_t *outRuns, int outCap) {
    if (!src || srcLen <= 0 || !outRuns || outCap < 2) return 0;
    int count = 0;
    int i = 0;
    while (i < srcLen) {
        /* Skip transparent pixels (fast 4-pixel skip) */
        while (i + 4 <= srcLen &&
               ((src[i] | src[i + 1] | src[i + 2] | src[i + 3]) & 0xFF000000u) == 0) {
            i += 4;
        }
        while (i < srcLen && (src[i] & 0xFF000000u) == 0) i++;
        if (i >= srcLen) break;

        int start = i;
        while (i + 4 <= srcLen &&
               ((src[i] & src[i + 1] & src[i + 2] & src[i + 3]) & 0xFF000000u) != 0) {
            i += 4;
        }
        while (i < srcLen && (src[i] & 0xFF000000u) != 0) i++;

        if (count + 2 <= outCap) {
            outRuns[count] = start;
            outRuns[count + 1] = i;
            count += 2;
        } else {
            return -1; /* caller must grow buffer */
        }
    }
    return count;
}

/* ============================================================================
 * 10. ImageOutlineDrawer.getOutline (1-pass 4-neighbor outline directly from src)
 * ============================================================================ */

SKALD_EXPORT void skald_make_outline(
    const uint32_t *src, int srcW, int srcH, int srcLen,
    uint32_t outlineColor,
    uint32_t *dst, int dstLen)
{
    if (!src || !dst || srcW <= 0 || srcH <= 0) return;
    int dstW = srcW + 2;
    int dstH = srcH + 2;
    if (srcLen < srcW * srcH || dstLen < dstW * dstH) return;
    memset(dst, 0, (size_t)(dstW * dstH) * 4u);

    for (int sy = 0; sy < srcH; sy++) {
        const uint32_t *sRow = src + sy * srcW;
        uint32_t *dAbove = dst + sy * dstW + 1;
        uint32_t *dCur   = dst + (sy + 1) * dstW + 1;
        uint32_t *dBelow = dst + (sy + 2) * dstW + 1;
        for (int sx = 0; sx < srcW; sx++) {
            if ((sRow[sx] & 0xFF000000u) == 0) continue;
            /* Mark 4 neighbors in dst if that neighbor is transparent in src */
            if (sy == 0 || (src[(sy - 1) * srcW + sx] & 0xFF000000u) == 0)
                dAbove[sx] = outlineColor;
            if (sy == srcH - 1 || (src[(sy + 1) * srcW + sx] & 0xFF000000u) == 0)
                dBelow[sx] = outlineColor;
            if (sx == 0 || (sRow[sx - 1] & 0xFF000000u) == 0)
                dCur[sx - 1] = outlineColor;
            if (sx == srcW - 1 || (sRow[sx + 1] & 0xFF000000u) == 0)
                dCur[sx + 1] = outlineColor;
        }
    }
}
