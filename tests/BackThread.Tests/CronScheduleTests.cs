using System.Text.Json;
using BackThread.Host.Cron;

namespace BackThread.Tests;

internal static class CronScheduleTests
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> test, string root, CancellationToken ct)
    {
        await test("stagec.cron-sha256-consent-and-tamper", () =>
        {
            string sha1 = CronSafetyAndEvaluator.ComputeCommandSha256("echo hello", "/tmp");
            string sha2 = CronSafetyAndEvaluator.ComputeCommandSha256("echo hello", "/tmp");
            Check.Equal(64, sha1.Length);
            Check.Equal(sha1, sha2);

            var approved = new CronJobDefinition(
                Id: "j1",
                Name: "Hello",
                Enabled: true,
                TemplateId: null,
                ShellCommand: "echo hello",
                WorkingDirectory: "/tmp",
                ApprovedSha256: sha1,
                RequireConsent: true,
                ScheduleKind: "interval",
                IntervalMinutes: 15,
                TimeOfDay: "03:00",
                DaysOfWeek: [],
                DayOfMonth: 1,
                RunAtUtc: null,
                MissedRunPolicy: "run_latest_once",
                GraceWindowSeconds: 900,
                TimeoutSeconds: 60,
                NotifyOnFinish: false,
                NotifyOnError: true,
                CreatedAtUtc: "2026-01-01T00:00:00Z");

            Check.True(CronSafetyAndEvaluator.VerifyJobConsent(approved, out _));
            var tampered = approved with { ShellCommand = "rm -rf /" };
            Check.True(!CronSafetyAndEvaluator.VerifyJobConsent(tampered, out string newSha));
            Check.True(newSha != sha1);
            return Task.CompletedTask;
        });

        await test("stagec.cron-evaluator-kinds-and-anti-catchup-storm", () =>
        {
            DateTimeOffset created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var intervalJob = new CronJobDefinition(
                Id: "iv",
                Name: "Interval",
                Enabled: true,
                TemplateId: null,
                ShellCommand: "uptime",
                WorkingDirectory: null,
                ApprovedSha256: CronSafetyAndEvaluator.ComputeCommandSha256("uptime"),
                RequireConsent: true,
                ScheduleKind: "interval",
                IntervalMinutes: 10,
                TimeOfDay: "00:00",
                DaysOfWeek: [],
                DayOfMonth: 1,
                RunAtUtc: null,
                MissedRunPolicy: "run_latest_once",
                GraceWindowSeconds: 300,
                TimeoutSeconds: 60,
                NotifyOnFinish: false,
                NotifyOnError: true,
                CreatedAtUtc: created.ToString("O"));

            // 105 minutes elapsed => 10 missed slots collapsed into 1 run
            var r1 = CronSafetyAndEvaluator.Evaluate(intervalJob, created.AddMinutes(105));
            Check.True(r1.IsDue);
            Check.Equal(10, r1.CollapsedMissedCount);

            // Skip policy suppresses catch-up run
            var skipJob = intervalJob with { MissedRunPolicy = "skip" };
            var rSkip = CronSafetyAndEvaluator.Evaluate(skipJob, created.AddMinutes(105));
            Check.True(!rSkip.IsDue);
            Check.Equal(10, rSkip.CollapsedMissedCount);

            // Grace window: 105m puts latestSlot at 100m (5m ago <= 300s => due); 106m is 6m ago (> 300s => not due)
            var graceJob = intervalJob with { MissedRunPolicy = "grace_window", GraceWindowSeconds = 300 };
            Check.True(CronSafetyAndEvaluator.Evaluate(graceJob, created.AddMinutes(105)).IsDue);
            Check.True(!CronSafetyAndEvaluator.Evaluate(graceJob, created.AddMinutes(106)).IsDue);

            // Once schedule
            var onceJob = intervalJob with
            {
                ScheduleKind = "once",
                RunAtUtc = created.AddHours(2).ToString("O"),
                MissedRunPolicy = "run_latest_once"
            };
            Check.True(!CronSafetyAndEvaluator.Evaluate(onceJob, created.AddHours(1)).IsDue);
            Check.True(CronSafetyAndEvaluator.Evaluate(onceJob, created.AddHours(2).AddSeconds(5)).IsDue);

            // Calendar schedules: daily, weekly, monthly (UTC timezone for determinism)
            var dailyJob = intervalJob with { ScheduleKind = "daily", TimeOfDay = "04:30" };
            Check.True(CronSafetyAndEvaluator.Evaluate(dailyJob, new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.Zero), timeZone: TimeZoneInfo.Utc).IsDue);

            var weeklyJob = intervalJob with
            {
                ScheduleKind = "weekly",
                TimeOfDay = "08:00",
                DaysOfWeek = [(int)DayOfWeek.Friday] // 2026-01-02 is Friday
            };
            Check.True(!CronSafetyAndEvaluator.Evaluate(weeklyJob, new DateTimeOffset(2026, 1, 1, 23, 0, 0, TimeSpan.Zero), timeZone: TimeZoneInfo.Utc).IsDue);
            Check.True(CronSafetyAndEvaluator.Evaluate(weeklyJob, new DateTimeOffset(2026, 1, 2, 9, 0, 0, TimeSpan.Zero), timeZone: TimeZoneInfo.Utc).IsDue);

            var monthlyJob = intervalJob with
            {
                ScheduleKind = "monthly",
                DayOfMonth = 31, // clamped to Feb 28 in non-leap 2026
                TimeOfDay = "06:00",
                CreatedAtUtc = "2026-02-01T00:00:00Z"
            };
            Check.True(CronSafetyAndEvaluator.Evaluate(monthlyJob, new DateTimeOffset(2026, 2, 28, 7, 0, 0, TimeSpan.Zero), timeZone: TimeZoneInfo.Utc).IsDue);
            return Task.CompletedTask;
        });

        await test("stagec.cron-secret-redaction-and-templates", () =>
        {
            string raw = "ok Bearer secret_abc12345 token=my_tok_999 ghp_1234567890abcdef";
            string redacted = CronSafetyAndEvaluator.RedactAndBoundLog(raw, 512);
            Check.True(!redacted.Contains("secret_abc12345", StringComparison.Ordinal));
            Check.True(!redacted.Contains("my_tok_999", StringComparison.Ordinal));
            Check.True(!redacted.Contains("ghp_1234567890abcdef", StringComparison.Ordinal));
            Check.True(redacted.Contains("[REDACTED]", StringComparison.Ordinal));

            var cats = CronTemplateCatalog.All.Select(t => t.Category).ToHashSet(StringComparer.Ordinal);
            Check.True(cats.Contains("network"));
            Check.True(cats.Contains("media_dev"));
            Check.True(cats.Contains("ios_system"));

            string rendered = CronTemplateCatalog.RenderCommand("net.http_webhook", new Dictionary<string, string>
            {
                ["METHOD"] = "GET",
                ["URL"] = "https://example.org/ping"
            });
            Check.True(rendered.Contains("GET", StringComparison.Ordinal));
            Check.True(rendered.Contains("https://example.org/ping", StringComparison.Ordinal));
            return Task.CompletedTask;
        });

        await test("stagec.cron-service-crud-persistence-and-2way-sync", async () =>
        {
            string dir = Path.Combine(root, "cron-svc");
            var svc = new CronScheduleService(dir);
            var job = svc.UpsertJob(new CronUpsertRequest(
                Id: "nightly-gh",
                Name: "Check CI",
                Enabled: true,
                TemplateId: "dev.github_ci_check",
                ShellCommand: "echo ci-ok",
                WorkingDirectory: null,
                ScheduleKind: "interval",
                IntervalMinutes: 60,
                TimeOfDay: "00:00",
                DaysOfWeek: [1, 2, 3],
                DayOfMonth: 1,
                RunAtUtc: null,
                MissedRunPolicy: "run_latest_once",
                GraceWindowSeconds: 900,
                TimeoutSeconds: 60,
                NotifyOnFinish: true,
                NotifyOnError: true,
                ApproveCommand: true));
            Check.Equal(64, job.ApprovedSha256.Length);

            // Persistence roundtrip
            var reloaded = new CronScheduleService(dir);
            Check.Equal(1, reloaded.ListJobs().Length);
            Check.Equal("nightly-gh", reloaded.ListJobs()[0].Id);

            var sentTypes = new List<string>();
            reloaded.SendPeerRequestAsync = (type, body, _) =>
            {
                sentTypes.Add(type);
                if (type == "cron.sync")
                {
                    Check.Equal(1, body.GetProperty("jobs").GetArrayLength());
                    return Task.FromResult<JsonElement?>(JsonDocument.Parse(
                        """{"syncedCount":1,"updatedAtUtc":"2026-01-01T00:00:00Z","dataDirectory":"/var/mobile/Library/Application Support/BackThread/cron"}""").RootElement.Clone());
                }
                if (type == "cron.run_now")
                {
                    return Task.FromResult<JsonElement?>(JsonDocument.Parse(
                        """{"runId":"r1","jobId":"nightly-gh","jobName":"Check CI","startedAtUtc":"2026-01-01T00:00:00Z","finishedAtUtc":"2026-01-01T00:00:01Z","durationMs":42,"exitCode":0,"stdout":"ci-ok\n","stderr":"","triggeredBy":"pc.run_now","collapsedMissedCount":0,"blockedReason":""}""").RootElement.Clone());
                }
                if (type == "cron.logs")
                {
                    return Task.FromResult<JsonElement?>(JsonDocument.Parse(
                        """{"logs":[{"runId":"r0","jobId":"nightly-gh","jobName":"Check CI","startedAtUtc":"2026-01-01T00:00:00Z","finishedAtUtc":"2026-01-01T00:00:01Z","durationMs":15,"exitCode":0,"stdout":"offline-run","stderr":"","triggeredBy":"schedule","collapsedMissedCount":1,"blockedReason":""}],"dataDirectory":"/var/mobile/Library/Application Support/BackThread/cron"}""").RootElement.Clone());
                }
                if (type == "cron.alerts.drain")
                {
                    return Task.FromResult<JsonElement?>(JsonDocument.Parse(
                        """{"alerts":[{"jobId":"nightly-gh","jobName":"Check CI","exitCode":0,"finishedAtUtc":"2026-01-01T00:00:01Z","summary":"Completed offline"}]}""").RootElement.Clone());
                }
                return Task.FromResult<JsonElement?>(null);
            };

            var syncRes = await reloaded.SyncToPeerAsync(ct);
            Check.True(syncRes.Synced);
            Check.Equal(1, syncRes.SyncedCount);

            var runRes = await reloaded.RunJobNowAsync(new CronRunNowRequest("nightly-gh"), ct);
            Check.True(runRes.Executed);
            Check.Equal(0, runRes.Log!.ExitCode);
            Check.Equal("ci-ok\n", runRes.Log.Stdout);

            var logsRes = await reloaded.FetchLogsFromPeerAsync(20, ct);
            Check.True(logsRes.SyncedFromPeer);
            Check.Equal(2, logsRes.Logs.Length);

            var alertsRes = await reloaded.DrainPeerAlertsAsync(ct);
            Check.True(alertsRes.Drained);
            Check.Equal(1, alertsRes.Alerts.Length);
            Check.Equal("nightly-gh", alertsRes.Alerts[0].JobId);

            Check.True(sentTypes.SequenceEqual(["cron.sync", "cron.run_now", "cron.logs", "cron.alerts.drain"]));
            Check.True(reloaded.DeleteJob("nightly-gh"));
            Check.Equal(0, reloaded.ListJobs().Length);
        });
    }
}
