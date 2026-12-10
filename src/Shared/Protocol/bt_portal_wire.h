#ifndef BT_PORTAL_WIRE_H
#define BT_PORTAL_WIRE_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define BT_PORTAL_MAGIC_0 'B'
#define BT_PORTAL_MAGIC_1 'T'
#define BT_PORTAL_MAGIC_2 'P'
#define BT_PORTAL_MAGIC_3 '1'
#define BT_PORTAL_HEADER_SIZE 16u
#define BT_PORTAL_MAX_PAYLOAD_BYTES (2u * 1024u * 1024u)

enum {
    BT_PORTAL_FLAG_JPEG = 1u << 0,
    BT_PORTAL_FLAG_KEYFRAME = 1u << 1
};

typedef struct BTPortalFrameHeader {
    uint16_t portal_id;
    uint16_t width;
    uint16_t height;
    uint16_t flags;
    uint32_t seq;
} BTPortalFrameHeader;

int bt_portal_has_magic(const uint8_t *buf, size_t len);
int bt_portal_encode_header(uint8_t *out_hdr, size_t out_cap, const BTPortalFrameHeader *hdr);
int bt_portal_decode_header(const uint8_t *buf, size_t len, BTPortalFrameHeader *out_hdr);
int bt_portal_validate_packet(const uint8_t *buf, size_t len, BTPortalFrameHeader *out_hdr, const uint8_t **out_jpeg, size_t *out_jpeg_len);

#ifdef __cplusplus
}
#endif

#endif
