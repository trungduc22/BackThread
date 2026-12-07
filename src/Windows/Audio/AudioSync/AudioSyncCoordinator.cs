using System.Collections.Concurrent;

namespace BackThread.Audio;

/// <summary>
/// Independent per-device bounded playout scheduler. One slow or overflowing receiver
/// never blocks or stalls any other receiver in the AudioSyncGroup.
/// </summary>
public sealed class AudioPlayoutScheduler
{
    private readonly ConcurrentQueue<ScheduledAudioFrame> _queue = new();
    private readonly int _maxBufferedFrames;
    private long _overflows;
    private long _underruns;
    private long _playedFrames;

    public AudioPlayoutScheduler(int maxBufferedFrames = 90)
    {
        _maxBufferedFrames = Math.Clamp(maxBufferedFrames, 16, 200);
    }

    public int BufferedFrames => _queue.Count;
    public long Overflows => Interlocked.Read(ref _overflows);
    public long Underruns => Interlocked.Read(ref _underruns);
    public long PlayedFrames => Interlocked.Read(ref _playedFrames);

    public void Enqueue(ScheduledAudioFrame frame)
    {
        while (_queue.Count >= _maxBufferedFrames)
        {
            if (_queue.TryDequeue(out _))
                Interlocked.Increment(ref _overflows);
            else
                break;
        }
        _queue.Enqueue(frame);
    }

    /// <summary>
    /// Pops the next frame whose TargetPlayoutUs is due at currentDeviceMonotonicUs (within a 2ms tolerance).
    /// Returns null if waiting for scheduled playout time or on underrun.
    /// </summary>
    public ScheduledAudioFrame? TryPopDue(long currentDeviceMonotonicUs, out bool wasUnderrun)
    {
        wasUnderrun = false;
        if (!_queue.TryPeek(out var head))
        {
            if (Interlocked.Read(ref _playedFrames) > 0)
            {
                Interlocked.Increment(ref _underruns);
                wasUnderrun = true;
            }
            return null;
        }

        // Not yet time to play this frame — wait cleanly without underrun.
        if (head.TargetPlayoutUs > currentDeviceMonotonicUs + 2_000)
            return null;

        if (_queue.TryDequeue(out var popped))
        {
            Interlocked.Increment(ref _playedFrames);
            return popped;
        }
        return null;
    }

    public void Clear()
    {
        while (_queue.TryDequeue(out _)) { }
    }
}

/// <summary>
/// Tracks end-to-end playback latency (transport + jitter + receiver buffer + hardware output latency)
/// for a single device participating in Adaptive Audio Sync.
/// </summary>
public sealed class DevicePlaybackLatencyTracker
{
    public string DeviceId { get; }
    public string DisplayName { get; set; }
    public string Route { get; set; }
    public bool SupportsSyncProtocol { get; set; }
    public bool IsPcLocalOutput { get; }
    public bool DelayCapable { get; set; }
    public AudioClockEstimator Clock { get; } = new();
    public AudioPlayoutScheduler Scheduler { get; } = new();

    public double HardwareOutputLatencyMs { get; set; }
    public double ReceiverBufferLatencyMs { get; set; }
    public double ManualCalibrationMs { get; set; }
    public double AppliedAdditionalDelayMs { get; set; }
    public long ReportedUnderruns { get; set; }
    public long ReportedOverflows { get; set; }
    public double ReportedBufferedMs { get; set; }
    public int Generation { get; set; }

    public DevicePlaybackLatencyTracker(
        string deviceId,
        string displayName,
        string route,
        bool supportsSyncProtocol,
        bool isPcLocalOutput,
        bool delayCapable)
    {
        DeviceId = deviceId;
        DisplayName = displayName;
        Route = route;
        SupportsSyncProtocol = supportsSyncProtocol;
        IsPcLocalOutput = isPcLocalOutput;
        DelayCapable = delayCapable;
    }

    /// <summary>
    /// Complete estimated output path latency: one-way transport + receiver PCM prime/buffer + hardware output latency.
    /// </summary>
    public double EstimatedEndToEndLatencyMs
    {
        get
        {
            double oneWayTransportMs = IsPcLocalOutput ? 0.0 : (Clock.SmoothedRttMs * 0.5);
            return Math.Max(0.0, oneWayTransportMs + ReceiverBufferLatencyMs + HardwareOutputLatencyMs);
        }
    }

    public double EffectiveLatencyWithCalibrationMs =>
        Math.Max(0.0, EstimatedEndToEndLatencyMs + ManualCalibrationMs);
}

/// <summary>
/// Multi-device Adaptive Audio Sync coordinator.
/// One audio capture pipeline fans out to N independent per-device schedulers (1 PC + 1, 2, 3+ iPhones).
/// The slowest active delay-capable output defines the common playback deadline (clamped to [60, 800] ms).
/// When disabled (default), returns immediately to ordinary low-latency operation with zero extra buffers.
/// </summary>
public sealed class AudioSyncCoordinator
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DevicePlaybackLatencyTracker> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _wallClock;
    private AudioSyncConfig _config;
    private double _targetGroupLatencyMs;
    private long _streamId = 1;
    private long _sequence;

    public AudioSyncCoordinator(AudioSyncConfig? initialConfig = null, Func<DateTimeOffset>? wallClock = null)
    {
        _config = initialConfig ?? new AudioSyncConfig();
        _wallClock = wallClock ?? (() => DateTimeOffset.UtcNow);
    }

    public AudioSyncConfig Config { get { lock (_gate) return _config; } }
    public bool IsEnabled { get { lock (_gate) return _config.Enabled; } }
    public double TargetGroupLatencyMs { get { lock (_gate) return _targetGroupLatencyMs; } }

    public AudioSyncSnapshot SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_config.Enabled == enabled)
                return BuildSnapshotLocked();

            _config = _config with { Enabled = enabled };
            if (!enabled)
            {
                _targetGroupLatencyMs = 0;
                foreach (var d in _devices.Values)
                {
                    d.AppliedAdditionalDelayMs = 0;
                    d.Scheduler.Clear();
                }
            }
            else
            {
                _streamId++;
                _sequence = 0;
                RecalculateGroupTargetLocked(forceUpdate: true);
            }
            return BuildSnapshotLocked();
        }
    }

    public AudioSyncSnapshot UpdateConfig(AudioSyncConfig updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        lock (_gate)
        {
            _config = updated;
            foreach (var d in _devices.Values)
            {
                d.ManualCalibrationMs = _config.GetCalibrationOffsetMs(d.DeviceId, d.Route);
                if (d.IsPcLocalOutput)
                    d.DelayCapable = _config.PcDelayCapable;
            }
            if (!_config.Enabled)
            {
                _targetGroupLatencyMs = 0;
                foreach (var d in _devices.Values)
                {
                    d.AppliedAdditionalDelayMs = 0;
                    d.Scheduler.Clear();
                }
            }
            else
            {
                RecalculateGroupTargetLocked(forceUpdate: true);
            }
            return BuildSnapshotLocked();
        }
    }

    public AudioSyncSnapshot SetManualCalibration(string deviceId, string route, double offsetMs)
    {
        double clamped = Math.Clamp(double.IsFinite(offsetMs) ? offsetMs : 0.0,
            AudioSyncConfig.MinCalibrationOffsetMs,
            AudioSyncConfig.MaxCalibrationOffsetMs);
        lock (_gate)
        {
            var nextMap = new Dictionary<string, double>(_config.CalibrationOffsetsMs, StringComparer.OrdinalIgnoreCase)
            {
                [AudioSyncConfig.CalibrationKey(deviceId, route)] = clamped
            };
            _config = _config with { CalibrationOffsetsMs = nextMap };
            if (_devices.TryGetValue(deviceId, out var d))
                d.ManualCalibrationMs = clamped;
            if (_config.Enabled)
                RecalculateGroupTargetLocked(forceUpdate: true);
            return BuildSnapshotLocked();
        }
    }

    public void RegisterOrUpdateDevice(
        string deviceId,
        string displayName,
        string route,
        bool supportsSyncProtocol,
        bool isPcLocalOutput,
        double hardwareOutputLatencyMs,
        double receiverBufferLatencyMs,
        int generation = 1)
    {
        lock (_gate)
        {
            bool delayCapable = isPcLocalOutput ? _config.PcDelayCapable : supportsSyncProtocol;
            if (!_devices.TryGetValue(deviceId, out var tracker))
            {
                tracker = new DevicePlaybackLatencyTracker(deviceId, displayName, route, supportsSyncProtocol, isPcLocalOutput, delayCapable);
                _devices[deviceId] = tracker;
            }
            else
            {
                tracker.DisplayName = displayName;
                tracker.Route = route;
                tracker.SupportsSyncProtocol = supportsSyncProtocol;
                tracker.DelayCapable = delayCapable;
            }

            if (tracker.Generation != generation)
            {
                tracker.Generation = generation;
                tracker.Clock.Reset(generation);
                tracker.Scheduler.Clear();
            }

            tracker.HardwareOutputLatencyMs = Math.Max(0.0, hardwareOutputLatencyMs);
            tracker.ReceiverBufferLatencyMs = Math.Max(0.0, receiverBufferLatencyMs);
            tracker.ManualCalibrationMs = _config.GetCalibrationOffsetMs(deviceId, route);

            if (_config.Enabled)
                RecalculateGroupTargetLocked(forceUpdate: false);
        }
    }

    public void RemoveDevice(string deviceId)
    {
        lock (_gate)
        {
            if (_devices.Remove(deviceId, out var removed))
            {
                removed.Scheduler.Clear();
                if (_config.Enabled)
                    RecalculateGroupTargetLocked(forceUpdate: false);
            }
        }
    }

    public void IngestClockSample(string deviceId, AudioClockSample sample)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out var d)) return;
            d.Clock.IngestSample(sample);
            if (_config.Enabled)
                RecalculateGroupTargetLocked(forceUpdate: false);
        }
    }

    public void UpdateReceiverPlayoutTelemetry(
        string deviceId,
        double hardwareOutputLatencyMs,
        double bufferedMs,
        long underruns,
        long overflows,
        string? updatedRoute = null)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out var d)) return;
            if (!string.IsNullOrWhiteSpace(updatedRoute) && !string.Equals(d.Route, updatedRoute, StringComparison.OrdinalIgnoreCase))
            {
                d.Route = updatedRoute;
                d.ManualCalibrationMs = _config.GetCalibrationOffsetMs(d.DeviceId, d.Route);
            }
            d.HardwareOutputLatencyMs = Math.Max(0.0, hardwareOutputLatencyMs);
            d.ReportedBufferedMs = Math.Max(0.0, bufferedMs);
            d.ReportedUnderruns = underruns;
            d.ReportedOverflows = overflows;
            if (_config.Enabled)
                RecalculateGroupTargetLocked(forceUpdate: false);
        }
    }

    /// <summary>
    /// Fans out one captured PCM frame to every active delay-capable receiver with its exact target playout timestamp.
    /// Zero duplicate WASAPI capture; independent bounded per-device queues.
    /// </summary>
    public int FanOutFrame(long sourceCaptureHostUs, ReadOnlySpan<byte> pcmBytes)
    {
        byte[] sharedPayload = pcmBytes.ToArray();
        int delivered = 0;
        lock (_gate)
        {
            if (!_config.Enabled) return 0;
            long seq = Interlocked.Increment(ref _sequence);
            long groupDeadlineHostUs = sourceCaptureHostUs + (long)Math.Round(_targetGroupLatencyMs * 1000.0);

            foreach (var d in _devices.Values)
            {
                if (!d.DelayCapable || !d.SupportsSyncProtocol) continue;
                double effective = d.EffectiveLatencyWithCalibrationMs;
                if (effective > _config.MaxTargetLatencyMs) continue;

                // Target playout timestamp in the device's monotonic clock domain, compensating for
                // its hardware + manual calibration so acoustic presentation aligns with groupDeadlineHostUs.
                long deviceDeadlineUs = d.IsPcLocalOutput
                    ? groupDeadlineHostUs - (long)Math.Round((d.HardwareOutputLatencyMs + d.ManualCalibrationMs) * 1000.0)
                    : d.Clock.HostUsToDeviceUs(groupDeadlineHostUs) - (long)Math.Round((d.HardwareOutputLatencyMs + d.ManualCalibrationMs) * 1000.0);

                d.Scheduler.Enqueue(new ScheduledAudioFrame(
                    _streamId,
                    seq,
                    sourceCaptureHostUs,
                    deviceDeadlineUs,
                    d.Generation,
                    sharedPayload));
                delivered++;
            }
        }
        return delivered;
    }

    public AudioPlayoutScheduler? GetScheduler(string deviceId)
    {
        lock (_gate) return _devices.TryGetValue(deviceId, out var d) ? d.Scheduler : null;
    }

    public AudioSyncSnapshot GetSnapshot()
    {
        lock (_gate) return BuildSnapshotLocked();
    }

    private void RecalculateGroupTargetLocked(bool forceUpdate)
    {
        double slowestEligibleMs = 0.0;
        int eligibleCount = 0;

        foreach (var d in _devices.Values)
        {
            if (!d.SupportsSyncProtocol || !d.DelayCapable) continue;
            double jitterHeadroom = d.Clock.JitterMs * _config.JitterHeadroomMultiplier;
            double requiredMs = d.EffectiveLatencyWithCalibrationMs + jitterHeadroom;
            if (requiredMs > _config.MaxTargetLatencyMs) continue; // Exceeds max bound -> excluded/degraded, never unbounded!
            if (requiredMs > slowestEligibleMs)
                slowestEligibleMs = requiredMs;
            eligibleCount++;
        }

        if (eligibleCount == 0)
        {
            _targetGroupLatencyMs = 0;
            foreach (var d in _devices.Values) d.AppliedAdditionalDelayMs = 0;
            return;
        }

        if (eligibleCount == 1)
        {
            foreach (var d in _devices.Values)
            {
                if (!d.SupportsSyncProtocol || !d.DelayCapable)
                {
                    d.AppliedAdditionalDelayMs = 0;
                    continue;
                }
                double trimMs = Math.Clamp(d.ManualCalibrationMs, 0.0, _config.MaxTargetLatencyMs);
                d.AppliedAdditionalDelayMs = d.EstimatedEndToEndLatencyMs > _config.MaxTargetLatencyMs
                    ? 0.0
                    : Math.Round(trimMs, 1);
                _targetGroupLatencyMs = Math.Round(
                    Math.Clamp(d.EstimatedEndToEndLatencyMs + d.AppliedAdditionalDelayMs,
                        _config.MinTargetLatencyMs, _config.MaxTargetLatencyMs), 1);
            }
            return;
        }

        double candidate = Math.Clamp(slowestEligibleMs, _config.MinTargetLatencyMs, _config.MaxTargetLatencyMs);
        // Always raise immediately when slowest output increases; apply hysteresis when lowering to prevent thrashing.
        if (forceUpdate || _targetGroupLatencyMs <= 0 || candidate > _targetGroupLatencyMs || (_targetGroupLatencyMs - candidate) >= _config.HysteresisMs)
        {
            _targetGroupLatencyMs = Math.Round(candidate, 1);
        }

        foreach (var d in _devices.Values)
        {
            if (!d.SupportsSyncProtocol || !d.DelayCapable)
            {
                d.AppliedAdditionalDelayMs = 0;
                continue;
            }
            double eff = d.EffectiveLatencyWithCalibrationMs;
            d.AppliedAdditionalDelayMs = eff > _config.MaxTargetLatencyMs
                ? 0
                : Math.Round(Math.Max(0.0, _targetGroupLatencyMs - eff), 1);
        }
    }

    private AudioSyncSnapshot BuildSnapshotLocked()
    {
        if (!_config.Enabled)
        {
            var idleList = _devices.Values.Select(d => new SyncDeviceTelemetry(
                d.DeviceId, d.DisplayName, d.Route, d.SupportsSyncProtocol, d.IsPcLocalOutput, d.DelayCapable,
                Math.Round(d.EstimatedEndToEndLatencyMs, 1), 0, d.ManualCalibrationMs,
                Math.Round(d.Clock.OffsetMs, 2), Math.Round(d.Clock.DriftPpm, 1), Math.Round(d.Clock.JitterMs, 1),
                Math.Round(d.ReportedBufferedMs, 1), d.ReportedUnderruns + d.Scheduler.Underruns, d.ReportedOverflows + d.Scheduler.Overflows,
                SyncDeviceStatus.Disconnected, "Adaptive Audio Sync is off (low-latency mode)")).ToArray();
            return new AudioSyncSnapshot(false, SyncGroupStatus.Disabled, "Disabled — ordinary low-latency audio active",
                0, _config.PcDelayCapable, idleList.Length, 0, idleList, _wallClock());
        }

        var list = new List<SyncDeviceTelemetry>(_devices.Count);
        bool anyPcUnavailable = false;
        bool anyDegraded = false;
        bool anyLegacy = false;
        bool anyCalibrating = false;
        int syncedCount = 0;

        foreach (var d in _devices.Values)
        {
            double est = Math.Round(d.EstimatedEndToEndLatencyMs, 1);
            double eff = d.EffectiveLatencyWithCalibrationMs;
            SyncDeviceStatus devStatus;
            string detail;

            if (d.IsPcLocalOutput && !d.DelayCapable)
            {
                devStatus = SyncDeviceStatus.PcDelayUnavailable;
                detail = "PC speakers cannot be delayed over WASAPI loopback (partial sync active for iPhones)";
                anyPcUnavailable = true;
            }
            else if (!d.SupportsSyncProtocol)
            {
                devStatus = SyncDeviceStatus.UnsupportedLegacy;
                detail = "Receiver does not support sync timing protocol";
                anyLegacy = true;
            }
            else if (eff + d.Clock.JitterMs * _config.JitterHeadroomMultiplier > _config.MaxTargetLatencyMs)
            {
                devStatus = SyncDeviceStatus.ExceedsMaxBound;
                detail = $"Latency ({est:0} ms) exceeds maximum sync bound ({_config.MaxTargetLatencyMs} ms)";
                anyDegraded = true;
            }
            else if (!d.IsPcLocalOutput && !d.Clock.IsCalibrated)
            {
                devStatus = SyncDeviceStatus.Calibrating;
                detail = "Calibrating monotonic clock offset…";
                anyCalibrating = true;
            }
            else if (d.Clock.JitterMs > 45.0)
            {
                devStatus = SyncDeviceStatus.Degraded;
                detail = $"High jitter ({d.Clock.JitterMs:0.0} ms); compensation +{d.AppliedAdditionalDelayMs:0} ms";
                anyDegraded = true;
                syncedCount++;
            }
            else
            {
                devStatus = SyncDeviceStatus.Synchronized;
                detail = $"+{d.AppliedAdditionalDelayMs:0} ms delay (target {_targetGroupLatencyMs:0} ms)";
                syncedCount++;
            }

            list.Add(new SyncDeviceTelemetry(
                d.DeviceId, d.DisplayName, d.Route, d.SupportsSyncProtocol, d.IsPcLocalOutput, d.DelayCapable,
                est, d.AppliedAdditionalDelayMs, d.ManualCalibrationMs,
                Math.Round(d.Clock.OffsetMs, 2), Math.Round(d.Clock.DriftPpm, 1), Math.Round(d.Clock.JitterMs, 1),
                Math.Round(d.ReportedBufferedMs, 1), d.ReportedUnderruns + d.Scheduler.Underruns, d.ReportedOverflows + d.Scheduler.Overflows,
                devStatus, detail));
        }

        SyncGroupStatus groupStatus;
        string summary;
        if (list.Count == 0)
        {
            groupStatus = SyncGroupStatus.Calibrating;
            summary = "Waiting for active audio outputs";
        }
        else if (syncedCount == 0 && anyLegacy)
        {
            groupStatus = SyncGroupStatus.UnsupportedOutput;
            summary = "Connected receiver does not support Adaptive Audio Sync";
        }
        else if (anyCalibrating && syncedCount == 0)
        {
            groupStatus = SyncGroupStatus.Calibrating;
            summary = "Calibrating device clocks and output latencies…";
        }
        else if (anyPcUnavailable && syncedCount > 0)
        {
            groupStatus = SyncGroupStatus.PartiallySynchronized;
            summary = $"Partially synchronized ({syncedCount} iPhone(s) aligned at {_targetGroupLatencyMs:0} ms; PC speakers not delayable over WASAPI loopback)";
        }
        else if (anyDegraded)
        {
            groupStatus = SyncGroupStatus.DeviceDegraded;
            summary = $"Degraded — {syncedCount}/{list.Count} outputs synchronized at {_targetGroupLatencyMs:0} ms";
        }
        else if (anyLegacy && syncedCount > 0)
        {
            groupStatus = SyncGroupStatus.PartiallySynchronized;
            summary = $"Partially synchronized ({syncedCount}/{list.Count} outputs at {_targetGroupLatencyMs:0} ms)";
        }
        else
        {
            groupStatus = SyncGroupStatus.Synchronized;
            summary = $"Synchronized ({syncedCount} outputs aligned at {_targetGroupLatencyMs:0} ms)";
        }

        return new AudioSyncSnapshot(
            true, groupStatus, summary, _targetGroupLatencyMs, _config.PcDelayCapable,
            list.Count, syncedCount, list, _wallClock());
    }
}
