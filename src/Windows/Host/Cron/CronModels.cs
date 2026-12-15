namespace BackThread.Host.Cron;

public sealed record CronJobDefinition(
    string Id,
    string Name,
    bool Enabled,
    string? TemplateId,
    string ShellCommand,
    string? WorkingDirectory,
    string ApprovedSha256,
    bool RequireConsent,
    string ScheduleKind,
    int IntervalMinutes,
    string TimeOfDay,
    int[] DaysOfWeek,
    int DayOfMonth,
    string? RunAtUtc,
    string MissedRunPolicy,
    int GraceWindowSeconds,
    int TimeoutSeconds,
    bool NotifyOnFinish,
    bool NotifyOnError,
    string CreatedAtUtc,
    string? LastScheduledRunUtc = null);

public sealed record CronJobRunLog(
    string RunId,
    string JobId,
    string JobName,
    string StartedAtUtc,
    string FinishedAtUtc,
    long DurationMs,
    int ExitCode,
    string Stdout,
    string Stderr,
    string TriggeredBy,
    int CollapsedMissedCount,
    string BlockedReason);

public sealed record CronTemplateParameter(
    string Key,
    string Label,
    string DefaultValue,
    string Placeholder);

public sealed record CronTemplateDescriptor(
    string Id,
    string Category,
    string CategoryLabel,
    string Title,
    string Description,
    string DefaultScheduleKind,
    int DefaultIntervalMinutes,
    string DefaultTimeOfDay,
    string CommandTemplate,
    CronTemplateParameter[] Parameters);

public sealed record CronScheduleEvalResult(
    bool IsDue,
    string? NextDueUtc,
    string? LatestSlotUtc,
    int CollapsedMissedCount,
    string Reason);

public sealed record CronJobSummary(
    CronJobDefinition Job,
    string? NextDueUtc,
    string EvaluationReason);

public sealed record CronUpsertRequest(
    string? Id,
    string Name,
    bool Enabled,
    string? TemplateId,
    string ShellCommand,
    string? WorkingDirectory,
    string ScheduleKind,
    int IntervalMinutes,
    string TimeOfDay,
    int[]? DaysOfWeek,
    int DayOfMonth,
    string? RunAtUtc,
    string MissedRunPolicy,
    int GraceWindowSeconds,
    int TimeoutSeconds,
    bool NotifyOnFinish,
    bool NotifyOnError,
    bool ApproveCommand);

public sealed record CronDeleteRequest(string Id);

public sealed record CronRunNowRequest(
    string? JobId,
    CronJobDefinition? InlineJob = null);

public sealed record CronSyncRequest(bool PushAll = true);

public sealed record CronLogsFetchRequest(int Limit = 50);

public sealed record CronSyncResult(
    bool Synced,
    int SyncedCount,
    string? UpdatedAtUtc,
    string? DataDirectory,
    string? Error);

public sealed record CronRunNowResult(
    bool Executed,
    CronJobRunLog? Log,
    string? Error);

public sealed record CronLogsFetchResult(
    bool SyncedFromPeer,
    CronJobRunLog[] Logs,
    string? DataDirectory,
    string? Error);

public sealed record CronStatusSnapshot(
    CronJobDefinition[] Jobs,
    CronJobSummary[] Summaries,
    CronTemplateDescriptor[] Templates,
    CronJobRunLog[] Logs,
    string? LastSyncedAtUtc,
    int LastSyncCount,
    string LastSyncMessage,
    string? IphoneDataDirectory);

public sealed record CronAlertEntry(
    string JobId,
    string JobName,
    int ExitCode,
    string FinishedAtUtc,
    string Summary);

public sealed record CronAlertsDrainResult(
    bool Drained,
    CronAlertEntry[] Alerts,
    string? Error);
