#include "BTPcmRing.h"
#include <math.h>
#include <string.h>

#define BT_RING_MASK (BT_MIX_RING_FRAMES - 1u)
_Static_assert((BT_MIX_RING_FRAMES & BT_RING_MASK) == 0, "Ring storage must be a power of two");

bool bt_mixer_init(BTMixer *m) {
    atomic_init(&m->suspended, false);
    atomic_init(&m->connected, 0);
    atomic_init(&m->callbacks, 0);
    atomic_init(&m->input_nonzero, 0);
    atomic_init(&m->render_nonzero, 0);
    atomic_init(&m->input_peak, 0);
    atomic_init(&m->render_peak, 0);
    for (unsigned i = 0; i < BT_MAX_PEERS; ++i) {
        BTMixPeer *p = &m->peers[i];
        atomic_init(&p->write, 0);
        atomic_init(&p->read, 0);
        atomic_init(&p->dropped, 0);
        atomic_init(&p->silence, 0);
        atomic_init(&p->reset_at, 0);
        atomic_init(&p->epoch, 0);
        atomic_init(&p->target, 1440);
        atomic_init(&p->capacity, 4800);
        atomic_init(&p->packet_frames, 480);
        atomic_init(&p->gain_q15, 32768);
        atomic_init(&p->spatial_role, (unsigned)BT_SPATIAL_STEREO);
        atomic_init(&p->active, false);
        p->render_epoch = 0;
        p->primed = false;
        bt_spatial_init(&p->spatial, BT_SPATIAL_STEREO);
    }
    return atomic_is_lock_free(&m->peers[0].write) &&
           atomic_is_lock_free(&m->connected) && atomic_is_lock_free(&m->suspended);
}

void bt_mixer_flush(BTMixPeer *p) {
    /* Set by the producer. The consumer discards only data preceding this marker. */
    atomic_store_explicit(&p->reset_at, atomic_load_explicit(&p->write, memory_order_relaxed), memory_order_relaxed);
    atomic_fetch_add_explicit(&p->epoch, 1, memory_order_release);
}

void bt_mixer_configure(BTMixPeer *p, unsigned packet, unsigned target, unsigned capacity) {
    if (packet != 480u && packet != 960u) packet = 480u;
    if (capacity < packet * 2u) capacity = packet * 2u;
    if (capacity > BT_MIX_RING_FRAMES) capacity = BT_MIX_RING_FRAMES;
    if (target < packet) target = packet;
    if (target > capacity - packet) target = capacity - packet;
    bool active = atomic_load_explicit(&p->active, memory_order_acquire);
    size_t fill = bt_mixer_buffered(p);
    atomic_store_explicit(&p->packet_frames, packet, memory_order_relaxed);
    atomic_store_explicit(&p->capacity, capacity, memory_order_relaxed);
    atomic_store_explicit(&p->target, target, memory_order_relaxed);
    if (!active || fill > capacity)
        bt_mixer_flush(p);
}

void bt_mixer_gain(BTMixPeer *p, float gain, bool muted) {
    if (!isfinite(gain) || gain < 0.0f || gain > 1.5f) return;
    atomic_store_explicit(&p->gain_q15, muted ? 0u : (unsigned)(gain * 32768.0f + 0.5f), memory_order_relaxed);
}

void bt_mixer_set_spatial_role(BTMixPeer *p, BTSpatialRole role) {
    if (!p) return;
    if ((unsigned)role > (unsigned)BT_SPATIAL_SUB) role = BT_SPATIAL_STEREO;
    atomic_store_explicit(&p->spatial_role, (unsigned)role, memory_order_relaxed);
}

size_t bt_mixer_buffered(const BTMixPeer *p) {
    size_t read = atomic_load_explicit(&p->read, memory_order_acquire);
    size_t write = atomic_load_explicit(&p->write, memory_order_acquire);
    size_t fill = write - read;
    return fill <= BT_MIX_RING_FRAMES ? fill : 0;
}

static void bt_peak(atomic_uint *peak, unsigned candidate) {
    unsigned observed = atomic_load_explicit(peak, memory_order_relaxed);
    /* Bound contention on the capture side, and keep rendering wait-free. */
    if (candidate > observed)
        atomic_compare_exchange_strong_explicit(peak, &observed, candidate, memory_order_relaxed, memory_order_relaxed);
}

size_t bt_mixer_push(BTMixer *m, unsigned slot, const uint8_t *data, size_t bytes) {
    if (slot >= BT_MAX_PEERS || bytes % 4u != 0) return 0;
    BTMixPeer *p = &m->peers[slot];
    if (!atomic_load_explicit(&p->active, memory_order_acquire) ||
        atomic_load_explicit(&m->suspended, memory_order_relaxed)) return 0;
    const size_t read = atomic_load_explicit(&p->read, memory_order_acquire);
    const size_t write = atomic_load_explicit(&p->write, memory_order_relaxed);
    const size_t limit = atomic_load_explicit(&p->capacity, memory_order_relaxed);
    const size_t used = write - read;
    const size_t available = used < limit ? limit - used : 0;
    const size_t total = bytes / 4u, count = total < available ? total : available;
    unsigned peak = 0;
    size_t nonzero = 0;
    for (size_t i = 0; i < count; ++i) {
        size_t index = (write + i) & BT_RING_MASK;
        for (unsigned c = 0; c < 2; ++c) {
            size_t src = i * 4u + c * 2u;
            uint16_t bits = (uint16_t)((unsigned)data[src] | ((unsigned)data[src + 1u] << 8u));
            int16_t sample = (int16_t)bits;
            p->data[index][c] = sample;
            unsigned abs_sample = (unsigned)(sample < 0 ? -(int)sample : sample);
            if (sample != 0) ++nonzero;
            if (abs_sample > peak) peak = abs_sample;
        }
    }
    atomic_store_explicit(&p->write, write + count, memory_order_release);
    atomic_fetch_add_explicit(&p->dropped, total - count, memory_order_relaxed);
    atomic_fetch_add_explicit(&m->input_nonzero, nonzero, memory_order_relaxed);
    bt_peak(&m->input_peak, peak);
    return count;
}

static void bt_mix_peer(BTMixPeer *p, float *mix, float *scratch, unsigned frames) {
    const size_t epoch = atomic_load_explicit(&p->epoch, memory_order_acquire);
    size_t read = atomic_load_explicit(&p->read, memory_order_relaxed);
    size_t write = atomic_load_explicit(&p->write, memory_order_acquire);
    if (epoch != p->render_epoch) {
        const size_t marker = atomic_load_explicit(&p->reset_at, memory_order_relaxed);
        if (marker - read <= write - read) read = marker;
        p->render_epoch = epoch;
        p->primed = false;
    }
    if (!atomic_load_explicit(&p->active, memory_order_acquire)) {
        atomic_store_explicit(&p->read, write, memory_order_release);
        p->primed = false;
        return;
    }
    const size_t fill = write - read;
    const unsigned target = atomic_load_explicit(&p->target, memory_order_relaxed);
    const unsigned packet = atomic_load_explicit(&p->packet_frames, memory_order_relaxed);
    const unsigned quantum = packet > frames ? packet : frames;
    if (!p->primed && fill >= (target > frames ? target : frames)) p->primed = true;
    if (!p->primed || fill + 1u < frames) {
        p->primed = false;
        atomic_store_explicit(&p->read, read, memory_order_release);
        atomic_fetch_add_explicit(&p->silence, frames, memory_order_relaxed);
        return;
    }
    int adjustment = 0;
    /* The deadband absorbs burst jitter; correct at most one frame per quantum. */
    if (fill > (size_t)target + quantum && fill > frames) adjustment = 1;
    else if (fill + quantum / 2u < target || fill < frames) adjustment = -1;
    const unsigned take = (unsigned)((int)frames + adjustment);
    const float gain = (float)atomic_load_explicit(&p->gain_q15, memory_order_relaxed) / (32768.0f * 32768.0f);
    const BTSpatialRole role = (BTSpatialRole)atomic_load_explicit(&p->spatial_role, memory_order_relaxed);
    const bool apply_spatial = (role != BT_SPATIAL_STEREO);
    float *target_buf = apply_spatial ? scratch : mix;
    if (apply_spatial) {
        memset(scratch, 0, (size_t)frames * 2u * sizeof(float));
    }
    for (unsigned i = 0; i < frames; ++i) {
        if (adjustment == 0) {
            const size_t index = (read + i) & BT_RING_MASK;
            target_buf[i * 2u] += (float)p->data[index][0] * gain;
            target_buf[i * 2u + 1u] += (float)p->data[index][1] * gain;
        } else {
            /* Interpolate the one-frame correction over the entire quantum. */
            const unsigned span = frames - 1u;
            const unsigned pos = i * (take - 1u);
            const unsigned at = pos / span;
            const float blend = (float)(pos % span) / (float)span;
            const size_t a = (read + at) & BT_RING_MASK;
            const size_t b = (read + (at + 1u < take ? at + 1u : at)) & BT_RING_MASK;
            for (unsigned c = 0; c < 2; ++c) {
                const float first = (float)p->data[a][c];
                const float second = (float)p->data[b][c];
                target_buf[i * 2u + c] += (first + (second - first) * blend) * gain;
            }
        }
    }
    if (apply_spatial) {
        bt_spatial_set_role(&p->spatial, role);
        bt_spatial_apply_f32(&p->spatial, scratch, frames);
        for (unsigned i = 0; i < frames * 2u; ++i) {
            mix[i] += scratch[i];
        }
    } else {
        bt_spatial_set_role(&p->spatial, BT_SPATIAL_STEREO);
    }
    atomic_store_explicit(&p->read, read + take, memory_order_release);
}

unsigned bt_mixer_quantum(const BTMixer *m) {
    if (atomic_load_explicit(&m->connected, memory_order_acquire) >= 2) return BT_MAX_RENDER_FRAMES;
    for (unsigned i = 0; i < BT_MAX_PEERS; ++i)
        if (atomic_load_explicit(&m->peers[i].active, memory_order_acquire))
            return atomic_load_explicit(&m->peers[i].packet_frames, memory_order_relaxed);
    return 480;
}

void bt_mixer_render(BTMixer *m, int16_t *output, unsigned frames) {
    if (frames < 2 || frames > BT_MAX_RENDER_FRAMES) return;
    float mix[BT_MAX_RENDER_FRAMES * 2] = {0};
    if (!atomic_load_explicit(&m->suspended, memory_order_relaxed))
        for (unsigned i = 0; i < BT_MAX_PEERS; ++i) bt_mix_peer(&m->peers[i], mix, m->scratch, frames);
    unsigned peak = 0;
    size_t nonzero = 0;
    for (unsigned i = 0; i < frames * 2u; ++i) {
        float magnitude = fabsf(mix[i]);
        if (magnitude > 0.8f) {
            float excess = magnitude - 0.8f;
            magnitude = 0.8f + 0.2f * excess / (excess + 0.2f);
        }
        if (magnitude > 1.0f) magnitude = 1.0f;
        const unsigned sample = (unsigned)(magnitude * 32767.0f + 0.5f);
        output[i] = (int16_t)(mix[i] < 0 ? -(int)sample : (int)sample);
        if (sample != 0) ++nonzero;
        if (sample > peak) peak = sample;
    }
    atomic_fetch_add_explicit(&m->callbacks, 1, memory_order_relaxed);
    atomic_fetch_add_explicit(&m->render_nonzero, nonzero, memory_order_relaxed);
    bt_peak(&m->render_peak, peak);
}
