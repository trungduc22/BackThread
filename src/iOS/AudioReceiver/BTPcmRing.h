#ifndef BT_PCM_RING_H
#define BT_PCM_RING_H
#include <stddef.h>
#include <stdint.h>
#include <stdatomic.h>
#include <stdbool.h>
#define BT_MAX_PEERS 4
#define BT_MAX_RENDER_FRAMES 960
#define BT_MIX_RING_FRAMES 65536u

/* A producer owns write; the render thread owns read. Producer overflow drops new frames. */
typedef struct {
    int16_t data[BT_MIX_RING_FRAMES][2];
    atomic_size_t write, read, dropped, silence;
    atomic_size_t reset_at, epoch;
    atomic_uint target, capacity, packet_frames;
    atomic_uint gain_q15;
    atomic_bool active;
    size_t render_epoch;
    bool primed;
} BTMixPeer;

typedef struct {
    BTMixPeer peers[BT_MAX_PEERS];
    atomic_bool suspended;
    atomic_uint connected;
    atomic_size_t callbacks, input_nonzero, render_nonzero;
    atomic_uint input_peak, render_peak;
} BTMixer;

bool bt_mixer_init(BTMixer *m);
void bt_mixer_flush(BTMixPeer *p);
void bt_mixer_configure(BTMixPeer *p, unsigned packet, unsigned target, unsigned capacity);
void bt_mixer_gain(BTMixPeer *p, float gain, bool muted);
size_t bt_mixer_buffered(const BTMixPeer *p);
size_t bt_mixer_push(BTMixer *m, unsigned slot, const uint8_t *data, size_t bytes);
void bt_mixer_render(BTMixer *m, int16_t *output, unsigned frames);
unsigned bt_mixer_quantum(const BTMixer *m);
#endif
