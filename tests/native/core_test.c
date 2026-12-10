#include "../../src/Shared/Protocol/bt_wire.h"
#include "../../src/Shared/Protocol/bt_input_wire.h"
#include "../../src/Shared/Protocol/bt_spatial_dsp.h"
#include "../../src/Shared/Protocol/bt_portal_wire.h"
#include "../../src/iOS/AudioReceiver/BTPcmRing.h"
#include <assert.h>
#include <math.h>
#include <stdio.h>
#include <string.h>

static void test_input_wire(void) {
    assert(BT_INPUT_HEADER_SIZE == 24u);

    uint8_t buf[BT_INPUT_MAX_FRAME_SIZE];
    size_t written = 0u;
    BTInputEvent ev_out;
    const uint8_t *utf8_out = NULL;
    size_t utf8_len = 0u;

    /* 1. Relative mouse movement with negative dx/dy */
    BTInputEvent rel = {
        .version = BT_INPUT_VERSION,
        .kind = BT_INPUT_MOUSE_REL,
        .flags = 0u,
        .hid_usage = 0u,
        .modifiers = BT_MOD_LSHIFT,
        .dx = -42,
        .dy = 17,
        .event_time_us = 0x0102030405060708ULL
    };
    assert(bt_input_encode(buf, sizeof(buf), &rel, NULL, 0u, &written) == 0);
    assert(written == 24u);
    assert(bt_input_decode(buf, written, &ev_out, &utf8_out, &utf8_len) == 0);
    assert(ev_out.version == BT_INPUT_VERSION);
    assert(ev_out.kind == BT_INPUT_MOUSE_REL);
    assert(ev_out.modifiers == BT_MOD_LSHIFT);
    assert(ev_out.dx == -42 && ev_out.dy == 17);
    assert(ev_out.event_time_us == 0x0102030405060708ULL);
    assert(utf8_out == NULL && utf8_len == 0u);

    /* Reject trailing garbage on fixed 24-byte events */
    buf[24] = 0xAAu;
    assert(bt_input_decode(buf, 25u, &ev_out, &utf8_out, &utf8_len) != 0);

    /* 2. Key event (USB HID 'C' = 0x06 + LCtrl + SwapCtrlCmd) */
    BTInputEvent key_ev = {
        .version = 0u, /* 0 defaults to BT_INPUT_VERSION */
        .kind = BT_INPUT_KEY,
        .flags = BT_INPUT_FLAG_PRESSED | BT_INPUT_FLAG_SWAP_CTRLCMD,
        .hid_usage = 0x06u,
        .modifiers = BT_MOD_LCTRL,
        .dx = 0,
        .dy = 0,
        .event_time_us = 123456789ULL
    };
    assert(bt_input_encode(buf, sizeof(buf), &key_ev, NULL, 0u, &written) == 0);
    assert(written == 24u);
    assert(bt_input_decode(buf, written, &ev_out, NULL, NULL) == 0);
    assert(ev_out.version == BT_INPUT_VERSION && ev_out.kind == BT_INPUT_KEY);
    assert(ev_out.flags == (BT_INPUT_FLAG_PRESSED | BT_INPUT_FLAG_SWAP_CTRLCMD));
    assert(ev_out.hid_usage == 0x06u && ev_out.modifiers == BT_MOD_LCTRL);

    /* 3. Vietnamese UTF-8 Unicode text commit */
    const char *vi = "Ti\xE1\xBA\xBFng Vi\xE1\xBB\x87t \xC4\x83\xC3\xA2\xC4\x91\xC3\xAA\xC3\xB4\xC6\xA1\xC6\xB0 \xF0\x9F\x9A\x80";
    size_t vi_len = strlen(vi);
    BTInputEvent text_ev = {
        .version = BT_INPUT_VERSION,
        .kind = BT_INPUT_UNICODE_TEXT,
        .flags = 0u,
        .hid_usage = 0u,
        .modifiers = 0u,
        .dx = 0,
        .dy = 0,
        .event_time_us = 999999ULL
    };
    assert(bt_input_encode(buf, sizeof(buf), &text_ev, (const uint8_t *)vi, vi_len, &written) == 0);
    assert(written == BT_INPUT_HEADER_SIZE + vi_len);
    assert(bt_input_decode(buf, written, &ev_out, &utf8_out, &utf8_len) == 0);
    assert(ev_out.kind == BT_INPUT_UNICODE_TEXT);
    assert(ev_out.hid_usage == vi_len && utf8_len == vi_len);
    assert(memcmp(utf8_out, vi, vi_len) == 0);

    /* 4. Reject empty or invalid UTF-8 (overlong, surrogate, truncated) */
    assert(bt_input_encode(buf, sizeof(buf), &text_ev, NULL, 0u, &written) != 0);
    const uint8_t bad_overlong[2] = {0xC0u, 0xAFu};
    const uint8_t bad_surrogate[3] = {0xEDu, 0xA0u, 0x80u};
    const uint8_t bad_truncated[2] = {0xE1u, 0xBAu};
    assert(bt_input_encode(buf, sizeof(buf), &text_ev, bad_overlong, sizeof(bad_overlong), &written) != 0);
    assert(bt_input_encode(buf, sizeof(buf), &text_ev, bad_surrogate, sizeof(bad_surrogate), &written) != 0);
    assert(bt_input_encode(buf, sizeof(buf), &text_ev, bad_truncated, sizeof(bad_truncated), &written) != 0);

    /* 5. Edge enter / exit validation + heartbeat + release-all */
    BTInputEvent enter_ev = {
        .version = BT_INPUT_VERSION,
        .kind = BT_INPUT_EDGE_ENTER,
        .flags = BT_INPUT_EDGE_RIGHT,
        .hid_usage = 0u,
        .modifiers = 0u,
        .dx = 0,
        .dy = 32768,
        .event_time_us = 42ULL
    };
    assert(bt_input_encode(buf, sizeof(buf), &enter_ev, NULL, 0u, &written) == 0);
    assert(bt_input_decode(buf, written, &ev_out, NULL, NULL) == 0);
    assert(ev_out.flags == BT_INPUT_EDGE_RIGHT && ev_out.dy == 32768);

    BTInputEvent bad_edge = enter_ev;
    bad_edge.flags = 9u;
    assert(bt_input_encode(buf, sizeof(buf), &bad_edge, NULL, 0u, &written) != 0);

    BTInputEvent hb = {.version = 1u, .kind = BT_INPUT_HEARTBEAT, .event_time_us = 1000ULL};
    BTInputEvent rel_all = {.version = 1u, .kind = BT_INPUT_RELEASE_ALL, .event_time_us = 2000ULL};
    assert(bt_input_encode(buf, sizeof(buf), &hb, NULL, 0u, &written) == 0 && written == 24u);
    assert(bt_input_decode(buf, written, &ev_out, NULL, NULL) == 0 && ev_out.kind == BT_INPUT_HEARTBEAT);
    assert(bt_input_encode(buf, sizeof(buf), &rel_all, NULL, 0u, &written) == 0 && written == 24u);
    assert(bt_input_decode(buf, written, &ev_out, NULL, NULL) == 0 && ev_out.kind == BT_INPUT_RELEASE_ALL);

    /* 6. Reject buffer too small, invalid version, invalid kind */
    assert(bt_input_encode(buf, 23u, &rel, NULL, 0u, &written) != 0);
    assert(bt_input_decode(buf, 23u, &ev_out, NULL, NULL) != 0);
    buf[0] = 2u;
    assert(bt_input_decode(buf, 24u, &ev_out, NULL, NULL) != 0);
    buf[0] = 1u;
    buf[1] = 0u;
    assert(bt_input_decode(buf, 24u, &ev_out, NULL, NULL) != 0);
    buf[1] = 11u;
    assert(bt_input_decode(buf, 24u, &ev_out, NULL, NULL) != 0);
}

static void test_spatial_dsp(void) {
    assert(bt_spatial_role_from_name("FL") == BT_SPATIAL_FL);
    assert(bt_spatial_role_from_name("FrontRight") == BT_SPATIAL_FR);
    assert(bt_spatial_role_from_name("Center") == BT_SPATIAL_CENTER);
    assert(bt_spatial_role_from_name("SL") == BT_SPATIAL_SL);
    assert(bt_spatial_role_from_name("sr") == BT_SPATIAL_SR);
    assert(bt_spatial_role_from_name("sub") == BT_SPATIAL_SUB);
    assert(bt_spatial_role_from_name("unknown") == BT_SPATIAL_STEREO);
    assert(strcmp(bt_spatial_role_name(BT_SPATIAL_SUB), "sub") == 0);

    /* FL / FR / MONO / SL / SR matrix */
    BTSpatialState st;
    bt_spatial_init(&st, BT_SPATIAL_FL);
    float fl_buf[4] = {0.6f, -0.4f, -0.2f, 0.8f};
    bt_spatial_apply_f32(&st, fl_buf, 2u);
    assert(fabsf(fl_buf[0] - 0.6f) < 1e-5f && fabsf(fl_buf[1] - 0.6f) < 1e-5f);
    assert(fabsf(fl_buf[2] + 0.2f) < 1e-5f && fabsf(fl_buf[3] + 0.2f) < 1e-5f);

    bt_spatial_set_role(&st, BT_SPATIAL_FR);
    float fr_buf[2] = {0.6f, -0.4f};
    bt_spatial_apply_f32(&st, fr_buf, 1u);
    assert(fabsf(fr_buf[0] + 0.4f) < 1e-5f && fabsf(fr_buf[1] + 0.4f) < 1e-5f);

    bt_spatial_set_role(&st, BT_SPATIAL_MONO);
    float mono_buf[2] = {0.6f, -0.2f};
    bt_spatial_apply_f32(&st, mono_buf, 1u);
    assert(fabsf(mono_buf[0] - 0.2f) < 1e-5f && fabsf(mono_buf[1] - 0.2f) < 1e-5f);

    bt_spatial_set_role(&st, BT_SPATIAL_SL);
    float sl_buf[2] = {0.8f, 0.2f};
    bt_spatial_apply_f32(&st, sl_buf, 1u);
    float exp_sl = 0.70710678f * 0.8f - 0.5f * 0.2f;
    assert(fabsf(sl_buf[0] - exp_sl) < 1e-4f && fabsf(sl_buf[1] - exp_sl) < 1e-4f);

    bt_spatial_set_role(&st, BT_SPATIAL_SR);
    float sr_buf[2] = {0.8f, 0.2f};
    bt_spatial_apply_f32(&st, sr_buf, 1u);
    float exp_sr = 0.70710678f * 0.2f - 0.5f * 0.8f;
    assert(fabsf(sr_buf[0] - exp_sr) < 1e-4f && fabsf(sr_buf[1] - exp_sr) < 1e-4f);

    /* Center 120 Hz HPF rejects DC after settling and passes 1 kHz */
    bt_spatial_set_role(&st, BT_SPATIAL_CENTER);
    float dc[4800 * 2];
    for (size_t i = 0; i < 4800u * 2u; ++i) dc[i] = 0.5f;
    bt_spatial_apply_f32(&st, dc, 4800u);
    assert(fabsf(dc[4799u * 2u]) < 0.02f);

    bt_spatial_reset(&st);
    float hi[480 * 2];
    for (size_t i = 0; i < 480u; ++i) {
        float s = 0.5f * sinf(2.0f * 3.14159265f * 1000.0f * (float)i / 48000.0f);
        hi[i * 2u] = hi[i * 2u + 1u] = s;
    }
    bt_spatial_apply_f32(&st, hi, 480u);
    float peak_hi = 0.0f;
    for (size_t i = 240u; i < 480u; ++i) {
        float a = fabsf(hi[i * 2u]);
        if (a > peak_hi) peak_hi = a;
    }
    assert(peak_hi > 0.45f);

    /* Sub 120 Hz LPF passes 60 Hz strongly and attenuates 2 kHz > 24 dB */
    bt_spatial_set_role(&st, BT_SPATIAL_SUB);
    float lo[1600 * 2];
    for (size_t i = 0; i < 1600u; ++i) {
        float s = 0.5f * sinf(2.0f * 3.14159265f * 60.0f * (float)i / 48000.0f);
        lo[i * 2u] = lo[i * 2u + 1u] = s;
    }
    bt_spatial_apply_f32(&st, lo, 1600u);
    float peak_lo = 0.0f;
    for (size_t i = 800u; i < 1600u; ++i) {
        float a = fabsf(lo[i * 2u]);
        if (a > peak_lo) peak_lo = a;
    }
    assert(peak_lo > 0.40f);

    bt_spatial_reset(&st);
    float rej[1600 * 2];
    for (size_t i = 0; i < 1600u; ++i) {
        float s = 0.5f * sinf(2.0f * 3.14159265f * 2000.0f * (float)i / 48000.0f);
        rej[i * 2u] = rej[i * 2u + 1u] = s;
    }
    bt_spatial_apply_f32(&st, rej, 1600u);
    float peak_rej = 0.0f;
    for (size_t i = 800u; i < 1600u; ++i) {
        float a = fabsf(rej[i * 2u]);
        if (a > peak_rej) peak_rej = a;
    }
    assert(peak_rej < 0.02f);

    /* Mute / Gain */
    bt_spatial_set_role(&st, BT_SPATIAL_STEREO);
    bt_spatial_set_gain(&st, 0.5f, true);
    int16_t s16[4] = {10000, -10000, 4000, -4000};
    bt_spatial_apply_s16(&st, s16, 2u);
    assert(s16[0] == 0 && s16[1] == 0 && s16[2] == 0 && s16[3] == 0);

    /* Ting chime non-zero and decays cleanly */
    int16_t ting[960 * 2];
    bt_spatial_generate_ting_s16(ting, 960u, 240u, 16800u, 659u);
    int16_t max_ting = 0;
    for (size_t i = 0; i < 960u * 2u; ++i) {
        int a = ting[i] < 0 ? -ting[i] : ting[i];
        if (a > max_ting) max_ting = (int16_t)a;
    }
    assert(max_ting > 5000);
}

int main(void) {
    assert(BT_HEADER_SIZE == 24);

    uint8_t header[24];
    BTHeader in = {1920, 2, 0x10203040, 0x0102030405060708ULL}, out;
    assert(bt_header_encode(header, &in) == 0);
    assert(header[4] == 'B' && header[5] == 'T' && header[6] == 'H' && header[7] == '1');
    assert(bt_header_decode(header, &out) == 0);
    assert(out.sequence == in.sequence && out.timestamp == in.timestamp && out.channel == 2);

    header[8] = 2; assert(bt_header_decode(header, &out) != 0);
    header[8] = 1; header[0] = 255; header[1] = 255; assert(bt_header_decode(header, &out) != 0);

    // Channel 7 (Diagnostics) allows up to 65536 bytes; channel 6 (Files) up to 32808; channel 8 (Input) up to 4096; channels 0/9 invalid.
    BTHeader media_ok = {65536, 7, 1, 999}; assert(bt_header_encode(header, &media_ok) == 0 && bt_header_decode(header, &out) == 0 && out.channel == 7 && out.length == 65536);
    BTHeader media_bad = {65537, 7, 2, 999}; assert(bt_header_encode(header, &media_bad) != 0);
    BTHeader file_ok = {32808, 6, 3, 0}; assert(bt_header_encode(header, &file_ok) == 0);
    BTHeader file_bad = {32809, 6, 4, 0}; assert(bt_header_encode(header, &file_bad) != 0);
    BTHeader input_ok = {4096, 8, 5, 777}; assert(bt_header_encode(header, &input_ok) == 0 && bt_header_decode(header, &out) == 0 && out.channel == 8 && out.length == 4096);
    BTHeader input_bad = {4097, 8, 6, 777}; assert(bt_header_encode(header, &input_bad) != 0);
    BTHeader ch0 = {16, 0, 1, 0}; assert(bt_header_encode(header, &ch0) != 0);
    BTHeader ch9 = {16, 9, 1, 0}; assert(bt_header_encode(header, &ch9) != 0);

    test_input_wire();
    test_spatial_dsp();

    /* Stage 5: BTP1 portal frame wire encoding, decode & corruption guards */
    uint8_t portal_pkt[BT_PORTAL_HEADER_SIZE + 4u];
    BTPortalFrameHeader ph_in = { .portal_id = 7u, .width = 640u, .height = 480u, .flags = BT_PORTAL_FLAG_JPEG | BT_PORTAL_FLAG_KEYFRAME, .seq = 42u };
    assert(bt_portal_encode_header(portal_pkt, sizeof(portal_pkt), &ph_in) == 0);
    portal_pkt[16] = 0xFFu; portal_pkt[17] = 0xD8u; portal_pkt[18] = 0xFFu; portal_pkt[19] = 0xD9u;
    assert(bt_portal_has_magic(portal_pkt, sizeof(portal_pkt)) == 1);
    BTPortalFrameHeader ph_out = {0};
    const uint8_t *jpeg_out = NULL;
    size_t jpeg_len = 0u;
    assert(bt_portal_validate_packet(portal_pkt, sizeof(portal_pkt), &ph_out, &jpeg_out, &jpeg_len) == 0);
    assert(ph_out.portal_id == 7u && ph_out.width == 640u && ph_out.height == 480u && ph_out.seq == 42u);
    assert(jpeg_len == 4u && jpeg_out == portal_pkt + 16);
    assert(bt_portal_validate_packet(portal_pkt, BT_PORTAL_HEADER_SIZE, &ph_out, &jpeg_out, &jpeg_len) != 0); /* empty payload rejected */
    portal_pkt[0] = 'X';
    assert(bt_portal_decode_header(portal_pkt, sizeof(portal_pkt), &ph_out) != 0); /* bad magic rejected */
    portal_pkt[0] = 'B'; portal_pkt[6] = 0u; portal_pkt[7] = 0u;
    assert(bt_portal_decode_header(portal_pkt, sizeof(portal_pkt), &ph_out) != 0); /* zero width rejected */

    static BTMixer mixer;
    assert(BT_MAX_PEERS == 8);
    assert(bt_mixer_init(&mixer));
    bt_mixer_configure(&mixer.peers[0], 480, 480, 4800);
    atomic_store(&mixer.peers[0].active, true);
    uint8_t frame[1920];
    for (size_t i = 0; i < sizeof(frame); i += 2u) {
        frame[i] = 0x00;
        frame[i + 1u] = 0x10;
    }
    assert(bt_mixer_push(&mixer, 0, frame, sizeof(frame)) == 480);
    int16_t output[960];
    bt_mixer_render(&mixer, output, 480);
    for (size_t i = 0; i < 960u; ++i) assert(output[i] == 4096);

    /* Peer slot 7 (8th speaker) with spatial FL role */
    bt_mixer_configure(&mixer.peers[7], 480, 480, 4800);
    bt_mixer_set_spatial_role(&mixer.peers[7], BT_SPATIAL_FL);
    atomic_store(&mixer.peers[7].active, true);
    uint8_t asym[1920];
    for (size_t f = 0; f < 480u; ++f) {
        asym[f * 4u + 0u] = 0x00; asym[f * 4u + 1u] = 0x20; /* L = 8192 */
        asym[f * 4u + 2u] = 0x00; asym[f * 4u + 3u] = 0x00; /* R = 0 */
    }
    assert(bt_mixer_push(&mixer, 7, asym, sizeof(asym)) == 480);
    bt_mixer_render(&mixer, output, 480);
    assert(output[0] == 8192 && output[1] == 8192);

    /* Minor target change while active must NOT flush buffered PCM */
    assert(bt_mixer_push(&mixer, 0, frame, sizeof(frame)) == 480);
    size_t buffered_before = bt_mixer_buffered(&mixer.peers[0]);
    assert(buffered_before == 480);
    bt_mixer_configure(&mixer.peers[0], 480, 960, 4800);
    assert(bt_mixer_buffered(&mixer.peers[0]) == buffered_before);

    puts("PASS native protocol, input wire, spatial DSP, and PCM ring");
    return 0;
}
