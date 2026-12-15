#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTFloatingMediaDock : UIView

@property(nonatomic, readonly, getter=isExpanded) BOOL expanded;
@property(nonatomic, copy, nullable) void (^onPlayPauseTapped)(void);
@property(nonatomic, copy, nullable) void (^onPreviousTapped)(void);
@property(nonatomic, copy, nullable) void (^onNextTapped)(void);
@property(nonatomic, copy, nullable) void (^onVolumeChanged)(float value);
@property(nonatomic, copy, nullable) void (^onOpenMediaVideoTapped)(void);
@property(nonatomic, copy, nullable) void (^onDismissOverlayTapped)(void);
@property(nonatomic, copy, nullable) void (^onPinToggleTapped)(void);

- (void)installInSuperview:(UIView *)superview;
- (void)setExpanded:(BOOL)expanded animated:(BOOL)animated;
- (void)updateTitle:(NSString *)title artist:(NSString *)artist playing:(BOOL)playing volume:(float)volume;
- (void)setPinned:(BOOL)pinned;

@end

NS_ASSUME_NONNULL_END
