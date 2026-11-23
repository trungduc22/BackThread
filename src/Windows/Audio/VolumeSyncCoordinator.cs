namespace BackThread.Audio;

public enum VolumeUpdateOrigin
{
    Startup = 0,
    Windows = 1,
    Phone = 2,
    Reconcile = 3
}

public sealed record VolumeSyncDecision(
    bool Accepted,
    bool ShouldPropagateToPeer,
    long Revision,
    float VolumeScalar,
    bool Muted,
    VolumeUpdateOrigin Origin,
    string Reason);

/// <summary>
/// Source-aware, revision-tracked coordinator for bidirectional PC &lt;-&gt; iPhone volume synchronization.
/// Prevents feedback loops, deduplicates identical values, bounds burst frequency, and reconciles
/// cleanly on reconnect without startup volume jumps.
/// </summary>
public sealed class VolumeSyncCoordinator
{
    private const float Epsilon = 0.005f;
    private readonly object _gate = new();
    private readonly TimeSpan _echoWindow;
    private readonly TimeSpan _minPropagateInterval;
    private readonly Func<DateTimeOffset> _clock;

    private long _revision;
    private float _volumeScalar = 1.0f;
    private bool _muted;
    private VolumeUpdateOrigin _lastOrigin = VolumeUpdateOrigin.Startup;
    private DateTimeOffset _lastChangeUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPropagateUtc = DateTimeOffset.MinValue;
    private bool _initialized;

    public VolumeSyncCoordinator(
        TimeSpan? echoWindow = null,
        TimeSpan? minPropagateInterval = null,
        Func<DateTimeOffset>? clock = null)
    {
        _echoWindow = echoWindow ?? TimeSpan.FromMilliseconds(250);
        _minPropagateInterval = minPropagateInterval ?? TimeSpan.FromMilliseconds(40);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public long Revision { get { lock (_gate) return _revision; } }
    public float VolumeScalar { get { lock (_gate) return _volumeScalar; } }
    public bool Muted { get { lock (_gate) return _muted; } }

    /// <summary>
    /// Seeds initial startup state without triggering a volume jump on either endpoint.
    /// </summary>
    public void SeedStartup(float volumeScalar, bool muted)
    {
        lock (_gate)
        {
            _volumeScalar = Clamp(volumeScalar);
            _muted = muted;
            _lastOrigin = VolumeUpdateOrigin.Startup;
            _lastChangeUtc = _clock();
            _initialized = true;
        }
    }

    /// <summary>
    /// Evaluates a local or remote volume/mute update and decides whether it should be applied and propagated.
    /// </summary>
    public VolumeSyncDecision ProcessUpdate(
        VolumeUpdateOrigin origin,
        float volumeScalar,
        bool muted,
        long? incomingRevision = null)
    {
        float clamped = Clamp(volumeScalar);
        var now = _clock();

        lock (_gate)
        {
            if (!_initialized)
            {
                _volumeScalar = clamped;
                _muted = muted;
                _lastOrigin = origin;
                _lastChangeUtc = now;
                _initialized = true;
            }

            // Reject stale out-of-order peer revisions.
            if (incomingRevision.HasValue && incomingRevision.Value > 0 && incomingRevision.Value < _revision)
            {
                return new VolumeSyncDecision(false, false, _revision, _volumeScalar, _muted, origin, "stale-revision");
            }

            bool sameLevel = Math.Abs(clamped - _volumeScalar) < Epsilon;
            bool sameMute = muted == _muted;
            if (sameLevel && sameMute && origin != VolumeUpdateOrigin.Reconcile)
            {
                return new VolumeSyncDecision(false, false, _revision, _volumeScalar, _muted, origin, "deduplicated");
            }

            // Echo suppression: ignore a bounce-back from the opposite peer within the echo window
            // if the level is within 2% of what we just pushed.
            bool oppositePeer = (_lastOrigin == VolumeUpdateOrigin.Windows && origin == VolumeUpdateOrigin.Phone)
                             || (_lastOrigin == VolumeUpdateOrigin.Phone && origin == VolumeUpdateOrigin.Windows);
            if (oppositePeer && (now - _lastChangeUtc) < _echoWindow && Math.Abs(clamped - _volumeScalar) < 0.02f && sameMute)
            {
                return new VolumeSyncDecision(false, false, _revision, _volumeScalar, _muted, origin, "echo-suppressed");
            }

            bool muteChanged = !sameMute;
            bool throttled = !muteChanged && origin != VolumeUpdateOrigin.Reconcile && (now - _lastPropagateUtc) < _minPropagateInterval;

            _revision = incomingRevision.HasValue && incomingRevision.Value > _revision
                ? incomingRevision.Value
                : _revision + 1;
            _volumeScalar = clamped;
            _muted = muted;
            _lastOrigin = origin;
            _lastChangeUtc = now;

            bool propagate = !throttled && origin != VolumeUpdateOrigin.Startup;
            if (propagate)
                _lastPropagateUtc = now;

            return new VolumeSyncDecision(true, propagate, _revision, _volumeScalar, _muted, origin,
                throttled ? "accepted-throttled" : "accepted");
        }
    }

    public VolumeSyncDecision CreateReconcileSnapshot()
    {
        lock (_gate)
        {
            _revision++;
            _lastOrigin = VolumeUpdateOrigin.Reconcile;
            _lastChangeUtc = _clock();
            _lastPropagateUtc = _lastChangeUtc;
            return new VolumeSyncDecision(true, true, _revision, _volumeScalar, _muted, VolumeUpdateOrigin.Reconcile, "reconcile");
        }
    }

    private static float Clamp(float v) => Math.Clamp(float.IsFinite(v) ? v : 1.0f, 0f, 1f);
}
