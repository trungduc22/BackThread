using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BackThread.Host.Cron;

/// <summary>
/// Port of DailyOps CommandConsentAndSafetyGuard + WorkflowScheduleEvaluator:
/// canonical SHA-256 command signing and anti-catchup-storm schedule evaluation.
/// </summary>
public static partial class CronSafetyAndEvaluator
{
    public const int DefaultMaxLogBytes = 16_384;

    public static string ComputeCommandSha256(string? shellCommand, string? workingDirectory = null)
    {
        string cmd = shellCommand ?? string.Empty;
        string wd = workingDirectory ?? string.Empty;
        string canonical = $"shell\n{cmd}\n{wd}\n";
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(digest);
    }

    public static bool VerifyJobConsent(CronJobDefinition job, out string currentSha256)
    {
        currentSha256 = ComputeCommandSha256(job.ShellCommand, job.WorkingDirectory);
        if (string.IsNullOrWhiteSpace(job.ShellCommand))
            return false;
        if (!job.RequireConsent)
            return true;
        return string.Equals(job.ApprovedSha256, currentSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static CronScheduleEvalResult Evaluate(
        CronJobDefinition job,
        DateTimeOffset nowUtc,
        DateTimeOffset? lastScheduledRunOverrideUtc = null,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(job);

        if (!job.Enabled)
        {
            return new CronScheduleEvalResult(false, null, null, 0, "Job is disabled.");
        }

        TimeZoneInfo tz = timeZone ?? TimeZoneInfo.Local;
        DateTimeOffset baselineUtc = lastScheduledRunOverrideUtc
            ?? ParseIsoUtc(job.LastScheduledRunUtc)
            ?? ParseIsoUtc(job.CreatedAtUtc)
            ?? DateTimeOffset.UnixEpoch;

        string kind = (job.ScheduleKind ?? "interval").Trim().ToLowerInvariant();
        string policy = (job.MissedRunPolicy ?? "run_latest_once").Trim().ToLowerInvariant();
        TimeSpan grace = TimeSpan.FromSeconds(Math.Clamp(job.GraceWindowSeconds, 60, 86400));

        if (kind == "once")
        {
            DateTimeOffset? runAt = ParseIsoUtc(job.RunAtUtc);
            if (runAt is null)
                return new CronScheduleEvalResult(false, null, null, 0, "Invalid runAtUtc.");

            DateTimeOffset target = runAt.Value.ToUniversalTime();
            if (target <= baselineUtc)
                return new CronScheduleEvalResult(false, null, target.ToString("O"), 0, "One-shot already executed.");

            if (target > nowUtc)
                return new CronScheduleEvalResult(false, target.ToString("O"), null, 0, "Scheduled for future execution.");

            return ApplyPolicy(policy, grace, nowUtc, target, null, 1, "One-shot schedule due.");
        }

        if (kind == "interval")
        {
            TimeSpan interval = TimeSpan.FromMinutes(Math.Clamp(job.IntervalMinutes, 1, 525_600));
            if (nowUtc <= baselineUtc)
                return new CronScheduleEvalResult(false, (baselineUtc + interval).ToString("O"), null, 0, "Interval not yet elapsed.");

            TimeSpan elapsed = nowUtc - baselineUtc;
            long completed = (long)Math.Floor(elapsed.Ticks / (double)interval.Ticks);
            if (completed <= 0)
                return new CronScheduleEvalResult(false, (baselineUtc + interval).ToString("O"), null, 0, "Interval not yet elapsed.");

            DateTimeOffset latestSlot = baselineUtc.AddTicks(completed * interval.Ticks);
            DateTimeOffset nextFuture = latestSlot + interval;
            int missed = (int)Math.Min(int.MaxValue, completed);
            return ApplyPolicy(
                policy,
                grace,
                nowUtc,
                latestSlot,
                nextFuture,
                missed,
                missed > 1 ? $"Collapsed {missed} missed intervals into 1 run." : "Interval elapsed.");
        }

        // Calendar schedules: daily / weekly / monthly
        DateTimeOffset? nextCalendar = FindNextCalendarSlotAfter(job, kind, tz, nowUtc);
        if (nowUtc <= baselineUtc)
            return new CronScheduleEvalResult(false, nextCalendar?.ToString("O"), null, 0, "Not yet due.");

        List<DateTimeOffset> slots = FindCalendarSlotsBetween(job, kind, tz, baselineUtc, nowUtc);
        if (slots.Count == 0)
            return new CronScheduleEvalResult(false, nextCalendar?.ToString("O"), null, 0, "Not yet due.");

        DateTimeOffset latest = slots[^1];
        int count = slots.Count;
        return ApplyPolicy(
            policy,
            grace,
            nowUtc,
            latest,
            nextCalendar,
            count,
            count > 1 ? $"Collapsed {count} missed calendar occurrences into 1 run." : "Scheduled occurrence is due.");
    }

    public static DateTimeOffset? NextAfter(CronJobDefinition job, DateTimeOffset afterUtc, TimeZoneInfo? timeZone = null)
    {
        if (!job.Enabled) return null;
        string kind = (job.ScheduleKind ?? "interval").Trim().ToLowerInvariant();
        if (kind == "once")
        {
            DateTimeOffset? target = ParseIsoUtc(job.RunAtUtc);
            return target is { } t && t > afterUtc ? t : null;
        }
        if (kind == "interval")
        {
            DateTimeOffset baseline = ParseIsoUtc(job.LastScheduledRunUtc)
                ?? ParseIsoUtc(job.CreatedAtUtc)
                ?? afterUtc;
            TimeSpan interval = TimeSpan.FromMinutes(Math.Clamp(job.IntervalMinutes, 1, 525_600));
            if (afterUtc < baseline) return baseline + interval;
            long completed = (long)Math.Floor((afterUtc - baseline).Ticks / (double)interval.Ticks);
            return baseline.AddTicks((completed + 1) * interval.Ticks);
        }
        return FindNextCalendarSlotAfter(job, kind, timeZone ?? TimeZoneInfo.Local, afterUtc);
    }

    private static CronScheduleEvalResult ApplyPolicy(
        string policy,
        TimeSpan grace,
        DateTimeOffset nowUtc,
        DateTimeOffset latestSlot,
        DateTimeOffset? nextFuture,
        int missedCount,
        string dueReason)
    {
        string? nextStr = nextFuture?.ToUniversalTime().ToString("O");
        string latestStr = latestSlot.ToUniversalTime().ToString("O");

        return policy switch
        {
            "skip" => new CronScheduleEvalResult(
                false, nextStr, latestStr, missedCount,
                $"Skipped {missedCount} missed occurrence(s) per Skip policy."),

            "grace_window" when nowUtc - latestSlot <= grace => new CronScheduleEvalResult(
                true, nextStr, latestStr, missedCount, dueReason),

            "grace_window" => new CronScheduleEvalResult(
                false, nextStr, latestStr, missedCount,
                "Missed grace window elapsed; waiting for next slot."),

            _ => new CronScheduleEvalResult(true, nextStr, latestStr, missedCount, dueReason)
        };
    }

    private static List<DateTimeOffset> FindCalendarSlotsBetween(
        CronJobDefinition job,
        string kind,
        TimeZoneInfo tz,
        DateTimeOffset exclusiveStartUtc,
        DateTimeOffset inclusiveEndUtc)
    {
        var slots = new List<DateTimeOffset>();
        if (inclusiveEndUtc <= exclusiveStartUtc) return slots;

        TimeOnly tod = ParseTimeOfDay(job.TimeOfDay);
        DateOnly minDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(inclusiveEndUtc.AddDays(-400), tz).DateTime);
        DateOnly startDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(exclusiveStartUtc, tz).DateTime).AddDays(-1);
        if (startDay < minDay) startDay = minDay;
        DateOnly endDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(inclusiveEndUtc, tz).DateTime).AddDays(1);

        for (DateOnly day = startDay; day <= endDay; day = day.AddDays(1))
        {
            if (!DayMatches(job, kind, day)) continue;
            DateTimeOffset slotUtc = ConvertLocalDayTimeToUtc(day, tod, tz);
            if (slotUtc > exclusiveStartUtc && slotUtc <= inclusiveEndUtc)
                slots.Add(slotUtc);
        }
        return slots;
    }

    private static DateTimeOffset? FindNextCalendarSlotAfter(
        CronJobDefinition job,
        string kind,
        TimeZoneInfo tz,
        DateTimeOffset afterUtc)
    {
        TimeOnly tod = ParseTimeOfDay(job.TimeOfDay);
        DateOnly startDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(afterUtc, tz).DateTime);
        int horizon = kind == "monthly" ? 64 : 8;
        for (int offset = 0; offset <= horizon; offset++)
        {
            DateOnly day = startDay.AddDays(offset);
            if (!DayMatches(job, kind, day)) continue;
            DateTimeOffset slotUtc = ConvertLocalDayTimeToUtc(day, tod, tz);
            if (slotUtc > afterUtc)
                return slotUtc.ToUniversalTime();
        }
        return null;
    }

    private static bool DayMatches(CronJobDefinition job, string kind, DateOnly day)
    {
        if (kind == "weekly" && job.DaysOfWeek is { Length: > 0 })
        {
            int dow = (int)day.DayOfWeek;
            return Array.IndexOf(job.DaysOfWeek, dow) >= 0;
        }
        if (kind == "monthly")
        {
            int targetDom = Math.Clamp(job.DayOfMonth, 1, 31);
            int daysInMonth = DateTime.DaysInMonth(day.Year, day.Month);
            return day.Day == Math.Min(targetDom, daysInMonth);
        }
        return true;
    }

    private static DateTimeOffset ConvertLocalDayTimeToUtc(DateOnly day, TimeOnly timeOfDay, TimeZoneInfo tz)
    {
        DateTime localUnspecified = day.ToDateTime(timeOfDay, DateTimeKind.Unspecified);
        while (tz.IsInvalidTime(localUnspecified))
            localUnspecified = localUnspecified.AddMinutes(30);
        TimeSpan offset = tz.IsAmbiguousTime(localUnspecified)
            ? tz.GetAmbiguousTimeOffsets(localUnspecified).Max()
            : tz.GetUtcOffset(localUnspecified);
        return new DateTimeOffset(localUnspecified, offset).ToUniversalTime();
    }

    public static TimeOnly ParseTimeOfDay(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text) && TimeOnly.TryParseExact(text.Trim(), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return parsed;
        if (!string.IsNullOrWhiteSpace(text) && TimeOnly.TryParseExact(text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed2))
            return parsed2;
        return new TimeOnly(3, 0);
    }

    public static DateTimeOffset? ParseIsoUtc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt
            : null;
    }

    public static string RedactAndBoundLog(string? rawLog, int maxBytes = DefaultMaxLogBytes)
    {
        if (string.IsNullOrEmpty(rawLog)) return string.Empty;
        string text = BearerRegex().Replace(rawLog, "$1[REDACTED]");
        text = KeyValueSecretRegex().Replace(text, "$1[REDACTED]");
        text = GitHubTokenRegex().Replace(text, "[REDACTED]");

        int limit = Math.Max(256, maxBytes);
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length <= limit) return text;

        const string suffix = "\n[... log truncated ...]";
        byte[] suffixBytes = Encoding.UTF8.GetBytes(suffix);
        int sliceLen = Math.Max(0, limit - suffixBytes.Length);
        while (sliceLen > 0 && (utf8[sliceLen - 1] & 0xC0) == 0x80)
            sliceLen--;
        return Encoding.UTF8.GetString(utf8, 0, sliceLen) + suffix;
    }

    [GeneratedRegex(@"(Bearer\s+)[A-Za-z0-9._\-+/=]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"((?:token|password|passwd|secret|api_?key|authorization)\s*[=:]\s*)([^\s'""&;]{4,})", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"gh[pousr]_[A-Za-z0-9_]{8,}")]
    private static partial Regex GitHubTokenRegex();
}
