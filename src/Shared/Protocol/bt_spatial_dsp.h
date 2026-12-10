#ifndef BT_SPATIAL_DSP_H
#define BT_SPATIAL_DSP_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef enum {
    BT_SPATIAL_STEREO = 0,
    BT_SPATIAL_MONO   = 1,
    BT_SPATIAL_FL     = 2,
    BT_SPATIAL_FR     = 3,
    BT_SPATIAL_CENTER = 4,
    BT_SPATIAL_SL     = 5,
    BT_SPATIAL_SR     = 6,
    BT_SPATIAL_SUB    = 7
} BTSpatialRole;

typedef struct {
    BTSpatialRole role;
    float gain;
    bool muted;
    double z1;
    double z2;
} BTSpatialState;

void bt_spatial_init(BTSpatialState *st, BTSpatialRole role);
void bt_spatial_reset(BTSpatialState *st);
void bt_spatial_set_role(BTSpatialState *st, BTSpatialRole role);
void bt_spatial_set_gain(BTSpatialState *st, float gain, bool muted);

BTSpatialRole bt_spatial_role_from_name(const char *name);
const char *bt_spatial_role_name(BTSpatialRole role);

/* Applies spatial matrix + biquad filter + gain/mute in-place on interleaved 48 kHz stereo float32 frames. */
void bt_spatial_apply_f32(BTSpatialState *st, float *interleaved_stereo, size_t frames);

/* Applies spatial matrix + biquad filter + gain/mute in-place on interleaved 48 kHz stereo PCM16 frames. */
void bt_spatial_apply_s16(BTSpatialState *st, int16_t *interleaved_stereo, size_t frames);

/* Generates a clean decaying acoustic "Ting!" chime into interleaved 48 kHz stereo PCM16 frames (zero allocation, zero libm). */
void bt_spatial_generate_ting_s16(
    int16_t *interleaved_stereo,
    size_t frames,
    size_t offset_frames,
    size_t total_frames,
    uint32_t freq_hz);

#ifdef __cplusplus
}
#endif

#endif /* BT_SPATIAL_DSP_H */
