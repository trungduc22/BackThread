#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTQuickActionsView : UIView
@property(nonatomic, copy, nullable) void (^onActionInvoked)(NSString *actionId);
@property(nonatomic, copy, nullable) void (^onDeckTileInvoked)(NSString *tileId);
@property(nonatomic, copy, nullable) void (^onDeckProfileSelected)(NSString *profileId);
- (void)updateActions:(NSArray<NSDictionary *> *)actions;
- (void)updateDeckSnapshot:(NSDictionary *)snapshot;
- (void)showFeedbackText:(NSString *)text;
@end

NS_ASSUME_NONNULL_END
