#ifndef BT_PALETTE_H
#define BT_PALETTE_H

#include <stddef.h>
#include <stdint.h>

typedef struct {
    double r;
    double g;
    double b;
} BTColor;

/*
 * Bounded, zero-allocation 512-bin RGBA color histogram extracting two visually
 * distinct dominant colors (primary + secondary) for Spotify-TV ambient blending.
 */
static inline void bt_art_palette(const uint8_t *pixels, size_t count, BTColor out[2]) {
    uint32_t n[512] = {0}, r[512] = {0}, g[512] = {0}, b[512] = {0};
    out[0] = (BTColor){0.12, 0.36, 0.44};
    out[1] = (BTColor){0.22, 0.18, 0.42};
    if (!pixels || count == 0 || count > 4096) return;

    for (size_t i = 0; i < count; i++) {
        const uint8_t *p = pixels + i * 4;
        if (p[3] < 192) continue;
        unsigned k = ((unsigned)(p[0] >> 5) << 6) | ((unsigned)(p[1] >> 5) << 3) | (unsigned)(p[2] >> 5);
        n[k]++;
        r[k] += p[0];
        g[k] += p[1];
        b[k] += p[2];
    }

    int first = -1, second = -1;
    double best = -1.0;
    for (int k = 0; k < 512; k++) {
        if (!n[k]) continue;
        double rr = (double)r[k] / n[k] / 255.0;
        double gg = (double)g[k] / n[k] / 255.0;
        double bb = (double)b[k] / n[k] / 255.0;
        double hi = rr > gg ? rr : gg;
        hi = hi > bb ? hi : bb;
        double lo = rr < gg ? rr : gg;
        lo = lo < bb ? lo : bb;
        double score = (double)n[k] * (0.18 + (hi - lo));
        if (hi < 0.08 || lo > 0.94) score *= 0.05;
        if (score > best) {
            best = score;
            first = k;
        }
    }
    if (first < 0) return;

    out[0] = (BTColor){
        (double)r[first] / n[first] / 255.0,
        (double)g[first] / n[first] / 255.0,
        (double)b[first] / n[first] / 255.0
    };

    best = -1.0;
    for (int k = 0; k < 512; k++) {
        if (!n[k]) continue;
        double rr = (double)r[k] / n[k] / 255.0;
        double gg = (double)g[k] / n[k] / 255.0;
        double bb = (double)b[k] / n[k] / 255.0;
        double dr = rr - out[0].r;
        double dg = gg - out[0].g;
        double db = bb - out[0].b;
        double dist = dr * dr + dg * dg + db * db;
        if (dist < 0.08) continue;
        double hi = rr > gg ? rr : gg;
        hi = hi > bb ? hi : bb;
        double lo = rr < gg ? rr : gg;
        lo = lo < bb ? lo : bb;
        double score = (double)n[k] * dist * (0.18 + (hi - lo));
        if (hi < 0.08 || lo > 0.94) score *= 0.05;
        if (score > best) {
            best = score;
            second = k;
        }
    }

    if (second >= 0) {
        out[1] = (BTColor){
            (double)r[second] / n[second] / 255.0,
            (double)g[second] / n[second] / 255.0,
            (double)b[second] / n[second] / 255.0
        };
    } else {
        /* Derive a complementary shifted secondary tint so the 2-color blend stays rich. */
        out[1] = (BTColor){
            out[0].r * 0.65 + 0.06,
            out[0].g * 0.55 + 0.04,
            out[0].b * 0.80 + 0.10
        };
    }
}

#endif
