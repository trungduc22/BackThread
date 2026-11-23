namespace BackThread.Audio;

public enum SyncGroupStatus
{
    Disabled = 0,
    Calibrating = 1,
    Synchronizing = 2,
    Synchronized = 3,
    PartiallySynchronized = 4,
    DeviceDegraded = 5,
    UnsupportedOutput = 6
}

public enum SyncDeviceStatus
{
    Calibrating = 0,
    Synchronized = 1,
    Degraded = 2,
    ExceedsMaxBound = 3,
    UnsupportedLegacy = 4,
    PcDelayUnavailable = 5,
    Disconnected = 6
}

public sealed record AudioSyncConfig
{
    public const int DefaultMinLatencyMs = 60;
    public const int DefaultMaxLatencyMs = 800;
    public const int MinCalibrationOffsetMs = -150;
    public const int MaxCalibrationOffsetMs = 300;

    /// <summary>Adaptive Audio Sync toggle. Default is OFF so ordinary low-latency behavior is preserved.</summary>
    public bool Enabled { get; init; }
    public int MinTargetLatencyMs { get; init; } = DefaultMinLatencyMs;
    public int MaxTargetLatencyMs { get; init; } = DefaultMaxLatencyMs;
    public double HysteresisMs { get; init; } = 15.0;
    public double JitterHeadroomMultiplier { get; init; } = 2.0;

    /// <summary>
    /// True only when an explicit user-authorized delayable PC render route is configured.
    /// Standard WASAPI loopback cannot postpone already-rendered PC speaker audio and must keep this false.
    /// </summary>
    public bool PcDelayCapable { get; init; }

    /// <summary>Manual per-device, per-route calibration offsets in milliseconds, keyed by "{deviceId}|{route}".</summary>
    public Dictionary<string, double> CalibrationOffsetsMs { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static string CalibrationKey(string deviceId, string route) =>
        $"{(deviceId ?? string.Empty).Trim()}|{(route ?? "default").Trim()}";

    public double GetCalibrationOffsetMs(string deviceId, string route)
    {
        if (CalibrationOffsetsMs.TryGetValue(CalibrationKey(deviceId, route), out double val))
            return Math.Clamp(val, MinCalibrationOffsetMs, MaxCalibrationOffsetMs);
        return 0.0;
    }
}

/// <summary>
/// Monotonic 4-timestamp NTP-style clock exchange sample (all timestamps in monotonic microseconds).
/// </summary>
public readonly record struct AudioClockSample(
    long T1HostSendUs,
    long T2DeviceRecvUs,
    long T3DeviceSendUs,
    long T4HostRecvUs,
    int ClockGeneration);

public sealed record SyncDeviceTelemetry(
    string DeviceId,
    string DisplayName,
    string Route,
    bool SupportsSyncProtocol,
    bool IsPcLocalOutput,
    bool DelayCapable,
    double EstimatedOutputLatencyMs,
    double AppliedAdditionalDelayMs,
    double ManualCalibrationMs,
    double ClockOffsetMs,
    double ClockDriftPpm,
    double JitterMs,
    double BufferedMs,
    long Underruns,
    long Overflows,
    SyncDeviceStatus Status,
    string Detail);

public sealed record AudioSyncSnapshot(
    bool Enabled,
    SyncGroupStatus Status,
    string StatusSummary,
    double TargetGroupLatencyMs,
    bool PcDelayCapable,
    int ActiveDeviceCount,
    int SynchronizedDeviceCount,
    IReadOnlyList<SyncDeviceTelemetry> Devices,
    DateTimeOffset UpdatedUtc);

public sealed record ScheduledAudioFrame(
    long StreamId,
    long Sequence,
    long SourceCaptureUs,
    long TargetPlayoutUs,
    int ClockGeneration,
    byte[] PcmPayload);
