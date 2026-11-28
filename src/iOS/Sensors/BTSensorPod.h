#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

/// Emits bounded structural motion telemetry only while explicitly enabled.
@interface BTSensorPod : NSObject
- (void)startWithPublish:(void (^)(NSDictionary<NSString *, NSNumber *> *frame))publish;
- (void)confirmTactileTrigger;
- (void)stop;
@end

NS_ASSUME_NONNULL_END
