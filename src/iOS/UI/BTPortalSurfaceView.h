#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTPortalSurfaceView : UIView

@property(nonatomic, copy, nullable) NSString *windowId;
@property(nonatomic, copy, nullable) void (^onPortalTouch)(NSString *windowId, NSString *kind, double normX, double normY, double deltaY);

- (void)updateFrameWithJpegData:(NSData *)jpegData width:(uint16_t)width height:(uint16_t)height;
- (void)clearFrame;
- (void)setFullBleed:(BOOL)fullBleed;

@end

NS_ASSUME_NONNULL_END
