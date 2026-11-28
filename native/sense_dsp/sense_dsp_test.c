#include "lopitan_sense_v1.h"
#include <math.h>
#include <stdio.h>
#include <windows.h>

#define CHECK(expr) do { if (!(expr)) { fprintf(stderr, "DSP verification failed at line %d\n", __LINE__); return 1; } } while (0)

int main(void)
{
    const lopitan_sense_descriptor_v1 *api = lopitan_get_sense_descriptor_v1();
    CHECK(api && api->abi_version == 1 && api->struct_size == sizeof(*api));
    CHECK(api->create(48000, 0) == NULL && api->create(1000, 2) == NULL);
    void *state = api->create(48000, 2);
    CHECK(state != NULL);
    float pcm[1920] = { 0 };
    lopitan_acoustic_metrics_v1 metrics;
    CHECK(api->analyze_pcm_f32(state, pcm, 960, &metrics) == 0);
    CHECK(metrics.ambient_class == LOPITAN_AMBIENT_SILENT && metrics.rms_dbfs == -160.0f);
    for (unsigned i = 0; i < 1920; i++) pcm[i] = ((i / 2) % 20 < 10) ? 0.1f : -0.1f;
    CHECK(api->analyze_pcm_f32(state, pcm, 960, &metrics) == 0);
    CHECK(fabsf(metrics.peak_dbfs + 20.0f) < 0.01f && fabsf(metrics.rms_dbfs + 20.0f) < 0.01f);
    CHECK(metrics.zero_crossing_rate > 0.09f && metrics.zero_crossing_rate < 0.11f);
    CHECK(api->analyze_pcm_f32(state, NULL, 960, &metrics) != 0);
    CHECK(api->analyze_pcm_f32(state, pcm, UINT32_MAX, &metrics) != 0);
    CHECK(api->analyze_pcm_f32(state, pcm, 960, NULL) != 0);
    lopitan_posture_state_v1 posture;
    CHECK(api->classify_posture(state, 1.0f, 0, -1.0f, 0, 500, &posture) == 0);
    CHECK(posture.posture_class == LOPITAN_POSTURE_PICKED_UP && posture.ambient_lux_bucket == 0);
    CHECK(api->classify_posture(state, 1.0f, 0, 4.0f, 0, 500, &posture) == 0);
    CHECK(posture.posture_class == LOPITAN_POSTURE_PICKED_UP);
    CHECK(api->classify_posture(state, 1.0f, 0, 4.0f, 0, 500, &posture) == 0);
    CHECK(posture.posture_class == LOPITAN_POSTURE_FACE_DOWN_DND && posture.ambient_lux_bucket == 1);
    api->reset(state);
    LARGE_INTEGER frequency, start, stop;
    QueryPerformanceFrequency(&frequency);
    QueryPerformanceCounter(&start);
    for (unsigned i = 0; i < 20000; i++) CHECK(api->analyze_pcm_f32(state, pcm, 960, &metrics) == 0);
    QueryPerformanceCounter(&stop);
    double micros = ((double)(stop.QuadPart - start.QuadPart) * 1000000.0) / (double)frequency.QuadPart / 20000.0;
    printf("{\"passed\":%s,\"meanFrameMicroseconds\":%.3f,\"frames\":20000,\"abi\":1}\n", micros < 50.0 ? "true" : "false", micros);
    api->destroy(state);
    return micros < 50.0 ? 0 : 2;
}
