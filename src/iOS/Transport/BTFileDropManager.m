#import "BTFileDropManager.h"
#import "BTBulkTlsClient.h"
#import "BTWifiClient.h"

#import <Photos/Photos.h>
#import <UIKit/UIKit.h>
#import <UserNotifications/UserNotifications.h>

@interface BTiOSIncomingOfferState : NSObject
@property(nonatomic, copy) NSString *transferId;
@property(nonatomic, copy) NSString *mode;
@property(nonatomic, copy) NSArray<NSDictionary *> *items;
@property(nonatomic, copy) NSArray<NSString *> *hosts;
@property(nonatomic, assign) uint16_t bulkPort;
@property(nonatomic, copy) NSString *fingerprint;
@property(nonatomic, strong) NSData *sessionKey;
@property(nonatomic, copy) NSString *deviceId;
@property(nonatomic, copy) NSString *deviceName;
@property(nonatomic, copy) NSString *stageDir;
@property(nonatomic, strong) NSMutableDictionary<NSNumber *, NSString *> *stagedPaths;
@property(nonatomic, assign) BOOL cancelled;
@property(nonatomic, assign) BOOL dropRequested;
@property(nonatomic, assign) BOOL pulling;
@end

@implementation BTiOSIncomingOfferState
@end

@implementation BTFileDropManager {
    BTWifiClient *_wifiClient;
    dispatch_queue_t _queue;
    NSLock *_lock;
    NSMutableDictionary<NSString *, BTiOSIncomingOfferState *> *_offers;
    NSString *_activeOfferId;
    NSString *_lastReceivedPath;
    NSString *_lastReceivedSummary;
}

- (instancetype)initWithWifiClient:(BTWifiClient *)wifiClient {
    if ((self = [super init])) {
        _wifiClient = wifiClient;
        _queue = dispatch_queue_create("app.backthread.ios.filedrop", DISPATCH_QUEUE_SERIAL);
        _lock = [NSLock new];
        _offers = [NSMutableDictionary new];
        _dropDirectory = [self resolveDropDirectory];
    }
    return self;
}

- (NSString *)resolveDropDirectory {
    NSFileManager *fm = [NSFileManager defaultManager];
#if BT_BUILD_ROOTED
    NSString *mobileDrop = @"/var/mobile/Documents/BackThreadDrop";
    if ([fm createDirectoryAtPath:mobileDrop withIntermediateDirectories:YES attributes:nil error:nil] &&
        [fm isWritableFileAtPath:mobileDrop]) {
        return mobileDrop;
    }
#endif
    NSString *docs = NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES).firstObject ?: NSTemporaryDirectory();
    NSString *appDrop = [docs stringByAppendingPathComponent:@"BackThreadDrop"];
    [fm createDirectoryAtPath:appDrop withIntermediateDirectories:YES attributes:nil error:nil];
    return appDrop;
}

- (NSString *)lastReceivedPath { [_lock lock]; NSString *p = [_lastReceivedPath copy]; [_lock unlock]; return p; }
- (void)setLastReceivedPath:(NSString *)lastReceivedPath { [_lock lock]; _lastReceivedPath = [lastReceivedPath copy]; [_lock unlock]; }
- (NSString *)lastReceivedSummary { [_lock lock]; NSString *s = [_lastReceivedSummary copy]; [_lock unlock]; return s; }
- (void)setLastReceivedSummary:(NSString *)lastReceivedSummary { [_lock lock]; _lastReceivedSummary = [lastReceivedSummary copy]; [_lock unlock]; }

- (void)emitEvent:(NSString *)type body:(NSDictionary *)body {
    void (^cb)(NSString *, NSDictionary *) = self.onEvent;
    if (cb) {
        dispatch_async(dispatch_get_main_queue(), ^{
            cb(type, body ?: @{});
        });
    }
}

- (void)updatePill:(NSString * _Nullable)label {
    void (^cb)(NSString * _Nullable) = self.onPillUpdate;
    if (cb) cb(label);
}

- (void)handleIncomingOffer:(NSDictionary *)offerBody
             candidateHosts:(NSArray<NSString *> *)hosts
           fallbackBulkPort:(uint16_t)fallbackPort
        fallbackFingerprint:(NSString *)fallbackFingerprint
                 sessionKey:(NSData *)sessionKey
                   deviceId:(NSString *)deviceId
                 deviceName:(NSString *)deviceName {
    NSString *tid = [offerBody[@"transferId"] isKindOfClass:NSString.class] ? offerBody[@"transferId"] : nil;
    NSArray *items = [offerBody[@"items"] isKindOfClass:NSArray.class] ? offerBody[@"items"] : nil;
    if (!tid.length || items.count == 0) return;

    NSString *safeTid = [BTBulkTlsClient sanitizeItemName:tid];
    if (!safeTid.length) return;

    NSString *offerHost = [offerBody[@"bulkHost"] isKindOfClass:NSString.class] ? offerBody[@"bulkHost"] : @"";
    NSMutableArray<NSString *> *mergedHosts = [NSMutableArray new];
    for (NSString *h in hosts) {
        if ([h isKindOfClass:NSString.class] && h.length && ![mergedHosts containsObject:h]) [mergedHosts addObject:h];
    }
    if (offerHost.length && ![mergedHosts containsObject:offerHost]) [mergedHosts addObject:offerHost];

    int bodyPort = [offerBody[@"bulkPort"] isKindOfClass:NSNumber.class] ? [offerBody[@"bulkPort"] intValue] : 0;
    uint16_t port = (bodyPort > 0 && bodyPort <= 65535) ? (uint16_t)bodyPort : fallbackPort;
    NSString *fp = [offerBody[@"fingerprint"] isKindOfClass:NSString.class] && [offerBody[@"fingerprint"] length] == 64
        ? [offerBody[@"fingerprint"] lowercaseString]
        : fallbackFingerprint;
    if (port == 0 || fp.length != 64 || sessionKey.length != 32 || mergedHosts.count == 0) return;

    NSString *mode = [offerBody[@"mode"] isKindOfClass:NSString.class] ? offerBody[@"mode"] : @"promise";
    NSString *stageDir = [[NSTemporaryDirectory() stringByAppendingPathComponent:@"bt-incoming"] stringByAppendingPathComponent:safeTid];
    [[NSFileManager defaultManager] createDirectoryAtPath:stageDir withIntermediateDirectories:YES attributes:nil error:nil];

    BTiOSIncomingOfferState *st = [BTiOSIncomingOfferState new];
    st.transferId = tid;
    st.mode = mode;
    st.items = items;
    st.hosts = mergedHosts;
    st.bulkPort = port;
    st.fingerprint = fp;
    st.sessionKey = sessionKey;
    st.deviceId = deviceId;
    st.deviceName = deviceName;
    st.stageDir = stageDir;
    st.stagedPaths = [NSMutableDictionary new];

    [_lock lock];
    _offers[tid] = st;
    _activeOfferId = tid;
    [_lock unlock];

    NSDictionary *firstItem = [items.firstObject isKindOfClass:NSDictionary.class] ? items.firstObject : @{};
    NSString *firstName = [firstItem[@"name"] isKindOfClass:NSString.class] ? firstItem[@"name"] : @"File";
    NSString *pill = items.count > 1 ? [NSString stringWithFormat:@"%@ (+%lu)", firstName, (unsigned long)(items.count - 1)] : firstName;
    [self updatePill:pill];
    [self emitEvent:@"filedrag.incoming" body:@{
        @"transferId": tid,
        @"label": pill,
        @"mode": mode,
        @"count": @(items.count)
    }];

    if ([mode isEqualToString:@"speculative"]) {
        [self materializeOfferAsync:st autoFinalizeWhenDropRequested:YES];
    }
}

- (void)handleOfferCancel:(NSString *)transferId {
    if (!transferId.length) return;
    [_lock lock];
    BTiOSIncomingOfferState *st = _offers[transferId];
    if (st) {
        st.cancelled = YES;
        [_offers removeObjectForKey:transferId];
    }
    if ([_activeOfferId isEqualToString:transferId]) {
        _activeOfferId = nil;
    }
    [_lock unlock];
    [self updatePill:nil];
    if (st.stageDir) {
        [[NSFileManager defaultManager] removeItemAtPath:st.stageDir error:nil];
    }
}

- (void)completeActiveDropIfPresent {
    [_lock lock];
    BTiOSIncomingOfferState *st = _activeOfferId ? _offers[_activeOfferId] : nil;
    if (st) {
        st.dropRequested = YES;
        _activeOfferId = nil;
    }
    [_lock unlock];

    [self updatePill:nil];
    if (!st || st.cancelled) return;

    dispatch_async(_queue, ^{
        if (!st.pulling) {
            [self materializeOfferSync:st finalizeAfter:YES];
        }
    });
}

- (void)acceptActiveOfferExplicitly {
    [self completeActiveDropIfPresent];
}

- (void)materializeOfferAsync:(BTiOSIncomingOfferState *)st autoFinalizeWhenDropRequested:(BOOL)autoFinalize {
    dispatch_async(_queue, ^{
        [self materializeOfferSync:st finalizeAfter:autoFinalize];
    });
}

- (void)materializeOfferSync:(BTiOSIncomingOfferState *)st finalizeAfter:(BOOL)autoFinalize {
    @synchronized(st) {
        if (st.cancelled || st.pulling) return;
        st.pulling = YES;
    }

    NSError *pullErr = nil;
    for (NSUInteger i = 0; i < st.items.count; i++) {
        if (st.cancelled) break;
        NSDictionary *item = st.items[i];
        if (![item isKindOfClass:NSDictionary.class]) continue;
        NSNumber *idxNum = [item[@"index"] isKindOfClass:NSNumber.class] ? item[@"index"] : @(i);
        NSString *rawName = [item[@"name"] isKindOfClass:NSString.class] ? item[@"name"] : [NSString stringWithFormat:@"item-%lu", (unsigned long)i];
        NSString *safeName = [BTBulkTlsClient sanitizeItemName:rawName] ?: [NSString stringWithFormat:@"item-%lu", (unsigned long)i];
        BOOL isDir = [item[@"isDirectory"] isKindOfClass:NSNumber.class] && [item[@"isDirectory"] boolValue];

        if (st.stagedPaths[idxNum]) continue;
        NSString *dest = [st.stageDir stringByAppendingPathComponent:safeName];
        NSString *sha = [BTBulkTlsClient pullItemWithWifiClient:_wifiClient
                                                 candidateHosts:st.hosts
                                                       bulkPort:st.bulkPort
                                                    fingerprint:st.fingerprint
                                                     sessionKey:st.sessionKey
                                                       deviceId:st.deviceId
                                                     deviceName:st.deviceName
                                                     transferId:st.transferId
                                                      itemIndex:idxNum.integerValue
                                                    isDirectory:isDir
                                                destinationPath:dest
                                                       progress:nil
                                                          error:&pullErr];
        if (!sha) break;
        st.stagedPaths[idxNum] = dest;
    }

    @synchronized(st) {
        st.pulling = NO;
    }

    if (pullErr) {
        [self emitEvent:@"filedrag.error" body:@{@"transferId": st.transferId, @"error": pullErr.localizedDescription ?: @"Download failed"}];
        return;
    }

    if (st.dropRequested || (![st.mode isEqualToString:@"speculative"] && autoFinalize)) {
        [self finalizeOffer:st];
    }
}

- (void)finalizeOffer:(BTiOSIncomingOfferState *)st {
    if (st.cancelled) return;
    [_lock lock];
    [_offers removeObjectForKey:st.transferId];
    [_lock unlock];

    NSFileManager *fm = [NSFileManager defaultManager];
    NSMutableArray<NSString *> *savedSummaryNames = [NSMutableArray new];
    NSString *lastFinalPath = nil;
    NSString *lastAction = @"saved";

    for (NSUInteger i = 0; i < st.items.count; i++) {
        NSDictionary *item = st.items[i];
        NSNumber *idxNum = [item[@"index"] isKindOfClass:NSNumber.class] ? item[@"index"] : @(i);
        NSString *src = st.stagedPaths[idxNum];
        if (!src || ![fm fileExistsAtPath:src]) continue;

        NSString *fileName = src.lastPathComponent;
        NSString *ext = [fileName pathExtension].lowercaseString;
        BOOL isImage = [@[@"jpg", @"jpeg", @"png", @"heic", @"webp", @"gif"] containsObject:ext];
        BOOL isVideo = [@[@"mp4", @"mov", @"m4v"] containsObject:ext];
        BOOL isPackage = [@[@"deb", @"ipa"] containsObject:ext];

        if (isImage) {
            UIImage *img = [UIImage imageWithContentsOfFile:src];
            if (img) {
                dispatch_async(dispatch_get_main_queue(), ^{
                    [UIPasteboard generalPasteboard].image = img;
                });
            }
            [self saveMediaURLToPhotoLibrary:[NSURL fileURLWithPath:src] isVideo:NO];
        } else if (isVideo) {
            [self saveMediaURLToPhotoLibrary:[NSURL fileURLWithPath:src] isVideo:YES];
        }

        NSString *dst = [self uniqueDropPathForName:fileName];
        [fm removeItemAtPath:dst error:nil];
        [fm copyItemAtPath:src toPath:dst error:nil];
        lastFinalPath = dst;
        [savedSummaryNames addObject:dst.lastPathComponent];
        if (isPackage) lastAction = @"install-package";
        else if (isImage || isVideo) lastAction = @"photos-and-clipboard";
    }

    [fm removeItemAtPath:st.stageDir error:nil];

    if (savedSummaryNames.count > 0) {
        NSString *joined = [savedSummaryNames componentsJoinedByString:@", "];
        self.lastReceivedPath = lastFinalPath;
        self.lastReceivedSummary = joined;
        [self emitEvent:@"filedrag.completed" body:@{
            @"transferId": st.transferId,
            @"summary": joined,
            @"path": lastFinalPath ?: @"",
            @"action": lastAction
        }];
        [self postLocalDropNotification:joined action:lastAction];
    }
}

- (NSString *)uniqueDropPathForName:(NSString *)fileName {
    NSFileManager *fm = [NSFileManager defaultManager];
    NSString *candidate = [_dropDirectory stringByAppendingPathComponent:fileName];
    if (![fm fileExistsAtPath:candidate]) return candidate;

    NSString *stem = [fileName stringByDeletingPathExtension];
    NSString *ext = [fileName pathExtension];
    for (int i = 1; i < 500; i++) {
        NSString *next = ext.length
            ? [NSString stringWithFormat:@"%@ (%d).%@", stem, i, ext]
            : [NSString stringWithFormat:@"%@ (%d)", stem, i];
        NSString *p = [_dropDirectory stringByAppendingPathComponent:next];
        if (![fm fileExistsAtPath:p]) return p;
    }
    return candidate;
}

- (void)saveMediaURLToPhotoLibrary:(NSURL *)fileURL isVideo:(BOOL)isVideo {
    if (![PHPhotoLibrary class]) return;
    void (^performSave)(void) = ^{
        [[PHPhotoLibrary sharedPhotoLibrary] performChanges:^{
            if (isVideo) {
                [PHAssetChangeRequest creationRequestForAssetFromVideoAtFileURL:fileURL];
            } else {
                [PHAssetChangeRequest creationRequestForAssetFromImageAtFileURL:fileURL];
            }
        } completionHandler:nil];
    };

    if (@available(iOS 14.0, *)) {
        [PHPhotoLibrary requestAuthorizationForAccessLevel:PHAccessLevelAddOnly handler:^(PHAuthorizationStatus status) {
            if (status == PHAuthorizationStatusAuthorized || status == PHAuthorizationStatusLimited) {
                performSave();
            }
        }];
    } else {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
        [PHPhotoLibrary requestAuthorization:^(PHAuthorizationStatus status) {
            if (status == PHAuthorizationStatusAuthorized) {
                performSave();
            }
        }];
#pragma clang diagnostic pop
    }
}

- (void)postLocalDropNotification:(NSString *)summary action:(NSString *)action {
    if (![UNUserNotificationCenter class]) return;
    UNMutableNotificationContent *content = [UNMutableNotificationContent new];
    content.title = [action isEqualToString:@"install-package"] ? @"BackThread: Package Ready" : @"BackThread Drop Received";
    content.body = [action isEqualToString:@"photos-and-clipboard"]
        ? [NSString stringWithFormat:@"Saved to Photos & Clipboard: %@", summary]
        : [NSString stringWithFormat:@"Saved to BackThreadDrop: %@", summary];
    UNNotificationRequest *req = [UNNotificationRequest requestWithIdentifier:[[NSUUID UUID] UUIDString] content:content trigger:nil];
    [[UNUserNotificationCenter currentNotificationCenter] addNotificationRequest:req withCompletionHandler:nil];
}

- (NSDictionary * _Nullable)preparePushOfferFromURLs:(NSArray<NSURL *> *)urls
                                       sourceNodeId:(NSString *)sourceNodeId
                                       targetNodeId:(NSString *)targetNodeId
                                           autoSave:(BOOL)autoSave
                                        resolvedOut:(NSArray<NSString *> * _Nullable *)resolvedPathsOut {
    NSFileManager *fm = [NSFileManager defaultManager];
    NSMutableArray *items = [NSMutableArray new];
    NSMutableArray<NSString *> *resolved = [NSMutableArray new];
    uint64_t total = 0;
    NSInteger idx = 0;

    for (NSURL *url in urls) {
        if (!url.isFileURL) continue;
        BOOL accessed = [url startAccessingSecurityScopedResource];
        NSString *path = url.path;
        BOOL isDir = NO;
        BOOL exists = path.length && [fm fileExistsAtPath:path isDirectory:&isDir];
        if (!exists || isDir) {
            if (accessed) [url stopAccessingSecurityScopedResource];
            continue;
        }
        NSString *safeName = [BTBulkTlsClient sanitizeItemName:path.lastPathComponent];
        if (!safeName) {
            if (accessed) [url stopAccessingSecurityScopedResource];
            continue;
        }
        /* Stage into temp copy before releasing security-scoped resource */
        NSString *tmpStage = [[NSTemporaryDirectory() stringByAppendingPathComponent:@"bt-outgoing"] stringByAppendingPathComponent:[[[NSUUID UUID] UUIDString] substringToIndex:8]];
        [fm createDirectoryAtPath:tmpStage withIntermediateDirectories:YES attributes:nil error:nil];
        NSString *localCopy = [tmpStage stringByAppendingPathComponent:safeName];
        NSError *cpErr = nil;
        [fm copyItemAtPath:path toPath:localCopy error:&cpErr];
        if (accessed) [url stopAccessingSecurityScopedResource];
        if (cpErr || ![fm fileExistsAtPath:localCopy]) continue;

        NSDictionary *attrs = [fm attributesOfItemAtPath:localCopy error:nil];
        uint64_t size = [attrs[NSFileSize] unsignedLongLongValue];
        NSDate *mtime = attrs[NSFileModificationDate] ?: [NSDate date];
        int64_t mtimeMs = (int64_t)([mtime timeIntervalSince1970] * 1000.0);
        [items addObject:@{
            @"index": @(idx++),
            @"name": safeName,
            @"isDirectory": @NO,
            @"size": @(size),
            @"modifiedUnixMs": @(mtimeMs)
        }];
        [resolved addObject:localCopy];
        total += size;
    }

    if (items.count == 0) return nil;
    if (resolvedPathsOut) *resolvedPathsOut = [resolved copy];

    NSString *transferId = [[[NSUUID UUID] UUIDString] stringByReplacingOccurrencesOfString:@"-" withString:@""].lowercaseString;
    return @{
        @"transferId": transferId,
        @"sourceNodeId": sourceNodeId ?: @"iphone",
        @"targetNodeId": targetNodeId ?: @"",
        @"bulkHost": @"",
        @"bulkPort": @0,
        @"fingerprint": @"",
        @"mode": @"push",
        @"pushMode": @YES,
        @"autoSave": @(autoSave),
        @"totalBytes": @(total),
        @"items": items
    };
}

- (void)pushPreparedPaths:(NSArray<NSString *> *)paths
               transferId:(NSString *)transferId
           candidateHosts:(NSArray<NSString *> *)hosts
                 bulkPort:(uint16_t)bulkPort
              fingerprint:(NSString *)fingerprintHex
               sessionKey:(NSData *)sessionKey
                 deviceId:(NSString *)deviceId
               deviceName:(NSString *)deviceName
               completion:(void (^)(BOOL, NSString *))completion {
    dispatch_async(_queue, ^{
        NSError *lastErr = nil;
        NSUInteger sentCount = 0;
        for (NSUInteger i = 0; i < paths.count; i++) {
            NSString *path = paths[i];
            NSString *sha = [BTBulkTlsClient pushFileWithWifiClient:_wifiClient
                                                     candidateHosts:hosts
                                                           bulkPort:bulkPort
                                                        fingerprint:fingerprintHex
                                                         sessionKey:sessionKey
                                                           deviceId:deviceId
                                                         deviceName:deviceName
                                                         transferId:transferId
                                                          itemIndex:(NSInteger)i
                                                         sourcePath:path
                                                           progress:nil
                                                              error:&lastErr];
            [[NSFileManager defaultManager] removeItemAtPath:[path stringByDeletingLastPathComponent] error:nil];
            if (!sha) break;
            sentCount++;
        }
        BOOL ok = (sentCount == paths.count && lastErr == nil);
        NSString *msg = ok
            ? [NSString stringWithFormat:@"Sent %lu item(s) to PC/Mac", (unsigned long)sentCount]
            : (lastErr.localizedDescription ?: @"Bulk push failed");
        if (completion) {
            dispatch_async(dispatch_get_main_queue(), ^{
                completion(ok, msg);
            });
        }
    });
}

@end
