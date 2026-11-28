#import "BTSensorPod.h"
#import <CoreMotion/CoreMotion.h>
#import <UIKit/UIKit.h>
#import <math.h>

@implementation BTSensorPod {
    CMMotionManager *_motion;
    NSDictionary *_last;
    NSTimeInterval _lastSent;
}

- (void)startWithPublish:(void (^)(NSDictionary<NSString *, NSNumber *> *frame))publish {
    NSAssert(NSThread.isMainThread, @"Start the sensor from the explicit UI toggle.");
    if (_motion) return;
    CMMotionManager *motion = [CMMotionManager new];
    if (!motion.deviceMotionAvailable) return;
    _motion = motion;
    _motion.deviceMotionUpdateInterval = 0.5;
    __weak BTSensorPod *weakSelf = self;
    [_motion startDeviceMotionUpdatesToQueue:NSOperationQueue.mainQueue
                                withHandler:^(CMDeviceMotion *sample, NSError *error) {
        BTSensorPod *owner = weakSelf;
        if (!owner || owner->_motion != motion || error || !sample) return;
        CMAcceleration a = sample.userAcceleration;
        double magnitude = sqrt(a.x * a.x + a.y * a.y + a.z * a.z);
        if (!isfinite(sample.gravity.z) || !isfinite(magnitude)) return;
        UIDevice *device = UIDevice.currentDevice;
        double gravity = round(fmax(-1.0, fmin(1.0, sample.gravity.z)) * 20.0) / 20.0;
        double movement = round(fmin(magnitude, 32.0) * 10.0) / 10.0;
        NSMutableDictionary<NSString *, NSNumber *> *frame = [@{
            @"gravityZ": @(gravity), @"motionG": @(movement),
            @"near": @(device.proximityMonitoringEnabled && device.proximityState),
            @"thermalState": @([NSProcessInfo processInfo].thermalState)
        } mutableCopy];
        // The pod does not enable system proximity or battery monitoring itself.
        if (device.batteryMonitoringEnabled && device.batteryLevel >= 0)
            frame[@"batteryPercent"] = @((int)round(device.batteryLevel * 100.0));
        NSTimeInterval now = [NSProcessInfo processInfo].systemUptime;
        if ([frame isEqualToDictionary:owner->_last] && now - owner->_lastSent < 2.0) return;
        NSData *encoded = [NSJSONSerialization dataWithJSONObject:frame options:0 error:nil];
        if (encoded.length == 0 || encoded.length > 256) return;
        owner->_last = [frame copy];
        owner->_lastSent = now;
        publish(owner->_last);
    }];
}

- (void)confirmTactileTrigger {
    if (@available(iOS 10.0, *)) {
        UIImpactFeedbackGenerator *haptic = [[UIImpactFeedbackGenerator alloc] initWithStyle:UIImpactFeedbackStyleLight];
        [haptic prepare];
        [haptic impactOccurred];
    }
}

- (void)stop {
    [_motion stopDeviceMotionUpdates];
    _motion = nil;
    _last = nil;
    _lastSent = 0;
}

- (void)dealloc { [_motion stopDeviceMotionUpdates]; }
@end
