#include "../../src/Shared/Protocol/bt_wire.h"
#include "../../src/Shared/Protocol/bt_input_wire.h"
#include "../../src/iOS/AudioReceiver/BTPcmRing.h"
#include <assert.h>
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

    static BTMixer mixer;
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
    puts("PASS native protocol, input wire, and PCM ring");
    return 0;
}
