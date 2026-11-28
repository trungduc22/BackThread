using System.Diagnostics;
using System.Runtime.CompilerServices;
using BackThread.Audio;
using BackThread.Desktop;
using BackThread.Events;
using BackThread.Host;
using BackThread.Transport;

namespace BackThread.Daemon;

internal static class IntegrationTestHost
{
    internal static async Task<int> RunAsync(string? directory, bool seed, string? senseDirectory)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || directory is null || !Path.IsPathFullyQualified(directory)
                || Environment.GetEnvironmentVariable("BACKTHREAD_TEST_ALLOW_SEED") != "1")
                throw new InvalidOperationException("Isolated IPC fixtures require the explicit test opt-in and a fresh temporary root.");

            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string name = Path.GetFileName(root);
            const string prefix = "backthread-t6-";
            if (!string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase)
                || !name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _)
                || Path.Exists(root))
                throw new InvalidOperationException("Expected a fresh backthread-t6-<guid> directory directly under Temp.");

            Directory.CreateDirectory(root);
            if (senseDirectory is not null && (!Path.IsPathFullyQualified(senseDirectory) ||
                !string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(senseDirectory))),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Isolate the test DSP immediately below Temp.");
            string keyPath = Path.Combine(root, "session.key");
            Authentication.CreateKey(keyPath);
            string? ring = senseDirectory is null ? null : Path.Combine(senseDirectory, "trusted-module-keyring.json");
            if (ring is not null && !File.Exists(ring)) ring = null;
            bool useGestures = ring is not null && File.Exists(Path.Combine(senseDirectory!, "acoustic_gesture.dll"));
            var config = new HostConfig
            {
                KeyFile = keyPath, Transport = "localhost", StreamAudio = false,
                EnableHttpApi = false, CollectWindowsNotifications = false,
                EnableWorldSenses = senseDirectory is not null, SenseDspDirectory = senseDirectory,
                TrustedModuleKeyringPath = ring, EnableAcousticGestures = useGestures, AcousticGestureDirectory = senseDirectory,
                AcousticGestureSignerSpkiBase64 = useGestures
                    ? File.ReadAllText(Path.Combine(senseDirectory!, "signer.public.spki.txt")).Trim() : null,
                SenseDspSignerSpkiBase64 = senseDirectory is null ? null :
                    File.ReadAllText(Path.Combine(senseDirectory, "sense_dsp.public.spki.txt")).Trim()
            };
            var identity = DaemonContract.CreateIdentity(root);
            identity.EnsureDirectoriesExist();
            var buffer = new NotificationPreviewBuffer();
            if (seed)
            {
                var now = DateTimeOffset.UtcNow;
                buffer.Add(new CompanionEvent("t6-preview-1", "fixture", "T6 fixture", "Isolated preview", 0,
                    now.AddMinutes(15), AppName: "BackThread test", CreatedUtc: now));
            }

            using var runtime = new HostRuntime(config, audioController: new NoAudioEndpoint(), dataDirectory: root);
            if (senseDirectory is not null)
            {
                if (runtime.Senses.LoadError != LopitanCore.Engine.NativeModuleError.None)
                    throw new InvalidOperationException("The isolated DSP did not validate: " + runtime.Senses.LoadError);
                short[] fixture = new short[1920];
                for (int i = 0; i < fixture.Length; i++)
                    fixture[i] = (short)(i / 20 % 2 == 0 ? 1024 : -1024);
                runtime.Senses.ObserveAudio(fixture);
                Array.Clear(fixture);
                if (runtime.Senses.Snapshot()[0].Availability != LopitanCore.Abstractions.SenseAvailability.Ready)
                    throw new InvalidOperationException("The isolated DSP did not produce metrics.");
            }
            if (useGestures)
            {
                Span<short> impulse = stackalloc short[1920];
                impulse.Clear();
                for (int i = 0; i < 64; ++i) impulse[i * 2] = (short)((i % 2 == 0 ? 27_000 : -27_000) * (64 - i) / 64);
                runtime.Gestures.ObserveAudio(impulse);
                Span<short> silence = stackalloc short[1920];
                silence.Clear();
                for (int i = 0; i < 8; ++i) runtime.Gestures.ObserveAudio(silence);
                runtime.Gestures.ObserveAudio(impulse);
                impulse.Clear();
                if (runtime.Gestures.LoadError != LopitanCore.Engine.NativeModuleError.None ||
                    runtime.Gestures.Snapshot().Kind != LopitanCore.Abstractions.AcousticGestureKind.DoubleClap)
                    throw new InvalidOperationException("Isolated gesture fixture failed: " + runtime.Gestures.LoadError);
            }
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var pipe = new DaemonIpcHost(identity, ControlPipe.CreateAuthenticator(identity),
                runtime, new DaemonLog(), () => stop.Cancel(), ControlPipe.GetName(identity, ControlPipe.InstanceSuffix(root)),
                buffer, senseFixture: senseDirectory is not null);
            pipe.Start();
            using var process = Process.GetCurrentProcess();
            bool native = !RuntimeFeature.IsDynamicCodeSupported && process.Modules.Cast<ProcessModule>().All(
                module => module.ModuleName is not ("coreclr.dll" or "clrjit.dll"));
            var ready = WireJson.Object(("pipe", pipe.PipeName), ("pid", Environment.ProcessId), ("nativeAot", native));
            string pending = Path.Combine(root, "ready.tmp");
            File.WriteAllText(pending, WireJson.String(ready));
            File.Move(pending, Path.Combine(root, "ready.json"));
            try { await Task.Delay(Timeout.InfiniteTimeSpan, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private sealed class NoAudioEndpoint : IMultimediaAudioController
    {
        public event EventHandler<EndpointVolumeSnapshot>? EndpointVolumeChanged { add { } remove { } }
        public EndpointVolumeSnapshot GetState() => new(false, null, 0, false, false);
        public EndpointVolumeSnapshot SetVolumeScalar(float scalar) => GetState();
        public EndpointVolumeSnapshot SetMuted(bool muted) => GetState();
        public EndpointVolumeSnapshot EnsureMutedForPhoneOnly() => GetState();
        public EndpointVolumeSnapshot RestoreMuteIfSaved() => GetState();
        public void StartObserving() { }
        public void Dispose() { }
    }
}
