using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BackThread.Transport;

namespace BackThread.Audio;

public sealed record LoopbackResourceSample(double ElapsedSeconds, long PrivateBytes, int Handles);

public sealed record LoopbackProbeResult(bool RealWindowsCapture, bool PhysicalIPhoneTest, int SampleRate,
    int Channels, int Bits, long CapturedBytes, long NonzeroBytes, int Callbacks, string? Device,
    bool HumanListeningVerified, int DurationSeconds, int CaptureStarts, int VerifiedReopens,
    long AudioFrames, long DroppedAudioFrames, bool StableResources, LoopbackResourceSample[] Resources);

public static class LoopbackDiagnostics
{
    public static async Task<LoopbackProbeResult> ProbeAsync(CancellationToken ct, TimeSpan? duration = null)
    {
        TimeSpan measurement = duration ?? TimeSpan.FromSeconds(5);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(measurement + TimeSpan.FromSeconds(15));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient { NoDelay = true };
        using var peer = await OpenPeerAsync();
        byte[] key = RandomNumberGenerator.GetBytes(32);
        await Task.WhenAll(Authentication.ClientAsync(client.GetStream(), key, stop.Token),
            Authentication.ServerAsync(peer.GetStream(), key, stop.Token));
        CryptographicOperations.ZeroMemory(key);

        await using var sender = new Connection(client.GetStream());
        await using var receiver = new Connection(peer.GetStream());
        long bytes = 0, nonzero = 0, frames = 0;
        int verifiedReopens = 0;
        DeviceChangeCallback? notification = null;
        var bridge = new LoopbackBridge
        {
            DiagnosticNotifications = value => Volatile.Write(ref notification, value)
        };
        Task stream = bridge.RunAsync(sender, fixture: false, stop.Token, enableSilenceSleep: false);
        Task readSender = sender.RunAsync((_, _, _) => ValueTask.CompletedTask, stop.Token);
        Task readReceiver = receiver.RunAsync(async (frame, message, token) =>
        {
            if (message?.Type == "audio.start")
            {
                if (message.Body.GetProperty("sampleRate").GetInt32() != 48000 ||
                    message.Body.GetProperty("channels").GetInt32() != 2 ||
                    message.Body.GetProperty("bits").GetInt32() != 16)
                    throw new InvalidDataException("Unexpected BTH1 audio format.");
                await receiver.SendAsync(LogicalChannel.Control, Message.Create("ok", replyTo: message.Id), token);
            }
            if (frame.Channel != LogicalChannel.Audio) return;
            int active = 0;
            foreach (byte item in frame.Payload)
                if (item != 0) active++;
            Interlocked.Add(ref bytes, frame.Payload.Length);
            Interlocked.Add(ref nonzero, active);
            Interlocked.Increment(ref frames);
        }, stop.Token);
        Task tone = Task.Factory.StartNew(() => WasapiCapture.PlayProbeTone(stop.Token), stop.Token,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        using var process = Process.GetCurrentProcess();
        var watch = Stopwatch.StartNew();
        var samples = new List<LoopbackResourceSample>();
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref notification) is not null && Interlocked.Read(ref nonzero) > 0);
            watch.Restart();
            bool soak = measurement >= TimeSpan.FromSeconds(30);
            int reopenCount = soak ? 3 : 1;
            for (int i = 1; i <= reopenCount; i++)
            {
                await SampleUntilAsync(measurement * i / (reopenCount + 1));
                int previousStarts = bridge.CaptureStarts;
                long previousPackets = bridge.NonZeroCapturePackets;
                Volatile.Read(ref notification)!.OnDefaultDeviceChanged((int)DataFlow.Render, (int)Role.Multimedia, 0);
                await WaitUntilAsync(() => bridge.CaptureStarts > previousStarts &&
                    bridge.NonZeroCapturePackets > previousPackets + 2);
                verifiedReopens++;
            }
            await SampleUntilAsync(measurement);
            if (Interlocked.Read(ref nonzero) == 0 || bridge.NonZeroCapturePackets == 0)
                throw new IOException("No nonzero WASAPI samples reached the authenticated BTH1 peer.");
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(stream, readSender, readReceiver, tone); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        // Compare the second half after connection, managed heap, and thread-pool warmup.
        var steady = samples.Where(s => s.ElapsedSeconds >= measurement.TotalSeconds / 2).ToArray();
        bool stable = steady.Length >= 2 && steady[^1].Handles <= steady[0].Handles + 2 &&
            steady[^1].PrivateBytes <= steady[0].PrivateBytes + 1024 * 1024;
        return new(true, false, 48000, 2, 16, bytes, nonzero,
            checked((int)(bridge.NonZeroCapturePackets + bridge.ZeroCapturePackets)), bridge.DeviceName, false,
            (int)measurement.TotalSeconds, bridge.CaptureStarts, verifiedReopens, frames, sender.DroppedAudio,
            stable, samples.ToArray());

        async Task<TcpClient> OpenPeerAsync()
        {
            try
            {
                var endpoint = (IPEndPoint)listener.LocalEndpoint;
                await client.ConnectAsync(endpoint.Address, endpoint.Port, stop.Token);
                var remote = await listener.AcceptTcpClientAsync(stop.Token);
                remote.NoDelay = true;
                return remote;
            }
            finally { listener.Stop(); }
        }

        async Task WaitUntilAsync(Func<bool> ready)
        {
            long begin = Stopwatch.GetTimestamp();
            while (!ready())
            {
                if (stream.IsCompleted || readReceiver.IsCompleted || readSender.IsCompleted || tone.IsCompleted)
                    throw new IOException("A loopback probe component stopped before reaching its checkpoint.");
                if (Stopwatch.GetElapsedTime(begin) > TimeSpan.FromSeconds(5))
                    throw new TimeoutException("WASAPI did not deliver or resume nonzero frames within 5 seconds.");
                await Task.Delay(30, stop.Token);
            }
        }

        async Task SampleUntilAsync(TimeSpan elapsed)
        {
            while (watch.Elapsed < elapsed)
            {
                await receiver.SendAsync(LogicalChannel.Control, Message.Create("ping"), stop.Token);
                process.Refresh();
                samples.Add(new(watch.Elapsed.TotalSeconds, process.PrivateMemorySize64, process.HandleCount));
                TimeSpan remaining = elapsed - watch.Elapsed;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), stop.Token);
            }
        }
    }
}
