#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

/// Shared Clipboard sync helper on iOS with 15s (originDeviceId, sha256) anti-echo dedupe
/// and bounded memory cache safe for 989 MB devices (iPhone 6).
@interface BTClipboardSync : NSObject

@property(nonatomic) BOOL enabled;
@property(nonatomic) BOOL syncImages;
@property(nonatomic, copy) NSString *localDeviceId;
@property(nonatomic, copy) NSString *localDeviceName;
@property(nonatomic, copy, nullable) void (^onSendSyncMessage)(NSDictionary *wireBody);
@property(nonatomic, copy, nullable) void (^onPullRemoteImage)(NSDictionary *wireBody, void (^done)(NSData * _Nullable pngData));
@property(nonatomic, copy, nullable) void (^onHistoryUpdated)(NSArray<NSDictionary *> *history);

- (instancetype)initWithDeviceId:(NSString *)deviceId deviceName:(NSString *)deviceName;
- (void)startObserving;
- (void)stopObserving;

- (void)checkLocalPasteboardNow;
- (BOOL)processLocalText:(NSString *)text;
- (BOOL)processLocalImageData:(NSData *)pngData;
- (BOOL)handleIncomingWireBody:(NSDictionary *)body sourceNodeId:(NSString *)sourceNodeId;
- (BOOL)pasteHistoryItemId:(NSString *)itemId;
- (NSArray<NSDictionary *> *)historySnapshot;

+ (NSString *)sha256Hex:(NSData *)data;

@end

NS_ASSUME_NONNULL_END
