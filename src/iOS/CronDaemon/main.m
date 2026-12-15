#import "BTCronCore.h"
#import <signal.h>
#import <unistd.h>

static volatile sig_atomic_t gShouldStop = 0;

static void HandleSignal(int sig) {
    (void)sig;
    gShouldStop = 1;
}

static int RunSelfTest(void) {
    NSString *tmp = [NSTemporaryDirectory() stringByAppendingPathComponent:
                     [NSString stringWithFormat:@"bt-crond-selftest-%@", [NSUUID UUID].UUIDString]];
    BTCronCore *core = [[BTCronCore alloc] initWithDataDirectory:tmp];

    @try {
        NSString *cmd1 = @"echo \"backthread-cron-ok Bearer secret_token_value\"";
        NSString *sha1 = [BTCronCore computeSha256ForCommand:cmd1 workingDirectory:nil];
        if (sha1.length != 64) {
            fprintf(stderr, "FAIL: expected 64-char sha256\n");
            return 1;
        }

        // 1. Tampered SHA-256 must block execution
        NSDictionary *tamperedJob = @{
            @"id": @"job-tamper",
            @"name": @"Tamper Test",
            @"enabled": @YES,
            @"shellCommand": cmd1,
            @"approvedSha256": @"0000000000000000000000000000000000000000000000000000000000000000",
            @"requireConsent": @YES,
            @"scheduleKind": @"interval",
            @"intervalMinutes": @10,
            @"missedRunPolicy": @"run_latest_once",
            @"timeoutSeconds": @10,
            @"createdAtUtc": @"2026-01-01T00:00:00Z"
        };
        NSDictionary *tamperRes = [core runJobById:nil inlineJob:tamperedJob triggeredBy:@"self-test" atUtc:[NSDate date]];
        if ([tamperRes[@"exitCode"] integerValue] != -2) {
            fprintf(stderr, "FAIL: tampered command should return exitCode -2\n");
            return 2;
        }

        // 2. Valid SHA-256 executes /bin/sh and redacts Bearer token
        NSDictionary *validJob = @{
            @"id": @"job-ok",
            @"name": @"Echo Test",
            @"enabled": @YES,
            @"shellCommand": cmd1,
            @"approvedSha256": sha1,
            @"requireConsent": @YES,
            @"scheduleKind": @"interval",
            @"intervalMinutes": @10,
            @"missedRunPolicy": @"run_latest_once",
            @"timeoutSeconds": @10,
            @"notifyOnFinish": @YES,
            @"createdAtUtc": @"2026-01-01T00:00:00Z"
        };

        // 3. Timeout enforcement test (sleep 5 with 1s timeout)
        NSString *timeoutCmd = @"sleep 5";
        NSString *timeoutSha = [BTCronCore computeSha256ForCommand:timeoutCmd workingDirectory:nil];
        NSDictionary *timeoutJob = @{
            @"id": @"job-timeout",
            @"name": @"Timeout Test",
            @"enabled": @NO,
            @"shellCommand": timeoutCmd,
            @"approvedSha256": timeoutSha,
            @"requireConsent": @YES,
            @"scheduleKind": @"interval",
            @"intervalMinutes": @60,
            @"missedRunPolicy": @"skip",
            @"timeoutSeconds": @1,
            @"createdAtUtc": @"2026-01-01T00:00:00Z"
        };

        NSError *saveErr = nil;
        NSUInteger saved = [core saveSchedules:@[validJob, timeoutJob] error:&saveErr];
        if (saved != 2 || saveErr) {
            fprintf(stderr, "FAIL: saveSchedules failed\n");
            return 3;
        }

        // Anti-catchup-storm: evaluate 55 minutes after creation -> 5 missed 10m slots collapsed into 1 run!
        NSDate *t55 = [[BTCronCore parseIsoUtc:@"2026-01-01T00:00:00Z"] dateByAddingTimeInterval:55 * 60];
        NSArray<NSDictionary *> *dueRuns = [core evaluateAndRunDueJobsAt:t55];
        if (dueRuns.count != 1) {
            fprintf(stderr, "FAIL: expected 1 collapsed run, got %lu\n", (unsigned long)dueRuns.count);
            return 4;
        }
        NSDictionary *r0 = dueRuns[0];
        if ([r0[@"exitCode"] integerValue] != 0 || [r0[@"collapsedMissedCount"] integerValue] != 5) {
            fprintf(stderr, "FAIL: unexpected exit=%ld collapsed=%ld\n",
                    (long)[r0[@"exitCode"] integerValue], (long)[r0[@"collapsedMissedCount"] integerValue]);
            return 5;
        }
        NSString *stdoutStr = r0[@"stdout"] ?: @"";
        if (![stdoutStr containsString:@"backthread-cron-ok"] || [stdoutStr containsString:@"secret_token_value"] || ![stdoutStr containsString:@"[REDACTED]"]) {
            fprintf(stderr, "FAIL: stdout check/redaction failed: %s\n", stdoutStr.UTF8String);
            return 6;
        }

        // Second evaluation 1 minute later must run 0 jobs
        NSArray<NSDictionary *> *secondRuns = [core evaluateAndRunDueJobsAt:[t55 dateByAddingTimeInterval:60]];
        if (secondRuns.count != 0) {
            fprintf(stderr, "FAIL: expected 0 runs immediately after catchup\n");
            return 7;
        }

        // Run timeout job directly
        NSDictionary *toRes = [core runJobById:@"job-timeout" inlineJob:nil triggeredBy:@"self-test" atUtc:[NSDate date]];
        if ([toRes[@"exitCode"] integerValue] != 124) {
            fprintf(stderr, "FAIL: expected timeout exitCode 124, got %ld\n", (long)[toRes[@"exitCode"] integerValue]);
            return 8;
        }

        // Verify persisted logs count (tamper + ok + timeout = 3)
        NSArray<NSDictionary *> *logs = [core loadLogsWithLimit:20];
        if (logs.count != 3) {
            fprintf(stderr, "FAIL: expected 3 persisted logs, got %lu\n", (unsigned long)logs.count);
            return 9;
        }

        // Verify pending alerts (job-ok notifyOnFinish=YES + job-tamper/timeout default notifyOnError=YES) & drain clears queue
        NSArray<NSDictionary *> *alerts = [core drainPendingAlerts];
        if (alerts.count == 0) {
            fprintf(stderr, "FAIL: expected pending alerts from finished/error jobs\n");
            return 10;
        }
        NSArray<NSDictionary *> *alertsAfterDrain = [core drainPendingAlerts];
        if (alertsAfterDrain.count != 0) {
            fprintf(stderr, "FAIL: expected 0 pending alerts after drain, got %lu\n", (unsigned long)alertsAfterDrain.count);
            return 11;
        }

        printf("PASS backthread_crond self-test: 5 missed slots -> 1 collapsed run, SHA-256 guard, secret redaction, timeout=124, logs=%lu, alertsDrained=%lu\n",
               (unsigned long)logs.count, (unsigned long)alerts.count);
        return 0;
    } @finally {
        [[NSFileManager defaultManager] removeItemAtPath:tmp error:nil];
    }
}

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        BOOL modeDaemon = YES;
        BOOL modeOnce = NO;
        BOOL modeSelfTest = NO;
        NSString *runNowId = nil;
        NSString *dataDir = nil;
        NSDate *nowOverride = nil;

        for (int i = 1; i < argc; i++) {
            NSString *arg = [NSString stringWithUTF8String:argv[i]];
            if ([arg isEqualToString:@"--self-test"]) {
                modeSelfTest = YES;
                modeDaemon = NO;
            } else if ([arg isEqualToString:@"--once"]) {
                modeOnce = YES;
                modeDaemon = NO;
            } else if ([arg isEqualToString:@"--daemon"]) {
                modeDaemon = YES;
            } else if ([arg isEqualToString:@"--data-dir"] && i + 1 < argc) {
                dataDir = [NSString stringWithUTF8String:argv[++i]];
            } else if ([arg isEqualToString:@"--run-now"] && i + 1 < argc) {
                runNowId = [NSString stringWithUTF8String:argv[++i]];
                modeDaemon = NO;
            } else if ([arg isEqualToString:@"--now-epoch"] && i + 1 < argc) {
                nowOverride = [NSDate dateWithTimeIntervalSince1970:atof(argv[++i])];
            }
        }

        if (modeSelfTest) {
            return RunSelfTest();
        }

        BTCronCore *core = [[BTCronCore alloc] initWithDataDirectory:dataDir];
        if (runNowId.length > 0) {
            NSDictionary *res = [core runJobById:runNowId inlineJob:nil triggeredBy:@"cli" atUtc:nowOverride ?: [NSDate date]];
            NSData *json = [NSJSONSerialization dataWithJSONObject:res options:0 error:nil];
            if (json) {
                fwrite(json.bytes, 1, json.length, stdout);
                fputc('\n', stdout);
            }
            return [res[@"exitCode"] intValue] == 0 ? 0 : 1;
        }

        if (modeOnce) {
            NSArray<NSDictionary *> *runs = [core evaluateAndRunDueJobsAt:nowOverride ?: [NSDate date]];
            printf("{\"ran\":%lu}\n", (unsigned long)runs.count);
            return 0;
        }

        if (modeDaemon) {
            signal(SIGTERM, HandleSignal);
            signal(SIGINT, HandleSignal);
            while (!gShouldStop) {
                @autoreleasepool {
                    [core evaluateAndRunDueJobsAt:[NSDate date]];
                }
                for (int s = 0; s < 15 && !gShouldStop; s++) {
                    sleep(1);
                }
            }
        }
        return 0;
    }
}
