#include "../src/iOS/AudioReceiver/BTPcmRing.h"
#include "../src/Shared/Protocol/bt_wire.h"
#include <assert.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#define THREAD_RESULT DWORD WINAPI
#define THREAD_RETURN 0
static void yield_cpu(void) { Sleep(0); }
#else
#include <pthread.h>
#include <sched.h>
#define THREAD_RESULT void *
#define THREAD_RETURN NULL
static void yield_cpu(void) { sched_yield(); }
#endif

static BTMixer mixer;

static void encode_frame(uint8_t *bytes, int16_t left, int16_t right) {
    uint16_t l = (uint16_t)left, r = (uint16_t)right;
    bytes[0] = (uint8_t)l;
    bytes[1] = (uint8_t)(l >> 8u);
    bytes[2] = (uint8_t)r;
    bytes[3] = (uint8_t)(r >> 8u);
}

static void open_peer(unsigned slot, unsigned packet, unsigned target, unsigned capacity) {
    bt_mixer_configure(&mixer.peers[slot], packet, target, capacity);
    atomic_store_explicit(&mixer.peers[slot].active, true, memory_order_release);
}

static void pcm(unsigned slot, unsigned frames, int16_t value) {
    uint8_t data[BT_MAX_RENDER_FRAMES * 4u + 4u];
    assert(frames <= BT_MAX_RENDER_FRAMES + 1u);
    for (unsigned i = 0; i < frames; ++i) encode_frame(data + i * 4u, value, (int16_t)-value);
    assert(bt_mixer_push(&mixer, slot, data, frames * 4u) == frames);
}

static int16_t pattern(unsigned frame) { return (int16_t)((int)(frame % 16000u) - 8000); }

enum { STRESS_BLOCKS = 500, STRESS_PACKET = 480 };
static THREAD_RESULT write_stream(void *context) {
    (void)context;
    uint8_t bytes[STRESS_PACKET * 4];
    for (unsigned block = 0; block < STRESS_BLOCKS; ++block) {
        while (bt_mixer_buffered(&mixer.peers[0]) > STRESS_PACKET) yield_cpu();
        for (unsigned i = 0; i < STRESS_PACKET; ++i) {
            int16_t value = pattern(block * STRESS_PACKET + i);
            encode_frame(bytes + i * 4u, value, (int16_t)-value);
        }
        assert(bt_mixer_push(&mixer, 0, bytes, sizeof(bytes)) == STRESS_PACKET);
    }
    return THREAD_RETURN;
}

static void concurrent_wrap(void) {
    assert(bt_mixer_init(&mixer));
    atomic_store(&mixer.peers[0].read, SIZE_MAX - 511u);
    atomic_store(&mixer.peers[0].write, SIZE_MAX - 511u);
    open_peer(0, STRESS_PACKET, STRESS_PACKET, STRESS_PACKET * 2u);
#if defined(_WIN32)
    HANDLE producer = CreateThread(NULL, 0, write_stream, NULL, 0, NULL);
    assert(producer != NULL);
#else
    pthread_t producer;
    assert(pthread_create(&producer, NULL, write_stream, NULL) == 0);
#endif
    int16_t out[STRESS_PACKET * 2];
    for (unsigned block = 0; block < STRESS_BLOCKS; ++block) {
        while (bt_mixer_buffered(&mixer.peers[0]) < STRESS_PACKET) yield_cpu();
        bt_mixer_render(&mixer, out, STRESS_PACKET);
        for (unsigned i = 0; i < STRESS_PACKET; ++i) {
            int16_t expected = pattern(block * STRESS_PACKET + i);
            assert(out[i * 2u] == expected);
            assert(out[i * 2u + 1u] == -expected);
        }
    }
#if defined(_WIN32)
    assert(WaitForSingleObject(producer, 1000) == WAIT_OBJECT_0);
    CloseHandle(producer);
#else
    assert(pthread_join(producer, NULL) == 0);
#endif
    assert(bt_mixer_buffered(&mixer.peers[0]) == 0);
    assert(atomic_load(&mixer.peers[0].dropped) == 0);
    puts("PASS concurrent SPSC wraparound: 240000 stereo frames, zero reordered or dropped");
}

static void mix_and_route(void) {
    assert(bt_mixer_init(&mixer));
    int16_t out[BT_MAX_RENDER_FRAMES * 2];
    uint8_t data[BT_MAX_RENDER_FRAMES * 4];
    const unsigned frames = BT_MAX_RENDER_FRAMES;
    atomic_store(&mixer.connected, 1);
    open_peer(0, 480, 480, 4800);
    assert(bt_mixer_quantum(&mixer) == 480);
    atomic_store(&mixer.connected, 3);
    for (unsigned peer = 0; peer < 3; ++peer) {
        open_peer(peer, frames, frames, 4800);
        bt_mixer_gain(&mixer.peers[peer], 1.5f, false);
        for (unsigned i = 0; i < frames; ++i) {
            double phase = (double)i * (0.04 + 0.016 * (double)peer);
            int16_t value = (int16_t)(26000.0 * sin(phase));
            encode_frame(data + i * 4u, value, (int16_t)-value);
        }
        assert(bt_mixer_push(&mixer, peer, data, sizeof(data)) == frames);
    }
    assert(bt_mixer_quantum(&mixer) == 960);
    bt_mixer_render(&mixer, out, frames);
    unsigned peak = 0;
    for (unsigned i = 0; i < frames; ++i) {
        assert(out[i * 2u] == -out[i * 2u + 1u]);
        assert(out[i * 2u] != INT16_MIN);
        unsigned value = (unsigned)abs(out[i * 2u]);
        if (value > peak) peak = value;
    }
    assert(peak > 28000u && peak < 32767u);
    printf("PASS three sine streams with limiter: peak=%u, 3840-byte render quantum\n", peak);

    bt_mixer_gain(&mixer.peers[0], 0.5f, false);
    bt_mixer_gain(&mixer.peers[1], 1.5f, true);
    bt_mixer_gain(&mixer.peers[2], 1.0f, false);
    pcm(0, frames, 10000);
    pcm(1, frames, 12000);
    pcm(2, frames, 3000);
    bt_mixer_render(&mixer, out, frames);
    assert(out[500] == 8000 && out[501] == -8000);
    assert(bt_mixer_buffered(&mixer.peers[1]) == 0);
    puts("PASS peer gain and mute isolation, muted ring continues draining");

    // A slot can be reused without retaining audio from the previous configuration.
    pcm(0, frames, 14000);
    open_peer(0, 480, 480, 1920);
    atomic_store(&mixer.connected, 1);
    atomic_store(&mixer.peers[1].active, false);
    atomic_store(&mixer.peers[2].active, false);
    bt_mixer_gain(&mixer.peers[0], 1.0f, false);
    pcm(0, 480, 1000);
    assert(bt_mixer_quantum(&mixer) == 480);
    bt_mixer_render(&mixer, out, 480);
    assert(out[0] == 1000 && out[1] == -1000);
    puts("PASS slot reuse and 20-to-10 ms transition flush old audio");
}

static void clock_drift(int delta) {
    assert(bt_mixer_init(&mixer));
    enum { PACKET = 480, TARGET = 1440 };
    open_peer(0, PACKET, TARGET, 4800);
    unsigned initial = delta > 0 ? 2300u : 1500u;
    int16_t out[PACKET * 2];
    for (unsigned i = 0; i < initial; ++i) pcm(0, 1, 6000);
    for (unsigned tick = 0; tick < 17000; ++tick) {
        unsigned input = tick % 10u == 0 ? (unsigned)(PACKET + delta) : PACKET;
        pcm(0, input, 6000);
        bt_mixer_render(&mixer, out, PACKET);
        assert(out[0] == 6000 && out[PACKET * 2 - 1] == -6000);
    }
    size_t fill = bt_mixer_buffered(&mixer.peers[0]);
    assert(fill >= (size_t)(TARGET - PACKET * 2) && fill <= (size_t)(TARGET + 1));
    assert(atomic_load(&mixer.peers[0].silence) == 0);
    assert(atomic_load(&mixer.peers[0].dropped) == 0);
    printf("PASS clock drift %c: initial=%u, final=%zu, zero underruns or overflow\n", delta > 0 ? '+' : '-', initial, fill);
}

static void wire_frames(void) {
    uint8_t bytes[BT_HEADER_SIZE];
    for (uint32_t size = 1920; size <= 3840; size *= 2) {
        const BTHeader request = {size, 2, 7, 55000};
        BTHeader response;
        assert(bt_header_encode(bytes, &request) == 0);
        assert(memcmp(bytes + 4, "BTH1", 4) == 0 && bytes[8] == 1);
        assert(bt_header_decode(bytes, &response) == 0);
        assert(response.length == size && response.channel == 2 && response.sequence == 7 && response.timestamp == 55000);
    }
    puts("PASS BTH1 24-byte wire header for 1920 and 3840 PCM payload bytes");
}

int main(void) {
    concurrent_wrap();
    mix_and_route();
    clock_drift(1);
    clock_drift(-1);
    wire_frames();
    return 0;
}
