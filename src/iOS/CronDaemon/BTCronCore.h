#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTCronCore : NSObject

@property (nonatomic, readonly, copy) NSString *dataDirectory;

+ (NSString *)defaultDataDirectory;
+ (NSString *)computeSha256ForCommand:(NSString *)shellCommand
                     workingDirectory:(nullable NSString *)workingDirectory;
+ (NSString *)redactAndBoundOutput:(nullable NSString *)raw maxBytes:(NSUInteger)maxBytes;
+ (nullable NSDate *)parseIsoUtc:(nullable NSString *)isoString;
+ (NSString *)formatIsoUtc:(NSDate *)date;

- (instancetype)initWithDataDirectory:(nullable NSString *)dataDirectory NS_DESIGNATED_INITIALIZER;
- (instancetype)init;

/// Atomically replaces schedules.json after validating job structures. Returns number of saved jobs.
- (NSUInteger)saveSchedules:(NSArray<NSDictionary *> *)jobs error:(NSError **)error;
- (NSArray<NSDictionary *> *)loadSchedules;
- (NSDictionary<NSString *, NSDictionary *> *)loadState;
- (NSArray<NSDictionary *> *)loadLogsWithLimit:(NSUInteger)limit;
- (NSArray<NSDictionary *> *)drainPendingAlerts;

/// Evaluates all enabled schedules at `nowDate` using anti-catchup-storm semantics and executes due jobs.
/// Returns run logs created during this tick.
- (NSArray<NSDictionary *> *)evaluateAndRunDueJobsAt:(NSDate *)nowDate;

/// Immediately executes one job by ID from schedules.json, or runs `inlineJob` if provided.
/// Enforces SHA-256 command consent unless requireConsent is explicitly false.
- (NSDictionary *)runJobById:(nullable NSString *)jobId
                   inlineJob:(nullable NSDictionary *)inlineJob
                 triggeredBy:(NSString *)triggeredBy
                       atUtc:(NSDate *)nowDate;

@end

NS_ASSUME_NONNULL_END
