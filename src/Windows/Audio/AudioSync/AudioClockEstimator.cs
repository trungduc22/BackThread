namespace BackThread.Audio;

/// <summary>
/// Monotonic NTP-style 4-timestamp clock offset, drift (ppm), RTT, and jitter estimator.
/// Rejects isolated network spikes so one abnormal packet never destabilizes the group target.
/// </summary>
public sealed class AudioClockEstimator
{
    private readonly double[] _rttWindow = new double[9];
    private int _rttCount;
    private int _rttCursor;

    private int _generation = -1;
    private bool _hasOffset;
    private double _offsetUs;
    private double _lastOffsetUs;
    private long _lastHostTimeUs;
    private double _driftPpm;
    private double _smoothedRttMs;
    private double _jitterMs;
    private long _sampleCount;

    public int ClockGeneration => _generation;
    public bool IsCalibrated => _sampleCount >= 2;
    public double OffsetUs => _offsetUs;
    public double OffsetMs => _offsetUs / 1000.0;
    public double DriftPpm => _driftPpm;
    public double SmoothedRttMs => _smoothedRttMs;
    public double JitterMs => _jitterMs;
    public long SampleCount => _sampleCount;

    public void Reset(int newGeneration)
    {
        _generation = newGeneration;
        _hasOffset = false;
        _offsetUs = 0;
        _lastOffsetUs = 0;
        _lastHostTimeUs = 0;
        _driftPpm = 0;
        _smoothedRttMs = 0;
        _jitterMs = 0;
        _sampleCount = 0;
        _rttCount = 0;
        _rttCursor = 0;
    }

    public bool IngestSample(AudioClockSample sample)
    {
        if (sample.ClockGeneration != _generation)
            Reset(sample.ClockGeneration);

        long rttUs = (sample.T4HostRecvUs - sample.T1HostSendUs) - (sample.T3DeviceSendUs - sample.T2DeviceRecvUs);
        if (rttUs < 0 || rttUs > 2_000_000) // Reject impossible negative or >2s corrupted samples.
            return false;

        double rttMs = rttUs / 1000.0;
        double offsetUs = ((sample.T2DeviceRecvUs - sample.T1HostSendUs) + (sample.T3DeviceSendUs - sample.T4HostRecvUs)) / 2.0;

        // Track sliding median RTT for outlier spike rejection.
        double medianBefore = _rttCount >= 3 ? MedianRtt() : rttMs;
        _rttWindow[_rttCursor] = rttMs;
        _rttCursor = (_rttCursor + 1) % _rttWindow.Length;
        if (_rttCount < _rttWindow.Length) _rttCount++;

        bool isSpike = _sampleCount >= 3 && rttMs > Math.Max(medianBefore * 2.5, medianBefore + 35.0);
        if (_sampleCount == 0)
        {
            _smoothedRttMs = rttMs;
            _jitterMs = 0;
        }
        else
        {
            double diff = Math.Abs(rttMs - _smoothedRttMs);
            _jitterMs = _jitterMs * 0.85 + diff * 0.15;
            if (!isSpike)
                _smoothedRttMs = _smoothedRttMs * 0.80 + rttMs * 0.20;
        }

        if (!isSpike || !_hasOffset)
        {
            if (!_hasOffset)
            {
                _offsetUs = offsetUs;
                _lastOffsetUs = offsetUs;
                _lastHostTimeUs = sample.T4HostRecvUs;
                _hasOffset = true;
            }
            else
            {
                long dtUs = sample.T4HostRecvUs - _lastHostTimeUs;
                if (dtUs >= 200_000) // >= 200ms elapsed for stable drift estimate
                {
                    double instDriftPpm = ((offsetUs - _lastOffsetUs) / dtUs) * 1_000_000.0;
                    instDriftPpm = Math.Clamp(instDriftPpm, -500.0, 500.0);
                    _driftPpm = _driftPpm * 0.85 + instDriftPpm * 0.15;
                    _lastOffsetUs = offsetUs;
                    _lastHostTimeUs = sample.T4HostRecvUs;
                }
                _offsetUs = _offsetUs * 0.82 + offsetUs * 0.18;
            }
        }

        _sampleCount++;
        return !isSpike;
    }

    public long HostUsToDeviceUs(long hostMonotonicUs) =>
        hostMonotonicUs + (long)Math.Round(_offsetUs);

    private double MedianRtt()
    {
        Span<double> tmp = stackalloc double[_rttCount];
        for (int i = 0; i < _rttCount; i++) tmp[i] = _rttWindow[i];
        tmp.Sort();
        return tmp[_rttCount / 2];
    }
}
