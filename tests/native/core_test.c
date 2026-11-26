#include "../../src/Shared/Protocol/bt_wire.h"
#include "../../src/iOS/AudioReceiver/BTPcmRing.h"
#include <assert.h>
#include <stdio.h>
#include <string.h>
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

    // Channel 7 (Media) allows up to 65536 bytes; channel 6 (Files) up to 32808; channels 0/8 invalid.
    BTHeader media_ok = {65536, 7, 1, 999}; assert(bt_header_encode(header, &media_ok) == 0 && bt_header_decode(header, &out) == 0 && out.channel == 7 && out.length == 65536);
    BTHeader media_bad = {65537, 7, 2, 999}; assert(bt_header_encode(header, &media_bad) != 0);
    BTHeader file_ok = {32808, 6, 3, 0}; assert(bt_header_encode(header, &file_ok) == 0);
    BTHeader file_bad = {32809, 6, 4, 0}; assert(bt_header_encode(header, &file_bad) != 0);
    BTHeader ch0 = {16, 0, 1, 0}; assert(bt_header_encode(header, &ch0) != 0);
    BTHeader ch8 = {16, 8, 1, 0}; assert(bt_header_encode(header, &ch8) != 0);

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
    puts("PASS native protocol and PCM ring");
    return 0;
}
