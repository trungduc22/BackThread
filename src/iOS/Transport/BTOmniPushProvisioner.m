#import "BTOmniPushProvisioner.h"
#import <errno.h>
#import <fcntl.h>
#import <limits.h>
#import <notify.h>
#import <stdio.h>
#import <stdlib.h>
#import <string.h>
#import <sys/stat.h>
#import <unistd.h>

static NSString *const kOmniPushPrefsPath = @"/var/mobile/Library/Preferences/com.lopitan.omnipush.json";
static NSString *const kOmniPushReloadNotification = @"com.lopitan.omnipush.reload";

static BOOL BTOPIsHex64(id _Nullable value) {
    if (![value isKindOfClass:NSString.class]) return NO;
    NSString *str = (NSString *)value;
    if (str.length != 64) return NO;
    NSCharacterSet *bad = [[NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdefABCDEF"] invertedSet];
    return [str rangeOfCharacterFromSet:bad].location == NSNotFound;
}

static BOOL BTOPIsValidDeviceId(id _Nullable value) {
    if (![value isKindOfClass:NSString.class]) return NO;
    NSString *str = (NSString *)value;
    if (str.length == 0 || str.length > 64) return NO;
    return [str rangeOfString:@"^[a-z0-9][a-z0-9._-]{0,63}\\z" options:NSRegularExpressionSearch].location == 0;
}

static BOOL BTOPIsValidHttpsOrigin(id _Nullable value) {
    if (![value isKindOfClass:NSString.class]) return NO;
    NSURLComponents *c = [NSURLComponents componentsWithString:(NSString *)value];
    if (!c || !c.URL) return NO;
    if (![[c.scheme lowercaseString] isEqualToString:@"https"]) return NO;
    if (!c.host.length || c.user || c.password || c.query || c.fragment) return NO;
    if (c.path.length && ![c.path isEqualToString:@"/"]) return NO;
    return YES;
}

static BOOL BTOPWriteAll(int fd, const uint8_t *bytes, size_t len) {
    size_t offset = 0;
    while (offset < len) {
        ssize_t n = write(fd, bytes + offset, len - offset);
        if (n < 0) {
            if (errno == EINTR) continue;
            return NO;
        }
        if (n == 0) return NO;
        offset += (size_t)n;
    }
    return YES;
}

@implementation BTOmniPushProvisionResult
@end

@implementation BTOmniPushProvisioner

+ (BOOL)isDaemonInstalled {
    return access("/usr/libexec/omnipushd", X_OK) == 0 || access("/var/jb/usr/libexec/omnipushd", X_OK) == 0;
}

+ (BTOmniPushProvisionResult *)provisionFromDictionary:(nullable NSDictionary *)dict {
    BTOmniPushProvisionResult *res = [BTOmniPushProvisionResult new];
    if (!dict) {
        res.status = BTOmniPushProvisionAbsent;
        res.summary = @"absent";
        return res;
    }
    if (![dict isKindOfClass:NSDictionary.class] || dict[@"key_private"] != nil) {
        res.status = BTOmniPushProvisionInvalid;
        res.summary = @"invalid";
        res.errorMessage = @"Invalid or non-desk OmniPush payload";
        return res;
    }

    NSString *deviceId = dict[@"device_id"];
    NSString *authSecret = [dict[@"auth_secret"] isKindOfClass:NSString.class] ? [dict[@"auth_secret"] lowercaseString] : nil;
    NSString *keyDesk = [dict[@"key_desk"] isKindOfClass:NSString.class] ? [dict[@"key_desk"] lowercaseString] : nil;
    id rawUrls = dict[@"server_urls"];

    if (!BTOPIsValidDeviceId(deviceId) || !BTOPIsHex64(authSecret) || !BTOPIsHex64(keyDesk) || [authSecret isEqualToString:keyDesk]) {
        res.status = BTOmniPushProvisionInvalid;
        res.summary = @"invalid";
        res.errorMessage = @"Invalid device_id or desk keys in OmniPush bundle";
        return res;
    }

    if (![rawUrls isKindOfClass:NSArray.class] || [(NSArray *)rawUrls count] == 0 || [(NSArray *)rawUrls count] > 8) {
        res.status = BTOmniPushProvisionInvalid;
        res.summary = @"invalid";
        res.errorMessage = @"Invalid server_urls count in OmniPush bundle";
        return res;
    }

    NSMutableArray<NSString *> *urls = [NSMutableArray arrayWithCapacity:[(NSArray *)rawUrls count]];
    for (id item in (NSArray *)rawUrls) {
        if (!BTOPIsValidHttpsOrigin(item)) {
            res.status = BTOmniPushProvisionInvalid;
            res.summary = @"invalid";
            res.errorMessage = @"Non-HTTPS origin rejected in OmniPush bundle";
            return res;
        }
        [urls addObject:(NSString *)item];
    }

    NSMutableDictionary *clean = [NSMutableDictionary dictionary];
    clean[@"device_id"] = deviceId;
    clean[@"server_urls"] = urls;
    clean[@"auth_secret"] = authSecret;
    clean[@"key_desk"] = keyDesk;
    clean[@"enable_signals"] = [dict[@"enable_signals"] isKindOfClass:NSNumber.class] ? dict[@"enable_signals"] : @NO;
    NSInteger interval = [dict[@"battery_interval_sec"] isKindOfClass:NSNumber.class] ? [dict[@"battery_interval_sec"] integerValue] : 90;
    if (interval < 15) interval = 15;
    if (interval > 600) interval = 600;
    clean[@"battery_interval_sec"] = @(interval);
    clean[@"approved_workflows"] = [dict[@"approved_workflows"] isKindOfClass:NSArray.class] ? dict[@"approved_workflows"] : @[];
    if ([dict[@"ca_der_b64"] isKindOfClass:NSString.class] && [dict[@"ca_der_b64"] length] > 0) {
        clean[@"ca_der_b64"] = dict[@"ca_der_b64"];
    }
    if ([dict[@"spki_sha256_b64"] isKindOfClass:NSString.class] && [dict[@"spki_sha256_b64"] length] > 0) {
        clean[@"spki_sha256_b64"] = dict[@"spki_sha256_b64"];
    }

    NSError *jsonError = nil;
    NSData *json = [NSJSONSerialization dataWithJSONObject:clean options:NSJSONWritingPrettyPrinted error:&jsonError];
    if (!json || json.length == 0 || json.length > 16384) {
        res.status = BTOmniPushProvisionInvalid;
        res.summary = @"invalid";
        res.errorMessage = jsonError.localizedDescription ?: @"OmniPush JSON exceeds size limit";
        return res;
    }

    NSString *prefsDir = [kOmniPushPrefsPath stringByDeletingLastPathComponent];
    [[NSFileManager defaultManager] createDirectoryAtPath:prefsDir withIntermediateDirectories:YES attributes:nil error:nil];

    char tmpPath[PATH_MAX];
    int n = snprintf(tmpPath, sizeof(tmpPath), "%s.XXXXXX", kOmniPushPrefsPath.fileSystemRepresentation);
    if (n <= 0 || (size_t)n >= sizeof(tmpPath)) {
        res.status = BTOmniPushProvisionWriteFailed;
        res.summary = @"write_failed";
        res.errorMessage = @"OmniPush config path too long";
        return res;
    }

    int fd = mkstemp(tmpPath);
    if (fd < 0) {
        res.status = BTOmniPushProvisionWriteFailed;
        res.summary = @"write_failed";
        res.errorMessage = [NSString stringWithFormat:@"mkstemp failed (%d)", errno];
        return res;
    }

    BOOL ok = (fchmod(fd, 0600) == 0)
        && BTOPWriteAll(fd, (const uint8_t *)json.bytes, json.length)
        && (fsync(fd) == 0);
    if (close(fd) != 0) ok = NO;

    if (!ok || rename(tmpPath, kOmniPushPrefsPath.fileSystemRepresentation) != 0) {
        unlink(tmpPath);
        res.status = BTOmniPushProvisionWriteFailed;
        res.summary = @"write_failed";
        res.errorMessage = [NSString stringWithFormat:@"Failed writing %@ (%d)", kOmniPushPrefsPath, errno];
        return res;
    }

    notify_post(kOmniPushReloadNotification.UTF8String);

    if ([self isDaemonInstalled]) {
        res.status = BTOmniPushProvisionProvisioned;
        res.summary = @"provisioned";
    } else {
        res.status = BTOmniPushProvisionDaemonNotInstalled;
        res.summary = @"not_installed";
    }
    return res;
}

@end
