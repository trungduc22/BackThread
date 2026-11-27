#include "lopitan_module_v1.h"
#include <math.h>
#include <stdlib.h>
#include <string.h>

typedef struct {
    uint32_t rate, channels;
    float ratio, attack_ms, release_ms, attack, release, envelope;
    int stopped;
} bubble;

static void update(bubble *state)
{
    state->attack = expf(-1000.0f / (state->attack_ms * (float)state->rate));
    state->release = expf(-1000.0f / (state->release_ms * (float)state->rate));
}

static void *LOPITAN_CALL create(uint32_t rate, uint32_t channels)
{
    if (rate < 8000 || rate > 192000 || channels == 0 || channels > 8)
        return NULL;
    bubble *state = calloc(1, sizeof(*state));
    if (state) {
        state->rate = rate;
        state->channels = channels;
        state->ratio = 0.35f;
        state->attack_ms = 12.0f;
        state->release_ms = 150.0f;
        state->envelope = 1.0f;
        update(state);
    }
    return state;
}

static int32_t LOPITAN_CALL process(void *handle, float *pcm, uint32_t frames, float gain_or_duck)
{
    bubble *state = handle;
    if (!state || !pcm || state->stopped || !isfinite(gain_or_duck))
        return -1;
    float amount = fminf(1.0f, fmaxf(0.0f, gain_or_duck));
    float knee = amount * amount * (3.0f - 2.0f * amount);
    float target = 1.0f - knee * (1.0f - state->ratio);
    float coefficient = target < state->envelope ? state->attack : state->release;
    for (uint32_t frame = 0; frame < frames; ++frame) {
        state->envelope = target + coefficient * (state->envelope - target);
        for (uint32_t c = 0; c < state->channels; ++c) {
            size_t index = (size_t)frame * state->channels + c;
            float sample = isfinite(pcm[index]) ? pcm[index] * state->envelope : 0.0f;
            pcm[index] = fminf(1.0f, fmaxf(-1.0f, sample));
        }
    }
    return LOPITAN_MODULE_OK;
}

static int32_t LOPITAN_CALL set_param(void *handle, const char *key, float value)
{
    bubble *state = handle;
    if (!state || !key || !isfinite(value) || state->stopped)
        return -1;
    if (!strcmp(key, "duckRatio") && value >= 0.0f && value <= 1.0f)
        state->ratio = value;
    else if (!strcmp(key, "attackMs") && value >= 1.0f && value <= 500.0f)
        state->attack_ms = value;
    else if (!strcmp(key, "releaseMs") && value >= 1.0f && value <= 3000.0f)
        state->release_ms = value;
    else return -1;
    update(state);
    return LOPITAN_MODULE_OK;
}

static int32_t LOPITAN_CALL quiesce(void *handle)
{
    if (!handle) return -1;
    ((bubble *)handle)->stopped = 1;
    return LOPITAN_MODULE_OK;
}

static void LOPITAN_CALL destroy(void *handle) { free(handle); }

static const lopitan_module_descriptor_v1 api = {
    LOPITAN_MODULE_ABI_V1, sizeof(lopitan_module_descriptor_v1),
    create, process, set_param, quiesce, destroy
};

LOPITAN_EXPORT const lopitan_module_descriptor_v1 *LOPITAN_CALL lopitan_get_module_descriptor_v1(void)
{
    return &api;
}
