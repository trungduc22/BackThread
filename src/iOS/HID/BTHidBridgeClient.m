#import "BTHidBridgeClient.h"

#if BT_BUILD_ROOTED

#import "BackThreadHIDProtocol.h"
#import "bt_input_wire.h"

#include <errno.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

@implementation BTHidBridgeClient {
    dispatch_queue_t _queue;
    int _fd;
    BOOL _tweakConnected;
    BOOL _hidAvailable;
    NSString *_statusSummary;
    uint32_t _lastEdgesMask;
    uint16_t _lastRightClickMode;
    dispatch_source_t _readSource;
}

+ (instancetype)shared {
    static BTHidBridgeClient *instance = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        instance = [BTHidBridgeClient new];
    });
    return instance;
}

- (instancetype)init {
    if ((self = [super init])) {
        _queue = dispatch_queue_create("app.backthread.ios.hidbridge", DISPATCH_QUEUE_SERIAL);
        _fd = -1;
        _statusSummary = @"Checking SpringBoard tweak...";
    }
    return self;
}

- (BOOL)tweakConnected { @synchronized(self) { return _tweakConnected; } }
- (BOOL)hidAvailable { @synchronized(self) { return _hidAvailable; } }
- (NSString *)statusSummary { @synchronized(self) { return _statusSummary; } }

static BOOL bt_hid_write_exact(int fd, const void *buf, size_t len) {
    const uint8_t *p = (const uint8_t *)buf;
    size_t sent = 0;
    while (sent < len) {
        ssize_t n = write(fd, p + sent, len - sent);
        if (n <= 0) {
            if (n < 0 && errno == EINTR) continue;
            return NO;
        }
        sent += (size_t)n;
    }
    return YES;
}

- (BOOL)ensureConnectedLocked {
    if (_fd >= 0) return YES;

    int yes = 1;
    int unixErr = 0;
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd >= 0) {
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, sizeof(yes));
        struct sockaddr_un addr;
        memset(&addr, 0, sizeof(addr));
        addr.sun_family = AF_UNIX;
        strncpy(addr.sun_path, BT_HID_SOCKET_PATH, sizeof(addr.sun_path) - 1);
        if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) == 0) {
            _fd = fd;
        } else {
            unixErr = errno;
            close(fd);
        }
    } else {
        unixErr = errno;
    }

    int tcpErr = 0;
    if (_fd < 0) {
        int tfd = socket(AF_INET, SOCK_STREAM, 0);
        if (tfd >= 0) {
            setsockopt(tfd, SOL_SOCKET, SO_NOSIGPIPE, &yes, sizeof(yes));
            setsockopt(tfd, IPPROTO_TCP, TCP_NODELAY, &yes, sizeof(yes));
            struct sockaddr_in sin;
            memset(&sin, 0, sizeof(sin));
            sin.sin_len = sizeof(sin);
            sin.sin_family = AF_INET;
            sin.sin_port = htons((uint16_t)BT_HID_TCP_PORT);
            sin.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            if (connect(tfd, (struct sockaddr *)&sin, sizeof(sin)) == 0) {
                _fd = tfd;
            } else {
                tcpErr = errno;
                close(tfd);
            }
        } else {
            tcpErr = errno;
        }
    }

    if (_fd < 0) {
        @synchronized(self) {
            _tweakConnected = NO;
            _hidAvailable = NO;
            _statusSummary = [NSString stringWithFormat:@"Tweak not running — Respring needed (unix=%d tcp=%d)", unixErr, tcpErr];
        }
        return NO;
    }

    [self startReadSourceLocked];

    if (_lastEdgesMask != 0 || _lastRightClickMode != 0) {
        BTHidIpcPacket edges;
        memset(&edges, 0, sizeof(edges));
        edges.magic = BT_HID_MAGIC;
        edges.type = BT_HID_MSG_SET_EDGES;
        edges.flags = _lastRightClickMode;
        edges.extra = _lastEdgesMask;
        [self sendPacketLocked:&edges payload:NULL];
    }

    @synchronized(self) {
        _tweakConnected = YES;
        _statusSummary = @"SpringBoard HID Tweak connected";
    }
    return YES;
}

- (void)closeLocked {
    if (_readSource) {
        dispatch_source_cancel(_readSource);
        _readSource = nil;
    }
    if (_fd >= 0) {
        close(_fd);
        _fd = -1;
    }
    @synchronized(self) {
        _tweakConnected = NO;
    }
}

- (void)startReadSourceLocked {
    if (_readSource) {
        dispatch_source_cancel(_readSource);
        _readSource = nil;
    }
    int fd = _fd;
    if (fd < 0) return;
    _readSource = dispatch_source_create(DISPATCH_SOURCE_TYPE_READ, (uintptr_t)fd, 0, _queue);
    __weak typeof(self) weakSelf = self;
    dispatch_source_set_event_handler(_readSource, ^{
        BTHidBridgeClient *strong = weakSelf;
        if (!strong || strong->_fd != fd) return;

        BTHidIpcPacket pkt;
        uint8_t *p = (uint8_t *)&pkt;
        size_t got = 0;
        while (got < sizeof(pkt)) {
            ssize_t n = read(fd, p + got, sizeof(pkt) - got);
            if (n <= 0) {
                if (n < 0 && errno == EINTR) continue;
                [strong closeLocked];
                return;
            }
            got += (size_t)n;
        }
        if (pkt.magic != BT_HID_MAGIC || pkt.payloadLen > BT_HID_MAX_PAYLOAD) {
            [strong closeLocked];
            return;
        }
        if (pkt.payloadLen > 0) {
            NSMutableData *discard = [NSMutableData dataWithLength:pkt.payloadLen];
            uint8_t *dp = discard.mutableBytes;
            size_t dgot = 0;
            while (dgot < pkt.payloadLen) {
                ssize_t n = read(fd, dp + dgot, pkt.payloadLen - dgot);
                if (n <= 0) {
                    if (n < 0 && errno == EINTR) continue;
                    [strong closeLocked];
                    return;
                }
                dgot += (size_t)n;
            }
        }

        if (pkt.type == BT_HID_MSG_PONG) {
            BOOL avail = (pkt.extra != 0);
            @synchronized(strong) {
                strong->_tweakConnected = YES;
                strong->_hidAvailable = avail;
                strong->_statusSummary = avail ? @"HID Tweak: Active (Cursor + Touch + Keys)" : @"Tweak overlay active (IOKit unavailable)";
            }
        } else if (pkt.type == BT_HID_MSG_EDGE_CROSS) {
            void (^cb)(uint8_t, uint16_t) = strong.onEdgeCross;
            if (cb) {
                cb((uint8_t)pkt.flags, (uint16_t)pkt.dx);
            }
        }
    });
    dispatch_resume(_readSource);
}

- (void)sendPacketLocked:(const BTHidIpcPacket *)pkt payload:(const void *)payload {
    if (![self ensureConnectedLocked]) return;
    BOOL ok = bt_hid_write_exact(_fd, pkt, sizeof(*pkt));
    if (ok && pkt->payloadLen > 0 && payload) {
        ok = bt_hid_write_exact(_fd, payload, pkt->payloadLen);
    }
    if (!ok) {
        [self closeLocked];
    }
}

- (void)probeWithCompletion:(void (^)(BOOL, BOOL))completion {
    dispatch_async(_queue, ^{
        BTHidIpcPacket ping;
        memset(&ping, 0, sizeof(ping));
        ping.magic = BT_HID_MAGIC;
        ping.type = BT_HID_MSG_PING;
        [self sendPacketLocked:&ping payload:NULL];
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 120 * NSEC_PER_MSEC), dispatch_get_main_queue(), ^{
            if (completion) {
                completion(self.tweakConnected, self.hidAvailable);
            }
        });
    });
}

- (BOOL)ensureConnectedSync {
    __block BOOL ok = NO;
    dispatch_sync(_queue, ^{
        ok = [self ensureConnectedLocked];
        if (ok && !self->_hidAvailable) {
            BTHidIpcPacket ping;
            memset(&ping, 0, sizeof(ping));
            ping.magic = BT_HID_MAGIC;
            ping.type = BT_HID_MSG_PING;
            [self sendPacketLocked:&ping payload:NULL];
        }
    });
    return ok;
}

- (void)handleWireInputPayload:(NSData *)payload {
    if (!payload || payload.length < BT_INPUT_HEADER_SIZE) return;
    BTInputEvent ev;
    const uint8_t *textPtr = NULL;
    size_t textLen = 0;
    if (bt_input_decode((const uint8_t *)payload.bytes, payload.length, &ev, &textPtr, &textLen) != 0) {
        return;
    }

    NSData *textCopy = (textPtr && textLen > 0) ? [NSData dataWithBytes:textPtr length:textLen] : nil;
    dispatch_async(_queue, ^{
        BTHidIpcPacket pkt;
        memset(&pkt, 0, sizeof(pkt));
        pkt.magic = BT_HID_MAGIC;
        pkt.modifiers = ev.modifiers;

        switch (ev.kind) {
            case BT_INPUT_MOUSE_REL:
                pkt.type = BT_HID_MSG_MOVE;
                pkt.dx = ev.dx;
                pkt.dy = ev.dy;
                [self sendPacketLocked:&pkt payload:NULL];
                break;

            case BT_INPUT_MOUSE_BUTTON:
                pkt.type = (ev.flags & BT_INPUT_FLAG_PRESSED) ? BT_HID_MSG_MOUSE_DOWN : BT_HID_MSG_MOUSE_UP;
                pkt.code = ev.hid_usage;
                [self sendPacketLocked:&pkt payload:NULL];
                break;

            case BT_INPUT_MOUSE_WHEEL:
                pkt.type = BT_HID_MSG_WHEEL;
                pkt.dx = ev.dx;
                pkt.dy = ev.dy;
                [self sendPacketLocked:&pkt payload:NULL];
                break;

            case BT_INPUT_KEY:
                pkt.type = (ev.flags & BT_INPUT_FLAG_PRESSED) ? BT_HID_MSG_KEY_DOWN : BT_HID_MSG_KEY_UP;
                pkt.code = ev.hid_usage;
                [self sendPacketLocked:&pkt payload:NULL];
                break;

            case BT_INPUT_UNICODE_TEXT:
                if (textCopy.length > 0 && textCopy.length <= BT_HID_MAX_PAYLOAD) {
                    pkt.type = BT_HID_MSG_UNICODE;
                    pkt.payloadLen = (uint32_t)textCopy.length;
                    [self sendPacketLocked:&pkt payload:textCopy.bytes];
                }
                break;

            case BT_INPUT_EDGE_ENTER:
                pkt.type = BT_HID_MSG_EDGE_ENTER;
                pkt.flags = ev.flags;
                pkt.dx = (ev.flags == BT_INPUT_EDGE_LEFT || ev.flags == BT_INPUT_EDGE_RIGHT) ? ev.dy : ev.dx;
                [self sendPacketLocked:&pkt payload:NULL];
                break;

            case BT_INPUT_HEARTBEAT:
                pkt.type = BT_HID_MSG_PING;
                [self sendPacketLocked:&pkt payload:NULL];
                break;

            case BT_INPUT_RELEASE_ALL:
                pkt.type = BT_HID_MSG_RELEASE;
                [self sendPacketLocked:&pkt payload:NULL];
                break;

            default:
                break;
        }
    });
}

- (void)setActiveEdgesMask:(uint32_t)mask {
    [self setActiveEdgesMask:mask rightClickMode:_lastRightClickMode];
}

- (void)setActiveEdgesMask:(uint32_t)mask rightClickMode:(uint16_t)mode {
    dispatch_async(_queue, ^{
        self->_lastEdgesMask = mask;
        self->_lastRightClickMode = mode;
        BTHidIpcPacket pkt;
        memset(&pkt, 0, sizeof(pkt));
        pkt.magic = BT_HID_MAGIC;
        pkt.type = BT_HID_MSG_SET_EDGES;
        pkt.flags = mode;
        pkt.extra = mask;
        [self sendPacketLocked:&pkt payload:NULL];
    });
}

- (void)showDragPill:(NSString *)label {
    NSData *utf8 = label.length ? [label dataUsingEncoding:NSUTF8StringEncoding] : nil;
    if (utf8.length > BT_HID_MAX_PAYLOAD) utf8 = [utf8 subdataWithRange:NSMakeRange(0, BT_HID_MAX_PAYLOAD)];
    dispatch_async(_queue, ^{
        BTHidIpcPacket pkt;
        memset(&pkt, 0, sizeof(pkt));
        pkt.magic = BT_HID_MAGIC;
        pkt.type = BT_HID_MSG_DRAG_PILL;
        pkt.flags = (utf8.length > 0) ? 1u : 0u;
        pkt.payloadLen = (uint32_t)utf8.length;
        [self sendPacketLocked:&pkt payload:utf8.bytes];
    });
}

- (void)releaseAll {
    dispatch_async(_queue, ^{
        BTHidIpcPacket pkt;
        memset(&pkt, 0, sizeof(pkt));
        pkt.magic = BT_HID_MAGIC;
        pkt.type = BT_HID_MSG_RELEASE;
        [self sendPacketLocked:&pkt payload:NULL];
    });
}

@end

#else

@implementation BTHidBridgeClient
+ (instancetype)shared { return [BTHidBridgeClient new]; }
- (BOOL)tweakConnected { return NO; }
- (BOOL)hidAvailable { return NO; }
- (NSString *)statusSummary { return @"Stock build (no HID tweak)"; }
- (void)probeWithCompletion:(void (^)(BOOL, BOOL))completion { if (completion) completion(NO, NO); }
- (void)handleWireInputPayload:(NSData *)payload { (void)payload; }
- (void)setActiveEdgesMask:(uint32_t)mask { (void)mask; }
- (void)setActiveEdgesMask:(uint32_t)mask rightClickMode:(uint16_t)mode { (void)mask; (void)mode; }
- (void)showDragPill:(NSString *)label { (void)label; }
- (void)releaseAll {}
@end

#endif
