using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using LopitanCore.Abstractions;
using LopitanCore.Engine;

namespace BackThread.Host;

[SupportedOSPlatform("windows")]
public sealed class BackThreadGesturePod(HostConfig settings) : IDisposable
{
    private readonly Lock gate = new();
    private bool opened, disposed;
    private NativeGestureProcessorHost? processor;
    private GestureSnapshot? last;
    public NativeModuleError LoadError { get; private set; }

    public void ObserveAudio(ReadOnlySpan<short> interleaved)
    {
        if (!settings.EnableAcousticGestures || interleaved.Length < 4) return;
        lock (gate)
        {
            if (disposed) return;
            if (!opened) Open();
            if (processor is null) return;
            Span<float> buffer = stackalloc float[1920];
            while (interleaved.Length >= 4)
            {
                int count = Math.Min(interleaved.Length & ~1, buffer.Length);
                Span<float> normalized = buffer[..count];
                for (int i = 0; i < count; i++) normalized[i] = interleaved[i] / 32768f;
                try
                {
                    if (processor.TryProcess(normalized, out var gesture) && gesture.Kind != AcousticGestureKind.None)
                        Publish(gesture.Kind, gesture.Confidence);
                }
                finally { normalized.Clear(); }
                interleaved = interleaved[count..];
            }
        }
    }

    public void ObserveTactile(JsonElement body)
    {
        if (!settings.EnableAcousticGestures || body.ValueKind != JsonValueKind.Object) return;
        var fields = body.EnumerateObject();
        if (!fields.MoveNext() || fields.Current.Name != "kind" ||
            fields.Current.Value.ValueKind != JsonValueKind.String || fields.Current.Value.GetString() != "DoubleDeskKnock" ||
            fields.MoveNext()) return;
        lock (gate)
        {
            if (!disposed && (last is null || DateTimeOffset.UtcNow - last.ObservedUtc >= TimeSpan.FromSeconds(1)))
                Publish(AcousticGestureKind.DoubleDeskKnock, 100);
        }
    }

    public GestureSnapshot Snapshot()
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (last is not null && now - last.ObservedUtc < TimeSpan.FromSeconds(5)) return last;
            return new(settings.EnableAcousticGestures ? SenseAvailability.HardwareAbsent : SenseAvailability.OptedOut,
                AcousticGestureKind.None, 0, now);
        }
    }

    private void Publish(AcousticGestureKind kind, uint confidence) =>
        last = new(SenseAvailability.Ready, kind, confidence, DateTimeOffset.UtcNow);

    private void Open()
    {
        opened = true;
        if (settings.AcousticGestureDirectory is not { } directory ||
            settings.AcousticGestureSignerSpkiBase64 is not { Length: > 0 and <= 256 } publicKey ||
            settings.TrustedModuleKeyringPath is not { } keyringPath ||
            !Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(keyringPath))
        {
            LoadError = NativeModuleError.UntrustedKey;
            return;
        }
        try
        {
            using var file = File.OpenRead(Path.Combine(directory, "acoustic_gesture.manifest.json"));
            if (file.Length > 4096) { LoadError = NativeModuleError.InvalidManifest; return; }
            var manifest = JsonSerializer.Deserialize(file, NativeModuleJsonContext.Default.NativeModuleManifest);
            if (manifest is null) { LoadError = NativeModuleError.InvalidManifest; return; }
            if (ModuleTrust.ReadKeyring(keyringPath) is not { } ring) { LoadError = NativeModuleError.UntrustedKey; return; }
            using var signer = ECDsa.Create();
            byte[] bytes = Convert.FromBase64String(publicKey);
            signer.ImportSubjectPublicKeyInfo(bytes, out int read);
            if (read != bytes.Length) { LoadError = NativeModuleError.UntrustedKey; return; }
            LoadError = NativeGestureProcessorHost.Open(Path.Combine(directory, "acoustic_gesture.dll"), manifest, ring,
                signer, 48_000, 2, out processor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException)
        { LoadError = NativeModuleError.FileUnavailable; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            last = null;
            processor?.Dispose();
            processor = null;
        }
    }
}

internal static class ModuleTrust
{
    public static TrustedModuleKeyring? ReadKeyring(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path)) return null;
        using var file = File.OpenRead(path);
        return file.Length is > 0 and <= 64 * 1024
            ? JsonSerializer.Deserialize(file, CognitiveJsonContext.Default.TrustedModuleKeyring) : null;
    }
}
