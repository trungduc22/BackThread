#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

typedef NS_ENUM(NSInteger, BTOmniPushProvisionStatus) {
    BTOmniPushProvisionAbsent = 0,
    BTOmniPushProvisionProvisioned = 1,
    BTOmniPushProvisionDaemonNotInstalled = 2,
    BTOmniPushProvisionInvalid = 3,
    BTOmniPushProvisionWriteFailed = 4,
};

@interface BTOmniPushProvisionResult : NSObject
@property(nonatomic, assign) BTOmniPushProvisionStatus status;
@property(nonatomic, copy) NSString *summary;
@property(nonatomic, copy, nullable) NSString *errorMessage;
@end

@interface BTOmniPushProvisioner : NSObject
+ (BTOmniPushProvisionResult *)provisionFromDictionary:(nullable NSDictionary *)dict;
+ (BOOL)isDaemonInstalled;
@end

NS_ASSUME_NONNULL_END
