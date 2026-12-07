using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackThread.Transport;

namespace BackThread.Host;

internal sealed record OmniPushRegisterRequest(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("trust_zone")] string TrustZone,
    [property: JsonPropertyName("allowed_zones")] string[] AllowedZones,
    [property: JsonPropertyName("auth_secret_hash_or_hex")] string AuthSecretHashOrHex);

internal sealed record OmniPushRevokeRequest(
    [property: JsonPropertyName("device_id")] string DeviceId);

public sealed record OmniPushStatusSnapshot(
    bool Enabled,
    string[] ServerUrls,
    bool HasAdminToken,
    bool HasDeskKey,
    bool EnableSignals,
    int BatteryIntervalSec,
    string? CaDerBase64,
    string? SpkiSha256Base64,
    string LastStatus);

public sealed record OmniPushSettingsUpdateRequest(
    bool Enabled,
    string[] ServerUrls,
    string? AdminToken = null,
    string? DeskKey = null,
    bool GenerateDeskKey = false,
    bool EnableSignals = false,
    int BatteryIntervalSec = 90,
    string? CaDerBase64 = null,
    string? SpkiSha256Base64 = null);

public sealed record OmniPushOriginHealth(string Origin, bool Healthy, string Detail);

public sealed record OmniPushHealthSnapshot(bool Healthy, OmniPushOriginHealth[] Origins, string Summary);

/// <summary>
/// Manages OmniPush configuration, DPAPI-protected credentials, receiver registration on
/// OmniPush relays during BackThread QR/USB pairing, and revocation synchronization.
/// </summary>
public sealed class OmniPushProvisioningService : IDisposable
{
    private readonly Lock gate = new();
    private readonly string configPath;
    private readonly IOmniPushSecretStore secrets;
    private readonly HttpMessageHandler? customHandler;
    private readonly bool ownsHttp;
    private readonly bool allowLoopbackHttpForTests;
    private HttpClient http;
    private OmniPushConfig config;
    private string lastStatus = "Not configured";

    public event Action<string>? Log;

    public OmniPushProvisioningService(
        OmniPushConfig initialConfig,
        string configFilePath,
        IOmniPushSecretStore? secretStore = null,
        HttpMessageHandler? httpHandler = null,
        bool allowLoopbackHttpForTests = false)
    {
        this.configPath = configFilePath;
        this.secrets = secretStore ?? (OperatingSystem.IsWindows()
            ? new WindowsOmniPushSecretStore()
            : new InMemoryOmniPushSecretStore());
        this.customHandler = httpHandler;
        this.allowLoopbackHttpForTests = allowLoopbackHttpForTests;
        this.config = LoadPersistedOrInitial(configFilePath, initialConfig);
        this.ownsHttp = httpHandler is null;
        this.http = BuildHttpClient(this.config.CaDerBase64, httpHandler);
        this.lastStatus = ComputeIdleStatus(this.config);
    }

    public bool IsEnabled
    {
        get { lock (gate) return config.Enabled; }
    }

    public OmniPushStatusSnapshot GetStatus()
    {
        lock (gate)
        {
            return new OmniPushStatusSnapshot(
                Enabled: config.Enabled,
                ServerUrls: [.. config.ServerUrls],
                HasAdminToken: !string.IsNullOrWhiteSpace(secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)),
                HasDeskKey: IsHex64(secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)),
                EnableSignals: config.EnableSignals,
                BatteryIntervalSec: config.BatteryIntervalSec,
                CaDerBase64: config.CaDerBase64,
                SpkiSha256Base64: config.SpkiSha256Base64,
                LastStatus: lastStatus);
        }
    }

    public OmniPushStatusSnapshot UpdateSettings(OmniPushSettingsUpdateRequest update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.BatteryIntervalSec is < 15 or > 600)
            throw new InvalidDataException("Battery interval must be between 15 and 600 seconds.");

        string[] normalizedUrls = (update.ServerUrls ?? [])
            .Select(u => u?.Trim().TrimEnd('/') ?? "")
            .Where(u => u.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalizedUrls.Length > 8 || normalizedUrls.Any(u => !HostConfig.IsValidHttpsOrigin(u, allowLoopbackHttpForTests)))
            throw new InvalidDataException("Server URLs must contain up to 8 valid HTTPS origins (no path, query, or credentials).");

        if (update.Enabled && normalizedUrls.Length == 0)
            throw new InvalidDataException("At least one Relay HTTPS origin is required when OmniPush is enabled.");

        string? caDer;
        if (update.CaDerBase64 is null)
        {
            lock (gate) caDer = config.CaDerBase64;
        }
        else if (string.IsNullOrWhiteSpace(update.CaDerBase64))
        {
            caDer = null;
        }
        else
        {
            caDer = update.CaDerBase64.Trim();
            try { _ = Convert.FromBase64String(caDer); }
            catch (FormatException) { throw new InvalidDataException("CA DER must be valid base64."); }
        }

        string? spki;
        if (update.SpkiSha256Base64 is null)
        {
            lock (gate) spki = config.SpkiSha256Base64;
        }
        else
        {
            spki = string.IsNullOrWhiteSpace(update.SpkiSha256Base64) ? null : update.SpkiSha256Base64.Trim();
        }

        if (!string.IsNullOrWhiteSpace(update.AdminToken))
        {
            string trimmedToken = update.AdminToken.Trim();
            if (!secrets.SaveSecret(OmniPushSecretKeys.AdminToken, trimmedToken))
                throw new InvalidOperationException("Failed to save OmniPush Admin Token to credential store.");
        }

        if (update.GenerateDeskKey)
        {
            string generated = GenerateHexKey32();
            if (!secrets.SaveSecret(OmniPushSecretKeys.DeskKey, generated))
                throw new InvalidOperationException("Failed to save generated OmniPush Desk Key to credential store.");
        }
        else if (!string.IsNullOrWhiteSpace(update.DeskKey))
        {
            string trimmedDesk = update.DeskKey.Trim().ToLowerInvariant();
            if (!IsHex64(trimmedDesk))
                throw new InvalidDataException("Desk Key must be exactly 64 hexadecimal characters (32 bytes).");
            if (!secrets.SaveSecret(OmniPushSecretKeys.DeskKey, trimmedDesk))
                throw new InvalidOperationException("Failed to save OmniPush Desk Key to credential store.");
        }

        var next = new OmniPushConfig
        {
            Enabled = update.Enabled,
            ServerUrls = normalizedUrls,
            CaDerBase64 = caDer,
            SpkiSha256Base64 = spki,
            EnableSignals = update.EnableSignals,
            BatteryIntervalSec = update.BatteryIntervalSec
        };

        if (next.Enabled)
        {
            if (string.IsNullOrWhiteSpace(secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)))
                throw new InvalidDataException("Admin Token is required when enabling OmniPush.");
            if (!IsHex64(secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)))
                throw new InvalidDataException("Desk Key (64 hex chars) is required when enabling OmniPush.");
        }

        PersistConfig(configPath, next);

        lock (gate)
        {
            bool rebuildHttp = customHandler is null && !string.Equals(config.CaDerBase64, next.CaDerBase64, StringComparison.Ordinal);
            config = next;
            if (rebuildHttp)
            {
                var old = http;
                http = BuildHttpClient(next.CaDerBase64, null);
                old.Dispose();
            }
            lastStatus = ComputeIdleStatus(next);
        }

        return GetStatus();
    }

    public async Task<OmniPushProvisionResult> ProvisionReceiverAsync(
        string backThreadDeviceId,
        string deviceName,
        CancellationToken ct)
    {
        OmniPushConfig cfg;
        HttpClient client;
        lock (gate)
        {
            cfg = config;
            client = http;
        }

        if (!cfg.Enabled)
            return new OmniPushProvisionResult("disabled", null);

        string? adminToken = secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)?.Trim();
        string? deskKey = secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)?.Trim().ToLowerInvariant();
        if (cfg.ServerUrls.Length == 0 || string.IsNullOrWhiteSpace(adminToken) || !IsHex64(deskKey))
        {
            SetStatus("Incomplete configuration (missing Relay URL, Admin Token, or Desk Key)");
            return new OmniPushProvisionResult("disabled", null, "Incomplete OmniPush credentials");
        }

        string omniDeviceId = SanitizeDeviceId(backThreadDeviceId);
        string authSecret;
        do
        {
            authSecret = GenerateHexKey32();
        } while (string.Equals(authSecret, deskKey, StringComparison.OrdinalIgnoreCase));

        var reqBody = new OmniPushRegisterRequest(
            DeviceId: omniDeviceId,
            Role: "receiver",
            TrustZone: "desk",
            AllowedZones: ["desk"],
            AuthSecretHashOrHex: authSecret);
        string json = JsonSerializer.Serialize(reqBody, HostJsonContext.Default.OmniPushRegisterRequest);

        var registeredOrigins = new List<string>(cfg.ServerUrls.Length);
        string? primaryError = null;
        for (int i = 0; i < cfg.ServerUrls.Length; i++)
        {
            string origin = cfg.ServerUrls[i].TrimEnd('/');
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{origin}/v1/admin/devices");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    registeredOrigins.Add(origin);
                }
                else
                {
                    string err = $"HTTP {(int)resp.StatusCode} from {origin}";
                    if (i == 0) primaryError = err;
                    Log?.Invoke($"OmniPush register failed on {origin}: {err}");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (i == 0) primaryError = ex.Message;
                Log?.Invoke($"OmniPush register error on {origin}: {ex.Message}");
            }
        }

        if (registeredOrigins.Count == 0 || primaryError is not null)
        {
            string msg = primaryError ?? "All OmniPush relays failed";
            SetStatus($"Relay unavailable ({msg})");
            return new OmniPushProvisionResult("unavailable", null, msg);
        }

        // Strict H11 isolation: NEVER include key_private in receiver provisioning bundles.
        var bundle = new OmniPushProvisionBundle(
            DeviceId: omniDeviceId,
            ServerUrls: registeredOrigins.ToArray(),
            AuthSecret: authSecret,
            KeyDesk: deskKey!,
            EnableSignals: cfg.EnableSignals,
            BatteryIntervalSec: cfg.BatteryIntervalSec,
            ApprovedWorkflows: [],
            CaDerBase64: cfg.CaDerBase64,
            SpkiSha256Base64: cfg.SpkiSha256Base64);

        SetStatus($"Provisioned {omniDeviceId} on {registeredOrigins.Count}/{cfg.ServerUrls.Length} relay(s)");
        return new OmniPushProvisionResult("provisioned", bundle);
    }

    public async Task RevokeReceiverAsync(string backThreadDeviceId, CancellationToken ct)
    {
        OmniPushConfig cfg;
        HttpClient client;
        lock (gate)
        {
            cfg = config;
            client = http;
        }

        if (!cfg.Enabled || cfg.ServerUrls.Length == 0)
            return;

        string? adminToken = secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)?.Trim();
        if (string.IsNullOrWhiteSpace(adminToken))
            return;

        string omniDeviceId = SanitizeDeviceId(backThreadDeviceId);
        string json = JsonSerializer.Serialize(new OmniPushRevokeRequest(omniDeviceId), HostJsonContext.Default.OmniPushRevokeRequest);

        foreach (string rawOrigin in cfg.ServerUrls)
        {
            string origin = rawOrigin.TrimEnd('/');
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{origin}/v1/admin/revoke");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    Log?.Invoke($"OmniPush revoke failed on {origin} for {omniDeviceId}: HTTP {(int)resp.StatusCode}");
                else
                    Log?.Invoke($"OmniPush revoked {omniDeviceId} on {origin}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log?.Invoke($"OmniPush revoke error on {origin} for {omniDeviceId}: {ex.Message}");
            }
        }
    }

    public async Task<OmniPushHealthSnapshot> CheckHealthAsync(CancellationToken ct)
    {
        OmniPushConfig cfg;
        HttpClient client;
        lock (gate)
        {
            cfg = config;
            client = http;
        }

        if (cfg.ServerUrls.Length == 0)
            return new OmniPushHealthSnapshot(false, [], "No relay URLs configured.");

        var list = new List<OmniPushOriginHealth>(cfg.ServerUrls.Length);
        foreach (string rawOrigin in cfg.ServerUrls)
        {
            string origin = rawOrigin.TrimEnd('/');
            try
            {
                using var resp = await client.GetAsync($"{origin}/v1/health", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    list.Add(new OmniPushOriginHealth(origin, true, body.Length > 160 ? body[..160] : body));
                }
                else
                {
                    list.Add(new OmniPushOriginHealth(origin, false, $"HTTP {(int)resp.StatusCode}"));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                list.Add(new OmniPushOriginHealth(origin, false, ex.Message));
            }
        }

        int ok = list.Count(x => x.Healthy);
        bool allOk = ok == list.Count && ok > 0;
        string summary = $"{ok}/{list.Count} relay(s) healthy";
        SetStatus(summary);
        return new OmniPushHealthSnapshot(allOk, list.ToArray(), summary);
    }

    public static string SanitizeDeviceId(string? backThreadDeviceId)
    {
        if (string.IsNullOrWhiteSpace(backThreadDeviceId))
            return "bt-iphone";

        var sb = new StringBuilder("bt-", 64);
        foreach (char raw in backThreadDeviceId.Trim().ToLowerInvariant())
        {
            if (sb.Length >= 64) break;
            bool allowed = (raw is >= 'a' and <= 'z') || (raw is >= '0' and <= '9') || raw is '.' or '_' or '-';
            sb.Append(allowed ? raw : '-');
        }
        return sb.Length > 3 ? sb.ToString() : "bt-iphone";
    }

    public static string GenerateHexKey32() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static bool IsHex64(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 64)
            return false;
        foreach (char c in value)
        {
            bool hex = (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    private void SetStatus(string status)
    {
        lock (gate) lastStatus = status;
    }

    private string ComputeIdleStatus(OmniPushConfig cfg)
    {
        if (!cfg.Enabled)
            return "Disabled";
        bool hasToken = !string.IsNullOrWhiteSpace(secrets.TryReadSecret(OmniPushSecretKeys.AdminToken));
        bool hasKey = IsHex64(secrets.TryReadSecret(OmniPushSecretKeys.DeskKey));
        if (cfg.ServerUrls.Length == 0 || !hasToken || !hasKey)
            return "Enabled (missing credentials or relay URL)";
        return $"Ready ({cfg.ServerUrls.Length} relay(s))";
    }

    private static OmniPushConfig LoadPersistedOrInitial(string path, OmniPushConfig initial)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = WireJson.Read<OmniPushConfig>(File.ReadAllText(path));
                if (loaded is not null)
                    return loaded;
            }
        }
        catch { }
        return initial;
    }

    private static void PersistConfig(string path, OmniPushConfig cfg)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, WireJson.String(cfg), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static HttpClient BuildHttpClient(string? caDerBase64, HttpMessageHandler? customHandler)
    {
        if (customHandler is not null)
            return new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(6) };

        var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(4) };
        if (!string.IsNullOrWhiteSpace(caDerBase64))
        {
            try
            {
                byte[] der = Convert.FromBase64String(caDerBase64);
                var pinnedRoot = X509CertificateLoader.LoadCertificate(der);
                handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
                {
                    if (errors == SslPolicyErrors.None)
                        return true;
                    if (cert is null)
                        return false;
                    using var leaf = new X509Certificate2(cert);
                    using var customChain = new X509Chain();
                    customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    customChain.ChainPolicy.CustomTrustStore.Add(pinnedRoot);
                    customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return customChain.Build(leaf);
                };
            }
            catch { }
        }
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(6) };
    }

    public void Dispose()
    {
        if (ownsHttp)
            http.Dispose();
    }
}
