#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

@class BTWifiClient;

@interface BTBulkTlsClient : NSObject

+ (nullable NSString *)sanitizeItemName:(NSString *)rawName;

+ (nullable NSString *)pullItemWithWifiClient:(BTWifiClient *)wifiClient
                               candidateHosts:(NSArray<NSString *> *)hosts
                                     bulkPort:(uint16_t)bulkPort
                                  fingerprint:(NSString *)fingerprintHex
                                   sessionKey:(NSData *)sessionKey
                                     deviceId:(NSString *)deviceId
                                   deviceName:(NSString *)deviceName
                                   transferId:(NSString *)transferId
                                    itemIndex:(NSInteger)itemIndex
                                  isDirectory:(BOOL)isDirectory
                              destinationPath:(NSString *)destinationPath
                                     progress:(nullable void (^)(uint64_t bytesTransferred))progress
                                        error:(NSError * _Nullable * _Nullable)error;

+ (nullable NSString *)pushFileWithWifiClient:(BTWifiClient *)wifiClient
                               candidateHosts:(NSArray<NSString *> *)hosts
                                     bulkPort:(uint16_t)bulkPort
                                  fingerprint:(NSString *)fingerprintHex
                                   sessionKey:(NSData *)sessionKey
                                     deviceId:(NSString *)deviceId
                                   deviceName:(NSString *)deviceName
                                   transferId:(NSString *)transferId
                                    itemIndex:(NSInteger)itemIndex
                                   sourcePath:(NSString *)sourcePath
                                     progress:(nullable void (^)(uint64_t bytesTransferred))progress
                                        error:(NSError * _Nullable * _Nullable)error;

@end

NS_ASSUME_NONNULL_END
