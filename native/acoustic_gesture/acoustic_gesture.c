#define LOPITAN_GESTURE_IMPLEMENTATION
#include "lopitan_gesture_v1.h"
#include <math.h>
#include <stdlib.h>
#include <string.h>

typedef struct gesture_state {
    uint32_t rate, channels, sensitivity;
    uint32_t prior_peak, tone_frames;
    uint64_t samples, peak_at, cooldown_until;
    float floor_rms;
    int loud;
} gesture_state;

static void LOPITAN_GESTURE_CALL reset(void *context) {
    gesture_state *state = context;
    if (!state) return;
    state->samples = 0;
    state->peak_at = 0;
    state->cooldown_until = 0;
    state->prior_peak = 0;
    state->tone_frames = 0;
    state->floor_rms = .005f;
    state->loud = 0;
}

static void *LOPITAN_GESTURE_CALL create(uint32_t rate, uint32_t channels) {
    if (rate < 8000 || rate > 192000 || channels < 1 || channels > 8) return NULL;
    gesture_state *state = calloc(1, sizeof(*state));
    if (state) {
        state->rate = rate;
        state->channels = channels;
        state->sensitivity = 50;
        reset(state);
    }
    return state;
}

static int32_t LOPITAN_GESTURE_CALL set_sensitivity(void *context, uint32_t sensitivity) {
    gesture_state *state = context;
    if (!state || sensitivity > 100) return -1;
    state->sensitivity = sensitivity;
    return 0;
}

static void LOPITAN_GESTURE_CALL destroy(void *context) {
    free(context);
}

static uint32_t ms(const gesture_state *state, uint64_t frames) {
    return (uint32_t)(frames * 1000 / state->rate);
}

static int32_t LOPITAN_GESTURE_CALL process(void *context, const float *pcm, uint32_t frames,
    lopitan_gesture_result_v1 *result) {
    gesture_state *state = context;
    if (!state || !pcm || !result || frames < 2 || frames > state->rate / 10) return -1;
    memset(result, 0, sizeof(*result));
    float peak = 0, sum = 0, previous = 0;
    uint32_t crossings = 0;
    for (uint32_t i = 0; i < frames; ++i) {
        /* Use the first channel so opposite stereo phases cannot cancel. */
        float value = pcm[(size_t)i * state->channels];
        if (!isfinite(value)) return -1;
        peak = fmaxf(peak, fabsf(value));
        sum += value * value;
        if (i && ((previous < 0) != (value < 0))) ++crossings;
        previous = value;
    }
    const float rms = sqrtf(sum / (float)frames);
    if (!isfinite(rms)) return -1;
    const float crest = rms > .00001f ? peak / rms : 0;
    const float zcr = (float)crossings / (float)frames;
    const float threshold = .48f - (float)state->sensitivity * .0028f;
    const uint64_t start = state->samples;
    state->samples += frames;
    if (start < state->cooldown_until) {
        result->cooldown_active = 1;
        return 0;
    }

    const int active = peak > threshold && peak > state->floor_rms * 6;
    /* Steady tones are eligible only in the whistle band and over a bounded duration. */
    const float frequency = zcr * (float)state->rate * .5f;
    const int tone = rms > .045f && crest >= 1.25f && crest <= 1.65f && frequency >= 1700 && frequency <= 4100;
    if (tone) {
        if (state->tone_frames < state->rate) state->tone_frames += frames;
    } else if (state->tone_frames) {
        const uint32_t duration = ms(state, state->tone_frames);
        state->tone_frames = 0;
        if (!active && duration >= 60 && duration <= 240) {
            result->detected_kind = LOPITAN_GESTURE_SHORT_WHISTLE;
            result->confidence_0_to_100 = 88;
            result->interval_ms = duration;
        }
    }
    if (active && !state->loud && !tone && crest >= 3.4f) {
        const uint32_t kind = zcr >= .026f ? LOPITAN_GESTURE_DOUBLE_CLAP : LOPITAN_GESTURE_DOUBLE_DESK_KNOCK;
        const uint64_t delay = start - state->peak_at;
        if (state->prior_peak == kind && delay >= state->rate / 10 && delay <= state->rate / 2) {
            result->detected_kind = kind;
            result->confidence_0_to_100 = 90;
            result->peak_count = 2;
            result->interval_ms = ms(state, delay);
        }
        state->prior_peak = kind;
        state->peak_at = start;
    }
    if (!active && !tone) state->floor_rms = state->floor_rms * .97f + .03f * rms;
    state->loud = active;
    if (result->detected_kind != LOPITAN_GESTURE_NONE) {
        state->prior_peak = 0;
        state->tone_frames = 0;
        state->cooldown_until = state->samples + state->rate;
        result->cooldown_active = 1;
    }
    return 0;
}

static const lopitan_gesture_descriptor_v1 descriptor = {
    LOPITAN_GESTURE_ABI_V1, sizeof(lopitan_gesture_descriptor_v1), create, process, set_sensitivity, reset, destroy
};

const lopitan_gesture_descriptor_v1 *LOPITAN_GESTURE_CALL lopitan_get_gesture_descriptor_v1(void) {
    return &descriptor;
}
