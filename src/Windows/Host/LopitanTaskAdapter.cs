using System.Text.Json;
using BackThread.Media;
using BackThread.Transport;

namespace BackThread.Host;

/// <summary>
/// Wire-compatible LopitanCore task delegation adapter for BackThread.Host.
/// Speaks the exact LopitanCore 0.2.0-alpha.1 TaskRequest / TaskStatusUpdate / CapabilityDescriptor
/// JSON schema over HTTP (/v1/lopitan/*) and HiberDesk named pipe without requiring external NuGet sources.
/// </summary>
public static class LopitanTaskAdapter
{
    public const int StatePending = 0;
    public const int StateDispatched = 1;
    public const int StateRunning = 2;
    public const int StateConfirmed = 3;
    public const int StateCompleted = 4;
    public const int StateFailed = 5;
    public const int StateCancelled = 6;

    public const string ExecutorId = "backthread.host";

    public static readonly string[] SupportedTaskTypes =
    [
        "media.play.youtube",
        "media.play_video",
        "media.control",
        "media.return_to_host",
        "backthread.audio.mode",
        "backthread.action"
    ];

    public sealed record LopitanTaskRequestDto(
        string? TaskId,
        string TaskType,
        long Generation,
        IReadOnlyDictionary<string, string>? Payload,
        string? PreferredExecutorId = null,
        DateTimeOffset CreatedUtc = default);

    public sealed record LopitanTaskStatusDto(
        string TaskId,
        string TaskType,
        long Generation,
        string ExecutorId,
        int State,
        string? Message = null,
        bool FallbackSuggested = false,
        IReadOnlyDictionary<string, string>? Output = null,
        DateTimeOffset UpdatedUtc = default);

    public sealed record LopitanCapabilityDto(
        string ExecutorId,
        string Kind,
        string DisplayName,
        string[] SupportedTaskTypes,
        bool IsAvailable,
        IReadOnlyDictionary<string, string>? Metadata = null);

    public static LopitanCapabilityDto DescribeCapabilities(HostRuntime host)
    {
        ArgumentNullException.ThrowIfNull(host);
        bool connected = host.ActiveRoute.Snapshot.Route != TransportRouteKind.None;
        return new LopitanCapabilityDto(
            ExecutorId: ExecutorId,
            Kind: "device",
            DisplayName: "BackThread Windows + iOS Companion",
            SupportedTaskTypes: SupportedTaskTypes,
            IsAvailable: true,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["companionConnected"] = connected ? "true" : "false",
                ["route"] = host.ActiveRoute.Snapshot.Route.ToString(),
                ["audioMode"] = host.CurrentAudioControlState().Mode.ToString()
            });
    }

    public static async Task<LopitanTaskStatusDto> ExecuteAsync(
        HostRuntime host,
        LopitanTaskRequestDto request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(request);

        string taskId = string.IsNullOrWhiteSpace(request.TaskId) ? Guid.NewGuid().ToString("N") : request.TaskId.Trim();
        string taskType = (request.TaskType ?? "").Trim().ToLowerInvariant();
        IReadOnlyDictionary<string, string> payload = request.Payload ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            switch (taskType)
            {
                case "media.play.youtube":
                case "media.play_video":
                {
                    payload.TryGetValue("url", out string? url);
                    if (string.IsNullOrWhiteSpace(url) && payload.TryGetValue("videoId", out string? videoId) && !string.IsNullOrWhiteSpace(videoId))
                    {
                        url = $"https://www.youtube.com/watch?v={videoId.Trim()}";
                    }

                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return Failed(taskId, taskType, request.Generation, "Missing 'url' or 'videoId' in task payload.", fallback: true);
                    }

                    double startSeconds = 0;
                    if (payload.TryGetValue("startSeconds", out string? sStr) || payload.TryGetValue("start", out sStr))
                    {
                        _ = double.TryParse(sStr, System.Globalization.CultureInfo.InvariantCulture, out startSeconds);
                    }

                    payload.TryGetValue("title", out string? title);
                    payload.TryGetValue("qualityCap", out string? qualityCap);

                    var session = await host.SubmitMediaAsync(new MediaSubmissionRequest(
                        Url: url,
                        Mode: PlaybackMode.Auto,
                        Title: title,
                        QualityCap: qualityCap,
                        StartPositionSeconds: Math.Max(0, startSeconds)), ct).ConfigureAwait(false);

                    return FromMediaSession(taskId, taskType, request.Generation, session);
                }

                case "media.control":
                {
                    if (!payload.TryGetValue("command", out string? cmd) || string.IsNullOrWhiteSpace(cmd))
                    {
                        return Failed(taskId, taskType, request.Generation, "Missing 'command' in media.control payload.");
                    }

                    double seconds = 0;
                    if (payload.TryGetValue("seconds", out string? secStr))
                    {
                        _ = double.TryParse(secStr, System.Globalization.CultureInfo.InvariantCulture, out seconds);
                    }

                    payload.TryGetValue("target", out string? target);
                    payload.TryGetValue("qualityCap", out string? qCap);
                    await host.MediaCommandAsync(cmd.Trim(), seconds, qCap, keepScreenAwake: null, target, ct).ConfigureAwait(false);
                    return new LopitanTaskStatusDto(
                        taskId,
                        taskType,
                        request.Generation,
                        ExecutorId,
                        StateCompleted,
                        $"Executed media.control '{cmd}'.",
                        Output: new Dictionary<string, string>(StringComparer.Ordinal) { ["command"] = cmd },
                        UpdatedUtc: DateTimeOffset.UtcNow);
                }

                case "media.return_to_host":
                {
                    bool resumeWindows = !payload.TryGetValue("resumeWindows", out string? rStr)
                        || !bool.TryParse(rStr, out bool parsed)
                        || parsed;
                    var session = await host.ReturnToWindowsAsync(resumeWindows, ct).ConfigureAwait(false);
                    return FromMediaSession(taskId, taskType, request.Generation, session);
                }

                case "backthread.audio.mode":
                {
                    if (!payload.TryGetValue("mode", out string? modeStr)
                        || !Enum.TryParse<AudioOutputMode>(modeStr, ignoreCase: true, out var mode))
                    {
                        return Failed(taskId, taskType, request.Generation, "Invalid or missing 'mode' (PcOnly, PhoneOnly, Both).");
                    }

                    var audioState = await host.SetAudioOutputModeAsync(mode, ct).ConfigureAwait(false);
                    return new LopitanTaskStatusDto(
                        taskId,
                        taskType,
                        request.Generation,
                        ExecutorId,
                        StateCompleted,
                        $"Audio mode set to {audioState.Mode}.",
                        Output: new Dictionary<string, string>(StringComparer.Ordinal) { ["mode"] = audioState.Mode.ToString() },
                        UpdatedUtc: DateTimeOffset.UtcNow);
                }

                case "backthread.action":
                {
                    if (!payload.TryGetValue("actionId", out string? actionId) || string.IsNullOrWhiteSpace(actionId))
                    {
                        return Failed(taskId, taskType, request.Generation, "Missing 'actionId' in backthread.action payload.");
                    }

                    object actionRes = await host.ActionAsync(actionId.Trim(), ct).ConfigureAwait(false);
                    return new LopitanTaskStatusDto(
                        taskId,
                        taskType,
                        request.Generation,
                        ExecutorId,
                        StateCompleted,
                        $"Action '{actionId}' invoked.",
                        Output: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["resultJson"] = JsonSerializer.Serialize(actionRes, Message.Json)
                        },
                        UpdatedUtc: DateTimeOffset.UtcNow);
                }

                default:
                    return Failed(taskId, taskType, request.Generation, $"Unsupported Lopitan taskType '{request.TaskType}'.", fallback: true);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Failed(taskId, taskType, request.Generation, ex.Message, fallback: true);
        }
    }

    public static async Task<LopitanTaskStatusDto> CancelAsync(
        HostRuntime host,
        string taskId,
        long generation,
        string? reason,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(host);
        var session = await host.CancelMediaHandoffAsync(reason, ct).ConfigureAwait(false);
        return new LopitanTaskStatusDto(
            string.IsNullOrWhiteSpace(taskId) ? session.SessionId : taskId,
            "media.handoff",
            generation > 0 ? generation : session.Generation,
            ExecutorId,
            StateCancelled,
            reason ?? "Cancelled on BackThread.",
            UpdatedUtc: DateTimeOffset.UtcNow);
    }

    private static LopitanTaskStatusDto FromMediaSession(string taskId, string taskType, long generation, MediaSessionState session)
    {
        int state = session.Stage switch
        {
            HandoffStage.Confirmed or HandoffStage.Playing or HandoffStage.Ready => StateConfirmed,
            HandoffStage.Returned => StateCompleted,
            HandoffStage.Cancelled => StateCancelled,
            HandoffStage.Failed => StateFailed,
            HandoffStage.Requested or HandoffStage.Validating or HandoffStage.Connecting => StateDispatched,
            HandoffStage.Buffering => StateRunning,
            _ => session.Owner == PlaybackOwner.TransferFailed ? StateFailed : StateCompleted
        };

        return new LopitanTaskStatusDto(
            TaskId: taskId,
            TaskType: taskType,
            Generation: generation > 0 ? generation : session.Generation,
            ExecutorId: ExecutorId,
            State: state,
            Message: session.Error ?? $"Session stage: {session.Stage} ({session.Owner})",
            FallbackSuggested: state == StateFailed,
            Output: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["sessionId"] = session.SessionId,
                ["provider"] = session.Provider,
                ["mode"] = session.Mode.ToString(),
                ["stage"] = session.Stage.ToString(),
                ["owner"] = session.Owner.ToString()
            },
            UpdatedUtc: session.UpdatedUtc);
    }

    private static LopitanTaskStatusDto Failed(string taskId, string taskType, long generation, string message, bool fallback = false) =>
        new(taskId, taskType, generation, ExecutorId, StateFailed, message, fallback, UpdatedUtc: DateTimeOffset.UtcNow);
}
