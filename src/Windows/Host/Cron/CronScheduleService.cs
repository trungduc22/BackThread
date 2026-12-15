using System.Text.Json;
using BackThread.Transport;

namespace BackThread.Host.Cron;

/// <summary>
/// Coordinates 24/7 iPhone Cron &amp; Shell schedules, template expansion,
/// SHA-256 command signing, and 2-way sync (cron.sync / cron.run_now / cron.logs).
/// </summary>
public sealed class CronScheduleService
{
    private const int MaxStoredLogs = 150;
    private readonly Lock gate = new();
    private readonly string schedulesPath;
    private readonly string logsPath;
    private readonly List<CronJobDefinition> jobs = new();
    private readonly List<CronJobRunLog> logs = new();

    private string? lastSyncedAtUtc;
    private int lastSyncCount;
    private string lastSyncMessage = "Chưa đồng bộ với iPhone";
    private string? iphoneDataDirectory;

    public Func<string, JsonElement, CancellationToken, Task<JsonElement?>>? SendPeerRequestAsync { get; set; }
    public event Action<string>? Log;

    public CronScheduleService(string dataRoot)
    {
        Directory.CreateDirectory(dataRoot);
        schedulesPath = Path.Combine(dataRoot, "cron-schedules.json");
        logsPath = Path.Combine(dataRoot, "cron-logs.json");
        LoadFromDisk();
    }

    public CronJobDefinition[] ListJobs()
    {
        lock (gate) return [.. jobs];
    }

    public CronJobRunLog[] GetLogs(int limit = 50)
    {
        int capped = Math.Clamp(limit, 1, MaxStoredLogs);
        lock (gate) return logs.Take(capped).ToArray();
    }

    public CronJobDefinition UpsertJob(CronUpsertRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Name))
            throw new InvalidDataException("Job name is required.");
        if (string.IsNullOrWhiteSpace(req.ShellCommand))
            throw new InvalidDataException("Shell command is required.");

        string cmd = req.ShellCommand.Trim();
        string? wd = string.IsNullOrWhiteSpace(req.WorkingDirectory) ? null : req.WorkingDirectory.Trim();
        string id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N")[..12] : req.Id.Trim();
        string kind = NormalizeScheduleKind(req.ScheduleKind);
        string policy = NormalizePolicy(req.MissedRunPolicy);
        int intervalMins = Math.Clamp(req.IntervalMinutes <= 0 ? 60 : req.IntervalMinutes, 1, 525_600);
        int dom = Math.Clamp(req.DayOfMonth <= 0 ? 1 : req.DayOfMonth, 1, 31);
        int graceSec = Math.Clamp(req.GraceWindowSeconds <= 0 ? 900 : req.GraceWindowSeconds, 60, 86400);
        int timeoutSec = Math.Clamp(req.TimeoutSeconds <= 0 ? 60 : req.TimeoutSeconds, 1, 600);
        string timeOfDay = CronSafetyAndEvaluator.ParseTimeOfDay(req.TimeOfDay).ToString("HH:mm");
        string sha = req.ApproveCommand ? CronSafetyAndEvaluator.ComputeCommandSha256(cmd, wd) : string.Empty;

        CronJobDefinition saved;
        lock (gate)
        {
            int idx = jobs.FindIndex(j => string.Equals(j.Id, id, StringComparison.Ordinal));
            string createdAt = idx >= 0 ? jobs[idx].CreatedAtUtc : DateTimeOffset.UtcNow.ToString("O");
            string? lastSlot = idx >= 0 ? jobs[idx].LastScheduledRunUtc : null;

            saved = new CronJobDefinition(
                Id: id,
                Name: req.Name.Trim(),
                Enabled: req.Enabled,
                TemplateId: string.IsNullOrWhiteSpace(req.TemplateId) ? null : req.TemplateId.Trim(),
                ShellCommand: cmd,
                WorkingDirectory: wd,
                ApprovedSha256: sha,
                RequireConsent: true,
                ScheduleKind: kind,
                IntervalMinutes: intervalMins,
                TimeOfDay: timeOfDay,
                DaysOfWeek: req.DaysOfWeek ?? [],
                DayOfMonth: dom,
                RunAtUtc: string.IsNullOrWhiteSpace(req.RunAtUtc) ? null : req.RunAtUtc.Trim(),
                MissedRunPolicy: policy,
                GraceWindowSeconds: graceSec,
                TimeoutSeconds: timeoutSec,
                NotifyOnFinish: req.NotifyOnFinish,
                NotifyOnError: req.NotifyOnError,
                CreatedAtUtc: createdAt,
                LastScheduledRunUtc: lastSlot);

            if (idx >= 0) jobs[idx] = saved;
            else jobs.Add(saved);

            PersistJobsUnsafe();
        }

        Log?.Invoke($"Cron job saved & SHA-256 signed: {saved.Name} ({saved.Id})");
        return saved;
    }

    public bool DeleteJob(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        bool removed;
        lock (gate)
        {
            removed = jobs.RemoveAll(j => string.Equals(j.Id, id.Trim(), StringComparison.Ordinal)) > 0;
            if (removed) PersistJobsUnsafe();
        }
        return removed;
    }

    public void RecordRunLog(CronJobRunLog log)
    {
        lock (gate)
        {
            logs.RemoveAll(l => string.Equals(l.RunId, log.RunId, StringComparison.Ordinal));
            logs.Insert(0, log);
            if (logs.Count > MaxStoredLogs)
                logs.RemoveRange(MaxStoredLogs, logs.Count - MaxStoredLogs);
            PersistLogsUnsafe();
        }
    }

    public CronStatusSnapshot GetStatusSnapshot(DateTimeOffset? nowOverrideUtc = null)
    {
        DateTimeOffset now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (gate)
        {
            var summaries = new CronJobSummary[jobs.Count];
            for (int i = 0; i < jobs.Count; i++)
            {
                CronJobDefinition j = jobs[i];
                var eval = CronSafetyAndEvaluator.Evaluate(j, now);
                DateTimeOffset? next = CronSafetyAndEvaluator.NextAfter(j, now);
                summaries[i] = new CronJobSummary(
                    Job: j,
                    NextDueUtc: next?.ToString("O") ?? eval.NextDueUtc,
                    EvaluationReason: eval.Reason);
            }

            return new CronStatusSnapshot(
                Jobs: [.. jobs],
                Summaries: summaries,
                Templates: CronTemplateCatalog.All,
                Logs: [.. logs.Take(50)],
                LastSyncedAtUtc: lastSyncedAtUtc,
                LastSyncCount: lastSyncCount,
                LastSyncMessage: lastSyncMessage,
                IphoneDataDirectory: iphoneDataDirectory);
        }
    }

    public async Task<CronSyncResult> SyncToPeerAsync(CancellationToken ct = default)
    {
        var sender = SendPeerRequestAsync;
        if (sender is null)
            return new CronSyncResult(false, 0, null, null, "No peer transport configured.");

        CronJobDefinition[] snapshot;
        lock (gate) snapshot = [.. jobs];

        JsonElement payload = JsonSerializer.SerializeToElement(
            new CronSyncWirePayload(snapshot),
            HostJsonContext.Default.CronSyncWirePayload);

        try
        {
            JsonElement? reply = await sender("cron.sync", payload, ct).ConfigureAwait(false);
            if (reply is null)
                return UpdateSyncState(false, 0, null, null, "Chưa có iPhone kết nối để đồng bộ.");

            int count = reply.Value.TryGetProperty("syncedCount", out var cEl) && cEl.TryGetInt32(out int c) ? c : snapshot.Length;
            string? updatedAt = reply.Value.TryGetProperty("updatedAtUtc", out var uEl) ? uEl.GetString() : DateTimeOffset.UtcNow.ToString("O");
            string? dir = reply.Value.TryGetProperty("dataDirectory", out var dEl) ? dEl.GetString() : null;
            return UpdateSyncState(true, count, updatedAt, dir, null);
        }
        catch (Exception ex)
        {
            return UpdateSyncState(false, 0, null, null, ex.Message);
        }
    }

    public async Task<CronRunNowResult> RunJobNowAsync(CronRunNowRequest req, CancellationToken ct = default)
    {
        var sender = SendPeerRequestAsync;
        if (sender is null)
            return new CronRunNowResult(false, null, "No peer transport configured.");

        CronJobDefinition? inline = req.InlineJob;
        if (inline is null && !string.IsNullOrWhiteSpace(req.JobId))
        {
            lock (gate) inline = jobs.FirstOrDefault(j => string.Equals(j.Id, req.JobId, StringComparison.Ordinal));
        }

        if (inline is null && string.IsNullOrWhiteSpace(req.JobId))
            return new CronRunNowResult(false, null, "JobId or InlineJob is required.");

        JsonElement payload = JsonSerializer.SerializeToElement(
            new CronRunNowWirePayload(req.JobId ?? inline?.Id, inline),
            HostJsonContext.Default.CronRunNowWirePayload);

        try
        {
            JsonElement? reply = await sender("cron.run_now", payload, ct).ConfigureAwait(false);
            if (reply is null)
                return new CronRunNowResult(false, null, "Chưa có iPhone kết nối.");

            CronJobRunLog? runLog = ParseRunLog(reply.Value);
            if (runLog is not null)
                RecordRunLog(runLog);

            bool ok = runLog is not null && string.IsNullOrWhiteSpace(runLog.BlockedReason);
            return new CronRunNowResult(ok || runLog is not null, runLog, runLog?.BlockedReason is { Length: > 0 } b ? b : null);
        }
        catch (Exception ex)
        {
            return new CronRunNowResult(false, null, ex.Message);
        }
    }

    public async Task<CronLogsFetchResult> FetchLogsFromPeerAsync(int limit = 50, CancellationToken ct = default)
    {
        var sender = SendPeerRequestAsync;
        if (sender is null)
            return new CronLogsFetchResult(false, GetLogs(limit), iphoneDataDirectory, "No peer transport configured.");

        JsonElement payload = JsonSerializer.SerializeToElement(
            new CronLogsWirePayload(Math.Clamp(limit, 1, 100)),
            HostJsonContext.Default.CronLogsWirePayload);
        try
        {
            JsonElement? reply = await sender("cron.logs", payload, ct).ConfigureAwait(false);
            if (reply is null)
                return new CronLogsFetchResult(false, GetLogs(limit), iphoneDataDirectory, "Chưa có iPhone kết nối.");

            string? dir = reply.Value.TryGetProperty("dataDirectory", out var dEl) ? dEl.GetString() : null;
            var fetched = new List<CronJobRunLog>();
            if (reply.Value.TryGetProperty("logs", out var logsEl) && logsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in logsEl.EnumerateArray())
                {
                    if (ParseRunLog(item) is { } parsed)
                    {
                        fetched.Add(parsed);
                        RecordRunLog(parsed);
                    }
                }
            }
            lock (gate)
            {
                if (!string.IsNullOrWhiteSpace(dir)) iphoneDataDirectory = dir;
            }
            return new CronLogsFetchResult(true, GetLogs(limit), iphoneDataDirectory, null);
        }
        catch (Exception ex)
        {
            return new CronLogsFetchResult(false, GetLogs(limit), iphoneDataDirectory, ex.Message);
        }
    }

    public async Task<CronAlertsDrainResult> DrainPeerAlertsAsync(CancellationToken ct = default)
    {
        var sender = SendPeerRequestAsync;
        if (sender is null)
            return new CronAlertsDrainResult(false, [], "No peer transport configured.");

        try
        {
            JsonElement emptyPayload = JsonSerializer.SerializeToElement(
                new CronLogsWirePayload(0),
                HostJsonContext.Default.CronLogsWirePayload);
            JsonElement? reply = await sender("cron.alerts.drain", emptyPayload, ct).ConfigureAwait(false);
            if (reply is null)
                return new CronAlertsDrainResult(false, [], "Chưa có iPhone kết nối.");

            var list = new List<CronAlertEntry>();
            if (reply.Value.TryGetProperty("alerts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string jobId = item.TryGetProperty("jobId", out var jEl) ? jEl.GetString() ?? "" : "";
                    string jobName = item.TryGetProperty("jobName", out var nEl) ? nEl.GetString() ?? jobId : jobId;
                    int exitCode = item.TryGetProperty("exitCode", out var eEl) && eEl.TryGetInt32(out int ec) ? ec : 0;
                    string finished = item.TryGetProperty("finishedAtUtc", out var fEl) ? fEl.GetString() ?? "" : "";
                    string summary = item.TryGetProperty("summary", out var sEl) ? sEl.GetString() ?? "" : "";
                    list.Add(new CronAlertEntry(jobId, jobName, exitCode, finished, summary));
                }
            }
            return new CronAlertsDrainResult(true, [.. list], null);
        }
        catch (Exception ex)
        {
            return new CronAlertsDrainResult(false, [], ex.Message);
        }
    }

    private CronSyncResult UpdateSyncState(bool synced, int count, string? updatedAt, string? dir, string? error)
    {
        lock (gate)
        {
            if (synced)
            {
                lastSyncedAtUtc = updatedAt ?? DateTimeOffset.UtcNow.ToString("O");
                lastSyncCount = count;
                lastSyncMessage = $"Đã đồng bộ {count} tác vụ sang iPhone lúc {DateTime.Now:HH:mm:ss}";
                if (!string.IsNullOrWhiteSpace(dir)) iphoneDataDirectory = dir;
            }
            else if (!string.IsNullOrWhiteSpace(error))
            {
                lastSyncMessage = $"Đồng bộ thất bại: {error}";
            }
        }
        return new CronSyncResult(synced, count, updatedAt, dir, error);
    }

    private static CronJobRunLog? ParseRunLog(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        string runId = el.TryGetProperty("runId", out var rEl) ? rEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        string jobId = el.TryGetProperty("jobId", out var jEl) ? jEl.GetString() ?? "" : "";
        string jobName = el.TryGetProperty("jobName", out var nEl) ? nEl.GetString() ?? jobId : jobId;
        string started = el.TryGetProperty("startedAtUtc", out var sEl) ? sEl.GetString() ?? "" : "";
        string finished = el.TryGetProperty("finishedAtUtc", out var fEl) ? fEl.GetString() ?? "" : "";
        long duration = el.TryGetProperty("durationMs", out var dEl) && dEl.TryGetInt64(out long d) ? d : 0;
        int exit = el.TryGetProperty("exitCode", out var eEl) && eEl.TryGetInt32(out int ec) ? ec : -1;
        string stdout = el.TryGetProperty("stdout", out var outEl) ? outEl.GetString() ?? "" : "";
        string stderr = el.TryGetProperty("stderr", out var errEl) ? errEl.GetString() ?? "" : "";
        string trig = el.TryGetProperty("triggeredBy", out var tEl) ? tEl.GetString() ?? "cron" : "cron";
        int collapsed = el.TryGetProperty("collapsedMissedCount", out var cEl) && cEl.TryGetInt32(out int cm) ? cm : 0;
        string blocked = el.TryGetProperty("blockedReason", out var bEl) ? bEl.GetString() ?? "" : "";
        return new CronJobRunLog(runId, jobId, jobName, started, finished, duration, exit, stdout, stderr, trig, collapsed, blocked);
    }

    private static string NormalizeScheduleKind(string? raw) => (raw ?? "interval").Trim().ToLowerInvariant() switch
    {
        "daily" => "daily",
        "weekly" => "weekly",
        "monthly" => "monthly",
        "once" => "once",
        _ => "interval"
    };

    private static string NormalizePolicy(string? raw) => (raw ?? "run_latest_once").Trim().ToLowerInvariant() switch
    {
        "skip" => "skip",
        "grace_window" => "grace_window",
        _ => "run_latest_once"
    };

    private void LoadFromDisk()
    {
        try
        {
            if (File.Exists(schedulesPath))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(schedulesPath), HostJsonContext.Default.CronJobDefinitionArray);
                if (loaded is { Length: > 0 })
                    jobs.AddRange(loaded);
            }
        }
        catch { }
        try
        {
            if (File.Exists(logsPath))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(logsPath), HostJsonContext.Default.CronJobRunLogArray);
                if (loaded is { Length: > 0 })
                    logs.AddRange(loaded.Take(MaxStoredLogs));
            }
        }
        catch { }
    }

    private void PersistJobsUnsafe()
    {
        try
        {
            string tmp = schedulesPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(jobs.ToArray(), HostJsonContext.Default.CronJobDefinitionArray));
            File.Move(tmp, schedulesPath, overwrite: true);
        }
        catch { }
    }

    private void PersistLogsUnsafe()
    {
        try
        {
            string tmp = logsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(logs.ToArray(), HostJsonContext.Default.CronJobRunLogArray));
            File.Move(tmp, logsPath, overwrite: true);
        }
        catch { }
    }
}

public sealed record CronSyncWirePayload(CronJobDefinition[] Jobs);
public sealed record CronRunNowWirePayload(string? JobId, CronJobDefinition? Job);
public sealed record CronLogsWirePayload(int Limit);
