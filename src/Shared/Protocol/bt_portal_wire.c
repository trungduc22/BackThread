#include "bt_portal_wire.h"
#include <string.h>

static uint16_t read_be16(const uint8_t *p) {
    return (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
}

static uint32_t read_be32(const uint8_t *p) {
    return ((uint32_t)p[0] << 24) |
           ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8) |
           (uint32_t)p[3];
}

static void write_be16(uint8_t *p, uint16_t v) {
    p[0] = (uint8_t)((v >> 8) & 0xFFu);
    p[1] = (uint8_t)(v & 0xFFu);
}

static void write_be32(uint8_t *p, uint32_t v) {
    p[0] = (uint8_t)((v >> 24) & 0xFFu);
    p[1] = (uint8_t)((v >> 16) & 0xFFu);
    p[2] = (uint8_t)((v >> 8) & 0xFFu);
    p[3] = (uint8_t)(v & 0xFFu);
}

int bt_portal_has_magic(const uint8_t *buf, size_t len) {
    if (!buf || len < 4u) return 0;
    return buf[0] == BT_PORTAL_MAGIC_0 &&
           buf[1] == BT_PORTAL_MAGIC_1 &&
           buf[2] == BT_PORTAL_MAGIC_2 &&
           buf[3] == BT_PORTAL_MAGIC_3;
}

int bt_portal_encode_header(uint8_t *out_hdr, size_t out_cap, const BTPortalFrameHeader *hdr) {
    if (!out_hdr || !hdr || out_cap < BT_PORTAL_HEADER_SIZE) return -1;
    out_hdr[0] = BT_PORTAL_MAGIC_0;
    out_hdr[1] = BT_PORTAL_MAGIC_1;
    out_hdr[2] = BT_PORTAL_MAGIC_2;
    out_hdr[3] = BT_PORTAL_MAGIC_3;
    write_be16(out_hdr + 4, hdr->portal_id);
    write_be16(out_hdr + 6, hdr->width);
    write_be16(out_hdr + 8, hdr->height);
    write_be16(out_hdr + 10, hdr->flags);
    write_be32(out_hdr + 12, hdr->seq);
    return 0;
}

int bt_portal_decode_header(const uint8_t *buf, size_t len, BTPortalFrameHeader *out_hdr) {
    if (!buf || !out_hdr || len < BT_PORTAL_HEADER_SIZE) return -1;
    if (!bt_portal_has_magic(buf, len)) return -1;

    uint16_t width = read_be16(buf + 6);
    uint16_t height = read_be16(buf + 8);
    if (width == 0u || height == 0u || width > 4096u || height > 4096u) return -1;

    out_hdr->portal_id = read_be16(buf + 4);
    out_hdr->width = width;
    out_hdr->height = height;
    out_hdr->flags = read_be16(buf + 10);
    out_hdr->seq = read_be32(buf + 12);
    return 0;
}

int bt_portal_validate_packet(const uint8_t *buf, size_t len, BTPortalFrameHeader *out_hdr, const uint8_t **out_jpeg, size_t *out_jpeg_len) {
    BTPortalFrameHeader hdr;
    if (bt_portal_decode_header(buf, len, &hdr) != 0) return -1;
    size_t payload_len = len - BT_PORTAL_HEADER_SIZE;
    if (payload_len == 0u || payload_len > BT_PORTAL_MAX_PAYLOAD_BYTES) return -1;
    if (out_hdr) *out_hdr = hdr;
    if (out_jpeg) *out_jpeg = buf + BT_PORTAL_HEADER_SIZE;
    if (out_jpeg_len) *out_jpeg_len = payload_len;
    return 0;
}
