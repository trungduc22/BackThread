#include "lopitan_module_v1.h"
#include <assert.h>
#include <math.h>

int main(void)
{
    const lopitan_module_descriptor_v1 *api = lopitan_get_module_descriptor_v1();
    assert(api->abi_version == LOPITAN_MODULE_ABI_V1);
    void *state = api->create(48000, 2);
    assert(state != NULL);
    assert(api->set_param(state, "duckRatio", 0.25f) == LOPITAN_MODULE_OK);
    assert(api->set_param(state, "attackMs", 1.0f) == LOPITAN_MODULE_OK);
    assert(api->set_param(state, "releaseMs", 1.0f) == LOPITAN_MODULE_OK);
    assert(api->set_param(state, "attackMs", 0.0f) != LOPITAN_MODULE_OK);
    float samples[960];
    for (size_t i = 0; i < 960; ++i) samples[i] = 1.0f;
    assert(api->process_pcm_f32(state, samples, 480, 1.0f) == LOPITAN_MODULE_OK);
    assert(samples[959] < 0.251f && samples[959] > 0.249f);
    for (size_t i = 0; i < 960; ++i) samples[i] = 2.0f;
    assert(api->process_pcm_f32(state, samples, 480, 0.0f) == LOPITAN_MODULE_OK);
    assert(samples[959] == 1.0f);
    assert(api->begin_quiesce(state) == LOPITAN_MODULE_OK);
    assert(api->process_pcm_f32(state, samples, 480, 1.0f) != LOPITAN_MODULE_OK);
    api->destroy(state);
    return 0;
}
