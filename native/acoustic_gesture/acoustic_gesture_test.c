#include "lopitan_gesture_v1.h"
#include <math.h>
#include <stdio.h>
#include <string.h>
#include <windows.h>

enum { Frame = 960 };
static const lopitan_gesture_descriptor_v1 *api;
static float pcm[Frame];

static int feed(void *state, lopitan_gesture_result_v1 *out) {
    return api->process_pcm_f32(state, pcm, Frame, out) == 0;
}
static void impulse(unsigned oscillation) {
    memset(pcm, 0, sizeof(pcm));
    for (unsigned i = 0; i < 64; ++i)
        pcm[i] = (i / oscillation % 2 ? -.9f : .9f) * (1.f - (float)i / 64.f);
}

static int double_test(void *state, unsigned oscillation, lopitan_gesture_kind_v1 want) {
    lopitan_gesture_result_v1 result;
    api->reset(state);
    impulse(oscillation);
    if (!feed(state, &result) || result.detected_kind != LOPITAN_GESTURE_NONE) return 0;
    memset(pcm, 0, sizeof(pcm));
    for (int i = 0; i < 8; ++i) {
        if (!feed(state, &result) || result.detected_kind != LOPITAN_GESTURE_NONE) return 0;
    }
    impulse(oscillation);
    if (!feed(state, &result) || result.detected_kind != (uint32_t)want ||
        result.peak_count != 2 || result.interval_ms != 180 || !result.cooldown_active) return 0;
    for (int i = 0; i < 5; ++i)
        if (!feed(state, &result) || !result.cooldown_active || result.detected_kind) return 0;
    return 1;
}

int main(void) {
    api = lopitan_get_gesture_descriptor_v1();
    if (!api || api->abi_version != LOPITAN_GESTURE_ABI_V1 || api->struct_size != sizeof(*api)) return 1;
    void *state = api->create(48000, 1);
    if (!state) return 2;
    if (!double_test(state, 1, LOPITAN_GESTURE_DOUBLE_CLAP) ||
        !double_test(state, 16, LOPITAN_GESTURE_DOUBLE_DESK_KNOCK)) return 3;
    api->reset(state);
    lopitan_gesture_result_v1 result;
    for (int i = 0; i < Frame; ++i) pcm[i] = .15f * sinf((float)i * .314159265f);
    for (int i = 0; i < 5; ++i)
        if (!feed(state, &result) || result.detected_kind) return 4;
    memset(pcm, 0, sizeof(pcm));
    if (!feed(state, &result) || result.detected_kind != LOPITAN_GESTURE_SHORT_WHISTLE) return 5;
    api->reset(state);
    uint32_t random = 17;
    float pink = 0;
    for (int frame = 0; frame < 180; ++frame) {
        for (int i = 0; i < Frame; ++i) {
            random = random * UINT32_C(1664525) + UINT32_C(1013904223);
            float white = (float)(random >> 16) / 32768.f - 1.f;
            pink = .93f * pink + .07f * white;
            pcm[i] = .09f * pink + .12f * sinf((float)(i + frame * Frame) * .032724923f);
        }
        if (!feed(state, &result) || result.detected_kind) return 6;
    }
    LARGE_INTEGER start, end, frequency;
    QueryPerformanceFrequency(&frequency);
    QueryPerformanceCounter(&start);
    for (int i = 0; i < 20000; ++i) if (!feed(state, &result) || result.detected_kind) return 7;
    QueryPerformanceCounter(&end);
    api->destroy(state);
    double elapsed = (double)(end.QuadPart - start.QuadPart) * 1000000.0 / (double)frequency.QuadPart / 20000.0;
    printf("{\"passed\":%s,\"frames\":20000,\"meanMicrosecondsPerFrame\":%.4f,"
           "\"doubleClap\":true,\"doubleDeskKnock\":true,\"shortWhistle\":true,\"noiseRejected\":true,\"cooldown\":true}\n",
           elapsed < 80.0 ? "true" : "false", elapsed);
    return elapsed < 80.0 ? 0 : 8;
}
