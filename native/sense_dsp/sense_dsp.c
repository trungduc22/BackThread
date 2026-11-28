#define LOPITAN_SENSE_IMPLEMENTATION
#include "lopitan_sense_v1.h"
#include <math.h>
#include <stdlib.h>
#include <string.h>

typedef struct sense_state {
    uint32_t channels;
    uint32_t posture, candidate, held_ms;
    float low_band, mid_band, high_band;
} sense_state;

static float dbfs(float linear)
{
    return 20.0f * log10f(fmaxf(linear, 0.00000001f));
}

static void *LOPITAN_SENSE_CALL create(uint32_t rate, uint32_t channels)
{
    if (rate < 8000 || rate > 192000 || channels == 0 || channels > 8) return NULL;
    sense_state *state = calloc(1, sizeof(*state));
    if (state != NULL) {
        state->channels = channels;
        state->posture = state->candidate = LOPITAN_POSTURE_PICKED_UP;
    }
    return state;
}

static int32_t LOPITAN_SENSE_CALL analyze(void *handle, const float *pcm, uint32_t frames, lopitan_acoustic_metrics_v1 *metrics)
{
    sense_state *state = handle;
    if (state == NULL || pcm == NULL || frames == 0 || frames > 48000 || metrics == NULL) return -1;
    double power = 0;
    float peak = 0, low = 0, mid = 0, high = 0, envelope = 0, previous = 0;
    uint32_t crossings = 0;
    for (uint32_t frame = 0; frame < frames; frame++) {
        float mono = 0;
        for (uint32_t channel = 0; channel < state->channels; channel++) {
            float value = pcm[frame * state->channels + channel];
            if (!isfinite(value) || fabsf(value) > 3.9f) return -1;
            power += (double)value * value;
            float magnitude = fabsf(value);
            if (magnitude > peak) peak = magnitude;
            mono += value;
        }
        mono /= (float)state->channels;
        envelope += 0.08f * (mono - envelope);
        low += fabsf(envelope);
        mid += fabsf(mono - envelope);
        high += fabsf(mono - previous) * 0.5f;
        if (frame != 0 && ((mono < 0) != (previous < 0))) crossings++;
        previous = mono;
    }
    low /= (float)frames;
    mid /= (float)frames;
    high /= (float)frames;
    float flux = fminf((fabsf(low - state->low_band) + fabsf(mid - state->mid_band) + fabsf(high - state->high_band)) / 3.0f, 1.0f);
    state->low_band = low;
    state->mid_band = mid;
    state->high_band = high;
    float rms = sqrtf((float)(power / ((double)frames * state->channels)));
    float zcr = frames > 1 ? (float)crossings / (float)(frames - 1) : 0;
    float level = dbfs(rms);
    float vad = fminf(fmaxf((level + 58.0f) / 30.0f, 0.0f), 1.0f);
    if (zcr > 0.28f) vad *= 0.4f;
    uint32_t ambient = LOPITAN_AMBIENT_QUIET_ROOM;
    if (level <= -65.0f) ambient = LOPITAN_AMBIENT_SILENT;
    else if (peak > 0.35f && peak > rms * 7.0f) ambient = LOPITAN_AMBIENT_TRANSIENT_TAP;
    else if (level > -12.0f) ambient = LOPITAN_AMBIENT_LOUD_NOISE;
    else if (vad >= 0.65f) ambient = LOPITAN_AMBIENT_SPEECH_ACTIVE;
    *metrics = (lopitan_acoustic_metrics_v1){ level, dbfs(peak), zcr, flux, vad, ambient, 0 };
    return LOPITAN_SENSE_OK;
}

static int32_t LOPITAN_SENSE_CALL classify(void *handle, float z, float motion, float lux,
    uint32_t near, uint32_t elapsed, lopitan_posture_state_v1 *result)
{
    sense_state *state = handle;
    if (state == NULL || result == NULL || !isfinite(z) || !isfinite(motion) || !isfinite(lux) ||
        fabsf(z) > 2.0f || motion < 0 || motion > 32.0f || lux < -1.0f || lux > 200000.0f ||
        near > 1 || elapsed > 30000) return -1;
    uint32_t bucket = lux < 0 ? 0u : lux < 5 ? 1u : lux < 100 ? 2u : lux < 1000 ? 3u : 4u;
    uint32_t moving = motion > 0.15f ? 1u : 0u;
    uint32_t candidate = (near && (bucket == 0 || bucket == 1)) ? LOPITAN_POSTURE_IN_POCKET_DARK :
        moving ? LOPITAN_POSTURE_MOVING : z > 0.8f ? LOPITAN_POSTURE_FACE_DOWN_DND :
        z < -0.8f ? LOPITAN_POSTURE_FACE_UP_DESK : LOPITAN_POSTURE_PICKED_UP;
    if (candidate != state->candidate) {
        state->candidate = candidate;
        state->held_ms = 0;
    } else if (state->held_ms < 1000) {
        state->held_ms += elapsed;
        if (state->held_ms >= 1000) {
            state->held_ms = 1000;
            state->posture = candidate;
        }
    }
    *result = (lopitan_posture_state_v1){ state->posture, bucket, moving,
        state->posture == candidate ? 95u : 50u, state->held_ms };
    return LOPITAN_SENSE_OK;
}

static void LOPITAN_SENSE_CALL reset(void *handle)
{
    sense_state *state = handle;
    if (state != NULL) {
        uint32_t channels = state->channels;
        memset(state, 0, sizeof(*state));
        state->channels = channels;
        state->posture = state->candidate = LOPITAN_POSTURE_PICKED_UP;
    }
}

static void LOPITAN_SENSE_CALL destroy(void *handle) { free(handle); }

static const lopitan_sense_descriptor_v1 descriptor = {
    LOPITAN_SENSE_ABI_V1, sizeof(lopitan_sense_descriptor_v1), create, analyze, classify, reset, destroy
};

const lopitan_sense_descriptor_v1 *LOPITAN_SENSE_CALL lopitan_get_sense_descriptor_v1(void) { return &descriptor; }
