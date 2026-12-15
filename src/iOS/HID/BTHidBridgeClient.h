#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTHidBridgeClient : NSObject
@property(atomic, readonly) BOOL tweakConnected;
@property(atomic, readonly) BOOL hidAvailable;
@property(atomic, copy, readonly) NSString *statusSummary;
@property(atomic, copy, nullable) void (^onEdgeCross)(uint8_t edge, uint16_t normalizedPos);

+ (instancetype)shared;
- (BOOL)ensureConnectedSync;
- (void)probeWithCompletion:(nullable void (^)(BOOL connected, BOOL hidAvailable))completion;
- (void)handleWireInputPayload:(NSData *)payload;
- (void)setActiveEdgesMask:(uint32_t)mask;
- (void)setActiveEdgesMask:(uint32_t)mask rightClickMode:(uint16_t)mode;
- (void)showDragPill:(nullable NSString *)label;
- (void)releaseAll;
@end

NS_ASSUME_NONNULL_END
