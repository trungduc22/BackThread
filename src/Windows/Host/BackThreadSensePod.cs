using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LopitanCore.Abstractions;
using LopitanCore.Engine;
using NativeShellKit.Core.Modules;

namespace BackThread.Host;

internal sealed record PodFrame(float GravityZ, float MotionG, bool Near, int? BatteryPercent, int? ThermalState);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PodFrame))]
internal partial class PodFrameJson : JsonSerializerContext;

[SupportedOSPlatform("windows")]
public sealed class BackThreadSensePod : ISenseSignalSource
{
    private readonly Lock gate = new();
    private readonly ContextBusEngine bus = new();
    private readonly HostConfig settings;
    private NativeSenseProcessorHost? processor;
    private long latestAudio, latestPhone;
    private bool closed;
    public ModuleManifest Manifest { get; } = new() { Id = "backthread.sense.pod", DisplayName = "BackThread Sensor Pod", Version = "1.0.0" };
    public SenseKind SenseKind => SenseKind.Acoustic;
    public SensePrivacyClass SensePrivacyClass => SensePrivacyClass.NumericTelemetryOnly;
    public NativeModuleError LoadError { get; private set; }

    public BackThreadSensePod(HostConfig settings)
    {
        this.settings = settings;
        if (!settings.EnableWorldSenses || settings.SenseDspDirectory is not { } directory ||
            settings.SenseDspSignerSpkiBase64 is not { Length: > 0 and <= 256 } trust || !Path.IsPathFullyQualified(directory))
            return;
        try
        {
            string path = Path.Combine(directory, "sense_dsp.dll");
            using var file = File.OpenRead(Path.Combine(directory, "sense_dsp.manifest.json"));
            if (file.Length > 4096) { LoadError = NativeModuleError.InvalidManifest; return; }
            var manifest = JsonSerializer.Deserialize(file, NativeModuleJsonContext.Default.NativeModuleManifest);
            if (manifest is null) { LoadError = NativeModuleError.InvalidManifest; return; }
            using var signer = ECDsa.Create();
            byte[] publicKey = Convert.FromBase64String(trust);
            signer.ImportSubjectPublicKeyInfo(publicKey, out int read);
            if (read != publicKey.Length) { LoadError = NativeModuleError.InvalidTrustKey; return; }
            var keyring = ModuleTrust.ReadKeyring(settings.TrustedModuleKeyringPath);
            LoadError = keyring is not null
                ? NativeSenseProcessorHost.Open(path, manifest, keyring, signer, 48_000, 2, out processor)
                : settings.TrustedModuleKeyringPath is null
                    ? NativeSenseProcessorHost.Open(path, manifest, signer, 48_000, 2, out processor)
                    : NativeModuleError.UntrustedKey;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException)
        { LoadError = NativeModuleError.FileUnavailable; }
    }

    public void ObserveAudio(Span<short> samples)
    {
        if (processor is null || samples.Length < 2) return;
        lock (gate)
        {
            long at = Stopwatch.GetTimestamp();
            if (closed || (latestAudio != 0 && Stopwatch.GetElapsedTime(latestAudio, at) < TimeSpan.FromMilliseconds(500))) return;
            latestAudio = at;
            int count = Math.Min(samples.Length & ~1, 1920);
            Span<float> normalized = stackalloc float[count];
            for (int i = 0; i < count; i++) normalized[i] = samples[i] / 32768f;
            try
            {
                if (processor.TryAnalyze(normalized, out var sample))
                    Publish(SenseKind.Acoustic, ImmutableDictionary<string, double>.Empty
                        .Add("rmsDbfs", sample.RmsDbfs).Add("peakDbfs", sample.PeakDbfs)
                        .Add("zeroCrossingRate", sample.ZeroCrossingRate).Add("spectralFlux", sample.SpectralFlux)
                        .Add("vadProbability", sample.VadProbability).Add("ambientClass", sample.AmbientClass));
            }
            finally { normalized.Clear(); }
        }
    }

    internal bool ObservePhone(JsonElement payload)
    {
        if (processor is null || payload.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(payload.GetRawText()) > 256)
            return false;
        PodFrame? frame;
        try { frame = payload.Deserialize(PodFrameJson.Default.PodFrame); }
        catch (JsonException) { return false; }
        if (frame is null || frame.BatteryPercent is < 0 or > 100 || frame.ThermalState is < 0 or > 3) return false;
        lock (gate)
        {
            long at = Stopwatch.GetTimestamp();
            double elapsed = latestPhone == 0 ? 0 : Stopwatch.GetElapsedTime(latestPhone, at).TotalMilliseconds;
            if (closed || latestPhone != 0 && elapsed < 350 ||
                !processor.TryClassify(frame.GravityZ, frame.MotionG, -1, frame.Near, (uint)Math.Clamp(elapsed, 0, 1000), out var result))
                return false;
            latestPhone = at;
            var metrics = ImmutableDictionary<string, double>.Empty.Add("postureState", result.PostureClass)
                .Add("isMoving", result.IsMoving).Add("confidence", result.Confidence0To100)
                .Add("proximity", frame.Near ? 1 : 0).Add("hysteresisHoldMs", result.HysteresisHoldMs);
            if (frame.BatteryPercent is int battery) metrics = metrics.Add("batteryPercent", battery);
            if (frame.ThermalState is int thermal) metrics = metrics.Add("thermalState", thermal);
            return Publish(SenseKind.PostureProximity, metrics);
        }
    }

    private bool Publish(SenseKind kind, ImmutableDictionary<string, double> metrics) =>
        bus.Publish(new("backthread", kind, SenseAvailability.Ready, SensePrivacyClass,
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(3), Metrics: metrics)) == SensePublishResult.Accepted;

    public SenseSignal[] Snapshot()
    {
        var observed = bus.Snapshot();
        return new[] { SenseKind.Acoustic, SenseKind.PostureProximity, SenseKind.AmbientLight }.Select(kind =>
            observed.FirstOrDefault(item => item.Kind == kind) ?? new("backthread", kind,
                settings.EnableWorldSenses ? SenseAvailability.HardwareAbsent : SenseAvailability.OptedOut,
                SensePrivacyClass, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(3))).ToArray();
    }

    public ValueTask<SenseSignal> QuerySnapshotAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Snapshot()[0]);
    }

    public ValueTask<SenseSignal> TrySampleOnDemandAsync(CancellationToken ct = default) => QuerySnapshotAsync(ct);
    public ValueTask InitializeAsync(IModuleExecutionContext context, CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask ActivateAsync(IModuleExecutionContext context, CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask DeactivateAsync(IModuleExecutionContext context, CancellationToken ct = default) => DisposeAsync();
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            closed = true;
            processor?.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
