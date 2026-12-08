#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTNowPlayingView : UIView
@property(nonatomic, readonly) UIView *videoSlotView;
@property(nonatomic, copy, nullable) void (^onPlayPauseTapped)(void);
@property(nonatomic, copy, nullable) void (^onPreviousTapped)(void);
@property(nonatomic, copy, nullable) void (^onNextTapped)(void);
@property(nonatomic, copy, nullable) void (^onSeekCommitted)(double seconds);
@property(nonatomic, copy, nullable) void (^onReturnToWindowsTapped)(void);
@property(nonatomic, copy, nullable) void (^onOpenVideoFocusTapped)(void);
@property(nonatomic, copy, nullable) void (^onOpenSettingsTapped)(void);
@property(nonatomic, copy, nullable) void (^onVolumeChanged)(float value);
@property(nonatomic, copy, nullable) void (^onIdleDimChanged)(BOOL dimmed, NSTimeInterval duration);
@property(nonatomic, copy, nullable) void (^onOffloadToPhoneTapped)(void);

- (void)updateWithHostMediaState:(NSDictionary *)hostState
                  playerSnapshot:(NSDictionary *)playerSnapshot
                     embedActive:(BOOL)embedActive
                     focusPolicy:(NSString *)focusPolicy
                       connected:(BOOL)connected;
- (void)updateVolume:(float)value;
- (void)updateNotificationCount:(NSUInteger)count;
- (void)setOffloadPending:(BOOL)pending message:(nullable NSString *)message;
- (void)clearArtworkCache;
@end

NS_ASSUME_NONNULL_END
