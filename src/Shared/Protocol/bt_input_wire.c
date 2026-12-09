#include "bt_input_wire.h"
#include "bt_wire.h"
#include <string.h>

static void put16_le(uint8_t *p, uint16_t v) {
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
}

static void put32_le(uint8_t *p, uint32_t v) {
    put16_le(p, (uint16_t)(v & 0xFFFFu));
    put16_le(p + 2, (uint16_t)((v >> 16) & 0xFFFFu));
}

static int kind_valid(uint8_t kind) {
    return kind >= BT_INPUT_MOUSE_REL && kind <= BT_INPUT_RELEASE_ALL;
}

int bt_input_validate_utf8(const uint8_t *data, size_t len) {
    if (len == 0u) return 1;
    if (!data) return 0;

    size_t i = 0u;
    while (i < len) {
        uint8_t b0 = data[i];
        if (b0 <= 0x7Fu) {
            i += 1u;
        } else if (b0 >= 0xC2u && b0 <= 0xDFu) {
            if (i + 1u >= len) return 0;
            uint8_t b1 = data[i + 1u];
            if ((b1 & 0xC0u) != 0x80u) return 0;
            i += 2u;
        } else if (b0 >= 0xE0u && b0 <= 0xEFu) {
            if (i + 2u >= len) return 0;
            uint8_t b1 = data[i + 1u];
            uint8_t b2 = data[i + 2u];
            if ((b1 & 0xC0u) != 0x80u || (b2 & 0xC0u) != 0x80u) return 0;
            if (b0 == 0xE0u && b1 < 0xA0u) return 0; /* overlong */
            if (b0 == 0xEDu && b1 >= 0xA0u) return 0; /* UTF-16 surrogates U+D800..U+DFFF */
            i += 3u;
        } else if (b0 >= 0xF0u && b0 <= 0xF4u) {
            if (i + 3u >= len) return 0;
            uint8_t b1 = data[i + 1u];
            uint8_t b2 = data[i + 2u];
            uint8_t b3 = data[i + 3u];
            if ((b1 & 0xC0u) != 0x80u || (b2 & 0xC0u) != 0x80u || (b3 & 0xC0u) != 0x80u) return 0;
            if (b0 == 0xF0u && b1 < 0x90u) return 0; /* overlong */
            if (b0 == 0xF4u && b1 > 0x8Fu) return 0; /* > U+10FFFF */
            i += 4u;
        } else {
            return 0;
        }
    }
    return 1;
}

int bt_input_encode(
    uint8_t *out,
    size_t out_cap,
    const BTInputEvent *ev,
    const uint8_t *utf8,
    size_t utf8_len,
    size_t *written_out)
{
    if (!out || !ev) return -1;
    if (!kind_valid(ev->kind)) return -1;

    uint8_t version = ev->version == 0u ? (uint8_t)BT_INPUT_VERSION : ev->version;
    if (version != BT_INPUT_VERSION) return -1;

    uint16_t hid_or_len = ev->hid_usage;
    size_t extra_len = 0u;

    if (ev->kind == BT_INPUT_UNICODE_TEXT) {
        if (!utf8 || utf8_len == 0u || utf8_len > BT_INPUT_MAX_TEXT_BYTES) return -1;
        if (!bt_input_validate_utf8(utf8, utf8_len)) return -1;
        hid_or_len = (uint16_t)utf8_len;
        extra_len = utf8_len;
    } else {
        if (utf8_len != 0u) return -1;
        if ((ev->kind == BT_INPUT_EDGE_ENTER || ev->kind == BT_INPUT_EDGE_EXIT) && ev->flags > BT_INPUT_EDGE_BOTTOM) {
            return -1;
        }
    }

    size_t total = (size_t)BT_INPUT_HEADER_SIZE + extra_len;
    if (total > BT_INPUT_MAX_FRAME_SIZE || out_cap < total) return -1;

    out[0] = version;
    out[1] = ev->kind;
    put16_le(out + 2, ev->flags);
    put16_le(out + 4, hid_or_len);
    put16_le(out + 6, ev->modifiers);
    put32_le(out + 8, (uint32_t)ev->dx);
    put32_le(out + 12, (uint32_t)ev->dy);
    bt_put64(out + 16, ev->event_time_us);

    if (extra_len > 0u) {
        memcpy(out + BT_INPUT_HEADER_SIZE, utf8, extra_len);
    }

    if (written_out) {
        *written_out = total;
    }
    return 0;
}

int bt_input_decode(
    const uint8_t *in,
    size_t in_len,
    BTInputEvent *ev,
    const uint8_t **utf8_out,
    size_t *utf8_len_out)
{
    if (!in || !ev) return -1;
    if (in_len < BT_INPUT_HEADER_SIZE || in_len > BT_INPUT_MAX_FRAME_SIZE) return -1;

    uint8_t version = in[0];
    uint8_t kind = in[1];
    if (version != BT_INPUT_VERSION || !kind_valid(kind)) return -1;

    uint16_t flags = bt_u16(in + 2);
    uint16_t hid_usage = bt_u16(in + 4);
    uint16_t modifiers = bt_u16(in + 6);
    int32_t dx = (int32_t)bt_u32(in + 8);
    int32_t dy = (int32_t)bt_u32(in + 12);
    uint64_t ts = bt_u64(in + 16);

    const uint8_t *text_ptr = NULL;
    size_t text_len = 0u;

    if (kind == BT_INPUT_UNICODE_TEXT) {
        if (hid_usage == 0u || hid_usage > BT_INPUT_MAX_TEXT_BYTES) return -1;
        if (in_len != (size_t)BT_INPUT_HEADER_SIZE + (size_t)hid_usage) return -1;
        text_ptr = in + BT_INPUT_HEADER_SIZE;
        text_len = (size_t)hid_usage;
        if (!bt_input_validate_utf8(text_ptr, text_len)) return -1;
    } else {
        if (in_len != BT_INPUT_HEADER_SIZE) return -1;
        if ((kind == BT_INPUT_EDGE_ENTER || kind == BT_INPUT_EDGE_EXIT) && flags > BT_INPUT_EDGE_BOTTOM) {
            return -1;
        }
    }

    ev->version = version;
    ev->kind = kind;
    ev->flags = flags;
    ev->hid_usage = hid_usage;
    ev->modifiers = modifiers;
    ev->dx = dx;
    ev->dy = dy;
    ev->event_time_us = ts;

    if (utf8_out) *utf8_out = text_ptr;
    if (utf8_len_out) *utf8_len_out = text_len;
    return 0;
}
