using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using LopitanCore.Engine;

namespace BackThread.Host;

[SupportedOSPlatform("windows")]
internal sealed class SoundBubble(NativeAudioProcessorHost host, float ducking) : IDisposable
{
    public static SoundBubble? TryOpen(HostConfig config, Action<string>? log)
    {
        if (config.SoundBubbleDirectory is not { } directory || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(config.SoundBubbleSignerSpkiBase64))
            return null;
        try
        {
            var manifestPath = Path.Combine(directory, "soundbubble.manifest.json");
            using var file = File.OpenRead(manifestPath);
            if (file.Length > 8192)
                throw new InvalidDataException("SoundBubble manifest exceeds 8 KiB.");
            var manifest = JsonSerializer.Deserialize(file, NativeModuleJsonContext.Default.NativeModuleManifest);
            if (manifest is null)
                return null;
            using var signer = ECDsa.Create();
            byte[] key = Convert.FromBase64String(config.SoundBubbleSignerSpkiBase64);
            signer.ImportSubjectPublicKeyInfo(key, out int read);
            if (read != key.Length)
                return null;
            var modulePath = Path.Combine(directory, "soundbubble.dll");
            var keyring = ModuleTrust.ReadKeyring(config.TrustedModuleKeyringPath);
            NativeAudioProcessorHost? host = null;
            var state = keyring is not null
                ? NativeAudioProcessorHost.Open(modulePath, manifest, keyring, signer, 48_000, 2, out host)
                : config.TrustedModuleKeyringPath is null
                    ? NativeAudioProcessorHost.Open(modulePath, manifest, signer, 48_000, 2, out host)
                    : NativeModuleError.UntrustedKey;
            if (state == NativeModuleError.None && host is not null)
                return new(host, float.IsFinite(config.SoundBubbleDucking) ? Math.Clamp(config.SoundBubbleDucking, 0, 1) : 0);
            log?.Invoke("SoundBubble bypassed: " + state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException)
        {
            log?.Invoke("SoundBubble bypassed: " + ex.GetType().Name);
        }
        return null;
    }

    public void Process(Span<short> pcm)
    {
        Span<float> buffer = stackalloc float[960];
        while (pcm.Length >= 2)
        {
            int len = Math.Min(pcm.Length & ~1, buffer.Length);
            Span<float> samples = buffer[..len];
            for (int i = 0; i < len; i++)
                samples[i] = pcm[i] / 32768f;
            if (host.Process(samples, ducking) == 0)
                for (int i = 0; i < len; i++)
                    pcm[i] = (short)Math.Clamp(samples[i] * 32768f, short.MinValue, short.MaxValue);
            pcm = pcm[len..];
        }
    }

    public void Dispose() => host.Dispose();
}
