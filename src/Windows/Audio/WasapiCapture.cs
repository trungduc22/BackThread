using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace BackThread.Audio;

internal delegate void PcmCaptureHandler(ReadOnlySpan<byte> pcm);
public delegate void PcmProcessor(Span<short> interleavedPcm);

internal static unsafe partial class WasapiCapture
{
    private const uint ConvertPcm = 0x88000000;
    private const uint LoopbackEvents = 0x00060000;
    private const uint Silent = 2;
    internal const int SampleRate = 48000;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort Alignment, Bits, ExtensionSize;
    }

    private static WaveFormat PcmFormat => new()
        { Tag = 1, Channels = 2, Rate = SampleRate, BytesPerSecond = SampleRate * 4, Alignment = 4, Bits = 16 };

    internal static void Run(PcmCaptureHandler handler, Action<string?> changed, CancellationToken ct, Action<DeviceChangeCallback>? diagnosticRegistration = null)
    {
        using var apartment = new ComApartment();
        using var retry = new AutoResetEvent(false);
        using var devices = new MMDeviceEnumerator();
        var callback = new DeviceChangeCallback(retry.Set);
        using var subscription = devices.NotifyRenderChange(callback);
        diagnosticRegistration?.Invoke(callback);
        WaitHandle[] standby = [ct.WaitHandle, retry];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                Capture(device, retry, handler, () => changed(device.FriendlyName), ct);
            }
            catch (Exception ex) when (ex is COMException or IOException || ex.HResult == unchecked((int)0x80070490))
            {
                changed(null);
                WaitHandle.WaitAny(standby, TimeSpan.FromSeconds(2));
            }
        }
    }

    private static void Capture(MMDevice device, AutoResetEvent changed, PcmCaptureHandler handle, Action onStarted, CancellationToken ct)
    {
        using var signal = new AutoResetEvent(false);
        using var source = device.Activate<IAudioClient>();
        WaveFormat format = PcmFormat;
        ComMethods.Check(source.Value.Initialize(0, ConvertPcm | LoopbackEvents, 0, 0, (nint)(&format), 0));
        ComMethods.Check(source.Value.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle()));
        using var capture = ComMethods.Service<IAudioCaptureClient>(source.Value);
        ComMethods.Check(source.Value.Start());
        var silence = new byte[8192];
        WaitHandle[] handles = [ct.WaitHandle, changed, signal];
        try
        {
            onStarted();
            while (WaitHandle.WaitAny(handles) == 2)
            {
                ComMethods.Check(capture.Value.GetNextPacketSize(out uint frames));
                while (frames != 0)
                {
                    ComMethods.Check(capture.Value.GetBuffer(out nint data, out frames, out uint flags, out _, out _));
                    try
                    {
                        int bytes = checked((int)frames * 4);
                        if ((flags & Silent) == 0)
                            handle(new ReadOnlySpan<byte>((void*)data, bytes));
                        else
                        {
                            while (bytes > 0)
                            {
                                int n = Math.Min(silence.Length, bytes);
                                handle(silence.AsSpan(0, n));
                                bytes -= n;
                            }
                        }
                    }
                    finally { ComMethods.Check(capture.Value.ReleaseBuffer(frames)); }
                    ComMethods.Check(capture.Value.GetNextPacketSize(out frames));
                }
            }
        }
        finally { _ = source.Value.Stop(); }
    }

    internal static void PlayProbeTone(CancellationToken ct)
    {
        using var apartment = new ComApartment();
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var client = device.Activate<IAudioClient>();
        using var signal = new AutoResetEvent(false);
        WaveFormat format = PcmFormat;
        ComMethods.Check(client.Value.Initialize(0, ConvertPcm | 0x00040000, 0, 0, (nint)(&format), 0));
        ComMethods.Check(client.Value.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle()));
        ComMethods.Check(client.Value.GetBufferSize(out uint capacity));
        using var render = ComMethods.Service<IAudioRenderClient>(client.Value);
        int sample = 0;
        void Fill(uint frames)
        {
            if (frames == 0) return;
            ComMethods.Check(render.Value.GetBuffer(frames, out nint address));
            Span<short> pcm = new((void*)address, checked((int)frames * 2));
            for (int i = 0; i < pcm.Length; i += 2)
            {
                short tone = (short)(240 * Math.Sin(2 * Math.PI * 440 * sample++ / SampleRate));
                pcm[i] = pcm[i + 1] = tone;
            }
            ComMethods.Check(render.Value.ReleaseBuffer(frames, 0));
        }

        Fill(capacity);
        ComMethods.Check(client.Value.Start());
        WaitHandle[] handles = [ct.WaitHandle, signal];
        try
        {
            while (WaitHandle.WaitAny(handles) == 1)
            {
                ComMethods.Check(client.Value.GetCurrentPadding(out uint used));
                Fill(capacity - used);
            }
        }
        finally { _ = client.Value.Stop(); }
    }
}
