#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

typedef NS_ENUM(NSInteger, BTNavigationDrawerState) {
    BTNavigationDrawerStateClosed = 0,
    BTNavigationDrawerStateDragging = 1,
    BTNavigationDrawerStateAnimating = 2,
    BTNavigationDrawerStateOpen = 3
};

@interface BTNavigationDrawerView : UIView <UIGestureRecognizerDelegate>

@property(nonatomic, readonly) BTNavigationDrawerState drawerState;
@property(nonatomic, readonly, getter=isOpen) BOOL open;

@property(nonatomic, copy, nullable) void (^onSelectDestination)(NSInteger tag);
@property(nonatomic, copy, nullable) void (^onCycleFocusPolicy)(void);
@property(nonatomic, copy, nullable) void (^onCycleQualityCap)(void);
@property(nonatomic, copy, nullable) void (^onToggleKeepAwake)(void);
@property(nonatomic, copy, nullable) void (^onDrawerStateChanged)(BTNavigationDrawerState state);

- (void)attachRightEdgePanToView:(UIView *)hostView;
- (void)setOpen:(BOOL)open animated:(BOOL)animated;
- (void)toggleAnimated:(BOOL)animated;

- (void)setActiveDestinationTag:(NSInteger)tag;
- (void)setConnectionText:(NSString *)text connected:(BOOL)connected;
- (void)setFocusPolicy:(NSString *)focusPolicy
            qualityCap:(NSString *)qualityCap
             keepAwake:(BOOL)keepAwake;

@end

NS_ASSUME_NONNULL_END
