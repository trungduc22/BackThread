using BackThread.Audio;

namespace BackThread.Tests;

public static class AudioSyncTests
{
    private static void CalibrateDevice(AudioSyncCoordinator coord, string id, long clockOffsetUs, double rttMs, int gen = 1, double driftPpm = 0)
    {
        long rttUs = (long)Math.Round(rttMs * 1000.0);
        for (int i = 0; i < 4; i++)
        {
            long t1 = 1_000_000L + i * 250_000L;
            long driftUs = (long)Math.Round((i * 250_000L) * (driftPpm / 1_000_000.0));
            long t2 = t1 + (rttUs / 2) + clockOffsetUs + driftUs;
            long t3 = t2 + 200; // 0.2ms device processing
            long t4 = t1 + rttUs + 200;
            coord.IngestClockSample(id, new AudioClockSample(t1, t2, t3, t4, gen));
        }
    }

    public static async Task RunAllAsync(Func<string, Func<Task>, Task> test)
    {
        await test("audiosync.default-off-and-rapid-toggle-clears-buffers", () =>
        {
            var coord = new AudioSyncCoordinator();
            Check.True(!coord.IsEnabled, "Adaptive Audio Sync must default to OFF");
            Check.Equal(SyncGroupStatus.Disabled, coord.GetSnapshot().Status);

            coord.RegisterOrUpdateDevice("ios-1", "iPhone 1", "Wi-Fi", true, false, 20, 60);
            CalibrateDevice(coord, "ios-1", 500_000, 10.0);

            for (int i = 0; i < 6; i++)
            {
                var on = coord.SetEnabled(true);
                Check.True(on.Enabled);
                coord.FanOutFrame(2_000_000 + i * 10_000, new byte[1920]);
                var off = coord.SetEnabled(false);
                Check.True(!off.Enabled);
                Check.Equal(SyncGroupStatus.Disabled, off.Status);
                Check.Equal(0, coord.GetScheduler("ios-1")!.BufferedFrames);
            }
            return Task.CompletedTask;
        });

        await test("audiosync.slowest-output-reference-1pc-3iphones-and-alignment", () =>
        {
            // Exact prompt scenario: PC 25ms, iPhone A 80ms, iPhone B 120ms, iPhone C 180ms
            // -> PC +155ms, iPhone A +100ms, iPhone B +60ms, iPhone C +0ms, aligned < 10ms on virtual clock!
            var coord = new AudioSyncCoordinator(new AudioSyncConfig { Enabled = true, PcDelayCapable = true });
            coord.RegisterOrUpdateDevice("pc", "PC Speakers", "PC", true, true, hardwareOutputLatencyMs: 25, receiverBufferLatencyMs: 0);
            coord.RegisterOrUpdateDevice("ios-a", "iPhone A", "USB", true, false, hardwareOutputLatencyMs: 20, receiverBufferLatencyMs: 58);
            coord.RegisterOrUpdateDevice("ios-b", "iPhone B", "Wi-Fi", true, false, hardwareOutputLatencyMs: 20, receiverBufferLatencyMs: 95);
            coord.RegisterOrUpdateDevice("ios-c", "iPhone C", "Bluetooth", true, false, hardwareOutputLatencyMs: 110, receiverBufferLatencyMs: 65);

            CalibrateDevice(coord, "ios-a", clockOffsetUs: +12_000_000, rttMs: 4.0);   // 2ms one-way -> 80ms total
            CalibrateDevice(coord, "ios-b", clockOffsetUs: -8_000_000, rttMs: 10.0);   // 5ms one-way -> 120ms total
            CalibrateDevice(coord, "ios-c", clockOffsetUs: +45_000_000, rttMs: 10.0);  // 5ms one-way -> 180ms total

            var snap = coord.GetSnapshot();
            Check.Equal(SyncGroupStatus.Synchronized, snap.Status);
            Check.Equal(4, snap.SynchronizedDeviceCount);
            Check.True(Math.Abs(snap.TargetGroupLatencyMs - 180.0) < 1.5, $"Expected target ~180ms, got {snap.TargetGroupLatencyMs}");

            double DelayOf(string id) => snap.Devices.First(d => d.DeviceId == id).AppliedAdditionalDelayMs;
            Check.True(Math.Abs(DelayOf("pc") - 155.0) < 1.5);
            Check.True(Math.Abs(DelayOf("ios-a") - 100.0) < 1.5);
            Check.True(Math.Abs(DelayOf("ios-b") - 60.0) < 1.5);
            Check.True(Math.Abs(DelayOf("ios-c") - 0.0) < 1.5);

            // Deterministic virtual-clock acoustic alignment check across all 4 outputs:
            long captureHostUs = 5_000_000;
            int fanned = coord.FanOutFrame(captureHostUs, new byte[1920]);
            Check.Equal(4, fanned);

            long groupAcousticHostUs = captureHostUs + (long)Math.Round(snap.TargetGroupLatencyMs * 1000.0);
            var offsets = new Dictionary<string, (long clockOff, double hwMs)>
            {
                ["pc"] = (0, 25),
                ["ios-a"] = (+12_000_000, 20),
                ["ios-b"] = (-8_000_000, 20),
                ["ios-c"] = (+45_000_000, 110)
            };

            foreach (var kv in offsets)
            {
                var sched = coord.GetScheduler(kv.Key)!;
                long deviceTimeAtTargetUs = groupAcousticHostUs + kv.Value.clockOff - (long)Math.Round(kv.Value.hwMs * 1000.0);
                // Should NOT pop 10ms early
                Check.True(sched.TryPopDue(deviceTimeAtTargetUs - 10_000, out _) is null);
                // Pops right at scheduled deadline -> acoustic emission aligns within < 1ms (< 10ms target)
                var frame = sched.TryPopDue(deviceTimeAtTargetUs, out bool underrun);
                Check.True(frame is not null && !underrun);
                long actualAcousticHostUs = frame!.TargetPlayoutUs - kv.Value.clockOff + (long)Math.Round(kv.Value.hwMs * 1000.0);
                double errMs = Math.Abs(actualAcousticHostUs - groupAcousticHostUs) / 1000.0;
                Check.True(errMs < 1.0, $"Expected <1ms alignment error for {kv.Key}, got {errMs}ms");
            }
            return Task.CompletedTask;
        });

        await test("audiosync.pc-delay-unavailable-reports-partial-sync-never-full", () =>
        {
            // Standard WASAPI loopback cannot postpone PC speakers (PcDelayCapable = false).
            var coord = new AudioSyncCoordinator(new AudioSyncConfig { Enabled = true, PcDelayCapable = false });
            coord.RegisterOrUpdateDevice("pc", "Windows Speakers", "PC", true, true, 25, 0);
            coord.RegisterOrUpdateDevice("ios-1", "iPhone 1", "USB", true, false, 18, 30);
            coord.RegisterOrUpdateDevice("ios-2", "iPhone 2", "Wi-Fi", true, false, 20, 70);
            CalibrateDevice(coord, "ios-1", 0, 4.0);
            CalibrateDevice(coord, "ios-2", 0, 12.0);

            var snap = coord.GetSnapshot();
            Check.Equal(SyncGroupStatus.PartiallySynchronized, snap.Status);
            Check.Equal(SyncDeviceStatus.PcDelayUnavailable, snap.Devices.First(d => d.DeviceId == "pc").Status);
            Check.Equal(2, snap.SynchronizedDeviceCount);
            return Task.CompletedTask;
        });

        await test("audiosync.dynamic-join-leave-bt-route-calibration-drift-overflow-and-bounds", () =>
        {
            var coord = new AudioSyncCoordinator(new AudioSyncConfig { Enabled = true, PcDelayCapable = false, MaxTargetLatencyMs = 800 });
            coord.RegisterOrUpdateDevice("ios-1", "iPhone 1", "Wi-Fi", true, false, 20, 70, generation: 1);
            CalibrateDevice(coord, "ios-1", 100_000, 10.0, gen: 1, driftPpm: 25.0);

            // Dynamic join of iPhone 2 + Bluetooth route change + per-route manual calibration
            coord.RegisterOrUpdateDevice("ios-2", "iPhone 2", "Bluetooth", true, false, 150, 70, generation: 1);
            CalibrateDevice(coord, "ios-2", -50_000, 12.0, gen: 1);
            coord.SetManualCalibration("ios-2", "Bluetooth", 20.0);
            var snap2 = coord.GetSnapshot();
            Check.Equal(2, snap2.SynchronizedDeviceCount);
            Check.True(snap2.TargetGroupLatencyMs >= 240.0);

            // Older receiver without sync protocol -> UnsupportedLegacy, never silently synced
            coord.RegisterOrUpdateDevice("ios-old", "Old iPhone", "USB", supportsSyncProtocol: false, isPcLocalOutput: false, 20, 30);
            Check.Equal(SyncDeviceStatus.UnsupportedLegacy, coord.GetSnapshot().Devices.First(d => d.DeviceId == "ios-old").Status);

            // Exceeding max bound (800ms) -> ExceedsMaxBound, never forces unbounded delay onto group
            coord.RegisterOrUpdateDevice("ios-bad", "Lagging iPhone", "Wi-Fi", true, false, 500, 450);
            CalibrateDevice(coord, "ios-bad", 0, 40.0);
            var snapBad = coord.GetSnapshot();
            Check.Equal(SyncDeviceStatus.ExceedsMaxBound, snapBad.Devices.First(d => d.DeviceId == "ios-bad").Status);
            Check.True(snapBad.TargetGroupLatencyMs <= 800.0);

            // Overflow on slow device never blocks other devices; underrun increments cleanly
            var sched1 = coord.GetScheduler("ios-1")!;
            for (int i = 0; i < 120; i++) coord.FanOutFrame(10_000_000 + i * 10_000, new byte[1920]);
            Check.True(sched1.Overflows > 0, "Bounded per-device queue must drop oldest frames on overflow");
            Check.True(sched1.BufferedFrames <= 90);

            // Disconnect releases device cleanly; remaining device continues
            coord.RemoveDevice("ios-bad");
            coord.RemoveDevice("ios-old");
            coord.RemoveDevice("ios-2");
            var snapAfter = coord.GetSnapshot();
            Check.Equal(1, snapAfter.ActiveDeviceCount);
            Check.Equal(SyncGroupStatus.Synchronized, snapAfter.Status);
            return Task.CompletedTask;
        });

        await test("audiosync.single-iphone-manual-trim-applies-delay", () =>
        {
            var coord = new AudioSyncCoordinator(new AudioSyncConfig { Enabled = true, PcDelayCapable = false });
            coord.RegisterOrUpdateDevice("pc", "Windows Speakers", "PC", true, true, 25, 0);
            coord.RegisterOrUpdateDevice("ios-1", "iPhone 6", "Wi-Fi", true, false, 18, 70);
            CalibrateDevice(coord, "ios-1", 0, 8.0);

            var baseSnap = coord.GetSnapshot();
            Check.Equal(SyncGroupStatus.PartiallySynchronized, baseSnap.Status);
            var dev0 = baseSnap.Devices.First(d => d.DeviceId == "ios-1");
            Check.Equal(SyncDeviceStatus.Synchronized, dev0.Status);
            Check.True(Math.Abs(dev0.AppliedAdditionalDelayMs - 0.0) < 0.5);

            var trimmed = coord.SetManualCalibration("ios-1", "Wi-Fi", 85.0);
            var dev85 = trimmed.Devices.First(d => d.DeviceId == "ios-1");
            Check.True(Math.Abs(dev85.AppliedAdditionalDelayMs - 85.0) < 0.5,
                $"Single-iPhone +85ms trim must apply +85ms delay, got {dev85.AppliedAdditionalDelayMs}");
            return Task.CompletedTask;
        });
    }
}
