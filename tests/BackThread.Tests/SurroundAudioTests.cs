using System.Runtime.InteropServices;
using BackThread.Audio;
using BackThread.Transport;

namespace BackThread.Tests;

internal static class SurroundAudioTests
{
    internal static async Task RunAllAsync(Func<string, Func<Task>, Task> test, string root)
    {
        await test("surround.spatial-dsp-matrix-and-filters", () =>
        {
            Check.Equal(SpatialSpeakerRole.FrontLeft, SpatialSpeakerRoleExtensions.Parse("FL"));
            Check.Equal(SpatialSpeakerRole.FrontRight, SpatialSpeakerRoleExtensions.Parse("FrontRight"));
            Check.Equal(SpatialSpeakerRole.Center, SpatialSpeakerRoleExtensions.Parse("C"));
            Check.Equal(SpatialSpeakerRole.SurroundLeft, SpatialSpeakerRoleExtensions.Parse("SL"));
            Check.Equal(SpatialSpeakerRole.SurroundRight, SpatialSpeakerRoleExtensions.Parse("sr"));
            Check.Equal(SpatialSpeakerRole.Subwoofer, SpatialSpeakerRoleExtensions.Parse("sub"));
            Check.Equal("sub", SpatialSpeakerRole.Subwoofer.ToWireName());

            var dsp = new SpatialAudioProcessor();

            dsp.SetRole(SpatialSpeakerRole.FrontLeft);
            short[] fl = [12000, -4000, -6000, 9000];
            dsp.Apply(fl);
            Check.True(Math.Abs(fl[0] - 12000) <= 2 && Math.Abs(fl[1] - 12000) <= 2);
            Check.True(Math.Abs(fl[2] + 6000) <= 2 && Math.Abs(fl[3] + 6000) <= 2);

            dsp.SetRole(SpatialSpeakerRole.FrontRight);
            short[] fr = [12000, -4000];
            dsp.Apply(fr);
            Check.True(Math.Abs(fr[0] + 4000) <= 2 && Math.Abs(fr[1] + 4000) <= 2);

            dsp.SetRole(SpatialSpeakerRole.Mono);
            short[] mono = [10000, -2000];
            dsp.Apply(mono);
            Check.True(Math.Abs(mono[0] - 4000) <= 2 && Math.Abs(mono[1] - 4000) <= 2);

            // Center 120 Hz HPF rejects DC
            dsp.SetRole(SpatialSpeakerRole.Center);
            short[] dc = new short[4800 * 2];
            Array.Fill(dc, (short)12000);
            dsp.Apply(dc);
            Check.True(Math.Abs(dc[^2]) < 300);

            // Sub 120 Hz LPF passes 60 Hz & attenuates 2 kHz > 24 dB
            dsp.SetRole(SpatialSpeakerRole.Subwoofer);
            short[] lo = new short[1600 * 2];
            for (int i = 0; i < 1600; i++)
            {
                short s = (short)(16000.0 * Math.Sin(2.0 * Math.PI * 60.0 * i / 48000.0));
                lo[i * 2] = lo[i * 2 + 1] = s;
            }
            dsp.Apply(lo);
            int peakLo = lo[1600..].Select(v => Math.Abs((int)v)).Max();
            Check.True(peakLo > 11000);

            dsp.Reset();
            short[] hi = new short[1600 * 2];
            for (int i = 0; i < 1600; i++)
            {
                short s = (short)(16000.0 * Math.Sin(2.0 * Math.PI * 2000.0 * i / 48000.0));
                hi[i * 2] = hi[i * 2 + 1] = s;
            }
            dsp.Apply(hi);
            int peakHi = hi[1600..].Select(v => Math.Abs((int)v)).Max();
            Check.True(peakHi < 800);

            // Ting chime non-zero
            short[] ting = SpatialAudioProcessor.GenerateTing(659, 300);
            Check.Equal(300 * 48 * 2, ting.Length);
            Check.True(ting.Select(v => Math.Abs((int)v)).Max() > 5000);

            return Task.CompletedTask;
        });

        await test("surround.wasapi-renderer-ring-delay-and-dsp", () =>
        {
            using var renderer = new WasapiPcmRenderer();
            renderer.ConfigureStream(primeMs: 20, ringCapacityMs: 400);
            renderer.SetSyncAdditionalDelayMs(20, enabled: true); // 40 ms prime threshold
            renderer.SetSpatialRole(SpatialSpeakerRole.FrontRight);

            short[] packet20ms = new short[960 * 2];
            for (int f = 0; f < 960; f++)
            {
                packet20ms[f * 2] = -2000;
                packet20ms[f * 2 + 1] = 7000;
            }
            byte[] packetBytes = MemoryMarshal.AsBytes(packet20ms.AsSpan()).ToArray();

            renderer.EnqueuePcm(packetBytes);
            short[] outEarly = new short[480 * 2];
            renderer.RenderMixedFrames(outEarly);
            Check.True(outEarly.All(v => v == 0));

            renderer.EnqueuePcm(packetBytes);
            short[] outReady = new short[480 * 2];
            renderer.RenderMixedFrames(outReady);
            Check.True(Math.Abs(outReady[0] - 7000) <= 2 && Math.Abs(outReady[1] - 7000) <= 2);

            renderer.PlayTing(523, 120);
            short[] outTing = new short[480 * 2];
            renderer.RenderMixedFrames(outTing);
            Check.True(outTing.Select(v => Math.Abs((int)v)).Max() > 4000);

            return Task.CompletedTask;
        });

        await test("surround.sync-5-to-8-devices", () =>
        {
            var sync = new AudioSyncCoordinator(new AudioSyncConfig { Enabled = true, PcDelayCapable = true });

            // 2 desktops + 3 iPhones = 5 speakers; verify 8 speakers also scales cleanly
            sync.RegisterOrUpdateDevice("pc-1", "Main PC", "PC", true, true, 24.0, 50.0);
            sync.RegisterOrUpdateDevice("mac-2", "Hackintosh", "Desktop", true, false, 24.0, 50.0);
            sync.RegisterOrUpdateDevice("ios-1", "iPhone 7", "USB", true, false, 18.0, 30.0);
            sync.RegisterOrUpdateDevice("ios-2", "iPhone 6s+", "Wi-Fi", true, false, 20.0, 75.0);
            sync.RegisterOrUpdateDevice("ios-3", "iPhone 6", "Wi-Fi", true, false, 18.0, 70.0);
            sync.RegisterOrUpdateDevice("ios-4", "iPad Air", "Wi-Fi", true, false, 18.0, 70.0);
            sync.RegisterOrUpdateDevice("win-3", "Surface", "Desktop", true, false, 24.0, 50.0);
            sync.RegisterOrUpdateDevice("ios-5", "iPhone SE", "Wi-Fi", true, false, 18.0, 120.0); // 138 ms slowest

            var snap = sync.GetSnapshot();
            Check.Equal(8, snap.Devices.Count);
            Check.True(snap.TargetGroupLatencyMs >= 137.0);
            var fastUsb = snap.Devices.First(d => d.DeviceId == "ios-1");
            Check.True(fastUsb.AppliedAdditionalDelayMs > 80.0);
            return Task.CompletedTask;
        });

        await test("surround.coordinator-presets-source-and-sweep", () =>
        {
            string cfgPath = Path.Combine(root, "surround-audio.json");
            var coord = new SurroundAudioCoordinator(cfgPath);
            coord.RegisterOrUpdateSpeaker("windows-pc-local", "Windows PC", "windows", "PC", isLocalPc: true, canBeAudioSource: true);
            coord.RegisterOrUpdateSpeaker("mac-peer", "Hackintosh Mac", "macos", "Wi-Fi", isLocalPc: false, canBeAudioSource: true);
            coord.RegisterOrUpdateSpeaker("ios-7", "iPhone 7", "ios", "USB", isLocalPc: false, canBeAudioSource: false);
            coord.RegisterOrUpdateSpeaker("ios-6sp", "iPhone 6s Plus", "ios", "Wi-Fi", isLocalPc: false, canBeAudioSource: false);
            coord.RegisterOrUpdateSpeaker("ios-6", "iPhone 6", "ios", "Wi-Fi", isLocalPc: false, canBeAudioSource: false);

            coord.SetEnabled(true);
            coord.ApplyPreset("5.1");
            coord.SetAudioSource("mac-peer");
            coord.UpdateSpeaker(new SurroundSpeakerUpdateRequest("ios-7", DelayOffsetMs: 99.0)); // clamps to +50ms

            var snap = coord.GetSnapshot();
            Check.True(snap.Enabled);
            Check.Equal("5.1", snap.Preset);
            Check.Equal("mac-peer", snap.AudioSourceNodeId);
            Check.Equal(50.0, snap.Speakers.First(s => s.NodeId == "ios-7").DelayOffsetMs);

            // Reject non-source iPhone as audio source -> falls back to "local"
            coord.SetAudioSource("ios-7");
            Check.Equal("local", coord.ActiveAudioSourceNodeId);

            // Sweep order FL -> Center -> FR -> SR -> SL
            string[] roles = coord.BuildSweepOrder().Select(s => s.Role).ToArray();
            Check.True(roles.SequenceEqual(["fl", "center", "fr", "sr", "sl"]));

            // Reload persisted config
            var reloaded = new SurroundAudioCoordinator(cfgPath);
            Check.True(reloaded.IsEnabled);
            Check.Equal("5.1", reloaded.GetSnapshot().Preset);
            return Task.CompletedTask;
        });
    }
}
