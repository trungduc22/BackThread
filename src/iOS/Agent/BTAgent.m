#import "BTAgent.h"
#import "../AudioReceiver/BTAudioReceiver.h"
#import "../Transport/BTBulkTlsClient.h"
#import "../Transport/BTClipboardSync.h"
#import "../Transport/BTFileDropManager.h"
#import "../Transport/BTOmniPushProvisioner.h"
#import "../Transport/BTWifiClient.h"
#import "../Worker/BTWorkerEngine.h"
#import "../Sensors/BTSensorPod.h"
#import "../../Shared/Protocol/bt_wire.h"
#import "../../Shared/Protocol/bt_input_wire.h"
#import "../../Shared/Protocol/bt_spatial_dsp.h"
#import "../../Shared/Protocol/bt_portal_wire.h"
#if BT_BUILD_ROOTED
#import "../HID/BTHidBridgeClient.h"
#import "../HID/BackThreadHIDProtocol.h"
#import "../CronDaemon/BTCronCore.h"
#import <UserNotifications/UserNotifications.h>
#import <notify.h>
#endif
#import <AVFoundation/AVFoundation.h>
#import <UIKit/UIKit.h>
#import <CommonCrypto/CommonHMAC.h>
#import <CommonCrypto/CommonDigest.h>
#import <Network/Network.h>
#import <Security/Security.h>
#import <sys/socket.h>
#import <netinet/in.h>
#import <netinet/tcp.h>
#import <stdatomic.h>
#import <unistd.h>
#import <sys/stat.h>
#import <mach/mach.h>
#import <time.h>

static BOOL exact(int fd, void *data, size_t n, BOOL writing) {
    uint8_t *p = data;
    while (n) {
        ssize_t r = writing ? send(fd, p, n, 0) : recv(fd, p, n, 0);
        if (r < 0 && errno == EINTR) continue;
        if (r <= 0) return NO;
        p += r;
        n -= (size_t)r;
    }
    return YES;
}
static NSString *hex(const uint8_t *b, size_t n) {
    char *p = malloc(n * 2 + 1);
    if (!p) return nil;
    for (size_t i = 0; i < n; i++) snprintf(p + i * 2, 3, "%02x", b[i]);
    NSString *s = [NSString stringWithUTF8String:p];
    free(p);
    return s;
}
static NSData *dataFromHex(NSString *s) {
    if (![s isKindOfClass:NSString.class] || s.length != 64) return nil;
    NSCharacterSet *bad = [[NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdefABCDEF"] invertedSet];
    if ([s rangeOfCharacterFromSet:bad].location != NSNotFound) return nil;
    NSMutableData *out = [NSMutableData dataWithLength:32];
    uint8_t *dst = (uint8_t *)out.mutableBytes;
    for (NSUInteger i = 0; i < 32; i++) {
        unsigned value = 0;
        [[NSScanner scannerWithString:[s substringWithRange:NSMakeRange(i * 2, 2)]] scanHexInt:&value];
        dst[i] = (uint8_t)value;
    }
    return out;
}
static BOOL hexString(NSString *s, NSUInteger length) {
    return [s isKindOfClass:NSString.class] && s.length == length && [s rangeOfCharacterFromSet:[[NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdefABCDEF"] invertedSet]].location == NSNotFound;
}
static BOOL constantEqual(NSString *a, NSString *b) {
    if (![a isKindOfClass:NSString.class] || a.length != b.length) return NO;
    NSData *x = [a dataUsingEncoding:NSASCIIStringEncoding], *y = [b dataUsingEncoding:NSASCIIStringEncoding];
    if (!x || !y) return NO;
    uint8_t diff = 0;
    for (NSUInteger i = 0; i < x.length; i++) diff |= ((const uint8_t *)x.bytes)[i] ^ ((const uint8_t *)y.bytes)[i];
    return diff == 0;
}
static NSString *proof(NSData *key, NSString *role, NSString *server, NSString *client) {
    NSData *text = [[NSString stringWithFormat:@"BTH1:%@:%@:%@", role, server, client] dataUsingEncoding:NSASCIIStringEncoding];
    uint8_t out[CC_SHA256_DIGEST_LENGTH];
    CCHmac(kCCHmacAlgSHA256, key.bytes, key.length, text.bytes, text.length, out);
    return hex(out, sizeof(out));
}
static BOOL jsonDepth(id value, unsigned depth) {
    BOOL dict = [value isKindOfClass:NSDictionary.class], array = [value isKindOfClass:NSArray.class];
    if ((dict || array) && depth > 16) return NO;
    if (dict) { for (id key in value) if (!jsonDepth(value[key], depth + 1)) return NO; }
    else if (array) { for (id child in value) if (!jsonDepth(child, depth + 1)) return NO; }
    return YES;
}

@interface BTPeerLink : NSObject {
@public
    int fd;
    unsigned slot;
    uint32_t sequences[16], previousAudio;
    uint64_t localGeneration, generation, audioPackets, audioBytes, audioGaps;
    BOOL ready, multi, audioOn, muted, volumeMuted;
    NSUInteger packetBytes;
    float gain, volume;
}
@property(nonatomic, strong) BTTlsStream *stream;
@property(nonatomic, strong) NSLock *writeLock;
@property(nonatomic, strong) dispatch_queue_t reader;
@property(nonatomic, strong) dispatch_queue_t statusQueue;
@property(nonatomic, strong) dispatch_semaphore_t statusSlot;
@property(nonatomic, copy) NSData *sessionKey;
@property(nonatomic, copy) NSString *route;
@property(nonatomic, copy) NSString *pairedId;
@property(nonatomic, copy) NSString *pcId;
@property(nonatomic, copy) NSString *peerId;
@property(nonatomic, copy) NSString *outputMode;
@property(nonatomic, assign) uint16_t bulkPort;
@property(nonatomic, copy) NSString *remoteFingerprint;
@property(nonatomic, copy) NSArray<NSString *> *candidateHosts;
@property(atomic) BOOL closed;
@end

@implementation BTPeerLink
- (instancetype)init {
    if ((self = [super init])) {
        fd = -1;
        _writeLock = [NSLock new];
        _reader = dispatch_queue_create("app.backthread.peer.reader", DISPATCH_QUEUE_SERIAL);
        _statusQueue = dispatch_queue_create("app.backthread.peer.status", DISPATCH_QUEUE_SERIAL);
        _statusSlot = dispatch_semaphore_create(1);
        _outputMode = @"Both";
        gain = volume = 1.0f;
    }
    return self;
}
@end

static BOOL BTNumber(id value) {
    return [value isKindOfClass:NSNumber.class] && CFGetTypeID((__bridge CFTypeRef)value) != CFBooleanGetTypeID();
}

static BOOL BTBoolean(id value) {
    return [value isKindOfClass:NSNumber.class] && CFGetTypeID((__bridge CFTypeRef)value) == CFBooleanGetTypeID();
}

static BOOL BTIdentifier(id value) {
    return [value isKindOfClass:NSString.class] && [value length] > 0 && [value length] <= 160;
}

static BOOL BTGeneration(id value, uint64_t *generation) {
    if (!BTNumber(value)) return NO;
    const char *type = [value objCType];
    if (type == NULL || strchr("fd", type[0]) != NULL) return NO;
    int64_t signedValue = [value longLongValue];
    if (signedValue <= 0) return NO;
    *generation = (uint64_t)signedValue;
    return YES;
}

@interface BTAgent (Stage2KvmCapSync)
- (void)broadcastMeshCapabilitiesUpdate;
@end

@implementation BTAgent {
    NSData *_key;
    BTSensorPod *_sensorPod;
    NSTimeInterval _lastTactileTrigger;
    NSString *_root;
    NSString *_configDir;
    NSString *_deviceId;
    BTAudioReceiver *_audio;
    BTClipboardSync *_clipboardSync;
    BTFileDropManager *_fileDropManager;
    BTWifiClient *_wifiClient;
    NSMutableDictionary<NSString *, NSNumber *> *_recentNotificationContent;
    NSDictionary *_cachedScreenMetrics;
    int _listener;
    NSMutableArray *_links;
    dispatch_group_t _networkGroup;
    atomic_bool _stopping;
    BOOL _nativePlaybackActive, _started;
    uint64_t _nextLink;
    NSLock *_tx, *_audioControlLock;
    dispatch_queue_t _network, _wifiNetwork, _worker, _commands, _fileIO, _bufferedIO;
    dispatch_semaphore_t _commandSlots, _fileSlots, _wifiWakeSem;
    nw_path_monitor_t _pathMonitor;
    dispatch_queue_t _pathQueue;
    NSMutableSet *_committing;
    NSString *_activeBufferedStreamId;
    NSMutableDictionary *_jobs, *_jobSpecs;
    NSMutableSet *_cancelled;
    NSMutableArray *_events;
    NSUInteger _queuedJobs;
    NSDate *_eventWindow;
    NSUInteger _eventsInWindow;
    int _lastBatteryLevel;
    BOOL _lastBatteryCharging;
    BOOL _observingOutputVolume;
    int64_t _volumeRevision;
    float _lastObservedVolume;
    NSTimeInterval _lastPcVolumeTimestamp;
    NSTimeInterval _lastPhoneVolumeSentTimestamp;
#if BT_BUILD_ROOTED
    BTCronCore *_cronCore;
    int _cronNotifyToken;
#endif
}

- (instancetype)initWithKey:(NSData *)key storage:(NSString *)storage {
    if (key != nil && key.length != 32) return nil;
    if ((self = [super init])) {
        _key = [key copy];
        _root = [storage copy];
        if ([_root hasSuffix:@"Documents/BackThread"]) {
            _configDir = [NSHomeDirectory() stringByAppendingPathComponent:@"Library/BackThread"];
        } else {
            _configDir = _root;
        }
        _listener = -1;
        _links = [NSMutableArray arrayWithCapacity:BT_MAX_PEERS];
        for (unsigned i = 0; i < BT_MAX_PEERS; ++i) [_links addObject:NSNull.null];
        _networkGroup = dispatch_group_create();
        _lastBatteryLevel = -1;
        _lastBatteryCharging = NO;
        self.deviceName = [NSProcessInfo processInfo].hostName ?: @"iPhone";
        atomic_init(&_stopping, NO);
        _tx = [NSLock new];
        _audioControlLock = [NSLock new];
        _audio = [BTAudioReceiver new];
        _wifiClient = [[BTWifiClient alloc] initWithStorageDirectory:_configDir];
        _fileDropManager = [[BTFileDropManager alloc] initWithWifiClient:_wifiClient];
        _cachedScreenMetrics = @{@"width": @375, @"height": @667, @"scale": @2.0, @"originX": @0, @"originY": @0};
        __weak typeof(self) weakSelfInit = self;
        _fileDropManager.onEvent = ^(NSString *evType, NSDictionary *evBody) {
            [weakSelfInit notify:evType body:evBody];
        };
        if (NSThread.isMainThread) {
            [self refreshCachedScreenMetricsOnMain];
        } else {
            dispatch_async(dispatch_get_main_queue(), ^{ [weakSelfInit refreshCachedScreenMetricsOnMain]; });
        }
#if BT_BUILD_ROOTED
        _cronCore = [[BTCronCore alloc] init];
        _cronNotifyToken = NOTIFY_TOKEN_INVALID;
        {
            BTCronCore *cronRef = _cronCore;
            notify_register_dispatch("app.backthread.cron.updated", &_cronNotifyToken, _worker, ^(int token) {
                (void)token;
                NSArray<NSDictionary *> *latest = [cronRef loadLogsWithLimit:1];
                NSDictionary *entry = latest.firstObject;
                if (!entry) return;
                NSInteger code = [entry[@"exitCode"] integerValue];
                NSString *jobName = [entry[@"jobName"] isKindOfClass:NSString.class] ? entry[@"jobName"] : @"Cron Job";
                NSString *blocked = [entry[@"blockedReason"] isKindOfClass:NSString.class] ? entry[@"blockedReason"] : @"";
                NSString *outStr = [entry[@"stdout"] isKindOfClass:NSString.class] ? entry[@"stdout"] : @"";
                NSString *body = blocked.length ? blocked : (outStr.length ? [outStr substringToIndex:MIN((NSUInteger)140, outStr.length)] : [NSString stringWithFormat:@"Exit code %ld", (long)code]);

                UNMutableNotificationContent *content = [UNMutableNotificationContent new];
                content.title = [NSString stringWithFormat:@"Cron %@: %@", (code == 0 ? @"xong" : @"lỗi"), jobName];
                content.body = body;
                content.sound = (code != 0) ? [UNNotificationSound defaultSound] : nil;
                NSString *reqId = [NSString stringWithFormat:@"bt-cron-%@", entry[@"runId"] ?: [NSUUID UUID].UUIDString];
                UNNotificationRequest *req = [UNNotificationRequest requestWithIdentifier:reqId content:content trigger:nil];
                [[UNUserNotificationCenter currentNotificationCenter] addNotificationRequest:req withCompletionHandler:nil];
            });
        }
        _fileDropManager.onPillUpdate = ^(NSString * _Nullable label) {
            [[BTHidBridgeClient shared] showDragPill:label];
        };
        [BTHidBridgeClient shared].onEdgeCross = ^(uint8_t edge, uint16_t normPos) {
            [weakSelfInit sendInputEdgeExit:edge normalizedPos:normPos];
        };
        [[BTHidBridgeClient shared] probeWithCompletion:^(BOOL tweakOk, BOOL hidOk) {
            if (tweakOk || hidOk) {
                [weakSelfInit broadcastMeshCapabilitiesUpdate];
            }
        }];
        [[NSNotificationCenter defaultCenter] addObserverForName:UIApplicationDidBecomeActiveNotification
                                                          object:nil
                                                           queue:nil
                                                      usingBlock:^(__unused NSNotification *note) {
            BTAgent *strong = weakSelfInit;
            if (!strong) return;
            if (![BTHidBridgeClient shared].tweakConnected) {
                [[BTHidBridgeClient shared] probeWithCompletion:^(BOOL tweakOk, BOOL hidOk) {
                    if (tweakOk || hidOk) {
                        [strong broadcastMeshCapabilitiesUpdate];
                    }
                }];
            }
        }];
#endif
        _wifiWakeSem = dispatch_semaphore_create(0);
        _network = dispatch_queue_create("app.backthread.network", DISPATCH_QUEUE_SERIAL);
        _wifiNetwork = dispatch_queue_create("app.backthread.wifi.session", DISPATCH_QUEUE_SERIAL);
        _worker = dispatch_queue_create("app.backthread.worker", dispatch_queue_attr_make_with_qos_class(DISPATCH_QUEUE_SERIAL, QOS_CLASS_UTILITY, 0));
        _commands = dispatch_queue_create("app.backthread.commands", DISPATCH_QUEUE_SERIAL);
        _commandSlots = dispatch_semaphore_create(32);
        _fileIO = dispatch_queue_create("app.backthread.fileio", dispatch_queue_attr_make_with_qos_class(DISPATCH_QUEUE_SERIAL, QOS_CLASS_UTILITY, 0));
        _fileSlots = dispatch_semaphore_create(2);
        _committing = [NSMutableSet new];
        _bufferedIO = dispatch_queue_create("app.backthread.buffered.chunk", dispatch_queue_attr_make_with_qos_class(DISPATCH_QUEUE_SERIAL, QOS_CLASS_USER_INITIATED, 0));

        [[NSFileManager defaultManager] createDirectoryAtPath:_root withIntermediateDirectories:YES attributes:@{NSFileProtectionKey: NSFileProtectionCompleteUntilFirstUserAuthentication} error:nil];
        _deviceId = [self loadOrCreateDeviceId];
        _recentNotificationContent = [NSMutableDictionary new];
        _clipboardSync = [[BTClipboardSync alloc] initWithDeviceId:_deviceId ?: @"iphone" deviceName:self.deviceName ?: @"iPhone"];
        _clipboardSync.onSendSyncMessage = ^(NSDictionary *wireBody) {
            BTAgent *strong = weakSelfInit;
            if (!strong) return;
            [strong sendControlMessage:@"clipboard.sync" body:wireBody channel:1];
        };
        _clipboardSync.onHistoryUpdated = ^(NSArray<NSDictionary *> *history) {
            [weakSelfInit notify:@"clipboard.history" body:@{@"history": history ?: @[]}];
        };
        _clipboardSync.onPullRemoteImage = ^(NSDictionary *wireBody, void (^done)(NSData * _Nullable)) {
            BTAgent *strong = weakSelfInit;
            if (!strong) { if (done) done(nil); return; }
            BTPeerLink *peer = [strong selectedPeer];
            if (!peer) { if (done) done(nil); return; }
            NSString *tid = [wireBody[@"bulkTransferId"] isKindOfClass:NSString.class] ? wireBody[@"bulkTransferId"] : @"clip-img";
            NSString *bHost = [wireBody[@"bulkHost"] isKindOfClass:NSString.class] ? wireBody[@"bulkHost"] : @"";
            uint16_t bPort = [wireBody[@"bulkPort"] isKindOfClass:NSNumber.class] ? (uint16_t)[wireBody[@"bulkPort"] unsignedShortValue] : peer.bulkPort;
            NSString *fp = [wireBody[@"fingerprint"] isKindOfClass:NSString.class] ? wireBody[@"fingerprint"] : peer.remoteFingerprint;
            NSArray<NSString *> *hosts = bHost.length ? @[bHost] : (peer.candidateHosts ?: @[]);
            if (hosts.count == 0 || bPort == 0 || fp.length != 64 || !peer.sessionKey) {
                if (done) done(nil);
                return;
            }
            NSString *tmpPath = [NSTemporaryDirectory() stringByAppendingPathComponent:[NSString stringWithFormat:@"%@.png", tid]];
            BTWifiClient *wc = strong->_wifiClient;
            NSString *devId = strong->_deviceId ?: @"iphone";
            NSString *devName = strong.deviceName ?: @"iPhone";
            NSData *sKey = peer.sessionKey;
            dispatch_async(strong->_fileIO, ^{
                NSError *err = nil;
                NSString *sha = [BTBulkTlsClient pullItemWithWifiClient:wc
                                                        candidateHosts:hosts
                                                              bulkPort:bPort
                                                           fingerprint:fp
                                                            sessionKey:sKey
                                                              deviceId:devId
                                                            deviceName:devName
                                                            transferId:tid
                                                             itemIndex:0
                                                           isDirectory:NO
                                                       destinationPath:tmpPath
                                                              progress:nil
                                                                 error:&err];
                NSData *data = (sha && !err) ? [NSData dataWithContentsOfFile:tmpPath] : nil;
                [[NSFileManager defaultManager] removeItemAtPath:tmpPath error:nil];
                if (done) done(data);
            });
        };

        NSDictionary *saved = [NSJSONSerialization JSONObjectWithData:[NSData dataWithContentsOfFile:[_root stringByAppendingPathComponent:@".jobs.json"]] ?: [NSData data] options:NSJSONReadingMutableContainers error:nil];
        _jobs = [saved isKindOfClass:NSDictionary.class] ? [saved mutableCopy] : [NSMutableDictionary new];
        _jobSpecs = [NSMutableDictionary new];
        _cancelled = [NSMutableSet new];
        _events = [NSMutableArray new];
        for (NSString *jid in [_jobs.allKeys copy]) {
            NSDictionary *s = _jobs[jid];
            if ([@[@"queued", @"running"] containsObject:s[@"state"]]) {
                _jobs[jid] = @{@"jobId": jid, @"state": @"interrupted", @"progress": @0, @"error": @"Agent restarted; submit a new job ID to retry"};
            }
        }
    }
    return self;
}

- (NSString *)loadOrCreateDeviceId {
    NSString *idPath = [_root stringByAppendingPathComponent:@".device-id"];
    NSString *existing = [[NSString stringWithContentsOfFile:idPath encoding:NSASCIIStringEncoding error:nil] stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
    if (hexString(existing, 16)) return existing.lowercaseString;
    uint8_t rnd[8];
    if (SecRandomCopyBytes(kSecRandomDefault, sizeof(rnd), rnd) == errSecSuccess) {
        NSString *created = hex(rnd, sizeof(rnd));
        [created writeToFile:idPath atomically:YES encoding:NSASCIIStringEncoding error:nil];
        [[NSFileManager defaultManager] setAttributes:@{NSFilePosixPermissions: @0600} ofItemAtPath:idPath error:nil];
        return created;
    }
    return [[[[NSUUID UUID] UUIDString] stringByReplacingOccurrencesOfString:@"-" withString:@""] substringToIndex:16].lowercaseString;
}

- (BTAudioReceiver *)audio { return _audio; }
- (BTClipboardSync *)clipboardSync { return _clipboardSync; }
- (BTFileDropManager *)fileDropManager { return _fileDropManager; }
- (BTWifiClient *)wifiClient { return _wifiClient; }

- (void)refreshCachedScreenMetricsOnMain {
    CGSize sz = [UIScreen mainScreen].bounds.size;
    CGFloat sc = MAX(1.0, [UIScreen mainScreen].scale);
    if (sz.width < 1.0 || sz.height < 1.0) sz = CGSizeMake(375.0, 667.0);
    NSDictionary *snap = @{
        @"width": @((NSInteger)llround(sz.width)),
        @"height": @((NSInteger)llround(sz.height)),
        @"scale": @(sc),
        @"originX": @0,
        @"originY": @0
    };
    @synchronized(self) { _cachedScreenMetrics = snap; }
}

- (NSDictionary *)currentScreenMetrics {
    @synchronized(self) { return _cachedScreenMetrics ?: @{@"width": @375, @"height": @667, @"scale": @2.0}; }
}

- (void)notifyScreenMetricsChanged {
    if (!NSThread.isMainThread) {
        dispatch_async(dispatch_get_main_queue(), ^{ [self notifyScreenMetricsChanged]; });
        return;
    }
    [self refreshCachedScreenMetricsOnMain];
    NSDictionary *metrics = [self currentScreenMetrics];
    [self sendControlMessage:@"mesh.screen.update" body:@{@"screenMetrics": metrics} channel:1];
}

- (void)broadcastMeshCapabilitiesUpdate {
#if BT_BUILD_ROOTED
    if (![[BTHidBridgeClient shared] ensureConnectedSync]) return;
    NSDictionary *capsBody = [self buildHelloCapabilities];
    [_tx lock];
    NSArray *peers = [[self readyPeersLocked] copy];
    [_tx unlock];
    for (BTPeerLink *peer in peers) {
        [self send:@"mesh.capabilities.update" body:@{
            @"capabilities": capsBody[@"capabilities"] ?: @[],
            @"screenMetrics": capsBody[@"screenMetrics"] ?: @{}
        } reply:nil channel:1 peer:peer];
    }
#endif
}

- (void)sendInputEdgeExit:(uint8_t)edge normalizedPos:(uint16_t)normPos {
    BTPeerLink *peer = [self selectedPeer];
    if (!peer) return;
    BTInputEvent ev = {0};
    ev.version = BT_INPUT_VERSION;
    ev.kind = BT_INPUT_EDGE_EXIT;
    ev.flags = edge;
    if (edge == BT_INPUT_EDGE_LEFT || edge == BT_INPUT_EDGE_RIGHT) {
        ev.dy = (int32_t)normPos;
    } else {
        ev.dx = (int32_t)normPos;
    }
    ev.event_time_us = clock_gettime_nsec_np(CLOCK_UPTIME_RAW) / 1000ULL;
    uint8_t buf[BT_INPUT_HEADER_SIZE];
    size_t written = 0;
    if (bt_input_encode(buf, sizeof(buf), &ev, NULL, 0, &written) == 0 && written > 0) {
        NSData *data = [NSData dataWithBytes:buf length:written];
        dispatch_async(_commands, ^{
            [self writeFrame:data channel:BT_CHANNEL_INPUT peer:peer];
        });
    }
}

- (NSDictionary *)meshKvmStatusSnapshot {
    BTPeerLink *peer = [self selectedPeer];
    BOOL tweakOk = NO;
    BOOL hidOk = NO;
    NSString *hidSummary = @"Stock iOS (File Drop only)";
#if BT_BUILD_ROOTED
    tweakOk = [BTHidBridgeClient shared].tweakConnected;
    hidOk = [BTHidBridgeClient shared].hidAvailable;
    hidSummary = [BTHidBridgeClient shared].statusSummary ?: @"Checking...";
#endif
    return @{
        @"connected": @(peer != nil),
        @"peerName": peer.pcId ?: @"",
        @"tweakConnected": @(tweakOk),
        @"hidAvailable": @(hidOk),
        @"hidSummary": hidSummary,
        @"dropDirectory": _fileDropManager.dropDirectory ?: @"",
        @"lastReceivedSummary": _fileDropManager.lastReceivedSummary ?: @"",
        @"lastReceivedPath": _fileDropManager.lastReceivedPath ?: @""
    };
}

- (void)sendFilesToActivePeer:(NSArray<NSURL *> *)urls
                     autoSave:(BOOL)autoSave
                   completion:(void (^)(BOOL ok, NSString *message))completion {
    BTPeerLink *peer = [self selectedPeer];
    if (!peer || !peer->ready) {
        if (completion) completion(NO, @"Chưa kết nối tới Windows hoặc Mac Master");
        return;
    }
    if (peer.bulkPort == 0 || peer.remoteFingerprint.length != 64 || peer.candidateHosts.count == 0) {
        if (completion) completion(NO, @"Master chưa hỗ trợ Bulk TLS hoặc thiếu địa chỉ LAN");
        return;
    }
    NSArray<NSString *> *paths = nil;
    NSDictionary *offer = [_fileDropManager preparePushOfferFromURLs:urls
                                                        sourceNodeId:_deviceId ?: @"iphone"
                                                        targetNodeId:peer.pcId ?: @""
                                                            autoSave:autoSave
                                                         resolvedOut:&paths];
    if (!offer || paths.count == 0) {
        if (completion) completion(NO, @"Không đọc được file đã chọn");
        return;
    }

    NSString *tid = offer[@"transferId"];
    NSArray<NSString *> *hosts = peer.candidateHosts;
    uint16_t bPort = peer.bulkPort;
    NSString *fp = peer.remoteFingerprint;
    NSData *sKey = peer.sessionKey;
    NSString *devId = _deviceId ?: @"iphone";
    NSString *devName = self.deviceName ?: @"iPhone";

    dispatch_async(_commands, ^{
        if (![self send:@"filedrag.offer" body:offer reply:nil channel:1 peer:peer]) {
            if (completion) dispatch_async(dispatch_get_main_queue(), ^{ completion(NO, @"Gửi filedrag.offer thất bại"); });
            return;
        }
        [self->_fileDropManager pushPreparedPaths:paths
                                       transferId:tid
                                   candidateHosts:hosts
                                         bulkPort:bPort
                                      fingerprint:fp
                                       sessionKey:sKey
                                         deviceId:devId
                                       deviceName:devName
                                       completion:completion];
    });
}
- (NSArray<BTPeerLink *> *)readyPeersLocked {
    NSMutableArray<BTPeerLink *> *readyPeers = [NSMutableArray new];
    for (id candidate in _links) {
        if (candidate == NSNull.null) continue;
        BTPeerLink *link = candidate;
        if (link->ready && !link.closed) [readyPeers addObject:link];
    }
    return readyPeers;
}

- (BTPeerLink *)selectedPeer {
    [_tx lock];
    BTPeerLink *selected = nil;
    for (BTPeerLink *link in [self readyPeersLocked])
        if (!selected || link->localGeneration < selected->localGeneration) selected = link;
    [_tx unlock];
    return selected;
}

- (NSString *)activeRoute {
    return [self selectedPeer].route ?: @"Disconnected";
}

- (float)currentVolume {
    BTPeerLink *peer = [self selectedPeer];
    if (peer) {
        return peer->volumeMuted ? 0.0f : peer->volume;
    }
    return [AVAudioSession sharedInstance].outputVolume;
}

- (void)setPhoneVolume:(float)value {
    float vol = fmaxf(0.0f, fminf(1.0f, isfinite(value) ? value : 1.0f));
    BOOL muted = (vol <= 0.001f);
    BTPeerLink *peer = [self selectedPeer];
    if (peer) {
        peer->volume = vol;
        peer->volumeMuted = muted;
        [self applyMixerToPeer:peer];
    }
    NSTimeInterval now = [NSProcessInfo processInfo].systemUptime;
    int64_t revision;
    @synchronized(self) {
        _lastObservedVolume = vol;
        _lastPhoneVolumeSentTimestamp = now;
        revision = ++_volumeRevision;
    }
    [self sendControlMessage:@"audio.volume.set" body:@{
        @"value": @(vol),
        @"muted": @(muted),
        @"layer": @"pc",
        @"origin": @"phone",
        @"revision": @(revision)
    } channel:1];
}

- (void)interruptPeer:(BTPeerLink *)link {
    @synchronized(link) {
        if (link.closed) return;
        link.closed = YES;
        if (link->fd >= 0) shutdown(link->fd, SHUT_RDWR);
        [link.stream close];
    }
}

- (void)updateKey:(NSData *)key {
    if (key.length != 32) return;
    [_tx lock];
    _key = [key copy];
    NSArray *links = [_links copy];
    [_tx unlock];
    for (id candidate in links)
        if (candidate != NSNull.null && [[candidate route] isEqual:@"USB"]) [self interruptPeer:candidate];
    [self triggerWifiReconnect];
}

- (void)triggerWifiReconnect {
    dispatch_semaphore_signal(_wifiWakeSem);
}

- (void)setNativePlaybackActive:(BOOL)active {
    [_audioControlLock lock];
    _nativePlaybackActive = active;
    [_audio setSuspended:active];
    [_audioControlLock unlock];
}

- (void)networkPhase:(NSString *)phase error:(int)code {
    NSDictionary *record = @{@"phase": phase, @"errno": @(code), @"port": @23451, @"pid": @(getpid())};
    NSString *path = [_root stringByAppendingPathComponent:@".network-diagnostics.json"];
    [[NSJSONSerialization dataWithJSONObject:record options:0 error:NULL] writeToFile:path atomically:YES];
    [[NSFileManager defaultManager] setAttributes:@{NSFilePosixPermissions: @0600} ofItemAtPath:path error:NULL];
    NSLog(@"BackThread.Agent network %@ errno=%d", phase, code);
}

- (void)notify:(NSString *)type body:(NSDictionary *)body {
    void (^callback)(NSString *, NSDictionary *) = self.stateChanged;
    if (callback) dispatch_async(dispatch_get_main_queue(), ^{ callback(type, body); });
}

- (BOOL)writeFrame:(NSData *)data channel:(uint16_t)channel peer:(BTPeerLink *)peer {
    if (!peer || channel >= 16) return NO;
    [peer.writeLock lock];
    BOOL ok = NO;
    if (!peer.closed && !_stopping) {
        uint8_t header[BT_HEADER_SIZE];
        BTHeader h = {(uint32_t)data.length, channel, ++peer->sequences[channel], 0};
        if (bt_header_encode(header, &h) == 0) {
            if (peer->fd >= 0) {
                ok = exact(peer->fd, header, sizeof(header), YES) &&
                     exact(peer->fd, (void *)data.bytes, data.length, YES);
            } else {
                ok = [peer.stream writeBytes:header length:sizeof(header) timeout:10.0] &&
                     [peer.stream writeBytes:data.bytes length:data.length timeout:10.0];
            }
        }
        if (!ok) [self interruptPeer:peer];
    }
    [peer.writeLock unlock];
    return ok;
}

- (BOOL)send:(NSString *)type body:(NSDictionary *)body reply:(id)reply channel:(uint16_t)channel peer:(BTPeerLink *)peer {
    NSMutableDictionary *m = [@{@"type": type, @"body": body ?: @{}} mutableCopy];
    if ([reply isKindOfClass:NSString.class]) m[@"replyTo"] = reply;
    if ([type isEqual:@"media.command"] || [type isEqual:@"media.offload.request"] || [type isEqual:@"action.invoke"] || [type isEqual:@"deck.invoke"] || [type isEqual:@"deck.profile.set"] || [type isEqual:@"deck.snapshot.get"] || [type isEqual:@"job.cancel"] || [type isEqual:@"audio.output.set"] || [type isEqual:@"audio.volume.set"] || [type isEqual:@"audio.control.get"])
        m[@"id"] = [[[NSUUID UUID] UUIDString] lowercaseString];
    NSData *data = [NSJSONSerialization dataWithJSONObject:m options:0 error:nil];
    return data && data.length <= ([type isEqualToString:@"sensor.pod.frame"] ? 256u : 65536u)
        && [self writeFrame:data channel:channel peer:peer];
}

- (NSDictionary *)readFromFd:(int)fd wifiStream:(BTTlsStream *)wifiStream header:(BTHeader *)h payload:(NSData **)payload timeout:(NSTimeInterval)timeout {
    uint8_t b[BT_HEADER_SIZE];
    BOOL gotHeader = (fd >= 0) ? exact(fd, b, sizeof(b), NO) : [wifiStream readExact:b length:sizeof(b) timeout:timeout];
    if (!gotHeader || bt_header_decode(b, h)) return nil;
    NSMutableData *p = [NSMutableData dataWithLength:h->length];
    BOOL gotPayload = (fd >= 0) ? exact(fd, p.mutableBytes, h->length, NO) : [wifiStream readExact:p.mutableBytes length:h->length timeout:timeout];
    if (!gotPayload) return nil;
    if (payload) *payload = p;
    if (h->channel == 2 || h->channel == 6 || h->channel == 8 ||
        (h->channel == 3 && bt_portal_has_magic((const uint8_t *)p.bytes, p.length))) return @{};
    id m = [NSJSONSerialization JSONObjectWithData:p options:0 error:nil];
    if (![m isKindOfClass:NSDictionary.class] || ![m[@"type"] isKindOfClass:NSString.class] || [m[@"type"] length] == 0 || [m[@"type"] length] > 80 || ![m[@"body"] isKindOfClass:NSDictionary.class] || !jsonDepth(m, 1)) return nil;
    for (NSString *field in @[@"id", @"replyTo"]) {
        if (m[field] && m[field] != NSNull.null && (![m[field] isKindOfClass:NSString.class] || [m[field] length] > 64)) return nil;
    }
    return m;
}

- (BOOL)authenticatePeer:(BTPeerLink *)peer {
    NSData *activeKey = peer.sessionKey;
    if (activeKey.length != 32) return NO;
    uint8_t random[32];
    if (SecRandomCopyBytes(kSecRandomDefault, sizeof(random), random) != errSecSuccess) return NO;
    NSString *server = hex(random, sizeof(random));
    NSDictionary *challengeBody = @{
        @"serverNonce": server,
        @"deviceId": _deviceId ?: @"iphone",
        @"deviceName": self.deviceName ?: @"iPhone"
    };
    if (![self send:@"auth.challenge" body:challengeBody reply:nil channel:1 peer:peer]) return NO;
    BTHeader h;
    NSDictionary *m = [self readFromFd:peer->fd wifiStream:peer.stream header:&h payload:NULL timeout:8.0];
    if (!m) return NO;
    NSDictionary *b = m[@"body"];
    if (h.channel != 1 || ![m[@"type"] isEqual:@"auth.response"] || !hexString(b[@"clientNonce"], 64) || !constantEqual(b[@"proof"], proof(activeKey, @"host", server, b[@"clientNonce"]))) return NO;
    return [self send:@"auth.ok" body:@{@"proof": proof(activeKey, @"agent", server, b[@"clientNonce"]),
        @"protocol": @1} reply:nil channel:1 peer:peer];
}

- (void)start {
    [_tx lock];
    if (_started) { [_tx unlock]; return; }
    _started = YES;
    _stopping = NO;
    [_tx unlock];

    [self startPathMonitor];
    [self startOutputVolumeObserver];
    [_clipboardSync startObserving];
    [_wifiClient startDiscovery];
    dispatch_group_async(_networkGroup, _network, ^{ [self runUsbLoop]; });
    dispatch_group_async(_networkGroup, _wifiNetwork, ^{ [self runWifiLoop]; });
    dispatch_group_notify(_networkGroup, _network, ^{
        [self->_tx lock];
        self->_started = NO;
        [self->_tx unlock];
    });
}

static void *BTOutputVolumeKvoContext = &BTOutputVolumeKvoContext;

- (void)startOutputVolumeObserver {
    if (_observingOutputVolume) return;
    AVAudioSession *session = [AVAudioSession sharedInstance];
    @synchronized(self) { _lastObservedVolume = session.outputVolume; }
    @try {
        [session addObserver:self forKeyPath:@"outputVolume" options:NSKeyValueObservingOptionNew context:BTOutputVolumeKvoContext];
        _observingOutputVolume = YES;
    } @catch (NSException *ignored) {
        (void)ignored;
    }
}

- (void)stopOutputVolumeObserver {
    if (!_observingOutputVolume) return;
    @try {
        [[AVAudioSession sharedInstance] removeObserver:self forKeyPath:@"outputVolume" context:BTOutputVolumeKvoContext];
    } @catch (NSException *ignored) {
        (void)ignored;
    }
    _observingOutputVolume = NO;
}

- (void)observeValueForKeyPath:(NSString *)keyPath ofObject:(id)object change:(NSDictionary<NSKeyValueChangeKey,id> *)change context:(void *)context {
    if (context != BTOutputVolumeKvoContext) {
        [super observeValueForKeyPath:keyPath ofObject:object change:change context:context];
        return;
    }
    if (![keyPath isEqualToString:@"outputVolume"]) return;
    NSNumber *num = change[NSKeyValueChangeNewKey];
    if (![num isKindOfClass:NSNumber.class]) return;
    float vol = fmaxf(0.0f, fminf(1.0f, num.floatValue));
    NSTimeInterval now = [NSProcessInfo processInfo].systemUptime;

    // Deduplicate and suppress echoes from PC-originated volume updates or rapid bursts (<40ms).
    int64_t revision;
    @synchronized(self) {
        if (fabsf(vol - _lastObservedVolume) < 0.005f ||
            (now - _lastPcVolumeTimestamp) < 0.25 || (now - _lastPhoneVolumeSentTimestamp) < 0.04) return;
        if ([AVAudioSession sharedInstance].otherAudioPlaying && !_audio.running) return;
        _lastObservedVolume = vol;
        _lastPhoneVolumeSentTimestamp = now;
        revision = ++_volumeRevision;
    }
    [self sendControlMessage:@"audio.volume.set" body:@{
        @"value": @(vol),
        @"muted": @(vol <= 0.001f),
        @"layer": @"pc",
        @"origin": @"phone",
        @"revision": @(revision)
    } channel:1];
}

- (void)dealloc {
#if BT_BUILD_ROOTED
    if (notify_is_valid_token(_cronNotifyToken)) {
        notify_cancel(_cronNotifyToken);
        _cronNotifyToken = NOTIFY_TOKEN_INVALID;
    }
#endif
    [self stopOutputVolumeObserver];
}

- (void)startPathMonitor {
    if (_pathMonitor) return;
    _pathQueue = dispatch_queue_create("app.backthread.wifi.path", DISPATCH_QUEUE_SERIAL);
    nw_path_monitor_t monitor = nw_path_monitor_create();
    if (!monitor) return;
    _pathMonitor = monitor;
    __weak typeof(self) weakSelf = self;
    nw_path_monitor_set_queue(monitor, _pathQueue);
    nw_path_monitor_set_update_handler(monitor, ^(nw_path_t path) {
        BTAgent *strong = weakSelf;
        if (!strong || strong->_stopping) return;
        if (nw_path_get_status(path) == nw_path_status_satisfied) {
            [strong triggerWifiReconnect];
        }
    });
    nw_path_monitor_start(monitor);
}

- (BTPeerLink *)reservePeerWithRoute:(NSString *)route pairedId:(NSString *)pairedId key:(NSData *)key socket:(int)fd {
    if (key.length != 32) return nil;
    [_tx lock];
    @try {
        if (_stopping) return nil;
        for (id candidate in _links) {
            if (candidate != NSNull.null && pairedId && [[candidate pairedId] isEqual:pairedId]) return nil;
        }
        NSUInteger index = [_links indexOfObject:NSNull.null];
        if (index == NSNotFound) return nil;
        BTPeerLink *peer = [BTPeerLink new];
        peer->slot = (unsigned)index;
        peer->localGeneration = ++_nextLink;
        peer->fd = fd;
        peer.route = route;
        peer.pairedId = pairedId;
        peer.sessionKey = key;
        _links[index] = peer;
        dispatch_group_enter(_networkGroup);
        return peer;
    } @finally { [_tx unlock]; }
}

- (NSArray *)describePeers:(NSArray<BTPeerLink *> *)peers {
    NSMutableArray *names = [NSMutableArray arrayWithCapacity:peers.count];
    for (BTPeerLink *peer in peers) {
        [names addObject:@{@"pcId": peer.pcId ?: peer.pairedId ?: @"legacy",
            @"peerId": peer.peerId ?: [NSString stringWithFormat:@"legacy-%llu", (unsigned long long)peer->localGeneration],
            @"route": peer.route}];
    }
    return names;
}

- (void)broadcastPeerStatus {
    [_tx lock];
    NSArray<BTPeerLink *> *ready = [self readyPeersLocked];
    NSArray *names = [self describePeers:ready];
    [_audio setConnectedPeerCount:(unsigned)ready.count];
    [_tx unlock];
    [self notify:@"connection" body:@{@"state": ready.count ? @"Connected" : @"Waiting for host",
        @"route": self.activeRoute, @"multiPeerActive": @(ready.count >= 2), @"peers": names}];
    for (BTPeerLink *peer in ready) {
        if (!peer->multi || dispatch_semaphore_wait(peer.statusSlot, DISPATCH_TIME_NOW) != 0) continue;
        dispatch_async(peer.statusQueue, ^{
            @try { [self sendPeerStatus:peer]; }
            @finally { dispatch_semaphore_signal(peer.statusSlot); }
        });
    }
}

- (void)sendPeerStatus:(BTPeerLink *)peer {
    [_tx lock];
    NSArray<BTPeerLink *> *peers = [self readyPeersLocked];
    BOOL ready = peer->ready && peer->multi;
    uint64_t generation = peer->generation;
    NSArray *names = ready ? [self describePeers:peers] : @[];
    [_tx unlock];
    if (ready && peers.count)
        [self send:@"peers.status" body:@{@"generation": @(generation), @"peerCount": @(peers.count),
            @"multiPeerActive": @(peers.count >= 2), @"peers": names} reply:nil channel:1 peer:peer];
}

- (void)runPeer:(BTPeerLink *)peer pairedPC:(BTPairedPC *)pc {
    @autoreleasepool {
        @try {
            if (pc) {
                NSMutableArray<NSString *> *hosts = [NSMutableArray arrayWithArray:pc.hosts ?: @[]];
                BTTlsStream *stream = [_wifiClient connectToPairedPC:pc timeout:4.0 error:NULL];
                @synchronized(peer) {
                    if (peer.closed) [stream close];
                    else {
                        peer.stream = stream;
                        if (stream.remoteHost.length && ![hosts containsObject:stream.remoteHost]) {
                            [hosts insertObject:stream.remoteHost atIndex:0];
                        }
                        peer.candidateHosts = [hosts copy];
                        peer.remoteFingerprint = pc.fingerprint;
                        if (pc.port > 0) peer.bulkPort = (uint16_t)(pc.port + 1);
                    }
                }
                if (!stream) return;
            } else {
                NSArray<BTPairedPC *> *pcs = [_wifiClient pairedPCs];
                BTPairedPC *firstPc = pcs.firstObject;
                if (firstPc) {
                    peer.candidateHosts = firstPc.hosts ?: @[];
                    peer.remoteFingerprint = firstPc.fingerprint;
                    if (firstPc.port > 0) peer.bulkPort = (uint16_t)(firstPc.port + 1);
                }
            }
            if (peer.closed || ![self authenticatePeer:peer]) return;
            if (peer->fd >= 0) {
                struct timeval timeout = {35, 0};
                setsockopt(peer->fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
            }
            [self sessionWithPeer:peer];
        } @catch (NSException *exception) {
            [self notify:@"error" body:@{@"error": exception.reason ?: @"Peer protocol error"}];
        } @finally {
            [self interruptPeer:peer];
            [peer.writeLock lock];
            if (peer->fd >= 0) close(peer->fd);
            [peer.writeLock unlock];
            [_audio stopPeer:peer->slot];
            [_audio setSpatialRole:BT_SPATIAL_STEREO peer:peer->slot];
            [_audio setSyncAdditionalDelayMs:0 enabled:NO peer:peer->slot];
            [_tx lock];
            BOOL hadHello = peer->ready;
            peer->ready = NO;
            _links[peer->slot] = NSNull.null;
            unsigned count = (unsigned)[self readyPeersLocked].count;
            [_audio setConnectedPeerCount:count];
            [_tx unlock];
            if (count == 0) [_audio stopIfDisconnected];
#if BT_BUILD_ROOTED
            if (count == 0) [[BTHidBridgeClient shared] releaseAll];
#endif
            if (hadHello) [self broadcastPeerStatus];
            dispatch_group_leave(_networkGroup);
        }
    }
}

- (void)runUsbLoop {
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) { [self networkPhase:@"socket-failed" error:errno]; return; }
    int yes = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof(yes));
    struct sockaddr_in address = {0};
    address.sin_len = sizeof(address);
    address.sin_family = AF_INET;
    address.sin_port = htons(23451);
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (bind(fd, (struct sockaddr *)&address, sizeof(address)) || listen(fd, BT_MAX_PEERS)) {
        [self networkPhase:@"listen-failed" error:errno];
        close(fd);
        return;
    }
    [_tx lock];
    _listener = fd;
    [_tx unlock];
    [self networkPhase:@"listening" error:0];
    while (!_stopping) {
        int client = accept(fd, NULL, NULL);
        if (client < 0) {
            if (errno == EINTR) continue;
            if (!_stopping) [self networkPhase:@"accept-failed" error:errno];
            break;
        }
        struct timeval timeout = {8, 0}, sendTimeout = {10, 0};
        setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
        setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, &sendTimeout, sizeof(sendTimeout));
        setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &yes, sizeof(yes));
        setsockopt(client, IPPROTO_TCP, TCP_NODELAY, &yes, sizeof(yes));
        [_tx lock];
        NSData *key = _key;
        [_tx unlock];
        BTPeerLink *link = [self reservePeerWithRoute:@"USB" pairedId:nil key:key socket:client];
        if (link) dispatch_async(link.reader, ^{ [self runPeer:link pairedPC:nil]; });
        else close(client);
    }
    [_tx lock];
    _listener = -1;
    close(fd);
    [_tx unlock];
}

- (void)runWifiLoop {
    while (!_stopping) {
        @autoreleasepool {
            NSArray<BTPairedPC *> *pcs = [_wifiClient pairedPCs];
            NSMutableSet *pairedIds = [NSMutableSet new];
            for (BTPairedPC *pc in pcs) if (pc.pcId) [pairedIds addObject:pc.pcId];
            [_tx lock];
            NSArray *links = [_links copy];
            NSData *legacyKey = _key;
            [_tx unlock];
            for (id candidate in links) {
                if (candidate != NSNull.null && [candidate pairedId] && ![pairedIds containsObject:[candidate pairedId]])
                    [self interruptPeer:candidate];
            }
            for (BTPairedPC *pc in pcs) {
                NSData *key = dataFromHex(pc.sessionKeyHex) ?: legacyKey;
                BTPeerLink *link = [self reservePeerWithRoute:@"Wi-Fi" pairedId:pc.pcId key:key socket:-1];
                if (link) dispatch_async(link.reader, ^{ [self runPeer:link pairedPC:pc]; });
            }
            dispatch_semaphore_wait(_wifiWakeSem, dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC));
        }
    }
}

- (void)stop {
    [self setSensorPodEnabled:NO];
#if BT_BUILD_ROOTED
    if (notify_is_valid_token(_cronNotifyToken)) {
        notify_cancel(_cronNotifyToken);
        _cronNotifyToken = NOTIFY_TOKEN_INVALID;
    }
#endif
    [_tx lock];
    _stopping = YES;
    if (_listener >= 0) shutdown(_listener, SHUT_RDWR);
    NSArray *links = [_links copy];
    [_tx unlock];
    [self stopOutputVolumeObserver];
    [_clipboardSync stopObserving];
    if (_pathMonitor) {
        nw_path_monitor_cancel(_pathMonitor);
        _pathMonitor = nil;
    }
    [_wifiClient stopDiscovery];
    for (id candidate in links)
        if (candidate != NSNull.null) [self interruptPeer:candidate];
    [self triggerWifiReconnect];
    [_audio stop];
}

- (void)command:(NSString *)type body:(NSDictionary *)body {
    if ([type isEqual:@"job.cancel"]) {
        NSString *jid = body[@"jobId"];
        @synchronized(self) {
            if (jid && [@[@"queued", @"running"] containsObject:_jobs[jid][@"state"]]) [_cancelled addObject:jid];
        }
        return;
    }
    [self sendControlMessage:type body:body channel:3];
}

- (void)sendMediaMessage:(NSString *)type body:(NSDictionary *)body {
    [self sendControlMessage:type body:body channel:3];
}

- (BOOL)isSensorPodEnabled { return _sensorPod != nil; }

- (void)setSensorPodEnabled:(BOOL)enabled {
    if (!NSThread.isMainThread) {
        dispatch_async(dispatch_get_main_queue(), ^{ [self setSensorPodEnabled:enabled]; });
        return;
    }
    if (!enabled) {
        [_sensorPod stop];
        _sensorPod = nil;
        return;
    }
    if (_sensorPod) return;
    _sensorPod = [BTSensorPod new];
    __weak BTAgent *weakSelf = self;
    [_sensorPod startWithPublish:^(NSDictionary<NSString *, NSNumber *> *frame) {
        [weakSelf sendControlMessage:@"sensor.pod.frame" body:frame channel:1];
    }];
}

- (void)sendTactileTrigger {
    NSAssert(NSThread.isMainThread, @"Tactile triggers come from the explicit settings gesture.");
    if (!_sensorPod || ![self selectedPeer]) return;
    NSTimeInterval now = [NSProcessInfo processInfo].systemUptime;
    if (_lastTactileTrigger && now - _lastTactileTrigger < 1.0) return;
    _lastTactileTrigger = now;
    [self sendControlMessage:@"sensor.pod.gesture" body:@{@"kind": @"DoubleDeskKnock"} channel:1];
    [_sensorPod confirmTactileTrigger];
}

- (void)sendControlMessage:(NSString *)type body:(NSDictionary *)body channel:(uint16_t)channel {
    if (dispatch_semaphore_wait(_commandSlots, DISPATCH_TIME_NOW) != 0) return;
    NSArray<BTPeerLink *> *targets;
    if ([type isEqual:@"client.viewport"] || [type isEqual:@"phone.health"]) {
        [_tx lock];
        targets = [self readyPeersLocked];
        [_tx unlock];
    } else {
        BTPeerLink *peer = [self selectedPeer];
        targets = peer ? @[peer] : @[];
    }
    dispatch_async(_commands, ^{
        @autoreleasepool {
            @try {
                for (BTPeerLink *peer in targets)
                    [self send:type body:body reply:nil channel:channel peer:peer];
            } @finally { dispatch_semaphore_signal(self->_commandSlots); }
        }
    });
}

- (void)sendViewportTab:(NSString *)tab awake:(BOOL)awake dimmed:(BOOL)dimmed {
    [self sendControlMessage:@"client.viewport" body:@{
        @"tab": tab ?: @"now",
        @"awake": @(awake),
        @"screenDimmed": @(dimmed)
    } channel:1];
}

- (void)sendPhoneHealthWithBatteryLevel:(int)batteryLevel charging:(BOOL)charging {
    @synchronized(self) {
        _lastBatteryLevel = batteryLevel;
        _lastBatteryCharging = charging;
    }
    [self sendControlMessage:@"phone.health" body:@{
        @"batteryLevel": @(batteryLevel),
        @"batteryCharging": @(charging),
        @"thermalState": [BTWorkerEngine thermalStateName]
    } channel:1];
}

- (void)claimPairingURI:(NSURL *)url completion:(void (^)(BOOL ok, NSString *message))completion {
    BTPairingProposal *proposal = [BTPairingProposal parseURI:url];
    if (!proposal) {
        if (completion) completion(NO, @"Invalid BackThread QR pairing URI");
        return;
    }
    __weak typeof(self) weakSelf = self;
    [_wifiClient claimProposal:proposal deviceId:_deviceId deviceName:self.deviceName ?: @"iPhone" completion:^(BTPairedPC * _Nullable pc, NSError * _Nullable error) {
        BTAgent *strong = weakSelf;
        if (!strong) return;
        if (!pc) {
            if (completion) completion(NO, error.localizedDescription ?: @"Pairing failed");
            return;
        }
        NSData *keyData = dataFromHex(pc.sessionKeyHex);
        if (keyData.length == 32) {
            // Persist session.key so USB & Wi-Fi share the exact same key immediately without restart!
            NSString *keyPath = [strong->_configDir stringByAppendingPathComponent:@"session.key"];
            [pc.sessionKeyHex writeToFile:keyPath atomically:YES encoding:NSASCIIStringEncoding error:nil];
            [[NSFileManager defaultManager] setAttributes:@{
                NSFilePosixPermissions: @0600,
                NSFileProtectionKey: NSFileProtectionCompleteUntilFirstUserAuthentication
            } ofItemAtPath:keyPath error:nil];
            [strong updateKey:keyData];
            [strong start];
            [strong triggerWifiReconnect];
        }
        NSString *msg = [NSString stringWithFormat:@"Paired with %@ (%@)", pc.pcName, pc.checkCode];
        if ([pc.omniPushStatus isEqualToString:@"provisioned"]) {
            msg = [NSString stringWithFormat:@"Paired with %@ (%@) + OmniPush", pc.pcName, pc.checkCode];
        } else if ([pc.omniPushStatus isEqualToString:@"not_installed"]) {
            msg = [NSString stringWithFormat:@"Paired with %@ (%@) · OmniPush config saved (install omnipushd)", pc.pcName, pc.checkCode];
        } else if ([pc.omniPushStatus isEqualToString:@"unavailable"]) {
            msg = [NSString stringWithFormat:@"Paired with %@ (%@) · OmniPush relay unreachable", pc.pcName, pc.checkCode];
        }
        if (completion) completion(YES, msg);
    }];
}

- (void)registerBufferedStreamId:(NSString *)streamId {
    if (![streamId isKindOfClass:NSString.class] || !hexString(streamId, 32)) return;
    @synchronized(self) { _activeBufferedStreamId = [streamId.lowercaseString copy]; }
}

- (void)unregisterBufferedStreamId:(NSString *)streamId {
    @synchronized(self) {
        if (!streamId || [_activeBufferedStreamId isEqual:streamId.lowercaseString]) _activeBufferedStreamId = nil;
    }
}

- (NSString *)path:(NSString *)name {
    if (![name isKindOfClass:NSString.class] || name.length == 0 || name.length > 120 || [name hasPrefix:@"."] || [name hasSuffix:@"."] || [name rangeOfCharacterFromSet:[[NSCharacterSet characterSetWithCharactersInString:@"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-"] invertedSet]].location != NSNotFound) return nil;
    NSString *stem = [[name componentsSeparatedByString:@"."][0] uppercaseString];
    if ([@[@"CON", @"PRN", @"AUX", @"NUL"] containsObject:stem] || ([stem length] == 4 && ([stem hasPrefix:@"COM"] || [stem hasPrefix:@"LPT"]) && [stem characterAtIndex:3] >= '0' && [stem characterAtIndex:3] <= '9')) return nil;
    return [_root stringByAppendingPathComponent:name];
}

- (NSString *)part:(NSString *)tid {
    return hexString(tid, 32) ? [_root stringByAppendingPathComponent:[NSString stringWithFormat:@".%@.part", tid.lowercaseString]] : nil;
}

- (void)fail:(NSString *)error message:(NSDictionary *)m channel:(uint16_t)channel peer:(BTPeerLink *)peer {
    [self send:@"error" body:@{@"error": error ?: @"Operation failed"} reply:m[@"id"] channel:channel peer:peer];
}

- (NSDictionary *)buildHelloCapabilities {
    NSOperatingSystemVersion os = [NSProcessInfo processInfo].operatingSystemVersion;
    NSString *iosVersion = [NSString stringWithFormat:@"%ld.%ld.%ld", (long)os.majorVersion, (long)os.minorVersion, (long)os.patchVersion];
    uint64_t ramMb = [NSProcessInfo processInfo].physicalMemory / (1024ULL * 1024ULL);
    NSUInteger cores = [NSProcessInfo processInfo].processorCount;
    BOOL hasNeural = (os.majorVersion >= 15 || ramMb >= 3000);

    NSMutableArray<NSString *> *caps = [@[
        @"pcm", @"jobs", @"files", @"events", @"UIKit", @"direct-handoff",
        @"hybrid-media", @"buffered-media", @"top-bar-notifications",
        @"telemetry", @"audio-modes", @"sync",
        @"wifi-tls", @"adaptive-audio", @"offload-v2", @"rules",
        @"multi-pc-v1", @"peer-mixer-v1", @"mesh-peer-v1", @"file-drag-v1", @"surround-v1",
        @"clipboard-v1", @"companion-v1", @"portal-v1"
    ] mutableCopy];
#if BT_BUILD_ROOTED
    if ([[BTHidBridgeClient shared] ensureConnectedSync]) {
        [caps addObject:@"kvm-v1"];
    }
#endif

    NSMutableDictionary *body = [@{
        @"agent": @"BackThread.Agent",
        @"version": @"0.10.0",
        @"simulated": @NO,
        @"deviceId": _deviceId ?: @"iphone",
        @"deviceName": self.deviceName ?: @"iPhone",
        @"deviceKind": @"ios",
        @"role": @"Peer",
        @"screenMetrics": [self currentScreenMetrics],
        @"iosVersion": iosVersion,
        @"ramMb": @(ramMb),
        @"cpuCores": @(cores),
        @"hasNeuralEngine": @(hasNeural),
        @"thermalState": [BTWorkerEngine thermalStateName],
        @"supportedCodecs": @[@"pcm16"],
        @"supportedJobs": [BTWorkerEngine supportedJobKinds],
        @"capabilities": [caps copy]
    } mutableCopy];
    @synchronized(self) {
        if (_lastBatteryLevel >= 0) {
            body[@"batteryLevel"] = @(_lastBatteryLevel);
            body[@"batteryCharging"] = @(_lastBatteryCharging);
        }
    }
    [_tx lock];
    body[@"peerCount"] = @([self readyPeersLocked].count);
    [_tx unlock];
    return body;
}

- (BOOL)acceptHello:(NSDictionary *)body peer:(BTPeerLink *)peer {
    id offered = body[@"capabilities"];
    BOOL multi = [offered isKindOfClass:NSArray.class] && [offered containsObject:@"multi-pc-v1"];
    uint64_t generation = 0;
    NSString *pcId = body[@"pcId"], *peerId = body[@"peerId"];
    if (multi && (![offered containsObject:@"peer-mixer-v1"] || ![body[@"protocol"] isEqual:@2] ||
        !BTIdentifier(pcId) || !BTIdentifier(peerId) || !BTGeneration(body[@"generation"], &generation) ||
        (peer.pairedId && ![peer.pairedId isEqualToString:pcId]))) return NO;

    [_tx lock];
    @try {
        if (peer.closed || _stopping) return NO;
        // A link keeps its negotiated identity and fencing token for its full lifetime.
        if (peer->ready)
            return peer->multi == multi && (!multi ||
                ([peer.pcId isEqualToString:pcId] && [peer.peerId isEqualToString:peerId] && peer->generation == generation));
        if (multi) {
            for (BTPeerLink *other in [self readyPeersLocked])
                if ([other.pcId isEqualToString:pcId] && [other.peerId isEqualToString:peerId]) return NO;
            peer.pcId = pcId;
            peer.peerId = peerId;
            peer->generation = generation;
        }
        int bp = [body[@"bulkPort"] isKindOfClass:NSNumber.class] ? [body[@"bulkPort"] intValue] : 0;
        if (bp > 0 && bp <= 65535) peer.bulkPort = (uint16_t)bp;
        NSString *fp = [body[@"fingerprint"] isKindOfClass:NSString.class] ? [body[@"fingerprint"] lowercaseString] : nil;
        if (hexString(fp, 64)) peer.remoteFingerprint = fp;
        peer->multi = multi;
        peer->ready = YES;
        [_audio setConnectedPeerCount:(unsigned)[self readyPeersLocked].count];
        return YES;
    } @finally { [_tx unlock]; }
}

- (BOOL)readMixer:(NSDictionary *)body peer:(BTPeerLink *)peer gain:(float *)gain muted:(BOOL *)muted {
    uint64_t generation = 0;
    id level = body[@"gain"], mute = body[@"muted"];
    if (!peer->multi || ![peer.pcId isEqual:body[@"pcId"]] || ![peer.peerId isEqual:body[@"peerId"]] ||
        !BTGeneration(body[@"generation"], &generation) || generation != peer->generation ||
        !BTNumber(level) || !BTBoolean(mute)) return NO;
    double value = [level doubleValue];
    if (!isfinite(value) || value < 0.0 || value > 1.5) return NO;
    *gain = (float)value;
    *muted = [mute boolValue];
    return YES;
}

- (void)applyMixerToPeer:(BTPeerLink *)peer {
    [_audio setGain:peer->gain * peer->volume muted:peer->muted || peer->volumeMuted peer:peer->slot];
}

- (void)sessionWithPeer:(BTPeerLink *)peer {
    while (!peer.closed && !_stopping) {
        @autoreleasepool {
            BTHeader h;
            NSData *payload;
            NSDictionary *m = [self readFromFd:peer->fd wifiStream:peer.stream header:&h payload:&payload timeout:40.0];
            if (!m) break;

            if (h.channel == 2) {
                if (!peer->audioOn) continue;
                if (payload.length != peer->packetBytes) break;
                if (peer->previousAudio && h.sequence != peer->previousAudio + 1) peer->audioGaps++;
                peer->previousAudio = h.sequence;
                peer->audioPackets++;
                peer->audioBytes += payload.length;
                if (![_audio running]) {
                    peer->audioOn = NO;
                    NSDictionary *stats = [_audio statistics];
                    [_audio stopPeer:peer->slot];
                    [self send:@"audio.error" body:@{@"error": @"AudioQueue stopped; request audio.start to retry",
                        @"lastOSStatus": stats[@"lastOSStatus"] ?: @0} reply:nil channel:7 peer:peer];
                    continue;
                }
                [_audio receive:payload peer:peer->slot];
                continue;
            }

            if (h.channel == 6) {
                if (payload.length >= 40) {
                    NSString *prefix = [[NSString alloc] initWithBytes:payload.bytes length:32 encoding:NSASCIIStringEncoding];
                    NSString *activeBuf = nil;
                    @synchronized(self) { activeBuf = _activeBufferedStreamId; }
                    if (peer == [self selectedPeer] && activeBuf && prefix && [[prefix lowercaseString] isEqual:activeBuf]) {
                        uint64_t chunkOffset = bt_u64((const uint8_t *)payload.bytes + 32);
                        NSData *chunkBytes = [payload subdataWithRange:NSMakeRange(40, payload.length - 40)];
                        void (^chunkCb)(NSString *, uint64_t, NSData *) = self.bufferedChunkReceived;
                        if (chunkCb) {
                            dispatch_async(_bufferedIO, ^{ @autoreleasepool { chunkCb(activeBuf, chunkOffset, chunkBytes); } });
                        }
                        continue;
                    }
                }
                if (dispatch_semaphore_wait(_fileSlots, DISPATCH_TIME_NOW) != 0) break;
                dispatch_async(_fileIO, ^{
                    @autoreleasepool {
                        @try {
                            if (![self append:payload peer:peer]) {
                                [self interruptPeer:peer];
                            }
                        } @catch (NSException *e) {
                            (void)e;
                            [self interruptPeer:peer];
                        } @finally {
                            dispatch_semaphore_signal(self->_fileSlots);
                        }
                    }
                });
                continue;
            }

            if (h.channel == BT_CHANNEL_INPUT) {
                BTInputEvent ev;
                if (bt_input_decode((const uint8_t *)payload.bytes, payload.length, &ev, NULL, NULL) == 0) {
                    if (ev.kind == BT_INPUT_MOUSE_BUTTON && !(ev.flags & BT_INPUT_FLAG_PRESSED) && ev.hid_usage == BT_MOUSE_BUTTON_LEFT) {
                        [_fileDropManager completeActiveDropIfPresent];
                    }
                }
#if BT_BUILD_ROOTED
                [[BTHidBridgeClient shared] handleWireInputPayload:payload];
#endif
                continue;
            }

            if (h.channel == 3 && bt_portal_has_magic((const uint8_t *)payload.bytes, payload.length)) {
                BTPortalFrameHeader phdr;
                const uint8_t *jpegPtr = NULL;
                size_t jpegLen = 0;
                if (bt_portal_validate_packet((const uint8_t *)payload.bytes, payload.length, &phdr, &jpegPtr, &jpegLen) == 0 && jpegPtr && jpegLen > 0) {
                    void (^cb)(uint16_t, uint16_t, uint16_t, NSData *) = self.portalFrameReceived;
                    if (cb) {
                        NSData *jpegData = [NSData dataWithBytes:jpegPtr length:jpegLen];
                        cb(phdr.portal_id, phdr.width, phdr.height, jpegData);
                    }
                }
                continue;
            }

            NSString *type = m[@"type"];
            NSDictionary *b = m[@"body"];
            id rid = m[@"id"];

            if ([type isEqual:@"ping"]) {
                [self send:@"pong" body:@{} reply:rid channel:1 peer:peer];
                if (peer->multi) [self sendPeerStatus:peer];
                continue;
            }
            if ([type isEqual:@"hello"]) {
                if (![self acceptHello:b peer:peer]) {
                    [self fail:@"Invalid hello identity or generation" message:m channel:h.channel peer:peer];
                    break;
                }
                [self send:@"ok" body:[self buildHelloCapabilities] reply:rid channel:h.channel peer:peer];
                [self broadcastPeerStatus];
                continue;
            }
            if (!peer->ready) {
                [self fail:@"Hello is required before peer commands" message:m channel:h.channel peer:peer];
                break;
            }
            if ([type isEqual:@"transport.wifi.provision"]) {
                if (![peer.route isEqual:@"USB"]) {
                    [self fail:@"Wi-Fi provisioning requires authenticated USB" message:m channel:h.channel peer:peer];
                    continue;
                }
                NSString *fp = [b[@"fingerprint"] isKindOfClass:NSString.class] ? [b[@"fingerprint"] lowercaseString] : nil;
                NSString *keyHex = [b[@"sessionKeyHex"] isKindOfClass:NSString.class] ? [b[@"sessionKeyHex"] lowercaseString] : nil;
                if (!hexString(keyHex, 64)) {
                    keyHex = hex(peer.sessionKey.bytes, peer.sessionKey.length);
                }
                if (hexString(fp, 64) && hexString(keyHex, 64)) {
                    BTPairedPC *pc = [BTPairedPC new];
                    pc.pcId = [b[@"pcId"] isKindOfClass:NSString.class] && [b[@"pcId"] length] ? b[@"pcId"] : [fp substringToIndex:16];
                    pc.pcName = [b[@"pcName"] isKindOfClass:NSString.class] && [b[@"pcName"] length] ? b[@"pcName"] : @"Windows PC";
                    pc.fingerprint = fp;
                    pc.checkCode = [b[@"checkCode"] isKindOfClass:NSString.class] && [b[@"checkCode"] length] ? b[@"checkCode"] : [BTPairedPC humanCheckCodeForFingerprint:fp];
                    int port = [b[@"tlsPort"] intValue];
                    pc.port = (port > 0 && port <= 65535) ? (uint16_t)port : 23453;
                    pc.hosts = [b[@"hosts"] isKindOfClass:NSArray.class] ? b[@"hosts"] : @[];
                    pc.sessionKeyHex = keyHex;
                    [_wifiClient savePairedPC:pc];
                    NSString *opStatus = @"absent";
                    if ([b[@"omnipush"] isKindOfClass:NSDictionary.class]) {
                        BTOmniPushProvisionResult *opRes = [BTOmniPushProvisioner provisionFromDictionary:b[@"omnipush"]];
                        opStatus = opRes.summary ?: @"invalid";
                    }
                    [self notify:@"transport.wifi.provision" body:@{
                        @"pcName": pc.pcName,
                        @"checkCode": pc.checkCode,
                        @"hosts": pc.hosts,
                        @"omniPushStatus": opStatus
                    }];
                }
                if (rid) [self send:@"ok" body:@{@"provisioned": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.start"]) {
                if (![b[@"sampleRate"] isEqual:@48000] || ![b[@"channels"] isEqual:@2] || ![b[@"bits"] isEqual:@16]) {
                    [self fail:@"Only 48 kHz stereo PCM16 supported" message:m channel:h.channel peer:peer];
                    continue;
                }
                int packetMs = BTNumber(b[@"packetMs"]) ? [b[@"packetMs"] intValue] : 0;
                float gain = peer->gain;
                BOOL muted = peer->muted;
                if (peer->multi && ((![b[@"packetMs"] isEqual:@10] && ![b[@"packetMs"] isEqual:@20]) ||
                    ![self readMixer:b peer:peer gain:&gain muted:&muted])) {
                    [self fail:@"Invalid PCM format, peer identity or generation" message:m channel:h.channel peer:peer];
                    continue;
                }
                if (packetMs != 10 && packetMs != 20) packetMs = [peer.route isEqual:@"Wi-Fi"] ? 20 : 10;
                int primeMs = BTNumber(b[@"primeMs"]) ? [b[@"primeMs"] intValue] : 0;
                int ringMs = BTNumber(b[@"ringCapacityMs"]) ? [b[@"ringCapacityMs"] intValue] : 0;
                if (primeMs < 10 || primeMs > 180) primeMs = packetMs == 20 ? 70 : 30;
                if (ringMs < 100 || ringMs > 850) ringMs = packetMs == 20 ? 200 : 100;
                NSError *error = nil;
                [_audioControlLock lock];
                BOOL allowed = !_nativePlaybackActive && ![peer.outputMode isEqual:@"PcOnly"] && !peer.closed;
                BOOL started = NO;
                if (allowed) {
                    peer->gain = gain;
                    peer->muted = muted;
                    [self applyMixerToPeer:peer];
                    started = [_audio startPeer:peer->slot packetMs:packetMs primeMs:primeMs ringMs:ringMs error:&error];
                    if (started) {
                        peer->packetBytes = (NSUInteger)packetMs * 192u;
                        peer->audioOn = YES;
                        peer->audioPackets = peer->audioBytes = peer->audioGaps = peer->previousAudio = 0;
                    }
                }
                [_audioControlLock unlock];
                if (started)
                    [self send:@"ok" body:@{@"ready": @YES, @"packetMs": @(packetMs), @"primeMs": @(primeMs),
                        @"ringCapacityMs": @(ringMs)} reply:rid channel:h.channel peer:peer];
                else
                    [self fail:error.localizedDescription ?: @"PCM is unavailable during independent playback or PC-Only output"
                        message:m channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"peer.audio.state"]) {
                float gain;
                BOOL muted;
                if (![self readMixer:b peer:peer gain:&gain muted:&muted]) {
                    [self fail:@"Invalid mixer state, peer identity or generation" message:m channel:h.channel peer:peer];
                    continue;
                }
                peer->gain = gain;
                peer->muted = muted;
                [self applyMixerToPeer:peer];
                [self send:@"ok" body:@{@"gain": @(gain), @"muted": @(muted)} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.stop"]) {
                peer->audioOn = NO;
                [_audio stopPeer:peer->slot];
                [self send:@"ok" body:@{@"stopped": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.stats"]) {
                NSMutableDictionary *stats = [[_audio statistics] mutableCopy];
                stats[@"packets"] = @(peer->audioPackets);
                stats[@"bytes"] = @(peer->audioBytes);
                stats[@"gaps"] = @(peer->audioGaps);
                stats[@"acceptingPCM"] = @(peer->audioOn);
                [_audioControlLock lock];
                stats[@"nativePlaybackActive"] = @(_nativePlaybackActive);
                [_audioControlLock unlock];
                stats[@"audioOutputMode"] = peer.outputMode;
                stats[@"route"] = peer.route;
                stats[@"queueGain"] = @(peer->volumeMuted ? 0.0f : peer->volume);
                [self send:@"ok" body:stats reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.volume"]) {
                BOOL muted = BTBoolean(b[@"muted"]) && [b[@"muted"] boolValue];
                float value = BTNumber(b[@"value"]) ? [b[@"value"] floatValue] : -1.0f;
                if (!isfinite(value) || value < 0.0f || value > 1.0f) {
                    [self fail:@"Invalid audio volume" message:m channel:h.channel peer:peer];
                    continue;
                }
                peer->volume = value;
                peer->volumeMuted = muted;
                [self applyMixerToPeer:peer];
                NSDictionary *state = @{@"value": @(muted ? 0.0f : value), @"muted": @(muted), @"scope": @"app-gain"};
                [self send:@"ok" body:state reply:rid channel:h.channel peer:peer];
                if (peer == [self selectedPeer]) {
                    @synchronized(self) {
                        int64_t revision = BTNumber(b[@"revision"]) ? [b[@"revision"] longLongValue] : 0;
                        if (revision > _volumeRevision) _volumeRevision = revision;
                        _lastPcVolumeTimestamp = [NSProcessInfo processInfo].systemUptime;
                    }
                    [self notify:@"audio.volume" body:state];
                }
            }
            else if ([type isEqual:@"audio.sync.ping"]) {
                uint64_t t2Us = clock_gettime_nsec_np(CLOCK_UPTIME_RAW) / 1000ULL;
                AVAudioSession *sess = [AVAudioSession sharedInstance];
                double hwLatMs = sess.outputLatency * 1000.0;
                uint64_t t3Us = clock_gettime_nsec_np(CLOCK_UPTIME_RAW) / 1000ULL;
                [self send:@"ok" body:@{
                    @"t1HostSendUs": b[@"t1HostSendUs"] ?: @0,
                    @"t2DeviceRecvUs": @(t2Us),
                    @"t3DeviceSendUs": @(t3Us),
                    @"clockGeneration": b[@"clockGeneration"] ?: @1,
                    @"hardwareOutputLatencyMs": @(hwLatMs)
                } reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.sync.config"]) {
                BOOL syncEn = [b[@"enabled"] isKindOfClass:NSNumber.class] && [b[@"enabled"] boolValue];
                int delayMs = [b[@"additionalDelayMs"] isKindOfClass:NSNumber.class] ? [b[@"additionalDelayMs"] intValue] : 0;
                [_audio setSyncAdditionalDelayMs:delayMs enabled:syncEn peer:peer->slot];
                [self send:@"ok" body:@{@"enabled": @(syncEn), @"additionalDelayMs": @(delayMs)} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.surround.config"]) {
                NSString *roleStr = [b[@"role"] isKindOfClass:NSString.class] ? b[@"role"] : @"stereo";
                BTSpatialRole spatialRole = bt_spatial_role_from_name(roleStr.UTF8String);
                [_audio setSpatialRole:spatialRole peer:peer->slot];
                if (BTNumber(b[@"gain"]) || BTBoolean(b[@"muted"])) {
                    float gainVal = BTNumber(b[@"gain"]) ? [b[@"gain"] floatValue] : peer->gain;
                    if (!isfinite(gainVal) || gainVal < 0.0f) gainVal = 0.0f;
                    if (gainVal > 1.5f) gainVal = 1.5f;
                    BOOL mutedVal = BTBoolean(b[@"muted"]) ? [b[@"muted"] boolValue] : peer->muted;
                    peer->gain = gainVal;
                    peer->muted = mutedVal;
                    [self applyMixerToPeer:peer];
                }
                BOOL hasSync = [b[@"syncEnabled"] isKindOfClass:NSNumber.class] || [b[@"additionalDelayMs"] isKindOfClass:NSNumber.class];
                BOOL syncEn = [b[@"syncEnabled"] isKindOfClass:NSNumber.class] ? [b[@"syncEnabled"] boolValue] : YES;
                int delayMs = [b[@"additionalDelayMs"] isKindOfClass:NSNumber.class] ? [b[@"additionalDelayMs"] intValue] : 0;
                if (hasSync) {
                    [_audio setSyncAdditionalDelayMs:delayMs enabled:syncEn peer:peer->slot];
                }
                [self send:@"ok" body:@{
                    @"role": @(bt_spatial_role_name(spatialRole)),
                    @"syncEnabled": @(syncEn),
                    @"additionalDelayMs": @(delayMs)
                } reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.surround.test"]) {
                uint32_t freqHz = BTNumber(b[@"freqHz"]) ? (uint32_t)MAX(80, MIN(4000, [b[@"freqHz"] intValue])) : 659u;
                unsigned durationMs = BTNumber(b[@"durationMs"]) ? (unsigned)MAX(80, MIN(1200, [b[@"durationMs"] intValue])) : 350u;
                [_audio playSpatialTingWithFreqHz:freqHz durationMs:durationMs peer:peer->slot];
                [self send:@"ok" body:@{@"playing": @YES, @"freqHz": @(freqHz), @"durationMs": @(durationMs)} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"audio.control.state"]) {
                NSString *mode = [b[@"mode"] isKindOfClass:NSString.class] ? b[@"mode"] : @"Both";
                peer.outputMode = mode;
                if ([mode isEqual:@"PcOnly"] && peer->audioOn) {
                    peer->audioOn = NO;
                    [_audio stopPeer:peer->slot];
                }
                [self notify:type body:b];
            }
            else if ([type isEqual:@"system.telemetry"] || [type isEqual:@"rule.action"] || [type isEqual:@"offload.pip.suggest"]) {
                [self notify:type body:b];
                if (rid) [self send:@"ok" body:@{@"received": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"media.volume.set"]) { [self notify:type body:b]; [self send:@"ok" body:@{@"value": b[@"value"] ?: @1.0} reply:rid channel:h.channel peer:peer]; }
            else if ([type isEqual:@"media.buffered.start"]) {
                if (peer != [self selectedPeer]) {
                    [self fail:@"Media handoff requires the selected PC" message:m channel:h.channel peer:peer];
                    continue;
                }
                NSString *sid = b[@"streamId"];
                if ([sid isKindOfClass:NSString.class]) [self registerBufferedStreamId:sid];
                [self notify:type body:b];
                [self send:@"ok" body:@{@"accepted": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"media.buffered.eof"]) {
                if (peer == [self selectedPeer]) {
                    [self notify:type body:b];
                    [self send:@"ok" body:@{@"acknowledged": @YES} reply:rid channel:h.channel peer:peer];
                } else {
                    [self fail:@"Media handoff requires the selected PC" message:m channel:h.channel peer:peer];
                }
            }
            else if ([type isEqual:@"media.sync"]) {
                NSDictionary * (^provider)(NSDictionary *) = self.mediaSyncProvider;
                NSDictionary *replyBody = provider ? (provider(b) ?: @{}) : @{@"independentActive": @NO};
                [self send:@"ok" body:replyBody reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"media.handoff"] || [type isEqual:@"media.handoff.cancel"] || [type isEqual:@"media.return_to_windows"] || [type isEqual:@"media.focus.set"] || [type isEqual:@"media.mode.select"] || [type isEqual:@"media.command"]) {
                if (peer != [self selectedPeer]) {
                    [self fail:@"Media handoff requires the selected PC" message:m channel:h.channel peer:peer];
                    continue;
                }
                [self notify:type body:b];
                [self send:@"ok" body:@{@"received": @YES, @"accepted": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"media.state"] || [type isEqual:@"action.registry"] || [type isEqual:@"deck.snapshot"]) {
                if (peer == [self selectedPeer]) [self notify:type body:b];
                [self send:@"ok" body:@{@"received": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"error"]) { [self notify:@"error" body:b]; }
            else if ([type isEqual:@"ok"] && [m[@"replyTo"] isKindOfClass:NSString.class]) {
                if ([b[@"success"] isEqual:@NO]) [self notify:@"error" body:@{@"error": @"Windows could not perform the requested action"}];
                else if (b[@"mode"] && b[@"pcVolumeScalar"]) [self notify:@"audio.control.state" body:b];
            }
            else if ([type isEqual:@"event.publish"]) { BOOL accepted = [self event:b]; [self send:@"ok" body:@{@"accepted": @(accepted)} reply:rid channel:h.channel peer:peer]; }
            else if ([type isEqual:@"event.history"]) { NSArray *history; @synchronized(self) { history = [_events copy]; } [self send:@"ok" body:@{@"events": history} reply:rid channel:h.channel peer:peer]; }
            else if ([type isEqual:@"job.submit"]) { [self submit:b message:m channel:h.channel peer:peer]; }
            else if ([type isEqual:@"job.query"]) { NSDictionary *s; @synchronized(self) { s = _jobs[b[@"jobId"]]; } if (s) [self send:@"ok" body:s reply:rid channel:h.channel peer:peer]; else [self fail:@"Unknown job" message:m channel:h.channel peer:peer]; }
            else if ([type isEqual:@"job.cancel"]) { BOOL found; @synchronized(self) { found = [@[@"queued", @"running"] containsObject:_jobs[b[@"jobId"]][@"state"]]; if (found) [_cancelled addObject:b[@"jobId"]]; } [self send:@"ok" body:@{@"cancelled": @(found)} reply:rid channel:h.channel peer:peer]; }
            else if ([type isEqual:@"mesh.layout.sync"]) {
                uint32_t edgesMask = 0u;
#if BT_BUILD_ROOTED
                NSArray *activeEdges = [b[@"activeEdges"] isKindOfClass:NSArray.class] ? b[@"activeEdges"] : nil;
                if (activeEdges) {
                    for (id edgeObj in activeEdges) {
                        if ([edgeObj isKindOfClass:NSNumber.class]) {
                            int e = [edgeObj intValue];
                            if (e >= 0 && e < 4) edgesMask |= (1u << e);
                        }
                    }
                }
                uint16_t rcMode = 0;
                NSString *rcStr = [b[@"rightClickAction"] isKindOfClass:NSString.class] ? [b[@"rightClickAction"] lowercaseString] : @"back_swipe";
                if ([rcStr isEqualToString:@"home"]) rcMode = 1;
                else if ([rcStr isEqualToString:@"long_press"]) rcMode = 2;
                [[BTHidBridgeClient shared] setActiveEdgesMask:edgesMask rightClickMode:rcMode];
#else
                (void)edgesMask;
#endif
                if (rid) [self send:@"ok" body:@{@"synced": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"kvm.release"]) {
#if BT_BUILD_ROOTED
                [[BTHidBridgeClient shared] releaseAll];
#endif
                if (rid) [self send:@"ok" body:@{@"released": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"filedrag.offer"]) {
                [_fileDropManager handleIncomingOffer:b
                                       candidateHosts:peer.candidateHosts ?: @[]
                                     fallbackBulkPort:peer.bulkPort
                                  fallbackFingerprint:peer.remoteFingerprint
                                           sessionKey:peer.sessionKey
                                             deviceId:_deviceId ?: @"iphone"
                                           deviceName:self.deviceName ?: @"iPhone"];
                if (rid) [self send:@"ok" body:@{@"accepted": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"filedrag.cancel"]) {
                NSString *tid = [b[@"transferId"] isKindOfClass:NSString.class] ? b[@"transferId"] : nil;
                if (tid.length) [_fileDropManager handleOfferCancel:tid];
            }
            else if ([type isEqual:@"clipboard.sync"]) {
                BOOL ok = [_clipboardSync handleIncomingWireBody:b sourceNodeId:peer.pcId ?: @"host"];
                if (rid) [self send:@"ok" body:@{@"accepted": @(ok)} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"clipboard.history.paste"]) {
                NSString *itemId = [b[@"itemId"] isKindOfClass:NSString.class] ? b[@"itemId"] : @"";
                BOOL ok = [_clipboardSync pasteHistoryItemId:itemId];
                if (rid) [self send:@"ok" body:@{@"pasted": @(ok)} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"companion.surface.update"] || [type isEqual:@"companion.camera.request"]) {
                [self notify:type body:b];
                if (rid) [self send:@"ok" body:@{@"received": @YES} reply:rid channel:h.channel peer:peer];
            }
            else if ([type isEqual:@"cron.sync"]) {
#if BT_BUILD_ROOTED
                NSArray *jobs = [b[@"jobs"] isKindOfClass:NSArray.class] ? b[@"jobs"] : @[];
                NSError *syncErr = nil;
                NSUInteger count = [_cronCore saveSchedules:jobs error:&syncErr];
                if (syncErr) {
                    if (rid) [self fail:syncErr.localizedDescription ?: @"Failed to write cron schedules" message:m channel:h.channel peer:peer];
                } else {
                    if (rid) [self send:@"ok" body:@{
                        @"syncedCount": @(count),
                        @"updatedAtUtc": [BTCronCore formatIsoUtc:[NSDate date]],
                        @"dataDirectory": _cronCore.dataDirectory ?: @""
                    } reply:rid channel:h.channel peer:peer];
                }
#else
                if (rid) [self fail:@"Cron 24/7 daemon requires rooted BackThread build" message:m channel:h.channel peer:peer];
#endif
            }
            else if ([type isEqual:@"cron.run_now"]) {
#if BT_BUILD_ROOTED
                NSString *jobId = [b[@"jobId"] isKindOfClass:NSString.class] ? b[@"jobId"] : nil;
                NSDictionary *inlineJob = [b[@"job"] isKindOfClass:NSDictionary.class] ? b[@"job"] : nil;
                uint16_t channel = h.channel;
                BTCronCore *cron = _cronCore;
                dispatch_async(_worker, ^{
                    @autoreleasepool {
                        NSDictionary *res = [cron runJobById:jobId inlineJob:inlineJob triggeredBy:@"pc.run_now" atUtc:[NSDate date]];
                        if (rid) [self send:@"ok" body:res reply:rid channel:channel peer:peer];
                    }
                });
#else
                if (rid) [self fail:@"Cron 24/7 daemon requires rooted BackThread build" message:m channel:h.channel peer:peer];
#endif
            }
            else if ([type isEqual:@"cron.logs"]) {
#if BT_BUILD_ROOTED
                NSUInteger limit = [b[@"limit"] respondsToSelector:@selector(unsignedIntegerValue)]
                    ? MIN((NSUInteger)100, MAX((NSUInteger)1, [b[@"limit"] unsignedIntegerValue])) : 50;
                NSArray *logs = [_cronCore loadLogsWithLimit:limit];
                NSDictionary *st = [_cronCore loadState];
                if (rid) [self send:@"ok" body:@{
                    @"logs": logs ?: @[],
                    @"daemonState": st ?: @{},
                    @"dataDirectory": _cronCore.dataDirectory ?: @""
                } reply:rid channel:h.channel peer:peer];
#else
                if (rid) [self fail:@"Cron 24/7 daemon requires rooted BackThread build" message:m channel:h.channel peer:peer];
#endif
            }
            else if ([type isEqual:@"cron.alerts.drain"]) {
#if BT_BUILD_ROOTED
                NSArray *alerts = [_cronCore drainPendingAlerts];
                if (rid) [self send:@"ok" body:@{
                    @"alerts": alerts ?: @[]
                } reply:rid channel:h.channel peer:peer];
#else
                if (rid) [self fail:@"Cron 24/7 daemon requires rooted BackThread build" message:m channel:h.channel peer:peer];
#endif
            }
            else if ([type isEqual:@"file.begin"]) {
                if (dispatch_semaphore_wait(_fileSlots, DISPATCH_TIME_NOW) != 0) {
                    [self fail:@"File I/O queue is busy" message:m channel:h.channel peer:peer];
                    continue;
                }
                uint16_t channel = h.channel;
                dispatch_async(_fileIO, ^{
                    @autoreleasepool {
                        @try { if (!peer.closed) [self begin:b message:m channel:channel peer:peer]; }
                        @catch (NSException *e) { [self fail:e.reason message:m channel:channel peer:peer]; }
                        @finally { dispatch_semaphore_signal(self->_fileSlots); }
                    }
                });
            }
            else if ([type isEqual:@"file.commit"]) { [self commit:b message:m channel:h.channel peer:peer]; }
            else if ([type isEqual:@"file.read"]) {
                if (dispatch_semaphore_wait(_fileSlots, DISPATCH_TIME_NOW) != 0) { [self fail:@"File I/O queue is busy" message:m channel:h.channel peer:peer]; continue; }
                uint16_t channel = h.channel;
                dispatch_async(_fileIO, ^{
                    @autoreleasepool {
                        @try { [self download:b message:m channel:channel peer:peer]; }
                        @catch (NSException *e) { [self send:@"error" body:@{@"error": e.reason ?: @"Artifact read failed"} reply:m[@"id"] channel:channel peer:peer]; }
                        @finally { dispatch_semaphore_signal(self->_fileSlots); }
                    }
                });
            }
            else if ([type isEqual:@"file.list"]) {
                NSMutableArray *files = [NSMutableArray new];
                for (NSString *name in [[NSFileManager defaultManager] contentsOfDirectoryAtPath:_root error:nil]) {
                    if (![name hasPrefix:@"."] && files.count < 256) {
                        NSDictionary *a = [[NSFileManager defaultManager] attributesOfItemAtPath:[self path:name] error:nil];
                        if (a) [files addObject:@{@"name": name, @"size": a[NSFileSize]}];
                    }
                }
                [self send:@"ok" body:@{@"files": files} reply:rid channel:h.channel peer:peer];
            }
            else if (![m[@"replyTo"] isKindOfClass:NSString.class]) {
                [self fail:@"Unsupported operation" message:m channel:h.channel peer:peer];
            }
        }
    }
}

- (BOOL)event:(NSDictionary *)b {
    NSString *eid = b[@"id"], *title = b[@"title"], *text = b[@"body"], *source = b[@"source"];
    if (![eid isKindOfClass:NSString.class] || eid.length == 0 || eid.length > 64 || ![title isKindOfClass:NSString.class] || title.length > 256 || ![text isKindOfClass:NSString.class] || text.length > 2048 || ![source isKindOfClass:NSString.class] || source.length > 128) return NO;
    id appName = b[@"appName"]; if (appName && appName != NSNull.null && (![appName isKindOfClass:NSString.class] || [appName length] > 128)) return NO;
    id category = b[@"category"]; if (category && category != NSNull.null && (![category isKindOfClass:NSString.class] || [category length] > 64)) return NO;
    id iconB64 = b[@"iconBase64"]; if (iconB64 && iconB64 != NSNull.null && (![iconB64 isKindOfClass:NSString.class] || [iconB64 length] > 24000)) return NO;
    NSISO8601DateFormatter *formatter = [NSISO8601DateFormatter new];
    formatter.formatOptions = NSISO8601DateFormatWithInternetDateTime | NSISO8601DateFormatWithFractionalSeconds;
    NSDate *expiry = [formatter dateFromString:b[@"expiresUtc"] ?: @""];
    if (!expiry) { formatter.formatOptions = NSISO8601DateFormatWithInternetDateTime; expiry = [formatter dateFromString:b[@"expiresUtc"] ?: @""]; }
    if (!expiry || [expiry timeIntervalSinceNow] <= 0 || [expiry timeIntervalSinceNow] > 86400 || [b[@"priority"] intValue] < 0 || [b[@"priority"] intValue] > 3) return NO;
    NSString *trimmedBody = [text stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]] ?: @"";
    NSString *bodyHash = [BTClipboardSync sha256Hex:([trimmedBody dataUsingEncoding:NSUTF8StringEncoding] ?: [NSData data])];
    NSString *contentKey = [NSString stringWithFormat:@"%@|%@|%@",
                            [source lowercaseString],
                            [title stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]] ?: @"",
                            bodyHash];
    CFAbsoluteTime nowTs = CFAbsoluteTimeGetCurrent();
    @synchronized(self) {
        if (!_eventWindow || -[_eventWindow timeIntervalSinceNow] >= 1) { _eventWindow = [NSDate date]; _eventsInWindow = 0; }
        if (++_eventsInWindow > 10) return NO;
        if ([_recentNotificationContent[contentKey] doubleValue] > nowTs) return NO;
        for (NSDictionary *e in _events) if ([e[@"id"] isEqual:eid]) return NO;
        _recentNotificationContent[contentKey] = @(nowTs + 5.0);
        if (_recentNotificationContent.count > 64) {
            for (NSString *k in _recentNotificationContent.allKeys) {
                if ([_recentNotificationContent[k] doubleValue] <= nowTs) [_recentNotificationContent removeObjectForKey:k];
            }
        }
        [_events addObject:[b copy]];
        while (_events.count > 64) [_events removeObjectAtIndex:0];
    }
    [self notify:@"event.publish" body:b];
    return YES;
}

- (void)begin:(NSDictionary *)b message:(NSDictionary *)m channel:(uint16_t)c peer:(BTPeerLink *)peer {
    NSString *part = [self part:b[@"transferId"]], *name = [self path:b[@"name"]];
    long long size = [b[@"size"] longLongValue];
    if (!part || !name || size < 0 || size > 2147483648LL || !hexString(b[@"sha256"], 64)) { [self fail:@"Invalid transfer" message:m channel:c peer:peer]; return; }
    @synchronized(self) { if ([_committing containsObject:[b[@"transferId"] lowercaseString]]) { [self fail:@"Transfer commit is still active" message:m channel:c peer:peer]; return; } }
    NSString *meta = [part stringByAppendingString:@".json"];
    NSData *old = [NSData dataWithContentsOfFile:meta];
    if (old) {
        NSDictionary *previous = [NSJSONSerialization JSONObjectWithData:old options:0 error:nil];
        if (![previous isEqual:b]) { [self fail:@"Transfer identifier conflict" message:m channel:c peer:peer]; return; }
    } else {
        NSUInteger count = 0, completed = 0;
        unsigned long long reserved = 0;
        for (NSString *file in [[NSFileManager defaultManager] contentsOfDirectoryAtPath:_root error:nil]) {
            NSString *path = [_root stringByAppendingPathComponent:file];
            if ([file hasSuffix:@".part.json"]) {
                count++;
                NSDictionary *spec = [NSJSONSerialization JSONObjectWithData:[NSData dataWithContentsOfFile:path] ?: [NSData data] options:0 error:nil];
                if (!spec) { [self fail:@"Invalid transfer journal" message:m channel:c peer:peer]; return; }
                reserved += [spec[@"size"] unsignedLongLongValue];
            } else if (![file hasPrefix:@"."]) {
                completed++;
                reserved += [[[NSFileManager defaultManager] attributesOfItemAtPath:path error:nil][NSFileSize] unsignedLongLongValue];
            }
        }
        if (count >= 16) { [self fail:@"Too many unfinished transfers" message:m channel:c peer:peer]; return; }
        if (reserved > 2147483648ULL - (unsigned long long)size) { [self fail:@"Application storage quota exceeded (2 GiB), including reserved partial transfers" message:m channel:c peer:peer]; return; }
        if (completed >= 256 && ![[NSFileManager defaultManager] fileExistsAtPath:name]) { [self fail:@"Stored file count limit reached" message:m channel:c peer:peer]; return; }
        unsigned long long free = [[[NSFileManager defaultManager] attributesOfFileSystemForPath:_root error:nil][NSFileSystemFreeSize] unsignedLongLongValue];
        if (free < (unsigned long long)size + 64ULL * 1024 * 1024) { [self fail:@"Insufficient storage: preserve at least 64 MiB free" message:m channel:c peer:peer]; return; }
        NSError *error = nil;
        NSData *data = [NSJSONSerialization dataWithJSONObject:b options:0 error:&error];
        if (![data writeToFile:meta options:NSDataWritingAtomic error:&error]) { [self fail:error.localizedDescription message:m channel:c peer:peer]; return; }
    }
    if (![[NSFileManager defaultManager] fileExistsAtPath:part]) [[NSFileManager defaultManager] createFileAtPath:part contents:nil attributes:nil];
    unsigned long long offset = [[[NSFileManager defaultManager] attributesOfItemAtPath:part error:nil][NSFileSize] unsignedLongLongValue];
    if (offset > (unsigned long long)size) { [self fail:@"Partial file exceeds declared size" message:m channel:c peer:peer]; return; }
    [self send:@"ok" body:@{@"offset": @(offset)} reply:m[@"id"] channel:c peer:peer];
}

- (BOOL)append:(NSData *)data peer:(BTPeerLink *)peer {
    if (peer.closed || _stopping) return NO;
    if (data.length < 40 || data.length > 32808) return NO;
    NSString *tid = [[NSString alloc] initWithBytes:data.bytes length:32 encoding:NSASCIIStringEncoding];
    NSString *part = [self part:tid];
    if (!part) return NO;
    @synchronized(self) { if ([_committing containsObject:tid.lowercaseString]) return NO; }
    NSDictionary *spec = [NSJSONSerialization JSONObjectWithData:[NSData dataWithContentsOfFile:[part stringByAppendingString:@".json"]] ?: [NSData data] options:0 error:nil];
    if (!spec) return NO;
    uint64_t offset = bt_u64((const uint8_t *)data.bytes + 32);
    NSFileHandle *file = [NSFileHandle fileHandleForWritingAtPath:part];
    if (!file) return NO;
    unsigned long long length = [file seekToEndOfFile];
    if (offset > length || offset + data.length - 40 > [spec[@"size"] unsignedLongLongValue] || (offset < length && offset + data.length - 40 > length)) { [file closeFile]; return NO; }
    if (offset == length) { [file writeData:[data subdataWithRange:NSMakeRange(40, data.length - 40)]]; [file synchronizeFile]; length = [file offsetInFile]; }
    [file closeFile];
    return [self send:@"file.ack" body:@{@"transferId": tid, @"offset": @(length)} reply:nil channel:5 peer:peer];
}

- (void)commit:(NSDictionary *)b message:(NSDictionary *)m channel:(uint16_t)c peer:(BTPeerLink *)peer {
    if (!hexString(b[@"transferId"], 32)) { [self fail:@"Invalid transfer" message:m channel:c peer:peer]; return; }
    NSString *tid = [b[@"transferId"] lowercaseString];
    NSString *part = [self part:tid];
    if (!part) { [self fail:@"Invalid transfer" message:m channel:c peer:peer]; return; }
    @synchronized(self) {
        if (_queuedJobs >= 8 || [_committing containsObject:tid]) { [self fail:@"Worker queue full or transfer commit already active" message:m channel:c peer:peer]; return; }
        _queuedJobs++;
        [_committing addObject:tid];
    }
    dispatch_async(_worker, ^{
        @autoreleasepool {
            @try {
                NSString *meta = [part stringByAppendingString:@".json"];
                NSDictionary *spec = [NSJSONSerialization JSONObjectWithData:[NSData dataWithContentsOfFile:meta] ?: [NSData data] options:0 error:nil];
                NSString *destination = [self path:spec[@"name"]];
                NSError *error = nil;
                NSString *sha = [self hash:part job:nil error:&error peer:peer];
                unsigned long long length = [[[NSFileManager defaultManager] attributesOfItemAtPath:part error:nil][NSFileSize] unsignedLongLongValue];
                if (!destination || !sha || length != [spec[@"size"] unsignedLongLongValue] || ![sha isEqual:[spec[@"sha256"] lowercaseString]]) {
                    [self send:@"error" body:@{@"error": error.localizedDescription ?: @"Incomplete transfer or checksum mismatch"} reply:m[@"id"] channel:c peer:peer];
                } else if (rename(part.fileSystemRepresentation, destination.fileSystemRepresentation)) {
                    [self send:@"error" body:@{@"error": @"Atomic archive rename failed"} reply:m[@"id"] channel:c peer:peer];
                } else {
                    [[NSFileManager defaultManager] removeItemAtPath:meta error:nil];
                    [self send:@"ok" body:@{@"name": spec[@"name"], @"size": @(length), @"sha256": sha} reply:m[@"id"] channel:c peer:peer];
                }
            } @catch (NSException *e) {
                [self send:@"error" body:@{@"error": e.reason ?: @"Commit failed"} reply:m[@"id"] channel:c peer:peer];
            } @finally {
                @synchronized(self) { self->_queuedJobs--; [self->_committing removeObject:tid]; }
            }
        }
    });
}

- (void)download:(NSDictionary *)b message:(NSDictionary *)m channel:(uint16_t)c peer:(BTPeerLink *)peer {
    if (peer.closed || _stopping) return;
    NSString *path = [self path:b[@"name"]], *tid = b[@"transferId"];
    long long offset = [b[@"offset"] longLongValue];
    int count = [b[@"count"] intValue];
    if (!path || !hexString(tid, 32) || offset < 0 || count < 1 || count > 32768) {
        [self send:@"error" body:@{@"error": @"Invalid artifact range"} reply:m[@"id"] channel:c peer:peer];
        return;
    }
    NSFileHandle *file = [NSFileHandle fileHandleForReadingAtPath:path];
    if (!file) { [self send:@"error" body:@{@"error": @"Artifact not found"} reply:m[@"id"] channel:c peer:peer]; return; }
    @try {
        unsigned long long size = [file seekToEndOfFile];
        if ((unsigned long long)offset > size) { [self send:@"error" body:@{@"error": @"Read beyond file"} reply:m[@"id"] channel:c peer:peer]; return; }
        [file seekToFileOffset:(unsigned long long)offset];
        NSData *chunk = [file readDataOfLength:(NSUInteger)count];
        NSMutableData *payload = [NSMutableData dataWithLength:40];
        memcpy(payload.mutableBytes, [tid dataUsingEncoding:NSASCIIStringEncoding].bytes, 32);
        bt_put64((uint8_t *)payload.mutableBytes + 32, (uint64_t)offset);
        [payload appendData:chunk];
        if ([self writeFrame:payload channel:6 peer:peer]) [self send:@"ok" body:@{@"length": @(chunk.length)} reply:m[@"id"] channel:c peer:peer];
    } @finally {
        [file closeFile];
    }
}

- (void)persist {
    NSData *data = [NSJSONSerialization dataWithJSONObject:_jobs options:0 error:nil];
    [data writeToFile:[_root stringByAppendingPathComponent:@".jobs.json"] atomically:YES];
}

- (void)update:(NSDictionary *)state peer:(BTPeerLink *)peer {
    @synchronized(self) {
        NSString *previous = _jobs[state[@"jobId"]][@"state"];
        _jobs[state[@"jobId"]] = state;
        if (![previous isEqual:state[@"state"]]) [self persist];
    }
    [self notify:@"job.progress" body:state];
    [self send:@"job.progress" body:state reply:nil channel:5 peer:peer];
}

- (BOOL)cancelled:(NSString *)jid {
    @synchronized(self) { return _stopping || (jid && [_cancelled containsObject:jid]); }
}

- (NSString *)hash:(NSString *)path job:(NSString *)jid error:(NSError **)error peer:(BTPeerLink *)peer {
    FILE *file = fopen(path.fileSystemRepresentation, "rb");
    if (!file) { if (error) *error = [NSError errorWithDomain:NSPOSIXErrorDomain code:errno userInfo:nil]; return nil; }
    struct stat st;
    if (fstat(fileno(file), &st)) { if (error) *error = [NSError errorWithDomain:NSPOSIXErrorDomain code:errno userInfo:nil]; fclose(file); return nil; }
    CC_SHA256_CTX hash;
    CC_SHA256_Init(&hash);
    uint8_t buffer[32768];
    size_t n;
    BOOL failed = NO;
    uint64_t done = 0;
    double last = 0;
    while ((n = fread(buffer, 1, sizeof(buffer), file)) > 0) {
        while (self.memoryPressure && ![self cancelled:jid]) usleep(100000);
        if ([self cancelled:jid]) { failed = YES; break; }
        CC_SHA256_Update(&hash, buffer, (CC_LONG)n);
        done += n;
        double progress = st.st_size ? ((double)done / (double)st.st_size) : 1;
        if (jid && progress - last >= .1) { [self update:@{@"jobId": jid, @"state": @"running", @"progress": @(progress)} peer:peer]; last = progress; }
    }
    if (ferror(file)) failed = YES;
    fclose(file);
    if (failed) return nil;
    uint8_t digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256_Final(digest, &hash);
    return hex(digest, sizeof(digest));
}

- (void)submit:(NSDictionary *)b message:(NSDictionary *)m channel:(uint16_t)c peer:(BTPeerLink *)peer {
    NSString *jid = b[@"jobId"], *kind = b[@"kind"], *name = b[@"name"];
    NSArray<NSString *> *allowedKinds = [BTWorkerEngine supportedJobKinds];
    if (![jid isKindOfClass:NSString.class] || jid.length == 0 || jid.length > 64 || ![allowedKinds containsObject:kind] || ![name isKindOfClass:NSString.class]) {
        [self fail:@"Invalid or unsupported job" message:m channel:c peer:peer];
        return;
    }
    @synchronized(self) {
        if (_jobs[jid]) {
            if (_jobSpecs[jid] && ![_jobSpecs[jid] isEqual:b]) [self fail:@"Job ID conflict" message:m channel:c peer:peer];
            else [self send:@"ok" body:_jobs[jid] reply:m[@"id"] channel:c peer:peer];
            return;
        }
        if (_queuedJobs >= 8 || self.memoryPressure) { [self fail:@"Worker busy or paused for memory pressure" message:m channel:c peer:peer]; return; }
        if (_jobs.count >= 64) {
            NSString *old = nil;
            for (NSString *key in _jobs) if (![@[@"queued", @"running"] containsObject:_jobs[key][@"state"]]) { old = key; break; }
            if (!old) { [self fail:@"Job history full" message:m channel:c peer:peer]; return; }
            [_jobs removeObjectForKey:old];
            [_jobSpecs removeObjectForKey:old];
        }
        _queuedJobs++;
        _jobSpecs[jid] = [b copy];
        _jobs[jid] = @{@"jobId": jid, @"state": @"queued", @"progress": @0};
        [self persist];
        [self send:@"ok" body:_jobs[jid] reply:m[@"id"] channel:c peer:peer];
    }
    dispatch_async(_worker, ^{
        @autoreleasepool {
            NSDictionary *result = nil;
            NSString *error = nil;
            @try {
                if (![self cancelled:jid]) {
                    [self update:@{@"jobId": jid, @"state": @"running", @"progress": @0} peer:peer];
                    NSString *path = [self path:name];
                    if ([kind isEqual:@"diagnostic"]) {
                        if ([name isEqual:@"version"]) result = @{@"agent": @"BackThread.Agent", @"version": @"0.3.0", @"protocol": @1};
                        else if ([name isEqual:@"memory"]) {
                            mach_task_basic_info_data_t info;
                            mach_msg_type_number_t count = MACH_TASK_BASIC_INFO_COUNT;
                            kern_return_t status = task_info(mach_task_self(), MACH_TASK_BASIC_INFO, (task_info_t)&info, &count);
                            if (status == KERN_SUCCESS) result = @{@"residentBytes": @(info.resident_size), @"virtualBytes": @(info.virtual_size), @"physicalMemory": @([NSProcessInfo processInfo].physicalMemory), @"thermalState": [BTWorkerEngine thermalStateName]};
                            else error = @"task_info failed";
                        } else error = @"Diagnostic is not authorized";
                    } else if ([BTWorkerEngine supportsExtendedJobKind:kind]) {
                        if (![kind isEqual:@"feed.poll"] && !path) {
                            error = @"Invalid storage name";
                        } else {
                            NSDictionary *params = [b[@"parameters"] isKindOfClass:NSDictionary.class] ? b[@"parameters"] : nil;
                            result = [BTWorkerEngine executeJobKind:kind
                                                               name:name
                                                          inputPath:path
                                                         storageDir:self->_root
                                                         parameters:params
                                                        isCancelled:^BOOL{
                                                            while (self.memoryPressure && ![self cancelled:jid]) usleep(100000);
                                                            return [self cancelled:jid];
                                                        }
                                                         onProgress:^(double progress) {
                                                             [self update:@{@"jobId": jid, @"state": @"running", @"progress": @(progress)} peer:peer];
                                                         }
                                                              error:&error];
                        }
                    } else if (!path) {
                        error = @"Invalid storage name";
                    } else if ([kind isEqual:@"metadata"]) {
                        NSDictionary *a = [[NSFileManager defaultManager] attributesOfItemAtPath:path error:nil];
                        if (a) result = @{@"name": name, @"size": a[NSFileSize]};
                        else error = @"File not found";
                    } else if ([kind isEqual:@"text"]) {
                        FILE *file = fopen(path.fileSystemRepresentation, "rb");
                        if (!file) error = @"File not found";
                        else {
                            uint8_t buffer[32768];
                            size_t n;
                            uint64_t bytes = 0, lines = 0, words = 0;
                            BOOL inWord = NO;
                            int last = -1;
                            while ((n = fread(buffer, 1, sizeof(buffer), file)) > 0) {
                                while (self.memoryPressure && ![self cancelled:jid]) usleep(100000);
                                if ([self cancelled:jid]) break;
                                for (size_t i = 0; i < n; i++) {
                                    int ch = buffer[i];
                                    BOOL space = ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r' || ch == '\f' || ch == '\v';
                                    if (ch == '\n') lines++;
                                    if (!space && !inWord) words++;
                                    inWord = !space;
                                    last = ch;
                                }
                                bytes += n;
                            }
                            if (ferror(file)) error = @"File read failed";
                            fclose(file);
                            if (!error) result = @{@"bytes": @(bytes), @"lines": @(lines + (last >= 0 && last != 10)), @"words": @(words), @"wordDefinition": @"ASCII whitespace"};
                        }
                    } else {
                        NSError *e = nil;
                        NSString *sha = [self hash:path job:jid error:&e peer:peer];
                        if (!sha) error = e.localizedDescription ?: @"Hash failed";
                        else if ([kind isEqual:@"verify"] && ![sha isEqual:[b[@"expectedSha256"] lowercaseString]]) error = @"Integrity verification failed";
                        else result = @{@"sha256": sha, @"verified": @([kind isEqual:@"verify"])};
                    }
                }
            } @catch (NSException *e) {
                error = e.reason;
            }
            BOOL cancelled = [self cancelled:jid];
            NSString *state = cancelled ? @"cancelled" : error ? @"failed" : @"completed";
            NSMutableDictionary *s = [@{@"jobId": jid, @"state": state, @"progress": @([state isEqual:@"completed"] ? 1 : 0)} mutableCopy];
            if (result) s[@"result"] = result;
            if (error) s[@"error"] = error;
            [self update:s peer:peer];
            @synchronized(self) { self->_queuedJobs--; [self->_cancelled removeObject:jid]; }
        }
    });
}

@end
