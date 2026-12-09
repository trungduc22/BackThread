#ifndef BT_INPUT_WIRE_H
#define BT_INPUT_WIRE_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define BT_CHANNEL_INPUT 8u
#define BT_INPUT_HEADER_SIZE 24u
#define BT_INPUT_VERSION 1u
#define BT_INPUT_MAX_TEXT_BYTES 1024u
#define BT_INPUT_MAX_FRAME_SIZE 4096u

typedef enum {
    BT_INPUT_MOUSE_REL    = 1,
    BT_INPUT_MOUSE_ABS    = 2,
    BT_INPUT_MOUSE_BUTTON = 3,
    BT_INPUT_MOUSE_WHEEL  = 4,
    BT_INPUT_KEY          = 5,
    BT_INPUT_UNICODE_TEXT = 6,
    BT_INPUT_EDGE_ENTER   = 7,
    BT_INPUT_EDGE_EXIT    = 8,
    BT_INPUT_HEARTBEAT    = 9,
    BT_INPUT_RELEASE_ALL  = 10
} BTInputKind;

typedef enum {
    BT_INPUT_EDGE_LEFT   = 0,
    BT_INPUT_EDGE_RIGHT  = 1,
    BT_INPUT_EDGE_TOP    = 2,
    BT_INPUT_EDGE_BOTTOM = 3
} BTInputEdge;

/* Flags bitmask (for KEY / MOUSE_BUTTON / MOUSE_WHEEL / MOUSE_REL). */
#define BT_INPUT_FLAG_PRESSED      0x0001u
#define BT_INPUT_FLAG_REPEAT       0x0002u
#define BT_INPUT_FLAG_HIGHRES      0x0004u
#define BT_INPUT_FLAG_SWAP_CTRLCMD 0x0008u

/* Modifiers bitmask (matches USB HID boot keyboard modifiers + lock states). */
#define BT_MOD_LCTRL    0x0001u
#define BT_MOD_LSHIFT   0x0002u
#define BT_MOD_LALT     0x0004u
#define BT_MOD_LMETA    0x0008u
#define BT_MOD_RCTRL    0x0010u
#define BT_MOD_RSHIFT   0x0020u
#define BT_MOD_RALT     0x0040u
#define BT_MOD_RMETA    0x0080u
#define BT_MOD_CAPSLOCK 0x0100u
#define BT_MOD_NUMLOCK  0x0200u

/* Mouse button identifiers in hid_usage when kind == BT_INPUT_MOUSE_BUTTON. */
#define BT_MOUSE_BUTTON_LEFT   1u
#define BT_MOUSE_BUTTON_RIGHT  2u
#define BT_MOUSE_BUTTON_MIDDLE 3u
#define BT_MOUSE_BUTTON_X1     4u
#define BT_MOUSE_BUTTON_X2     5u

/*
 * Compact 24-byte little-endian binary wire event for LogicalChannel.Input (channel 8):
 *   [0]      uint8_t  version       (BT_INPUT_VERSION = 1)
 *   [1]      uint8_t  kind          (BTInputKind 1..10)
 *   [2..3]   uint16_t flags         (flags or BTInputEdge for EDGE_ENTER/EDGE_EXIT)
 *   [4..5]   uint16_t hid_usage     (USB HID usage 0x07, mouse button, or UTF-8 text byte length)
 *   [6..7]   uint16_t modifiers     (BT_MOD_* bitmask)
 *   [8..11]  int32_t  dx            (relative dx, normalized 0..65535 X, or horizontal wheel)
 *   [12..15] int32_t  dy            (relative dy, normalized 0..65535 Y, or vertical wheel)
 *   [16..23] uint64_t event_time_us (monotonic microseconds)
 *   [24..24+text_len) optional UTF-8 bytes ONLY when kind == BT_INPUT_UNICODE_TEXT
 */
typedef struct {
    uint8_t  version;
    uint8_t  kind;
    uint16_t flags;
    uint16_t hid_usage;
    uint16_t modifiers;
    int32_t  dx;
    int32_t  dy;
    uint64_t event_time_us;
} BTInputEvent;

/* Returns 1 if [data, data+len) is valid UTF-8 (empty is valid), 0 otherwise. */
int bt_input_validate_utf8(const uint8_t *data, size_t len);

/*
 * Encodes an input event (and optional UTF-8 text when kind == BT_INPUT_UNICODE_TEXT) into out.
 * Returns 0 on success and sets *written_out (if non-NULL); returns -1 on invalid input or small buffer.
 */
int bt_input_encode(
    uint8_t *out,
    size_t out_cap,
    const BTInputEvent *ev,
    const uint8_t *utf8,
    size_t utf8_len,
    size_t *written_out);

/*
 * Decodes a binary input frame from [in, in+in_len) into ev (and sets *utf8_out / *utf8_len_out
 * to point inside `in` for BT_INPUT_UNICODE_TEXT). Returns 0 on success, -1 on invalid/malformed frame.
 */
int bt_input_decode(
    const uint8_t *in,
    size_t in_len,
    BTInputEvent *ev,
    const uint8_t **utf8_out,
    size_t *utf8_len_out);

#ifdef __cplusplus
}
#endif

#endif /* BT_INPUT_WIRE_H */
