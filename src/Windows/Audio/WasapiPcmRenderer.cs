using System.Runtime.InteropServices;

namespace BackThread.Audio;

/// <summary>
/// WASAPI 48 kHz stereo PCM16 receiver/renderer for a Windows PC acting as a secondary surround speaker
/// (or local PC speaker when playing audio sourced from another desktop peer).
/// </summary>
public sealed unsafe class WasapiPcmRenderer : IDisposable
{
    private const uint ConvertPcm = 0x88000000;
    private const uint EventCallbackFlag = 0x00040000;

    private readonly PcmRing ring = new(PcmRing.BytesPer10Ms * 100); // up to 1000 ms capacity
    private readonly SpatialAudioProcessor dsp = new();
    private readonly object dspGate = new();
    private readonly object tingGate = new();

    private CancellationTokenSource? runCts;
    private Task? renderTask;
    private readonly AutoResetEvent audioWake = new(false);
    private long lastAudioPacketTickMs;
    private bool primed;
    private int basePrimeMs = 50;
    private int additionalDelayMs;
    private bool syncEnabled;
    private double hardwareLatencyMs = 24.0;
    private byte[] scratchBytes = new byte[PcmRing.BytesPer10Ms * 8];

    private short[] tingSamples = [];
    private int tingIndex;

    public bool IsRunning => renderTask is { IsCompleted: false };
    public double HardwareOutputLatencyMs => Volatile.Read(ref hardwareLatencyMs);
    public double BufferedMs => ring.Count / (double)PcmRing.BytesPer10Ms * 10.0;
    public long DroppedBytes => ring.DroppedBytes;
    public long SilenceBytes => ring.SilenceBytes;

    public void ConfigureStream(int primeMs, int ringCapacityMs)
    {
        lock (dspGate)
        {
            basePrimeMs = Math.Clamp(primeMs, 10, 250);
            primed = false;
            _ = ringCapacityMs;
        }
        ring.Clear();
    }

    public void SetSpatialRole(SpatialSpeakerRole role)
    {
        lock (dspGate) dsp.SetRole(role);
    }

    public void SetGain(float gain, bool muted)
    {
        lock (dspGate) dsp.SetGain(gain, muted);
    }

    public void SetSyncAdditionalDelayMs(int delayMs, bool enabled)
    {
        lock (dspGate)
        {
            syncEnabled = enabled;
            additionalDelayMs = enabled ? Math.Clamp(delayMs, 0, 800) : 0;
        }
    }

    public void EnqueuePcm(ReadOnlySpan<byte> pcmBytes)
    {
        if (pcmBytes.Length < 4 || pcmBytes.Length % 4 != 0)
            return;
        ring.Write(pcmBytes);
        Volatile.Write(ref lastAudioPacketTickMs, Environment.TickCount64);
        audioWake.Set();
    }

    public void PlayTing(int freqHz = 659, int durationMs = 350)
    {
        short[] samples = SpatialAudioProcessor.GenerateTing(freqHz, durationMs);
        lock (tingGate)
        {
            tingSamples = samples;
            tingIndex = 0;
        }
        Volatile.Write(ref lastAudioPacketTickMs, Environment.TickCount64);
        audioWake.Set();
    }

    public void Flush()
    {
        lock (dspGate)
        {
            primed = false;
            dsp.Reset();
        }
        ring.Clear();
    }

    public void Start()
    {
        if (renderTask is { IsCompleted: false })
            return;
        if (!OperatingSystem.IsWindows())
            return;

        runCts = new CancellationTokenSource();
        var ct = runCts.Token;
        renderTask = Task.Factory.StartNew(() => RunWasapiLoop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Stop()
    {
        var cts = runCts;
        runCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { renderTask?.Wait(1500); } catch { }
            cts.Dispose();
        }
        renderTask = null;
        Flush();
    }

    /// <summary>
    /// Renders queued stereo PCM16 frames applying prime/delay alignment, SpatialAudioProcessor, and Ting test chime.
    /// Exposed internally for pure unit testing without WASAPI hardware.
    /// </summary>
    internal void RenderMixedFrames(Span<short> output)
    {
        if (output.Length < 2)
            return;

        int frames = output.Length / 2;
        int neededBytes = frames * 4;
        if (scratchBytes.Length < neededBytes)
            scratchBytes = new byte[neededBytes];

        Span<byte> workBytes = scratchBytes.AsSpan(0, neededBytes);
        bool hasAudio = false;

        lock (dspGate)
        {
            int targetPrimeMs = Math.Clamp(basePrimeMs + (syncEnabled ? additionalDelayMs : 0), 20, 820);
            int targetPrimeBytes = targetPrimeMs * 48 * 4;
            int maxAllowedBuffered = targetPrimeBytes + PcmRing.BytesPer10Ms * 8;

            // Trim excess drift if producer got significantly ahead of the target delay window.
            int buffered = ring.Count;
            if (buffered > maxAllowedBuffered)
            {
                int excess = (buffered - (targetPrimeBytes + PcmRing.BytesPer10Ms * 2)) & ~3;
                while (excess > 0)
                {
                    int step = Math.Min(excess, scratchBytes.Length);
                    ring.Read(scratchBytes.AsSpan(0, step), zeroFill: false);
                    excess -= step;
                }
            }

            if (!primed && ring.Count >= targetPrimeBytes)
                primed = true;

            if (primed && ring.Count >= neededBytes)
            {
                ring.Read(workBytes, zeroFill: true);
                hasAudio = true;
            }
            else if (primed && ring.Count < neededBytes)
            {
                primed = false;
            }

            if (hasAudio)
            {
                var pcmShorts = MemoryMarshal.Cast<byte, short>(workBytes);
                dsp.Apply(pcmShorts);
                pcmShorts.CopyTo(output);
            }
            else
            {
                output.Clear();
            }
        }

        lock (tingGate)
        {
            if (tingIndex < tingSamples.Length)
            {
                int copyCount = Math.Min(output.Length, tingSamples.Length - tingIndex);
                for (int i = 0; i < copyCount; i++)
                {
                    int mixed = output[i] + tingSamples[tingIndex + i];
                    output[i] = (short)Math.Clamp(mixed, short.MinValue, short.MaxValue);
                }
                tingIndex += copyCount;
                if (tingIndex >= tingSamples.Length)
                {
                    tingSamples = [];
                    tingIndex = 0;
                }
            }
        }
    }

    private void RunWasapiLoop(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var apartment = new ComApartment();
        using var retry = new AutoResetEvent(false);
        using var devices = new MMDeviceEnumerator();
        var callback = new DeviceChangeCallback(retry.Set);
        using var subscription = devices.NotifyRenderChange(callback);
        WaitHandle[] standby = [ct.WaitHandle, retry];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                RenderOnDevice(device, retry, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is COMException or IOException || ex.HResult == unchecked((int)0x80070490))
            {
                _ = ex;
                WaitHandle.WaitAny(standby, TimeSpan.FromSeconds(2));
            }
        }
    }

    private void RenderOnDevice(MMDevice device, AutoResetEvent changed, CancellationToken ct)
    {
        using var signal = new AutoResetEvent(false);
        using var client = device.Activate<IAudioClient>();
        var format = WasapiCapture.PcmFormat;
        ComMethods.Check(client.Value.Initialize(0, ConvertPcm | EventCallbackFlag, 0, 0, (nint)(&format), 0));
        ComMethods.Check(client.Value.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle()));
        ComMethods.Check(client.Value.GetBufferSize(out uint capacity));
        if (client.Value.GetStreamLatency(out long latency100Ns) == 0 && latency100Ns > 0)
            Volatile.Write(ref hardwareLatencyMs, Math.Clamp(latency100Ns / 10_000.0, 5.0, 120.0));

        using var render = ComMethods.Service<IAudioRenderClient>(client.Value);

        void Fill(uint frames)
        {
            if (frames == 0) return;
            ComMethods.Check(render.Value.GetBuffer(frames, out nint address));
            try
            {
                Span<short> pcm = new((void*)address, checked((int)frames * 2));
                RenderMixedFrames(pcm);
            }
            finally
            {
                ComMethods.Check(render.Value.ReleaseBuffer(frames, 0));
            }
        }

        Fill(capacity);
        ComMethods.Check(client.Value.Start());
        bool clientRunning = true;
        WaitHandle[] activeHandles = [ct.WaitHandle, changed, signal];
        WaitHandle[] idleHandles = [ct.WaitHandle, changed, audioWake];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool hasPendingAudio = ring.Count >= 4;
                if (!hasPendingAudio)
                {
                    lock (tingGate)
                        hasPendingAudio = tingIndex < tingSamples.Length;
                }
                long silenceMs = Environment.TickCount64 - Volatile.Read(ref lastAudioPacketTickMs);
                if (!hasPendingAudio && silenceMs > 500 && clientRunning)
                {
                    _ = client.Value.Stop();
                    clientRunning = false;
                }

                if (!clientRunning)
                {
                    int woke = WaitHandle.WaitAny(idleHandles);
                    if (woke == 0 || woke == 1)
                        break;
                    if (!clientRunning)
                    {
                        Fill(capacity);
                        ComMethods.Check(client.Value.Start());
                        clientRunning = true;
                    }
                    continue;
                }

                if (WaitHandle.WaitAny(activeHandles) != 2)
                    break;
                ComMethods.Check(client.Value.GetCurrentPadding(out uint used));
                if (capacity > used)
                    Fill(capacity - used);
            }
        }
        finally
        {
            if (clientRunning)
                _ = client.Value.Stop();
        }
    }

    public void Dispose()
    {
        Stop();
        audioWake.Dispose();
    }
}
