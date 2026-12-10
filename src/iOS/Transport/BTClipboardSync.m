#import "BTClipboardSync.h"
#import <CommonCrypto/CommonDigest.h>
#import <UIKit/UIKit.h>

static const NSUInteger kBTClipboardMaxTextBytes = 256u * 1024u;
static const NSUInteger kBTClipboardMaxImageBytes = 10u * 1024u * 1024u;
static const NSTimeInterval kBTClipboardAntiEchoSec = 15.0;
static const NSUInteger kBTClipboardMaxHistory = 20u;

@implementation BTClipboardSync {
    NSInteger _lastChangeCount;
    int64_t _seq;
    CFAbsoluteTime _suppressUntil;
    NSMutableDictionary<NSString *, NSNumber *> *_recentKeys;
    NSMutableDictionary<NSString *, NSNumber *> *_recentAppliedSha;
    NSMutableArray<NSDictionary *> *_history;
    NSData *_latestImageCache;
    NSString *_latestImageItemId;
    id _pasteObserver;
    id _fgObserver;
}

+ (NSString *)sha256Hex:(NSData *)data {
    uint8_t digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256(data.bytes, (CC_LONG)data.length, digest);
    NSMutableString *hex = [NSMutableString stringWithCapacity:CC_SHA256_DIGEST_LENGTH * 2];
    for (int i = 0; i < CC_SHA256_DIGEST_LENGTH; i++) {
        [hex appendFormat:@"%02x", digest[i]];
    }
    return hex;
}

- (instancetype)initWithDeviceId:(NSString *)deviceId deviceName:(NSString *)deviceName {
    self = [super init];
    if (self) {
        _enabled = YES;
        _syncImages = YES;
        _localDeviceId = [deviceId copy] ?: @"iphone";
        _localDeviceName = [deviceName copy] ?: @"iPhone";
        _recentKeys = [NSMutableDictionary new];
        _recentAppliedSha = [NSMutableDictionary new];
        _history = [NSMutableArray new];
    }
    return self;
}

- (void)dealloc {
    [self stopObserving];
}

- (void)startObserving {
    if (_pasteObserver) return;
    _lastChangeCount = [UIPasteboard generalPasteboard].changeCount;
    __weak typeof(self) weakSelf = self;
    NSNotificationCenter *nc = [NSNotificationCenter defaultCenter];
    _pasteObserver = [nc addObserverForName:UIPasteboardChangedNotification object:nil queue:[NSOperationQueue mainQueue] usingBlock:^(NSNotification *note) {
        (void)note;
        [weakSelf checkLocalPasteboardNow];
    }];
    _fgObserver = [nc addObserverForName:UIApplicationDidBecomeActiveNotification object:nil queue:[NSOperationQueue mainQueue] usingBlock:^(NSNotification *note) {
        (void)note;
        [weakSelf checkLocalPasteboardNow];
    }];
}

- (void)stopObserving {
    NSNotificationCenter *nc = [NSNotificationCenter defaultCenter];
    if (_pasteObserver) {
        [nc removeObserver:_pasteObserver];
        _pasteObserver = nil;
    }
    if (_fgObserver) {
        [nc removeObserver:_fgObserver];
        _fgObserver = nil;
    }
}

- (void)checkLocalPasteboardNow {
    if (!_enabled) return;
    UIPasteboard *pb = [UIPasteboard generalPasteboard];
    NSInteger count = pb.changeCount;
    @synchronized(self) {
        if (count == _lastChangeCount) return;
        _lastChangeCount = count;
        if (CFAbsoluteTimeGetCurrent() < _suppressUntil) return;
    }

    NSString *str = pb.string;
    if (str.length > 0) {
        [self processLocalText:str];
        return;
    }
    if (_syncImages && pb.hasImages) {
        UIImage *img = pb.image;
        if (img) {
            NSData *png = UIImagePNGRepresentation(img);
            if (png.length > 0 && png.length <= kBTClipboardMaxImageBytes) {
                [self processLocalImageData:png];
            }
        }
    }
}

- (BOOL)processLocalText:(NSString *)text {
    if (!_enabled || text.length == 0) return NO;
    NSData *utf8 = [text dataUsingEncoding:NSUTF8StringEncoding];
    if (!utf8 || utf8.length > kBTClipboardMaxTextBytes) return NO;

    NSString *sha = [BTClipboardSync sha256Hex:utf8];
    NSString *key = [NSString stringWithFormat:@"%@|%@", [_localDeviceId lowercaseString], sha];
    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    int64_t seq = 0;

    @synchronized(self) {
        [self pruneLocked:now];
        if ([_recentAppliedSha[sha] doubleValue] > now) return NO;
        if ([_recentKeys[key] doubleValue] > now) return NO;
        _recentAppliedSha[sha] = @(now + kBTClipboardAntiEchoSec);
        _recentKeys[key] = @(now + kBTClipboardAntiEchoSec);
        seq = ++_seq;
    }

    int64_t tsMs = (int64_t)(NSDate.date.timeIntervalSince1970 * 1000.0);
    NSString *preview = [[text stringByReplacingOccurrencesOfString:@"\n" withString:@" "] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
    if (preview.length > 140) preview = [[preview substringToIndex:140] stringByAppendingString:@"…"];

    [self addHistoryItem:@{
        @"id": [NSString stringWithFormat:@"clip-%lld", seq],
        @"originDeviceId": _localDeviceId ?: @"iphone",
        @"originName": _localDeviceName ?: @"iPhone",
        @"mime": @"text/plain",
        @"sha256": sha,
        @"preview": preview ?: @"",
        @"text": text,
        @"sizeBytes": @(utf8.length),
        @"timestampMs": @(tsMs)
    } imageCacheData:nil];

    if (self.onSendSyncMessage) {
        self.onSendSyncMessage(@{
            @"originDeviceId": _localDeviceId ?: @"iphone",
            @"originName": _localDeviceName ?: @"iPhone",
            @"seq": @(seq),
            @"mime": @"text/plain",
            @"sha256": sha,
            @"text": text,
            @"timestampMs": @(tsMs)
        });
    }
    return YES;
}

- (BOOL)processLocalImageData:(NSData *)pngData {
    if (!_enabled || !_syncImages || pngData.length == 0 || pngData.length > kBTClipboardMaxImageBytes) return NO;

    NSString *sha = [BTClipboardSync sha256Hex:pngData];
    NSString *key = [NSString stringWithFormat:@"%@|%@", [_localDeviceId lowercaseString], sha];
    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    int64_t seq = 0;

    @synchronized(self) {
        [self pruneLocked:now];
        if ([_recentAppliedSha[sha] doubleValue] > now) return NO;
        if ([_recentKeys[key] doubleValue] > now) return NO;
        _recentAppliedSha[sha] = @(now + kBTClipboardAntiEchoSec);
        _recentKeys[key] = @(now + kBTClipboardAntiEchoSec);
        seq = ++_seq;
    }

    int64_t tsMs = (int64_t)(NSDate.date.timeIntervalSince1970 * 1000.0);
    NSString *itemId = [NSString stringWithFormat:@"clip-%@", [[NSUUID UUID].UUIDString substringToIndex:12].lowercaseString];
    [self addHistoryItem:@{
        @"id": itemId,
        @"originDeviceId": _localDeviceId ?: @"iphone",
        @"originName": _localDeviceName ?: @"iPhone",
        @"mime": @"image/png",
        @"sha256": sha,
        @"preview": [NSString stringWithFormat:@"PNG Image (%lu KB)", (unsigned long)(pngData.length / 1024u)],
        @"sizeBytes": @(pngData.length),
        @"timestampMs": @(tsMs)
    } imageCacheData:pngData];

    if (self.onSendSyncMessage) {
        self.onSendSyncMessage(@{
            @"originDeviceId": _localDeviceId ?: @"iphone",
            @"originName": _localDeviceName ?: @"iPhone",
            @"seq": @(seq),
            @"mime": @"image/png",
            @"sha256": sha,
            @"bulkTransferId": itemId,
            @"totalBytes": @(pngData.length),
            @"pushMode": @YES,
            @"timestampMs": @(tsMs)
        });
    }
    return YES;
}

- (BOOL)handleIncomingWireBody:(NSDictionary *)body sourceNodeId:(NSString *)sourceNodeId {
    if (!_enabled || ![body isKindOfClass:NSDictionary.class]) return NO;
    NSString *originId = [body[@"originDeviceId"] isKindOfClass:NSString.class] ? body[@"originDeviceId"] : (sourceNodeId ?: @"host");
    if ([[originId lowercaseString] isEqualToString:[_localDeviceId lowercaseString]]) return NO;

    NSString *mime = [body[@"mime"] isKindOfClass:NSString.class] ? [body[@"mime"] lowercaseString] : @"";
    NSString *sha = [body[@"sha256"] isKindOfClass:NSString.class] ? [body[@"sha256"] lowercaseString] : @"";
    if (sha.length == 0) return NO;

    NSString *key = [NSString stringWithFormat:@"%@|%@", [originId lowercaseString], sha];
    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    @synchronized(self) {
        [self pruneLocked:now];
        if ([_recentKeys[key] doubleValue] > now) return NO;
        _recentKeys[key] = @(now + kBTClipboardAntiEchoSec);
        _recentAppliedSha[sha] = @(now + kBTClipboardAntiEchoSec);
    }

    NSString *originName = [body[@"originName"] isKindOfClass:NSString.class] ? body[@"originName"] : originId;
    int64_t tsMs = [body[@"timestampMs"] isKindOfClass:NSNumber.class]
        ? [body[@"timestampMs"] longLongValue]
        : (int64_t)(NSDate.date.timeIntervalSince1970 * 1000.0);

    if ([mime isEqualToString:@"text/plain"] && [body[@"text"] isKindOfClass:NSString.class]) {
        NSString *text = body[@"text"];
        NSData *utf8 = [text dataUsingEncoding:NSUTF8StringEncoding];
        if (!utf8 || utf8.length > kBTClipboardMaxTextBytes) return NO;
        NSString *actualSha = [BTClipboardSync sha256Hex:utf8];
        @synchronized(self) {
            _recentAppliedSha[actualSha] = @(now + kBTClipboardAntiEchoSec);
            _suppressUntil = now + 0.8;
        }
        dispatch_async(dispatch_get_main_queue(), ^{
            [UIPasteboard generalPasteboard].string = text;
            @synchronized(self) {
                self->_lastChangeCount = [UIPasteboard generalPasteboard].changeCount;
            }
        });
        NSString *preview = [[text stringByReplacingOccurrencesOfString:@"\n" withString:@" "] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
        if (preview.length > 140) preview = [[preview substringToIndex:140] stringByAppendingString:@"…"];
        [self addHistoryItem:@{
            @"id": [NSString stringWithFormat:@"clip-%lld", tsMs],
            @"originDeviceId": originId,
            @"originName": originName ?: originId,
            @"mime": @"text/plain",
            @"sha256": actualSha,
            @"preview": preview ?: @"",
            @"text": text,
            @"sizeBytes": @(utf8.length),
            @"timestampMs": @(tsMs)
        } imageCacheData:nil];
        return YES;
    }

    if ([mime isEqualToString:@"image/png"] && _syncImages && self.onPullRemoteImage) {
        __weak typeof(self) weakSelf = self;
        NSString *transferId = [body[@"bulkTransferId"] isKindOfClass:NSString.class] ? body[@"bulkTransferId"] : @"clip-img";
        self.onPullRemoteImage(body, ^(NSData *pngData) {
            BTClipboardSync *strong = weakSelf;
            if (!strong || pngData.length == 0 || pngData.length > kBTClipboardMaxImageBytes) return;
            UIImage *img = [UIImage imageWithData:pngData];
            if (!img) return;
            NSString *actualSha = [BTClipboardSync sha256Hex:pngData];
            @synchronized(strong) {
                strong->_recentAppliedSha[actualSha] = @(CFAbsoluteTimeGetCurrent() + kBTClipboardAntiEchoSec);
                strong->_suppressUntil = CFAbsoluteTimeGetCurrent() + 0.8;
            }
            dispatch_async(dispatch_get_main_queue(), ^{
                [UIPasteboard generalPasteboard].image = img;
                @synchronized(strong) {
                    strong->_lastChangeCount = [UIPasteboard generalPasteboard].changeCount;
                }
            });
            [strong addHistoryItem:@{
                @"id": transferId,
                @"originDeviceId": originId,
                @"originName": originName ?: originId,
                @"mime": @"image/png",
                @"sha256": actualSha,
                @"preview": [NSString stringWithFormat:@"PNG Image (%lu KB)", (unsigned long)(pngData.length / 1024u)],
                @"sizeBytes": @(pngData.length),
                @"timestampMs": @(tsMs)
            } imageCacheData:pngData];
        });
        return YES;
    }

    return NO;
}

- (BOOL)pasteHistoryItemId:(NSString *)itemId {
    NSDictionary *found = nil;
    NSData *imgData = nil;
    @synchronized(self) {
        for (NSDictionary *entry in _history) {
            if ([entry[@"id"] isEqualToString:itemId]) {
                found = entry;
                break;
            }
        }
        if ([itemId isEqualToString:_latestImageItemId]) {
            imgData = _latestImageCache;
        }
    }
    if (!found) return NO;
    CFAbsoluteTime now = CFAbsoluteTimeGetCurrent();
    @synchronized(self) {
        _recentAppliedSha[found[@"sha256"]] = @(now + kBTClipboardAntiEchoSec);
        _suppressUntil = now + 0.8;
    }
    if ([found[@"text"] isKindOfClass:NSString.class]) {
        NSString *text = found[@"text"];
        dispatch_async(dispatch_get_main_queue(), ^{
            [UIPasteboard generalPasteboard].string = text;
            @synchronized(self) {
                self->_lastChangeCount = [UIPasteboard generalPasteboard].changeCount;
            }
        });
        return YES;
    }
    if (imgData) {
        UIImage *img = [UIImage imageWithData:imgData];
        if (img) {
            dispatch_async(dispatch_get_main_queue(), ^{
                [UIPasteboard generalPasteboard].image = img;
                @synchronized(self) {
                    self->_lastChangeCount = [UIPasteboard generalPasteboard].changeCount;
                }
            });
            return YES;
        }
    }
    return NO;
}

- (NSArray<NSDictionary *> *)historySnapshot {
    @synchronized(self) {
        return [_history copy];
    }
}

- (void)addHistoryItem:(NSDictionary *)item imageCacheData:(nullable NSData *)imageData {
    NSArray<NSDictionary *> *snap = nil;
    @synchronized(self) {
        NSString *sha = item[@"sha256"];
        NSString *mime = item[@"mime"];
        for (NSInteger i = (NSInteger)_history.count - 1; i >= 0; i--) {
            NSDictionary *cur = _history[(NSUInteger)i];
            if ([cur[@"sha256"] isEqualToString:sha] && [cur[@"mime"] isEqualToString:mime]) {
                [_history removeObjectAtIndex:(NSUInteger)i];
            }
        }
        [_history insertObject:item atIndex:0];
        while (_history.count > kBTClipboardMaxHistory) {
            [_history removeLastObject];
        }
        if (imageData) {
            /* Bound full-res image cache to 1 entry for 989 MB devices (iPhone 6). */
            _latestImageCache = imageData;
            _latestImageItemId = item[@"id"];
        }
        snap = [_history copy];
    }
    if (self.onHistoryUpdated) {
        self.onHistoryUpdated(snap);
    }
}

- (void)pruneLocked:(CFAbsoluteTime)now {
    if (_recentKeys.count > 128) {
        for (NSString *k in _recentKeys.allKeys) {
            if ([_recentKeys[k] doubleValue] <= now) [_recentKeys removeObjectForKey:k];
        }
    }
    if (_recentAppliedSha.count > 128) {
        for (NSString *k in _recentAppliedSha.allKeys) {
            if ([_recentAppliedSha[k] doubleValue] <= now) [_recentAppliedSha removeObjectForKey:k];
        }
    }
}

@end
