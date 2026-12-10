#include "bt_spatial_dsp.h"

/* 2nd-order Butterworth fc=120 Hz @ fs=48000 Hz normalized Direct Form II Transposed coefficients */
static const double BT_BIQUAD_A1 = -1.9777864837767641;
static const double BT_BIQUAD_A2 =  0.9780305084925224;

static const double BT_LPF_B0 = 0.000061006178939543;
static const double BT_LPF_B1 = 0.000122012357879086;
static const double BT_LPF_B2 = 0.000061006178939543;

static const double BT_HPF_B0 =  0.9889542480673216;
static const double BT_HPF_B1 = -1.9779084961346432;
static const double BT_HPF_B2 =  0.9889542480673216;

static const float BT_HAFLER_MAIN = 0.70710678f;
static const float BT_HAFLER_OPP  = 0.50000000f;

static float bt_clamp_f32(float v, float lo, float hi) {
    return (v < lo) ? lo : ((v > hi) ? hi : v);
}

static char bt_ascii_lower(char c) {
    return (c >= 'A' && c <= 'Z') ? (char)(c + ('a' - 'A')) : c;
}

static bool bt_ascii_eq(const char *a, const char *b) {
    if (!a || !b) return false;
    while (*a && *b) {
        if (bt_ascii_lower(*a) != bt_ascii_lower(*b)) return false;
        ++a;
        ++b;
    }
    return *a == '\0' && *b == '\0';
}

static double bt_biquad_step(BTSpatialState *st, double x, double b0, double b1, double b2) {
    double y = b0 * x + st->z1;
    st->z1 = b1 * x - BT_BIQUAD_A1 * y + st->z2;
    st->z2 = b2 * x - BT_BIQUAD_A2 * y;
    /* Flush denormals without libm */
    if (st->z1 > -1e-24 && st->z1 < 1e-24) st->z1 = 0.0;
    if (st->z2 > -1e-24 && st->z2 < 1e-24) st->z2 = 0.0;
    return y;
}

/* Fast sine approximation on normalized turn [0, 1) -> [-1, 1], zero libm dependency. */
static double bt_fast_sin_turn(double turn) {
    double wrap = turn - (double)(int64_t)turn;
    if (wrap < 0.0) wrap += 1.0;
    /* Map [0, 1) -> [-pi, pi] */
    const double pi = 3.14159265358979323846;
    double x = (wrap - 0.5) * (2.0 * pi);
    /* Since wrap-0.5 shifts phase by pi, negate back so sin(0)=0, sin(0.25)=1 */
    x = -x;
    double abs_x = x < 0.0 ? -x : x;
    const double b = 4.0 / pi;
    const double c = -4.0 / (pi * pi);
    double y = b * x + c * x * abs_x;
    double abs_y = y < 0.0 ? -y : y;
    return 0.225 * (y * abs_y - y) + y;
}

void bt_spatial_init(BTSpatialState *st, BTSpatialRole role) {
    if (!st) return;
    st->role = role;
    st->gain = 1.0f;
    st->muted = false;
    st->z1 = 0.0;
    st->z2 = 0.0;
}

void bt_spatial_reset(BTSpatialState *st) {
    if (!st) return;
    st->z1 = 0.0;
    st->z2 = 0.0;
}

void bt_spatial_set_role(BTSpatialState *st, BTSpatialRole role) {
    if (!st) return;
    if ((unsigned)role > (unsigned)BT_SPATIAL_SUB) role = BT_SPATIAL_STEREO;
    if (st->role != role) {
        st->role = role;
        bt_spatial_reset(st);
    }
}

void bt_spatial_set_gain(BTSpatialState *st, float gain, bool muted) {
    if (!st) return;
    if (gain >= 0.0f && gain <= 1.5f) {
        st->gain = gain;
    } else if (gain > 1.5f) {
        st->gain = 1.5f;
    } else {
        st->gain = 0.0f;
    }
    st->muted = muted;
}

BTSpatialRole bt_spatial_role_from_name(const char *name) {
    if (!name || !name[0]) return BT_SPATIAL_STEREO;
    if (bt_ascii_eq(name, "stereo")) return BT_SPATIAL_STEREO;
    if (bt_ascii_eq(name, "mono")) return BT_SPATIAL_MONO;
    if (bt_ascii_eq(name, "fl") || bt_ascii_eq(name, "frontleft") || bt_ascii_eq(name, "front_left")) return BT_SPATIAL_FL;
    if (bt_ascii_eq(name, "fr") || bt_ascii_eq(name, "frontright") || bt_ascii_eq(name, "front_right")) return BT_SPATIAL_FR;
    if (bt_ascii_eq(name, "c") || bt_ascii_eq(name, "center")) return BT_SPATIAL_CENTER;
    if (bt_ascii_eq(name, "sl") || bt_ascii_eq(name, "surroundleft") || bt_ascii_eq(name, "surround_left")) return BT_SPATIAL_SL;
    if (bt_ascii_eq(name, "sr") || bt_ascii_eq(name, "surroundright") || bt_ascii_eq(name, "surround_right")) return BT_SPATIAL_SR;
    if (bt_ascii_eq(name, "sub") || bt_ascii_eq(name, "lfe") || bt_ascii_eq(name, "subwoofer")) return BT_SPATIAL_SUB;
    return BT_SPATIAL_STEREO;
}

const char *bt_spatial_role_name(BTSpatialRole role) {
    switch (role) {
        case BT_SPATIAL_STEREO: return "stereo";
        case BT_SPATIAL_MONO:   return "mono";
        case BT_SPATIAL_FL:     return "fl";
        case BT_SPATIAL_FR:     return "fr";
        case BT_SPATIAL_CENTER: return "center";
        case BT_SPATIAL_SL:     return "sl";
        case BT_SPATIAL_SR:     return "sr";
        case BT_SPATIAL_SUB:    return "sub";
        default:                return "stereo";
    }
}

void bt_spatial_apply_f32(BTSpatialState *st, float *interleaved_stereo, size_t frames) {
    if (!st || !interleaved_stereo || frames == 0u) return;
    if (st->muted || !(st->gain > 0.0f)) {
        for (size_t i = 0u; i < frames * 2u; ++i) {
            interleaved_stereo[i] = 0.0f;
        }
        return;
    }

    const float gain = bt_clamp_f32(st->gain, 0.0f, 1.5f);
    for (size_t i = 0u; i < frames; ++i) {
        float l = interleaved_stereo[i * 2u];
        float r = interleaved_stereo[i * 2u + 1u];
        float out_l = l;
        float out_r = r;

        switch (st->role) {
            case BT_SPATIAL_STEREO:
                out_l = l;
                out_r = r;
                break;
            case BT_SPATIAL_MONO: {
                float m = 0.5f * (l + r);
                out_l = m;
                out_r = m;
                break;
            }
            case BT_SPATIAL_FL:
                out_l = l;
                out_r = l;
                break;
            case BT_SPATIAL_FR:
                out_l = r;
                out_r = r;
                break;
            case BT_SPATIAL_CENTER: {
                double m = 0.5 * ((double)l + (double)r);
                float hpf = (float)bt_biquad_step(st, m, BT_HPF_B0, BT_HPF_B1, BT_HPF_B2);
                out_l = hpf;
                out_r = hpf;
                break;
            }
            case BT_SPATIAL_SL: {
                float amb = BT_HAFLER_MAIN * l - BT_HAFLER_OPP * r;
                amb = bt_clamp_f32(amb, -1.0f, 1.0f);
                out_l = amb;
                out_r = amb;
                break;
            }
            case BT_SPATIAL_SR: {
                float amb = BT_HAFLER_MAIN * r - BT_HAFLER_OPP * l;
                amb = bt_clamp_f32(amb, -1.0f, 1.0f);
                out_l = amb;
                out_r = amb;
                break;
            }
            case BT_SPATIAL_SUB: {
                double m = 0.5 * ((double)l + (double)r);
                float lpf = (float)bt_biquad_step(st, m, BT_LPF_B0, BT_LPF_B1, BT_LPF_B2);
                out_l = lpf;
                out_r = lpf;
                break;
            }
            default:
                break;
        }

        interleaved_stereo[i * 2u] = bt_clamp_f32(out_l * gain, -1.0f, 1.0f);
        interleaved_stereo[i * 2u + 1u] = bt_clamp_f32(out_r * gain, -1.0f, 1.0f);
    }
}

void bt_spatial_apply_s16(BTSpatialState *st, int16_t *interleaved_stereo, size_t frames) {
    if (!st || !interleaved_stereo || frames == 0u) return;
    if (st->muted || !(st->gain > 0.0f)) {
        for (size_t i = 0u; i < frames * 2u; ++i) {
            interleaved_stereo[i] = 0;
        }
        return;
    }

    const float inv = 1.0f / 32768.0f;
    const float gain = bt_clamp_f32(st->gain, 0.0f, 1.5f);
    for (size_t i = 0u; i < frames; ++i) {
        float l = (float)interleaved_stereo[i * 2u] * inv;
        float r = (float)interleaved_stereo[i * 2u + 1u] * inv;
        float out_l = l;
        float out_r = r;

        switch (st->role) {
            case BT_SPATIAL_STEREO:
                out_l = l;
                out_r = r;
                break;
            case BT_SPATIAL_MONO: {
                float m = 0.5f * (l + r);
                out_l = m;
                out_r = m;
                break;
            }
            case BT_SPATIAL_FL:
                out_l = l;
                out_r = l;
                break;
            case BT_SPATIAL_FR:
                out_l = r;
                out_r = r;
                break;
            case BT_SPATIAL_CENTER: {
                double m = 0.5 * ((double)l + (double)r);
                float hpf = (float)bt_biquad_step(st, m, BT_HPF_B0, BT_HPF_B1, BT_HPF_B2);
                out_l = hpf;
                out_r = hpf;
                break;
            }
            case BT_SPATIAL_SL: {
                float amb = BT_HAFLER_MAIN * l - BT_HAFLER_OPP * r;
                amb = bt_clamp_f32(amb, -1.0f, 1.0f);
                out_l = amb;
                out_r = amb;
                break;
            }
            case BT_SPATIAL_SR: {
                float amb = BT_HAFLER_MAIN * r - BT_HAFLER_OPP * l;
                amb = bt_clamp_f32(amb, -1.0f, 1.0f);
                out_l = amb;
                out_r = amb;
                break;
            }
            case BT_SPATIAL_SUB: {
                double m = 0.5 * ((double)l + (double)r);
                float lpf = (float)bt_biquad_step(st, m, BT_LPF_B0, BT_LPF_B1, BT_LPF_B2);
                out_l = lpf;
                out_r = lpf;
                break;
            }
            default:
                break;
        }

        float fl = bt_clamp_f32(out_l * gain, -1.0f, 1.0f) * 32767.0f;
        float fr = bt_clamp_f32(out_r * gain, -1.0f, 1.0f) * 32767.0f;
        interleaved_stereo[i * 2u] = (int16_t)(fl >= 0.0f ? (fl + 0.5f) : (fl - 0.5f));
        interleaved_stereo[i * 2u + 1u] = (int16_t)(fr >= 0.0f ? (fr + 0.5f) : (fr - 0.5f));
    }
}

void bt_spatial_generate_ting_s16(
    int16_t *interleaved_stereo,
    size_t frames,
    size_t offset_frames,
    size_t total_frames,
    uint32_t freq_hz)
{
    if (!interleaved_stereo || frames == 0u || total_frames == 0u) return;
    if (freq_hz < 40u) freq_hz = 40u;
    if (freq_hz > 8000u) freq_hz = 8000u;

    const size_t attack_frames = 240u; /* 5 ms attack @ 48 kHz */
    for (size_t i = 0u; i < frames; ++i) {
        size_t pos = offset_frames + i;
        if (pos >= total_frames) {
            interleaved_stereo[i * 2u] = 0;
            interleaved_stereo[i * 2u + 1u] = 0;
            continue;
        }

        double env = 1.0;
        if (pos < attack_frames) {
            env = (double)pos / (double)attack_frames;
        } else {
            double rem = (double)(total_frames - pos) / (double)(total_frames - attack_frames);
            if (rem < 0.0) rem = 0.0;
            env = rem * rem * rem;
        }

        double turn1 = ((double)pos * (double)freq_hz) / 48000.0;
        double turn2 = ((double)pos * (double)(freq_hz * 2u)) / 48000.0;
        double tone = 0.80 * bt_fast_sin_turn(turn1) + 0.20 * bt_fast_sin_turn(turn2);
        double scaled = tone * env * 14000.0;
        if (scaled > 32767.0) scaled = 32767.0;
        if (scaled < -32767.0) scaled = -32767.0;
        int16_t s = (int16_t)(scaled >= 0.0 ? (scaled + 0.5) : (scaled - 0.5));
        interleaved_stereo[i * 2u] = s;
        interleaved_stereo[i * 2u + 1u] = s;
    }
}
