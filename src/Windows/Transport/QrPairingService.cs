using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Net.Codecrete.QrCodeGenerator;

namespace BackThread.Transport;

public sealed record OmniPushProvisionBundle(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("server_urls")] string[] ServerUrls,
    [property: JsonPropertyName("auth_secret")] string AuthSecret,
    [property: JsonPropertyName("key_desk")] string KeyDesk,
    [property: JsonPropertyName("enable_signals")] bool EnableSignals = false,
    [property: JsonPropertyName("battery_interval_sec")] int BatteryIntervalSec = 90,
    [property: JsonPropertyName("approved_workflows")] string[]? ApprovedWorkflows = null,
    [property: JsonPropertyName("ca_der_b64"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CaDerBase64 = null,
    [property: JsonPropertyName("spki_sha256_b64"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SpkiSha256Base64 = null);

public sealed record OmniPushProvisionResult(
    string Status,
    OmniPushProvisionBundle? Bundle,
    string? Error = null);

public sealed record PairingSessionSnapshot(
    long Attempt,
    string OneTimeCode,
    string PairingUri,
    string HumanCheckCode,
    string Fingerprint,
    string PcId,
    string PcName,
    int Port,
    IReadOnlyList<string> Hosts,
    long ExpiresAtUnixMs,
    string SvgMarkup);

public sealed record MeshMasterClaimResult(
    string PcId,
    string PcName,
    string Fingerprint,
    string SessionKeyHex,
    int Port,
    string[] Hosts);

public sealed record ParsedPairingUri(
    string PcName,
    string Fingerprint,
    int Port,
    string[] Hosts,
    string OneTimeCode);

public sealed record WifiProvisionPayload(
    string PcId,
    string PcName,
    string Fingerprint,
    string CheckCode,
    int TlsPort,
    IReadOnlyList<string> Hosts,
    string SessionKeyHex,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OmniPushProvisionBundle? OmniPush = null);

/// <summary>
/// Single-use, short-lived QR Wi-Fi pairing manager.
/// The actual 32-byte session key is NEVER placed in the QR URI; instead, the QR carries a 128-bit single-use
/// claim code in the URL fragment (#) along with the pinned TLS certificate SHA-256 fingerprint.
/// The iPhone connects over TLS (verifying the exact fingerprint) and trades the one-time code for the key.
/// </summary>
public sealed class QrPairingService
{
    public const long LifetimeMs = 5 * 60_000;
    public const int MaxFailures = 10;

    private readonly Lock gate = new();
    private byte[]? activeCodeUtf8;
    private long expiresAtUnixMs;
    private int failures;
    private long claims;
    private long attempt;

    public long TotalClaims => Interlocked.Read(ref claims);

    public (string Code, long ExpiresAtUnixMs, long Attempt) Start(long? nowUnixMs = null)
    {
        long now = nowUnixMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        byte[] random = RandomNumberGenerator.GetBytes(16);
        string code = Convert.ToBase64String(random).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        lock (gate)
        {
            activeCodeUtf8 = Encoding.UTF8.GetBytes(code);
            expiresAtUnixMs = now + LifetimeMs;
            failures = 0;
            return (code, expiresAtUnixMs, ++attempt);
        }
    }

    public PairingSessionSnapshot CreateSession(string pcName, string fingerprint, int tlsPort, IReadOnlyList<string> hosts, long? nowUnixMs = null)
    {
        var (code, exp, currentAttempt) = Start(nowUnixMs);
        string pcId = LanCertificateStore.GetPcId(fingerprint);
        string checkCode = LanCertificateStore.GetHumanCheckCode(fingerprint);
        string uri = BuildPairingUri(pcName, fingerprint, tlsPort, hosts, code);
        string svg = RenderSvg(uri);
        return new PairingSessionSnapshot(
            Attempt: currentAttempt,
            OneTimeCode: code,
            PairingUri: uri,
            HumanCheckCode: checkCode,
            Fingerprint: fingerprint,
            PcId: pcId,
            PcName: pcName,
            Port: tlsPort,
            Hosts: hosts,
            ExpiresAtUnixMs: exp,
            SvgMarkup: svg);
    }

    public void Cancel(long expectedAttempt)
    {
        lock (gate)
        {
            if (expectedAttempt == attempt)
                activeCodeUtf8 = null;
        }
    }

    /// <summary>Returns true at most once for an active, unexpired code using constant-time comparison.</summary>
    public bool Claim(string? code, long? nowUnixMs = null)
    {
        long now = nowUnixMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            if (activeCodeUtf8 is null || string.IsNullOrEmpty(code) || code.Length > 64)
                return false;

            if (now > expiresAtUnixMs)
            {
                activeCodeUtf8 = null;
                return false;
            }

            byte[] given = Encoding.UTF8.GetBytes(code);
            if (!CryptographicOperations.FixedTimeEquals(given, activeCodeUtf8))
            {
                if (++failures >= MaxFailures)
                    activeCodeUtf8 = null;
                return false;
            }

            activeCodeUtf8 = null;
            Interlocked.Increment(ref claims);
            return true;
        }
    }

    public static string BuildPairingUri(string pcName, string fingerprint, int tlsPort, IEnumerable<string> hosts, string oneTimeCode)
        => "backthread://pair#v=1"
            + "&pc=" + Uri.EscapeDataString(pcName)
            + "&fp=" + fingerprint.ToLowerInvariant()
            + "&port=" + tlsPort
            + "&h=" + string.Join(",", hosts.Select(Uri.EscapeDataString))
            + "&c=" + Uri.EscapeDataString(oneTimeCode);

    public static bool TryParsePairingUri(string? uri, out ParsedPairingUri? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(uri)) return false;
        string trimmed = uri.Trim();
        int hashIdx = trimmed.IndexOf('#');
        if (!trimmed.StartsWith("backthread://pair#", StringComparison.OrdinalIgnoreCase) || hashIdx < 0)
            return false;

        string fragment = trimmed[(hashIdx + 1)..];
        string? pc = null, fp = null, code = null;
        int port = 23453;
        string[] hosts = [];

        foreach (string part in fragment.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq];
            string v = Uri.UnescapeDataString(part[(eq + 1)..]);
            switch (k)
            {
                case "pc":
                case "n":
                    pc = v;
                    break;
                case "fp":
                    fp = v.Trim().ToLowerInvariant();
                    break;
                case "port":
                    if (int.TryParse(v, out int p) && p is >= 1 and <= 65535)
                        port = p;
                    break;
                case "h":
                    hosts = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(h => !string.IsNullOrWhiteSpace(h)).ToArray();
                    break;
                case "c":
                    code = v;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(fp) || fp.Length != 64 || !fp.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(code) || hosts.Length == 0)
            return false;

        parsed = new ParsedPairingUri(string.IsNullOrWhiteSpace(pc) ? hosts[0] : pc, fp, port, hosts, code);
        return true;
    }

    public static WifiProvisionPayload BuildUsbProvisionPayload(
        string pcName,
        string fingerprint,
        int tlsPort,
        IReadOnlyList<string> hosts,
        byte[] sessionKey,
        OmniPushProvisionBundle? omniPush = null)
        => new(
            PcId: LanCertificateStore.GetPcId(fingerprint),
            PcName: pcName,
            Fingerprint: fingerprint.ToLowerInvariant(),
            CheckCode: LanCertificateStore.GetHumanCheckCode(fingerprint),
            TlsPort: tlsPort,
            Hosts: hosts,
            SessionKeyHex: Convert.ToHexString(sessionKey).ToLowerInvariant(),
            OmniPush: omniPush);

    public static string RenderSvg(string text) =>
        QrCode.EncodeText(text, QrCode.Ecc.Medium).ToSvgString(4);

    public static byte[] RenderPng(string text, int pixelsPerModule = 8) =>
        QrCode.EncodeText(text, QrCode.Ecc.Medium).ToPngBitmap(4, pixelsPerModule);
}
