#import "BTCronCore.h"
#import <CommonCrypto/CommonDigest.h>
#import <errno.h>
#import <fcntl.h>
#import <notify.h>
#import <poll.h>
#import <signal.h>
#import <spawn.h>
#import <sys/wait.h>
#import <unistd.h>

static NSUInteger const kBTCronMaxOutputBytes = 16384;
static NSUInteger const kBTCronMaxLogEntries = 100;

@implementation BTCronCore

+ (NSString *)defaultDataDirectory {
    NSString *override = NSProcessInfo.processInfo.environment[@"BT_CRON_DATA_DIR"];
    if (override.length > 0) return override;
#if TARGET_OS_IPHONE
    return @"/var/mobile/Library/Application Support/BackThread/cron";
#else
    NSString *support = NSSearchPathForDirectoriesInDomains(NSApplicationSupportDirectory, NSUserDomainMask, YES).firstObject ?: NSTemporaryDirectory();
    return [support stringByAppendingPathComponent:@"BackThread/cron"];
#endif
}

- (instancetype)init {
    return [self initWithDataDirectory:nil];
}

- (instancetype)initWithDataDirectory:(NSString *)dataDirectory {
    self = [super init];
    if (self) {
        _dataDirectory = (dataDirectory.length > 0 ? dataDirectory : [BTCronCore defaultDataDirectory]).copy;
    }
    return self;
}

- (NSString *)schedulesPath { return [_dataDirectory stringByAppendingPathComponent:@"schedules.json"]; }
- (NSString *)statePath { return [_dataDirectory stringByAppendingPathComponent:@"state.json"]; }
- (NSString *)logsPath { return [_dataDirectory stringByAppendingPathComponent:@"logs.json"]; }
- (NSString *)alertsPath { return [_dataDirectory stringByAppendingPathComponent:@"pending_alerts.json"]; }

- (void)ensureDirectory {
    NSFileManager *fm = [NSFileManager defaultManager];
    if (![fm fileExistsAtPath:_dataDirectory]) {
        [fm createDirectoryAtPath:_dataDirectory withIntermediateDirectories:YES attributes:nil error:nil];
    }
}

+ (NSString *)computeSha256ForCommand:(NSString *)shellCommand workingDirectory:(NSString *)workingDirectory {
    NSString *cmd = [shellCommand isKindOfClass:NSString.class] ? shellCommand : @"";
    NSString *wd = [workingDirectory isKindOfClass:NSString.class] ? workingDirectory : @"";
    NSString *canonical = [NSString stringWithFormat:@"shell\n%@\n%@\n", cmd, wd];
    NSData *utf8 = [canonical dataUsingEncoding:NSUTF8StringEncoding];
    uint8_t digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256(utf8.bytes, (CC_LONG)utf8.length, digest);
    NSMutableString *hex = [NSMutableString stringWithCapacity:CC_SHA256_DIGEST_LENGTH * 2];
    for (int i = 0; i < CC_SHA256_DIGEST_LENGTH; i++) {
        [hex appendFormat:@"%02x", digest[i]];
    }
    return [hex copy];
}

+ (NSString *)redactAndBoundOutput:(NSString *)raw maxBytes:(NSUInteger)maxBytes {
    if (![raw isKindOfClass:NSString.class] || raw.length == 0) return @"";
    NSString *text = [raw copy];
    NSArray<NSString *> *patterns = @[
        @"(?i)(Bearer\\s+)[A-Za-z0-9._\\-+/=]{6,}",
        @"(?i)((?:token|password|passwd|secret|api_?key|authorization)\\s*[=:]\\s*)([^\\s'\"&;]{4,})",
        @"(gh[pousr]_[A-Za-z0-9_]{8,})"
    ];
    for (NSUInteger i = 0; i < patterns.count; i++) {
        NSRegularExpression *re = [NSRegularExpression regularExpressionWithPattern:patterns[i] options:0 error:nil];
        if (!re) continue;
        NSString *tmpl = (i == 2) ? @"[REDACTED]" : @"$1[REDACTED]";
        text = [re stringByReplacingMatchesInString:text options:0 range:NSMakeRange(0, text.length) withTemplate:tmpl];
    }
    NSUInteger limit = MAX((NSUInteger)256, maxBytes);
    NSData *utf8 = [text dataUsingEncoding:NSUTF8StringEncoding];
    if (!utf8 || utf8.length <= limit) return text;

    NSString *suffix = @"\n[... truncated ...]";
    NSData *suffixData = [suffix dataUsingEncoding:NSUTF8StringEncoding];
    NSUInteger sliceLen = limit > suffixData.length ? (limit - suffixData.length) : 0;
    while (sliceLen > 0) {
        NSString *prefix = [[NSString alloc] initWithBytes:utf8.bytes length:sliceLen encoding:NSUTF8StringEncoding];
        if (prefix) return [prefix stringByAppendingString:suffix];
        sliceLen--;
    }
    return suffix;
}

+ (NSDate *)parseIsoUtc:(NSString *)isoString {
    if (![isoString isKindOfClass:NSString.class] || isoString.length == 0) return nil;
    static NSISO8601DateFormatter *fracFormatter = nil;
    static NSISO8601DateFormatter *basicFormatter = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        fracFormatter = [[NSISO8601DateFormatter alloc] init];
        fracFormatter.formatOptions = NSISO8601DateFormatWithInternetDateTime | NSISO8601DateFormatWithFractionalSeconds;
        basicFormatter = [[NSISO8601DateFormatter alloc] init];
        basicFormatter.formatOptions = NSISO8601DateFormatWithInternetDateTime;
    });
    NSDate *d = [fracFormatter dateFromString:isoString];
    if (!d) d = [basicFormatter dateFromString:isoString];
    return d;
}

+ (NSString *)formatIsoUtc:(NSDate *)date {
    static NSISO8601DateFormatter *formatter = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        formatter = [[NSISO8601DateFormatter alloc] init];
        formatter.formatOptions = NSISO8601DateFormatWithInternetDateTime;
        formatter.timeZone = [NSTimeZone timeZoneWithAbbreviation:@"UTC"];
    });
    return [formatter stringFromDate:date ?: [NSDate date]];
}

- (nullable id)readJsonAtPath:(NSString *)path {
    NSData *data = [NSData dataWithContentsOfFile:path];
    if (!data || data.length == 0) return nil;
    return [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
}

- (BOOL)writeJsonObject:(id)obj toPath:(NSString *)path error:(NSError **)error {
    [self ensureDirectory];
    NSData *data = [NSJSONSerialization dataWithJSONObject:obj options:NSJSONWritingPrettyPrinted error:error];
    if (!data) return NO;
    return [data writeToFile:path options:NSDataWritingAtomic error:error];
}

- (NSArray<NSDictionary *> *)loadSchedules {
    @synchronized(self) {
        id obj = [self readJsonAtPath:[self schedulesPath]];
        if ([obj isKindOfClass:NSArray.class]) return obj;
        if ([obj isKindOfClass:NSDictionary.class] && [obj[@"jobs"] isKindOfClass:NSArray.class]) return obj[@"jobs"];
        return @[];
    }
}

- (NSUInteger)saveSchedules:(NSArray<NSDictionary *> *)jobs error:(NSError **)error {
    NSMutableArray<NSDictionary *> *sanitized = [NSMutableArray array];
    for (id item in jobs) {
        if (![item isKindOfClass:NSDictionary.class]) continue;
        NSDictionary *d = (NSDictionary *)item;
        NSString *jid = [d[@"id"] isKindOfClass:NSString.class] ? d[@"id"] : @"";
        NSString *cmd = [d[@"shellCommand"] isKindOfClass:NSString.class] ? d[@"shellCommand"] : @"";
        if (jid.length == 0 || cmd.length == 0) continue;
        [sanitized addObject:d];
    }
    @synchronized(self) {
        if (![self writeJsonObject:sanitized toPath:[self schedulesPath] error:error]) {
            return 0;
        }
    }
    notify_post("app.backthread.cron.schedules_changed");
    return sanitized.count;
}

- (NSDictionary<NSString *, NSDictionary *> *)loadState {
    @synchronized(self) {
        id obj = [self readJsonAtPath:[self statePath]];
        return [obj isKindOfClass:NSDictionary.class] ? obj : @{};
    }
}

- (void)saveState:(NSDictionary<NSString *, NSDictionary *> *)state {
    @synchronized(self) {
        [self writeJsonObject:state toPath:[self statePath] error:nil];
    }
}

- (NSArray<NSDictionary *> *)loadLogsWithLimit:(NSUInteger)limit {
    @synchronized(self) {
        id obj = [self readJsonAtPath:[self logsPath]];
        if (![obj isKindOfClass:NSArray.class]) return @[];
        NSArray *arr = (NSArray *)obj;
        if (limit == 0 || arr.count <= limit) return arr;
        return [arr subarrayWithRange:NSMakeRange(0, limit)];
    }
}

- (NSArray<NSDictionary *> *)drainPendingAlerts {
    @synchronized(self) {
        id obj = [self readJsonAtPath:[self alertsPath]];
        if (![obj isKindOfClass:NSArray.class] || [(NSArray *)obj count] == 0) {
            return @[];
        }
        NSArray *alerts = [(NSArray *)obj copy];
        [self writeJsonObject:@[] toPath:[self alertsPath] error:nil];
        return alerts;
    }
}

- (void)appendRunLog:(NSDictionary *)entry alertOnFinish:(BOOL)notifyFinish alertOnError:(BOOL)notifyError {
    @synchronized(self) {
        NSMutableArray *logs = [[self loadLogsWithLimit:kBTCronMaxLogEntries] mutableCopy];
        [logs insertObject:entry atIndex:0];
        if (logs.count > kBTCronMaxLogEntries) {
            [logs removeObjectsInRange:NSMakeRange(kBTCronMaxLogEntries, logs.count - kBTCronMaxLogEntries)];
        }
        [self writeJsonObject:logs toPath:[self logsPath] error:nil];

        NSInteger exitCode = [entry[@"exitCode"] integerValue];
        if (notifyFinish || (notifyError && exitCode != 0)) {
            id existingAlerts = [self readJsonAtPath:[self alertsPath]];
            NSMutableArray *alerts = [existingAlerts isKindOfClass:NSArray.class] ? [existingAlerts mutableCopy] : [NSMutableArray array];
            [alerts addObject:@{
                @"jobId": entry[@"jobId"] ?: @"",
                @"jobName": entry[@"jobName"] ?: @"",
                @"exitCode": @(exitCode),
                @"finishedAtUtc": entry[@"finishedAtUtc"] ?: @"",
                @"summary": entry[@"blockedReason"] ?: (exitCode == 0 ? @"Completed" : @"Failed")
            }];
            if (alerts.count > 40) {
                [alerts removeObjectsInRange:NSMakeRange(0, alerts.count - 40)];
            }
            [self writeJsonObject:alerts toPath:[self alertsPath] error:nil];
            notify_post("app.backthread.cron.updated");
        }
    }
}

#pragma mark - Schedule Evaluation (Ported from DailyOps WorkflowScheduleEvaluator)

+ (NSTimeInterval)slotForLocalDay:(NSDateComponents *)dayComponents hour:(NSInteger)hour minute:(NSInteger)minute calendar:(NSCalendar *)cal {
    NSDateComponents *c = [dayComponents copy];
    c.hour = hour;
    c.minute = minute;
    c.second = 0;
    NSDate *dt = [cal dateFromComponents:c];
    return dt ? dt.timeIntervalSince1970 : 0;
}

+ (void)parseTimeOfDay:(nullable NSString *)timeStr outHour:(NSInteger *)outHour outMinute:(NSInteger *)outMinute {
    NSInteger h = 3, m = 0;
    if ([timeStr isKindOfClass:NSString.class]) {
        NSArray<NSString *> *parts = [timeStr componentsSeparatedByString:@":"];
        if (parts.count >= 2) {
            h = MAX(0, MIN(23, [parts[0] integerValue]));
            m = MAX(0, MIN(59, [parts[1] integerValue]));
        }
    }
    if (outHour) *outHour = h;
    if (outMinute) *outMinute = m;
}

+ (BOOL)evaluateJob:(NSDictionary *)job
              state:(nullable NSDictionary *)jobState
              atUtc:(NSDate *)nowDate
       outShouldRun:(BOOL *)outShouldRun
      outLatestSlot:(NSDate *_Nullable *_Nullable)outLatestSlot
     outMissedCount:(NSInteger *)outMissedCount
          outReason:(NSString *_Nullable *_Nullable)outReason {
    *outShouldRun = NO;
    *outMissedCount = 0;
    if (outLatestSlot) *outLatestSlot = nil;

    if ([job[@"enabled"] respondsToSelector:@selector(boolValue)] && ![job[@"enabled"] boolValue]) {
        if (outReason) *outReason = @"Job is disabled";
        return YES;
    }

    NSString *kind = [job[@"scheduleKind"] isKindOfClass:NSString.class] ? [job[@"scheduleKind"] lowercaseString] : @"interval";
    NSString *policy = [job[@"missedRunPolicy"] isKindOfClass:NSString.class] ? [job[@"missedRunPolicy"] lowercaseString] : @"run_latest_once";
    NSTimeInterval graceSec = [job[@"graceWindowSeconds"] respondsToSelector:@selector(doubleValue)]
        ? MAX(60.0, [job[@"graceWindowSeconds"] doubleValue]) : 900.0;

    NSDate *baseline = [BTCronCore parseIsoUtc:jobState[@"lastScheduledSlotUtc"]];
    if (!baseline) baseline = [BTCronCore parseIsoUtc:job[@"lastScheduledRunUtc"]];
    if (!baseline) baseline = [BTCronCore parseIsoUtc:job[@"createdAtUtc"]];
    if (!baseline) baseline = [NSDate dateWithTimeIntervalSince1970:0];

    NSTimeInterval nowSec = nowDate.timeIntervalSince1970;
    NSTimeInterval baseSec = baseline.timeIntervalSince1970;

    if ([kind isEqualToString:@"once"]) {
        NSDate *target = [BTCronCore parseIsoUtc:job[@"runAtUtc"]];
        if (!target) {
            if (outReason) *outReason = @"Invalid runAtUtc";
            return NO;
        }
        NSTimeInterval tSec = target.timeIntervalSince1970;
        if (tSec > baseSec && tSec <= nowSec) {
            if (outLatestSlot) *outLatestSlot = target;
            *outMissedCount = 1;
            if ([policy isEqualToString:@"skip"] && (nowSec - tSec) > 60.0) {
                *outShouldRun = NO;
                if (outReason) *outReason = @"Skipped missed once schedule";
            } else if ([policy isEqualToString:@"grace_window"] && (nowSec - tSec) > graceSec) {
                *outShouldRun = NO;
                if (outReason) *outReason = @"Missed once schedule outside grace window";
            } else {
                *outShouldRun = YES;
                if (outReason) *outReason = @"One-shot schedule due";
            }
        }
        return YES;
    }

    if ([kind isEqualToString:@"interval"]) {
        NSInteger mins = [job[@"intervalMinutes"] respondsToSelector:@selector(integerValue)]
            ? MAX(1, [job[@"intervalMinutes"] integerValue]) : 60;
        NSTimeInterval intervalSec = (NSTimeInterval)mins * 60.0;
        if (nowSec <= baseSec) {
            if (outReason) *outReason = @"Not yet due";
            return YES;
        }
        NSTimeInterval elapsed = nowSec - baseSec;
        long long completed = (long long)floor(elapsed / intervalSec);
        if (completed <= 0) {
            if (outReason) *outReason = @"Interval not yet elapsed";
            return YES;
        }
        NSTimeInterval latestSec = baseSec + ((NSTimeInterval)completed * intervalSec);
        if (outLatestSlot) *outLatestSlot = [NSDate dateWithTimeIntervalSince1970:latestSec];
        *outMissedCount = (NSInteger)MIN((long long)NSIntegerMax, completed);

        if ([policy isEqualToString:@"skip"]) {
            *outShouldRun = NO;
            if (outReason) *outReason = @"Missed intervals skipped per policy";
        } else if ([policy isEqualToString:@"grace_window"] && (nowSec - latestSec) > graceSec) {
            *outShouldRun = NO;
            if (outReason) *outReason = @"Interval outside grace window";
        } else {
            *outShouldRun = YES;
            if (outReason) *outReason = (completed > 1) ? @"Collapsed missed intervals into 1 run" : @"Interval due";
        }
        return YES;
    }

    // Calendar schedules: daily / weekly / monthly
    if (nowSec <= baseSec) {
        if (outReason) *outReason = @"Not yet due";
        return YES;
    }

    NSCalendar *cal = [[NSCalendar alloc] initWithCalendarIdentifier:NSCalendarIdentifierGregorian];
    cal.timeZone = [NSTimeZone localTimeZone];
    NSInteger targetHour = 3, targetMin = 0;
    [self parseTimeOfDay:job[@"timeOfDay"] outHour:&targetHour outMinute:&targetMin];

    NSArray *daysOfWeek = [job[@"daysOfWeek"] isKindOfClass:NSArray.class] ? job[@"daysOfWeek"] : @[];
    NSMutableSet<NSNumber *> *allowedWeekdays = [NSMutableSet set];
    for (id num in daysOfWeek) {
        if ([num respondsToSelector:@selector(integerValue)]) {
            // Input uses 0=Sun..6=Sat (C# DayOfWeek); Foundation weekday is 1=Sun..7=Sat
            [allowedWeekdays addObject:@(([num integerValue] % 7) + 1)];
        }
    }
    NSInteger targetDom = [job[@"dayOfMonth"] respondsToSelector:@selector(integerValue)]
        ? MAX(1, MIN(31, [job[@"dayOfMonth"] integerValue])) : 1;

    NSDate *cursor = [cal startOfDayForDate:[baseline dateByAddingTimeInterval:-86400.0]];
    NSDate *endDay = [cal startOfDayForDate:[nowDate dateByAddingTimeInterval:86400.0]];
    NSTimeInterval latestMatchSec = 0;
    NSInteger matchCount = 0;

    // Limit scan to at most 400 days to avoid runaway loops if baseline is epoch 0
    NSDate *minCursor = [cal startOfDayForDate:[nowDate dateByAddingTimeInterval:-400.0 * 86400.0]];
    if ([cursor compare:minCursor] == NSOrderedAscending) cursor = minCursor;

    NSUInteger guardDays = 0;
    while ([cursor compare:endDay] != NSOrderedDescending && guardDays < 410) {
        guardDays++;
        NSDateComponents *dc = [cal components:(NSCalendarUnitYear | NSCalendarUnitMonth | NSCalendarUnitDay | NSCalendarUnitWeekday) fromDate:cursor];
        BOOL dayOk = YES;
        if ([kind isEqualToString:@"weekly"] && allowedWeekdays.count > 0) {
            dayOk = [allowedWeekdays containsObject:@(dc.weekday)];
        } else if ([kind isEqualToString:@"monthly"]) {
            NSRange dim = [cal rangeOfUnit:NSCalendarUnitDay inUnit:NSCalendarUnitMonth forDate:cursor];
            NSInteger clampedDom = MIN((NSInteger)dim.length, targetDom);
            dayOk = (dc.day == clampedDom);
        }
        if (dayOk) {
            NSTimeInterval slotSec = [self slotForLocalDay:dc hour:targetHour minute:targetMin calendar:cal];
            if (slotSec > baseSec && slotSec <= nowSec) {
                latestMatchSec = slotSec;
                matchCount++;
            }
        }
        cursor = [cal dateByAddingUnit:NSCalendarUnitDay value:1 toDate:cursor options:0];
        if (!cursor) break;
    }

    if (matchCount == 0) {
        if (outReason) *outReason = @"Not yet due";
        return YES;
    }

    if (outLatestSlot) *outLatestSlot = [NSDate dateWithTimeIntervalSince1970:latestMatchSec];
    *outMissedCount = matchCount;
    if ([policy isEqualToString:@"skip"]) {
        *outShouldRun = NO;
        if (outReason) *outReason = @"Skipped missed calendar occurrences";
    } else if ([policy isEqualToString:@"grace_window"] && (nowSec - latestMatchSec) > graceSec) {
        *outShouldRun = NO;
        if (outReason) *outReason = @"Outside grace window";
    } else {
        *outShouldRun = YES;
        if (outReason) *outReason = matchCount > 1 ? @"Collapsed missed occurrences into latest run" : @"Scheduled calendar slot due";
    }
    return YES;
}

#pragma mark - Execution Engine

- (NSDictionary *)executeShellCommand:(NSString *)command
                     workingDirectory:(nullable NSString *)workingDirectory
                       timeoutSeconds:(NSTimeInterval)timeoutSeconds {
    int stdoutPipe[2] = {-1, -1};
    int stderrPipe[2] = {-1, -1};
    if (pipe(stdoutPipe) != 0) {
        return @{ @"exitCode": @(-1), @"stdout": @"", @"stderr": @"Failed to create stdout pipe" };
    }
    if (pipe(stderrPipe) != 0) {
        close(stdoutPipe[0]); close(stdoutPipe[1]);
        return @{ @"exitCode": @(-1), @"stdout": @"", @"stderr": @"Failed to create stderr pipe" };
    }

    posix_spawn_file_actions_t actions;
    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_adddup2(&actions, stdoutPipe[1], STDOUT_FILENO);
    posix_spawn_file_actions_adddup2(&actions, stderrPipe[1], STDERR_FILENO);
    posix_spawn_file_actions_addclose(&actions, stdoutPipe[0]);
    posix_spawn_file_actions_addclose(&actions, stdoutPipe[1]);
    posix_spawn_file_actions_addclose(&actions, stderrPipe[0]);
    posix_spawn_file_actions_addclose(&actions, stderrPipe[1]);

    NSString *effectiveCmd = command;
    if (workingDirectory.length > 0) {
        NSString *escapedDir = [workingDirectory stringByReplacingOccurrencesOfString:@"'" withString:@"'\\''"];
        effectiveCmd = [NSString stringWithFormat:@"cd '%@' && %@", escapedDir, command];
    }

    const char *argv[] = { "/bin/sh", "-c", effectiveCmd.UTF8String, NULL };
    extern char **environ;
    pid_t pid = 0;
    int spawnRc = posix_spawn(&pid, "/bin/sh", &actions, NULL, (char *const *)argv, environ);
    posix_spawn_file_actions_destroy(&actions);

    close(stdoutPipe[1]);
    close(stderrPipe[1]);

    if (spawnRc != 0) {
        close(stdoutPipe[0]);
        close(stderrPipe[0]);
        return @{
            @"exitCode": @(-1),
            @"stdout": @"",
            @"stderr": [NSString stringWithFormat:@"posix_spawn failed: %s", strerror(spawnRc)]
        };
    }

    fcntl(stdoutPipe[0], F_SETFL, O_NONBLOCK);
    fcntl(stderrPipe[0], F_SETFL, O_NONBLOCK);

    NSMutableData *outData = [NSMutableData data];
    NSMutableData *errData = [NSMutableData data];
    BOOL outOpen = YES, errOpen = YES;
    NSDate *deadline = [NSDate dateWithTimeIntervalSinceNow:MAX(1.0, MIN(600.0, timeoutSeconds))];
    BOOL timedOut = NO;
    int status = 0;
    BOOL reaped = NO;

    while (outOpen || errOpen || !reaped) {
        if (!timedOut && [[NSDate date] compare:deadline] == NSOrderedDescending) {
            timedOut = YES;
            kill(pid, SIGTERM);
            usleep(100000);
            if (waitpid(pid, &status, WNOHANG) == 0) {
                kill(pid, SIGKILL);
            } else {
                reaped = YES;
            }
        }

        struct pollfd fds[2];
        nfds_t nfds = 0;
        if (outOpen) { fds[nfds++] = (struct pollfd){ .fd = stdoutPipe[0], .events = POLLIN | POLLHUP }; }
        if (errOpen) { fds[nfds++] = (struct pollfd){ .fd = stderrPipe[0], .events = POLLIN | POLLHUP }; }

        if (nfds > 0) {
            poll(fds, nfds, 100);
            char buf[4096];
            if (outOpen) {
                ssize_t n = read(stdoutPipe[0], buf, sizeof(buf));
                if (n > 0 && outData.length < kBTCronMaxOutputBytes * 2) {
                    [outData appendBytes:buf length:(NSUInteger)n];
                } else if (n == 0) {
                    outOpen = NO;
                } else if (n < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR) {
                    outOpen = NO;
                }
            }
            if (errOpen) {
                ssize_t n = read(stderrPipe[0], buf, sizeof(buf));
                if (n > 0 && errData.length < kBTCronMaxOutputBytes * 2) {
                    [errData appendBytes:buf length:(NSUInteger)n];
                } else if (n == 0) {
                    errOpen = NO;
                } else if (n < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR) {
                    errOpen = NO;
                }
            }
        } else {
            usleep(20000);
        }

        if (!reaped) {
            pid_t w = waitpid(pid, &status, WNOHANG);
            if (w == pid || (w < 0 && errno == ECHILD)) {
                reaped = YES;
            }
        }
    }

    close(stdoutPipe[0]);
    close(stderrPipe[0]);

    int exitCode = 0;
    if (timedOut) {
        exitCode = 124;
    } else if (WIFEXITED(status)) {
        exitCode = WEXITSTATUS(status);
    } else if (WIFSIGNALED(status)) {
        exitCode = 128 + WTERMSIG(status);
    }

    NSString *outStr = [[NSString alloc] initWithData:outData encoding:NSUTF8StringEncoding] ?: @"";
    NSString *errStr = [[NSString alloc] initWithData:errData encoding:NSUTF8StringEncoding] ?: @"";
    if (timedOut) {
        errStr = [errStr stringByAppendingFormat:@"\n[Timed out after %.0fs]", timeoutSeconds];
    }
    return @{
        @"exitCode": @(exitCode),
        @"stdout": [BTCronCore redactAndBoundOutput:outStr maxBytes:kBTCronMaxOutputBytes],
        @"stderr": [BTCronCore redactAndBoundOutput:errStr maxBytes:kBTCronMaxOutputBytes]
    };
}

- (NSDictionary *)executeJobDictionary:(NSDictionary *)job
                           triggeredBy:(NSString *)triggeredBy
                                 atUtc:(NSDate *)nowDate
                 collapsedMissedCount:(NSInteger)collapsedCount {
    NSString *jobId = [job[@"id"] isKindOfClass:NSString.class] ? job[@"id"] : @"";
    NSString *jobName = [job[@"name"] isKindOfClass:NSString.class] ? job[@"name"] : jobId;
    NSString *cmd = [job[@"shellCommand"] isKindOfClass:NSString.class] ? job[@"shellCommand"] : @"";
    NSString *wd = [job[@"workingDirectory"] isKindOfClass:NSString.class] ? job[@"workingDirectory"] : nil;
    NSString *approvedSha = [job[@"approvedSha256"] isKindOfClass:NSString.class] ? job[@"approvedSha256"] : @"";
    BOOL requireConsent = ![job[@"requireConsent"] respondsToSelector:@selector(boolValue)] || [job[@"requireConsent"] boolValue];
    NSTimeInterval timeoutSec = [job[@"timeoutSeconds"] respondsToSelector:@selector(doubleValue)]
        ? MAX(1.0, MIN(600.0, [job[@"timeoutSeconds"] doubleValue])) : 60.0;
    BOOL notifyFinish = [job[@"notifyOnFinish"] respondsToSelector:@selector(boolValue)] && [job[@"notifyOnFinish"] boolValue];
    BOOL notifyError = ![job[@"notifyOnError"] respondsToSelector:@selector(boolValue)] || [job[@"notifyOnError"] boolValue];

    NSString *runId = [NSUUID UUID].UUIDString.lowercaseString;
    NSDate *start = nowDate ?: [NSDate date];
    NSString *computedSha = [BTCronCore computeSha256ForCommand:cmd workingDirectory:wd];

    if (cmd.length == 0) {
        NSDictionary *blocked = @{
            @"runId": runId, @"jobId": jobId, @"jobName": jobName,
            @"startedAtUtc": [BTCronCore formatIsoUtc:start],
            @"finishedAtUtc": [BTCronCore formatIsoUtc:start],
            @"durationMs": @0, @"exitCode": @(-1),
            @"stdout": @"", @"stderr": @"",
            @"triggeredBy": triggeredBy ?: @"manual",
            @"blockedReason": @"Empty shellCommand"
        };
        [self appendRunLog:blocked alertOnFinish:notifyFinish alertOnError:notifyError];
        return blocked;
    }

    if (requireConsent && ![approvedSha.lowercaseString isEqualToString:computedSha]) {
        NSString *reason = [NSString stringWithFormat:@"Blocked: SHA-256 consent mismatch (expected %@, got %@)",
                            [computedSha substringToIndex:MIN((NSUInteger)12, computedSha.length)],
                            approvedSha.length > 0 ? [approvedSha substringToIndex:MIN((NSUInteger)12, approvedSha.length)] : @"none"];
        NSDictionary *blocked = @{
            @"runId": runId, @"jobId": jobId, @"jobName": jobName,
            @"startedAtUtc": [BTCronCore formatIsoUtc:start],
            @"finishedAtUtc": [BTCronCore formatIsoUtc:start],
            @"durationMs": @0, @"exitCode": @(-2),
            @"stdout": @"", @"stderr": @"",
            @"triggeredBy": triggeredBy ?: @"manual",
            @"blockedReason": reason
        };
        [self appendRunLog:blocked alertOnFinish:notifyFinish alertOnError:notifyError];
        return blocked;
    }

    NSTimeInterval wallStart = [NSDate date].timeIntervalSince1970;
    NSDictionary *execRes = [self executeShellCommand:cmd workingDirectory:wd timeoutSeconds:timeoutSec];
    NSTimeInterval wallEnd = [NSDate date].timeIntervalSince1970;
    NSInteger durationMs = MAX(0, (NSInteger)llround((wallEnd - wallStart) * 1000.0));
    NSDate *finish = [start dateByAddingTimeInterval:MAX(0.0, wallEnd - wallStart)];

    NSDictionary *entry = @{
        @"runId": runId,
        @"jobId": jobId,
        @"jobName": jobName,
        @"startedAtUtc": [BTCronCore formatIsoUtc:start],
        @"finishedAtUtc": [BTCronCore formatIsoUtc:finish],
        @"durationMs": @(durationMs),
        @"exitCode": execRes[@"exitCode"] ?: @(-1),
        @"stdout": execRes[@"stdout"] ?: @"",
        @"stderr": execRes[@"stderr"] ?: @"",
        @"triggeredBy": triggeredBy ?: @"schedule",
        @"collapsedMissedCount": @(collapsedCount),
        @"blockedReason": @""
    };
    [self appendRunLog:entry alertOnFinish:notifyFinish alertOnError:notifyError];
    return entry;
}

- (NSArray<NSDictionary *> *)evaluateAndRunDueJobsAt:(NSDate *)nowDate {
    NSDate *now = nowDate ?: [NSDate date];
    NSArray<NSDictionary *> *jobs = [self loadSchedules];
    NSMutableDictionary<NSString *, NSDictionary *> *state = [[self loadState] mutableCopy];
    NSMutableArray<NSDictionary *> *runs = [NSMutableArray array];

    for (NSDictionary *job in jobs) {
        NSString *jid = [job[@"id"] isKindOfClass:NSString.class] ? job[@"id"] : @"";
        if (jid.length == 0) continue;

        NSDictionary *jobState = [state[jid] isKindOfClass:NSDictionary.class] ? state[jid] : nil;
        BOOL shouldRun = NO;
        NSDate *latestSlot = nil;
        NSInteger missedCount = 0;
        NSString *reason = nil;

        [BTCronCore evaluateJob:job state:jobState atUtc:now outShouldRun:&shouldRun outLatestSlot:&latestSlot outMissedCount:&missedCount outReason:&reason];

        if (!latestSlot) continue;

        NSMutableDictionary *nextState = jobState ? [jobState mutableCopy] : [NSMutableDictionary dictionary];
        nextState[@"lastScheduledSlotUtc"] = [BTCronCore formatIsoUtc:latestSlot];
        nextState[@"lastEvalReason"] = reason ?: @"";
        nextState[@"lastCollapsedMissedCount"] = @(missedCount);

        if (shouldRun) {
            NSDictionary *log = [self executeJobDictionary:job triggeredBy:@"schedule" atUtc:now collapsedMissedCount:missedCount];
            [runs addObject:log];
            nextState[@"lastRunUtc"] = [BTCronCore formatIsoUtc:now];
            nextState[@"lastExitCode"] = log[@"exitCode"] ?: @(-1);
            nextState[@"runCount"] = @([nextState[@"runCount"] integerValue] + 1);
        }
        state[jid] = nextState;
    }

    if (state.count > 0) {
        [self saveState:state];
    }
    return runs;
}

- (NSDictionary *)runJobById:(NSString *)jobId
                   inlineJob:(NSDictionary *)inlineJob
                 triggeredBy:(NSString *)triggeredBy
                       atUtc:(NSDate *)nowDate {
    NSDictionary *target = [inlineJob isKindOfClass:NSDictionary.class] ? inlineJob : nil;
    if (!target && jobId.length > 0) {
        for (NSDictionary *j in [self loadSchedules]) {
            if ([j[@"id"] isKindOfClass:NSString.class] && [j[@"id"] isEqualToString:jobId]) {
                target = j;
                break;
            }
        }
    }
    if (!target) {
        return @{
            @"runId": [NSUUID UUID].UUIDString.lowercaseString,
            @"jobId": jobId ?: @"",
            @"jobName": jobId ?: @"",
            @"startedAtUtc": [BTCronCore formatIsoUtc:nowDate ?: [NSDate date]],
            @"finishedAtUtc": [BTCronCore formatIsoUtc:nowDate ?: [NSDate date]],
            @"durationMs": @0,
            @"exitCode": @(-1),
            @"stdout": @"",
            @"stderr": @"",
            @"triggeredBy": triggeredBy ?: @"manual",
            @"blockedReason": @"Job not found on iPhone"
        };
    }

    NSDictionary *log = [self executeJobDictionary:target triggeredBy:triggeredBy ?: @"manual" atUtc:nowDate ?: [NSDate date] collapsedMissedCount:0];
    NSString *jid = [target[@"id"] isKindOfClass:NSString.class] ? target[@"id"] : @"";
    if (jid.length > 0) {
        NSMutableDictionary<NSString *, NSDictionary *> *state = [[self loadState] mutableCopy];
        NSMutableDictionary *nextState = [state[jid] isKindOfClass:NSDictionary.class] ? [state[jid] mutableCopy] : [NSMutableDictionary dictionary];
        nextState[@"lastRunUtc"] = log[@"finishedAtUtc"] ?: [BTCronCore formatIsoUtc:[NSDate date]];
        nextState[@"lastExitCode"] = log[@"exitCode"] ?: @(-1);
        nextState[@"runCount"] = @([nextState[@"runCount"] integerValue] + 1);
        state[jid] = nextState;
        [self saveState:state];
    }
    return log;
}

@end
