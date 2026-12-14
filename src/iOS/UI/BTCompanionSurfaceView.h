#import <UIKit/UIKit.h>

@class BTPortalSurfaceView;

NS_ASSUME_NONNULL_BEGIN

@interface BTCompanionSurfaceView : UIView

@property(nonatomic, readonly) BTPortalSurfaceView *portalView;
@property(nonatomic) BOOL fullScreenOverlayMode;
@property(nonatomic, copy, nullable) void (^onSurfaceEvent)(NSString *profileId, NSString *widgetId, NSString *action, NSNumber * _Nullable slotIndex, NSNumber * _Nullable value, NSString * _Nullable payload);
@property(nonatomic, copy, nullable) void (^onPortalTouch)(NSString *windowId, NSString *kind, double normX, double normY, double deltaY);
@property(nonatomic, copy, nullable) void (^onCameraTapped)(void);
@property(nonatomic, copy, nullable) void (^onDropToLiteChatTapped)(NSString * _Nullable textPayload);
@property(nonatomic, copy, nullable) void (^onClipboardPasteTapped)(NSString *itemId);

- (void)updateSurfaceDocument:(NSDictionary *)document;
- (void)updateClipboardHistory:(NSArray<NSDictionary *> *)history;
- (void)updatePortalJpegData:(NSData *)jpegData width:(uint16_t)width height:(uint16_t)height;

@end

NS_ASSUME_NONNULL_END
