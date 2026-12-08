#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTActivityTableViewController : UITableViewController
@property(nonatomic, copy, nullable) void (^onCancelJobTapped)(NSString *jobId);
@property(nonatomic, copy, nullable) void (^onReplayEventTapped)(NSDictionary *event);
@property(nonatomic, copy, nullable) void (^onDeleteEventTapped)(NSString *eventId);
@property(nonatomic, copy, nullable) void (^onClearHistoryTapped)(void);

- (instancetype)initWithNativeStyle;
- (void)updateWithJob:(nullable NSDictionary *)job
       memoryPressure:(BOOL)memoryPressure
       bufferedStatus:(NSDictionary *)bufferedStatus
               events:(NSArray<NSDictionary *> *)events;
@end

NS_ASSUME_NONNULL_END
