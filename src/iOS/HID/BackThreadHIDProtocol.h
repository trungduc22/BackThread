#ifndef BACKTHREAD_HID_PROTOCOL_H
#define BACKTHREAD_HID_PROTOCOL_H

#include <stdint.h>

#define BT_HID_MAGIC 0x42544844u /* "BTHD" */
#define BT_HID_SOCKET_PATH "/var/mobile/Library/Caches/backthread_hid.sock"
#define BT_HID_TCP_PORT 23458u
#define BT_HID_MAX_PAYLOAD 4096u

typedef enum {
    BT_HID_MSG_PING = 1,
    BT_HID_MSG_PONG = 2,
    BT_HID_MSG_MOVE = 3,
    BT_HID_MSG_MOUSE_DOWN = 4,
    BT_HID_MSG_MOUSE_UP = 5,
    BT_HID_MSG_WHEEL = 6,
    BT_HID_MSG_KEY_DOWN = 7,
    BT_HID_MSG_KEY_UP = 8,
    BT_HID_MSG_UNICODE = 9,
    BT_HID_MSG_DRAG_PILL = 10,
    BT_HID_MSG_SET_EDGES = 11,
    BT_HID_MSG_RELEASE = 12,
    BT_HID_MSG_EDGE_CROSS = 13,
    BT_HID_MSG_EDGE_ENTER = 14
} BTHidMsgType;

enum {
    BT_HID_EDGE_LEFT   = 1u << 0,
    BT_HID_EDGE_RIGHT  = 1u << 1,
    BT_HID_EDGE_TOP    = 1u << 2,
    BT_HID_EDGE_BOTTOM = 1u << 3
};

typedef struct __attribute__((packed)) {
    uint32_t magic;
    uint16_t type;
    uint16_t flags;
    uint32_t payloadLen;
    int32_t x;
    int32_t y;
    int32_t dx;
    int32_t dy;
    uint32_t code;
    uint32_t modifiers;
    uint32_t extra;
} BTHidIpcPacket;

#endif /* BACKTHREAD_HID_PROTOCOL_H */
