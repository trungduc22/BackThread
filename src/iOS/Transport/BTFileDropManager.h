#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

@class BTWifiClient;

@interface BTFileDropManager : NSObject

@property(nonatomic, copy, readonly) NSString *dropDirectory;
@property(nonatomic, copy, nullable) NSString *lastReceivedPath;
@property(nonatomic, copy, nullable) NSString *lastReceivedSummary;
@property(nonatomic, copy, nullable) void (^onEvent)(NSString *eventType, NSDictionary *body);
@property(nonatomic, copy, nullable) void (^onPillUpdate)(NSString * _Nullable label);

- (instancetype)initWithWifiClient:(BTWifiClient *)wifiClient;

- (void)handleIncomingOffer:(NSDictionary *)offerBody
             candidateHosts:(NSArray<NSString *> *)hosts
           fallbackBulkPort:(uint16_t)fallbackPort
        fallbackFingerprint:(nullable NSString *)fallbackFingerprint
                 sessionKey:(NSData *)sessionKey
                   deviceId:(NSString *)deviceId
                 deviceName:(NSString *)deviceName;

- (void)handleOfferCancel:(NSString *)transferId;
- (void)completeActiveDropIfPresent;
- (void)acceptActiveOfferExplicitly;

- (NSDictionary * _Nullable)preparePushOfferFromURLs:(NSArray<NSURL *> *)urls
                                       sourceNodeId:(NSString *)sourceNodeId
                                       targetNodeId:(NSString *)targetNodeId
                                           autoSave:(BOOL)autoSave
                                       resolvedOut:(NSArray<NSString *> * _Nullable * _Nullable)resolvedPathsOut;

- (void)pushPreparedPaths:(NSArray<NSString *> *)paths
               transferId:(NSString *)transferId
           candidateHosts:(NSArray<NSString *> *)hosts
                 bulkPort:(uint16_t)bulkPort
              fingerprint:(NSString *)fingerprintHex
               sessionKey:(NSData *)sessionKey
                 deviceId:(NSString *)deviceId
               deviceName:(NSString *)deviceName
               completion:(nullable void (^)(BOOL ok, NSString *message))completion;

@end

NS_ASSUME_NONNULL_END
