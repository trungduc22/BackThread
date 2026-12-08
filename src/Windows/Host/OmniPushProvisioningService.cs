using System.Net;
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
    string LastStatus,
    string Mode = "builtin",
    int BuiltInPort = 23454,
    bool BuiltInRunning = false,
    int ActiveStreams = 0,
    int RegisteredDevices = 0,
    string[]? ConnectedDeviceIds = null,
    string[]? ActiveUrls = null);

public sealed record OmniPushSettingsUpdateRequest(
    bool Enabled,
    string[] ServerUrls,
    string? AdminToken = null,
    string? DeskKey = null,
    bool GenerateDeskKey = false,
    bool EnableSignals = false,
    int BatteryIntervalSec = 90,
    string? CaDerBase64 = null,
    string? SpkiSha256Base64 = null,
    string? Mode = null);

public sealed record OmniPushOriginHealth(string Origin, bool Healthy, string Detail);

public sealed record OmniPushHealthSnapshot(
    bool Healthy,
    OmniPushOriginHealth[] Origins,
    string Summary,
    bool TestAlertSent = false,
    int ActiveStreams = 0,
    int RegisteredDevices = 0,
    bool BackThreadPeerNotified = false,
    string[]? ConnectedDeviceIds = null);

public sealed record OmniPushAlertDispatchResult(
    bool Sent,
    string Summary,
    int ActiveStreamsDelivered);

/// <summary>
/// Manages OmniPush configuration, DPAPI-protected credentials, embedded zero-config local relay hosting,
/// receiver registration during BackThread QR/USB pairing, revocation synchronization, and alert dispatch.
/// </summary>
public sealed class OmniPushProvisioningService : IDisposable
{
    private readonly Lock gate = new();
    private readonly string configPath;
    private readonly string dataDirectory;
    private readonly IOmniPushSecretStore secrets;
    private readonly HttpMessageHandler? customHandler;
    private readonly bool ownsHttp;
    private readonly bool allowLoopbackHttpForTests;
    private readonly IPAddress builtInBindAddress;
    private BuiltInOmniPushRelay? builtInRelay;
    private HttpClient http;
    private OmniPushConfig config;
    private string lastStatus = "Not configured";
    private bool externalSenderRegistered;

    public event Action<string>? Log;

    public OmniPushProvisioningService(
        OmniPushConfig initialConfig,
        string configFilePath,
        IOmniPushSecretStore? secretStore = null,
        HttpMessageHandler? httpHandler = null,
        bool allowLoopbackHttpForTests = false,
        bool enableBuiltInByDefault = false,
        IPAddress? builtInBindAddress = null)
    {
        this.configPath = configFilePath;
        this.dataDirectory = Path.GetDirectoryName(Path.GetFullPath(configFilePath)) ?? AppContext.BaseDirectory;
        this.secrets = secretStore ?? (OperatingSystem.IsWindows()
            ? new WindowsOmniPushSecretStore()
            : new InMemoryOmniPushSecretStore());
        this.customHandler = httpHandler;
        this.allowLoopbackHttpForTests = allowLoopbackHttpForTests;
        this.builtInBindAddress = builtInBindAddress ?? IPAddress.Any;
        this.config = LoadPersistedOrInitial(configFilePath, initialConfig, enableBuiltInByDefault);
        this.ownsHttp = httpHandler is null;
        this.http = BuildHttpClient(this.config.CaDerBase64, httpHandler);

        if (this.config.Enabled && IsBuiltIn(this.config))
            EnsureBuiltInSecrets();

        this.lastStatus = ComputeIdleStatus(this.config);
    }

    public bool IsEnabled
    {
        get { lock (gate) return config.Enabled; }
    }

    public bool IsBuiltInMode
    {
        get { lock (gate) return IsBuiltIn(config); }
    }

    public void EnsureStartedIfEnabled()
    {
        OmniPushConfig cfg;
        lock (gate) cfg = config;
        if (!cfg.Enabled || !IsBuiltIn(cfg))
            return;
        _ = EnsureBuiltInRelayStarted();
    }

    public OmniPushStatusSnapshot GetStatus()
    {
        lock (gate)
        {
            string mode = NormalizeMode(config);
            bool builtIn = mode == "builtin";
            BuiltInOmniPushRelay? relay = builtIn ? builtInRelay : null;
            string[] activeUrls = builtIn
                ? (relay is { IsRunning: true } ? relay.GetServerOrigins() : BuildPlannedBuiltInOrigins(config.BuiltInPort))
                : [.. config.ServerUrls];

            return new OmniPushStatusSnapshot(
                Enabled: config.Enabled,
                ServerUrls: [.. config.ServerUrls],
                HasAdminToken: !string.IsNullOrWhiteSpace(secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)),
                HasDeskKey: IsHex64(secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)),
                EnableSignals: config.EnableSignals,
                BatteryIntervalSec: config.BatteryIntervalSec,
                CaDerBase64: builtIn && relay is not null ? relay.CaDerBase64 : config.CaDerBase64,
                SpkiSha256Base64: config.SpkiSha256Base64,
                LastStatus: lastStatus,
                Mode: mode,
                BuiltInPort: relay is { IsRunning: true } ? relay.Port : config.BuiltInPort,
                BuiltInRunning: relay is { IsRunning: true },
                ActiveStreams: relay?.ActiveStreamCount ?? 0,
                RegisteredDevices: relay?.RegisteredDeviceCount ?? 0,
                ConnectedDeviceIds: relay?.ConnectedDeviceIds ?? [],
                ActiveUrls: activeUrls);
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

        string currentMode;
        int builtInPort;
        lock (gate)
        {
            currentMode = NormalizeMode(config);
            builtInPort = config.BuiltInPort;
        }

        string targetMode;
        if (!string.IsNullOrWhiteSpace(update.Mode))
        {
            string m = update.Mode.Trim().ToLowerInvariant();
            if (m is not ("builtin" or "external"))
                throw new InvalidDataException("OmniPush mode must be 'builtin' or 'external'.");
            targetMode = m;
        }
        else
        {
            targetMode = normalizedUrls.Length > 0 || (currentMode == "external" && update.Enabled)
                ? "external"
                : "builtin";
        }

        if (update.Enabled && targetMode == "external" && normalizedUrls.Length == 0)
            throw new InvalidDataException("At least one Relay HTTPS origin is required when OmniPush is enabled in external mode.");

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
            builtInRelay?.UpdateAdminToken(trimmedToken);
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

        if (targetMode == "builtin" && update.Enabled)
            EnsureBuiltInSecrets();

        var next = new OmniPushConfig
        {
            Enabled = update.Enabled,
            Mode = targetMode,
            BuiltInPort = builtInPort,
            ServerUrls = normalizedUrls,
            CaDerBase64 = caDer,
            SpkiSha256Base64 = spki,
            EnableSignals = update.EnableSignals,
            BatteryIntervalSec = update.BatteryIntervalSec
        };

        if (next.Enabled && targetMode == "external")
        {
            if (string.IsNullOrWhiteSpace(secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)))
                throw new InvalidDataException("Admin Token is required when enabling OmniPush.");
            if (!IsHex64(secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)))
                throw new InvalidDataException("Desk Key (64 hex chars) is required when enabling OmniPush.");
        }

        PersistConfig(configPath, next);

        BuiltInOmniPushRelay? toStop = null;
        lock (gate)
        {
            bool rebuildHttp = customHandler is null && !string.Equals(config.CaDerBase64, next.CaDerBase64, StringComparison.Ordinal);
            config = next;
            externalSenderRegistered = false;
            if (rebuildHttp)
            {
                var old = http;
                http = BuildHttpClient(next.CaDerBase64, null);
                old.Dispose();
            }
            if (!next.Enabled || targetMode != "builtin")
            {
                toStop = builtInRelay;
                builtInRelay = null;
            }
            lastStatus = ComputeIdleStatus(next);
        }

        if (toStop is not null)
        {
            try { toStop.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }

        if (next.Enabled && targetMode == "builtin")
            _ = EnsureBuiltInRelayStarted();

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

        string omniDeviceId = SanitizeDeviceId(backThreadDeviceId);

        if (IsBuiltIn(cfg))
        {
            var (_, deskKey, _) = EnsureBuiltInSecrets();
            var relay = EnsureBuiltInRelayStarted();
            string builtInAuth = GenerateDistinctAuthSecret(deskKey);
            relay.RegisterDevice(omniDeviceId, builtInAuth);

            string[] origins = relay.GetServerOrigins();
            var bundle = new OmniPushProvisionBundle(
                DeviceId: omniDeviceId,
                ServerUrls: origins,
                AuthSecret: builtInAuth,
                KeyDesk: deskKey,
                EnableSignals: cfg.EnableSignals,
                BatteryIntervalSec: cfg.BatteryIntervalSec,
                ApprovedWorkflows: [],
                CaDerBase64: relay.CaDerBase64,
                SpkiSha256Base64: null);

            SetStatus($"Built-in relay ready ({origins.Length} LAN URL(s), provisioned {omniDeviceId})");
            return new OmniPushProvisionResult("provisioned", bundle);
        }

        string? adminToken = secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)?.Trim();
        string? deskKeyExt = secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)?.Trim().ToLowerInvariant();
        if (cfg.ServerUrls.Length == 0 || string.IsNullOrWhiteSpace(adminToken) || !IsHex64(deskKeyExt))
        {
            SetStatus("Incomplete configuration (missing Relay URL, Admin Token, or Desk Key)");
            return new OmniPushProvisionResult("disabled", null, "Incomplete OmniPush credentials");
        }

        string authSecret = GenerateDistinctAuthSecret(deskKeyExt!);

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
        var extBundle = new OmniPushProvisionBundle(
            DeviceId: omniDeviceId,
            ServerUrls: registeredOrigins.ToArray(),
            AuthSecret: authSecret,
            KeyDesk: deskKeyExt!,
            EnableSignals: cfg.EnableSignals,
            BatteryIntervalSec: cfg.BatteryIntervalSec,
            ApprovedWorkflows: [],
            CaDerBase64: cfg.CaDerBase64,
            SpkiSha256Base64: cfg.SpkiSha256Base64);

        SetStatus($"Provisioned {omniDeviceId} on {registeredOrigins.Count}/{cfg.ServerUrls.Length} relay(s)");
        return new OmniPushProvisionResult("provisioned", extBundle);
    }

    public async Task RevokeReceiverAsync(string backThreadDeviceId, CancellationToken ct)
    {
        OmniPushConfig cfg;
        HttpClient client;
        BuiltInOmniPushRelay? relay;
        lock (gate)
        {
            cfg = config;
            client = http;
            relay = builtInRelay;
        }

        string omniDeviceId = SanitizeDeviceId(backThreadDeviceId);

        if (IsBuiltIn(cfg))
        {
            if (relay is not null && relay.RevokeDevice(omniDeviceId))
                Log?.Invoke($"OmniPush revoked {omniDeviceId} on built-in relay");
            return;
        }

        if (!cfg.Enabled || cfg.ServerUrls.Length == 0)
            return;

        string? adminToken = secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)?.Trim();
        if (string.IsNullOrWhiteSpace(adminToken))
            return;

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

    public async Task<OmniPushAlertDispatchResult> SendAlertAsync(
        string appId,
        string appName,
        string title,
        string body,
        string category = "windows.toast",
        int priority = 1,
        bool redactWhenLocked = true,
        CancellationToken ct = default,
        string? subtitle = null)
    {
        OmniPushConfig cfg;
        HttpClient client;
        lock (gate)
        {
            cfg = config;
            client = http;
        }

        if (!cfg.Enabled)
            return new OmniPushAlertDispatchResult(false, "OmniPush is disabled.", 0);

        if (IsBuiltIn(cfg))
        {
            var (_, deskKey, senderSecret) = EnsureBuiltInSecrets();
            var relay = EnsureBuiltInRelayStarted();
            var receipt = relay.PushAlert(
                senderId: "backthread-pc",
                senderAuthSecretHex: senderSecret,
                deskKey: Convert.FromHexString(deskKey),
                appId: appId,
                appName: appName,
                title: title,
                body: body,
                category: category,
                priority: priority,
                redactWhenLocked: redactWhenLocked,
                subtitle: subtitle);

            string summary = receipt.ActiveStreamsDelivered > 0
                ? $"Delivered to {receipt.ActiveStreamsDelivered} connected iPhone(s)"
                : $"Queued (#{receipt.Seq}); waiting for iPhone OmniPush connection";
            return new OmniPushAlertDispatchResult(receipt.Accepted, summary, receipt.ActiveStreamsDelivered);
        }

        string? adminToken = secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)?.Trim();
        string? deskKeyExt = secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)?.Trim().ToLowerInvariant();
        if (cfg.ServerUrls.Length == 0 || !IsHex64(deskKeyExt))
            return new OmniPushAlertDispatchResult(false, "OmniPush external configuration incomplete.", 0);

        string extSenderSecret = EnsureSenderSecret();
        if (!string.IsNullOrWhiteSpace(adminToken) && !externalSenderRegistered)
        {
            var senderReg = new OmniPushRegisterRequest("backthread-pc", "sender", "desk", ["desk"], extSenderSecret);
            string regJson = JsonSerializer.Serialize(senderReg, HostJsonContext.Default.OmniPushRegisterRequest);
            bool anyReg = false;
            foreach (string rawOrigin in cfg.ServerUrls)
            {
                string origin = rawOrigin.TrimEnd('/');
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{origin}/v1/admin/devices");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
                    req.Content = new StringContent(regJson, Encoding.UTF8, "application/json");
                    using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                        anyReg = true;
                }
                catch { }
            }
            if (anyReg)
                lock (gate) externalSenderRegistered = true;
        }

        var (_, envJson) = BuiltInOmniPushRelay.CreateEncryptedAlertEnvelope(
            seq: 0,
            tsUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            senderId: "backthread-pc",
            senderAuthSecretHex: extSenderSecret,
            deskKey: Convert.FromHexString(deskKeyExt!),
            appId: appId,
            appName: appName,
            title: title,
            body: body,
            category: category,
            priority: priority,
            redactWhenLocked: redactWhenLocked,
            subtitle: subtitle);

        int sentOrigins = 0;
        string? firstErr = null;
        foreach (string rawOrigin in cfg.ServerUrls)
        {
            string origin = rawOrigin.TrimEnd('/');
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{origin}/v1/push");
                req.Content = new StringContent(envJson, Encoding.UTF8, "application/json");
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    sentOrigins++;
                else
                    firstErr ??= $"HTTP {(int)resp.StatusCode} from {origin}";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                firstErr ??= ex.Message;
            }
        }

        return sentOrigins > 0
            ? new OmniPushAlertDispatchResult(true, $"Pushed via {sentOrigins}/{cfg.ServerUrls.Length} external relay(s)", sentOrigins)
            : new OmniPushAlertDispatchResult(false, firstErr ?? "External push failed", 0);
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

        if (IsBuiltIn(cfg))
        {
            if (!cfg.Enabled)
                return new OmniPushHealthSnapshot(false, [], "Built-in OmniPush sync is disabled.");

            var relay = EnsureBuiltInRelayStarted();
            string[] origins = relay.GetServerOrigins();
            int streams = relay.ActiveStreamCount;
            int reg = relay.RegisteredDeviceCount;
            string[] connected = relay.ConnectedDeviceIds;
            var originList = origins
                .Select(o => new OmniPushOriginHealth(o, true, streams > 0 ? $"Connected ({streams} stream(s))" : "Listening for QR pairing"))
                .ToArray();
            string summary = streams > 0
                ? $"Built-in relay ready · {streams} iPhone connected"
                : $"Built-in relay ready ({origins.FirstOrDefault() ?? "LAN"}) · Waiting for QR scan";
            SetStatus(summary);
            return new OmniPushHealthSnapshot(
                Healthy: true,
                Origins: originList,
                Summary: summary,
                ActiveStreams: streams,
                RegisteredDevices: reg,
                ConnectedDeviceIds: connected);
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
        string extSummary = $"{ok}/{list.Count} relay(s) healthy";
        SetStatus(extSummary);
        return new OmniPushHealthSnapshot(allOk, list.ToArray(), extSummary);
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

    private BuiltInOmniPushRelay EnsureBuiltInRelayStarted()
    {
        var (adminToken, _, _) = EnsureBuiltInSecrets();
        lock (gate)
        {
            if (builtInRelay is not null && builtInRelay.IsRunning)
                return builtInRelay;

            var relay = new BuiltInOmniPushRelay(dataDirectory, config.BuiltInPort, adminToken, builtInBindAddress);
            relay.Log += msg => Log?.Invoke(msg);
            relay.Start();
            builtInRelay = relay;
            lastStatus = ComputeIdleStatus(config);
            return relay;
        }
    }

    private (string AdminToken, string DeskKey, string SenderSecret) EnsureBuiltInSecrets()
    {
        string? adminToken = secrets.TryReadSecret(OmniPushSecretKeys.AdminToken)?.Trim();
        if (string.IsNullOrWhiteSpace(adminToken))
        {
            adminToken = "bt-adm-" + GenerateHexKey32();
            if (!secrets.SaveSecret(OmniPushSecretKeys.AdminToken, adminToken))
                throw new InvalidOperationException("Failed to initialize OmniPush Admin Token.");
        }

        string? deskKey = secrets.TryReadSecret(OmniPushSecretKeys.DeskKey)?.Trim().ToLowerInvariant();
        if (!IsHex64(deskKey))
        {
            deskKey = GenerateHexKey32();
            if (!secrets.SaveSecret(OmniPushSecretKeys.DeskKey, deskKey))
                throw new InvalidOperationException("Failed to initialize OmniPush Desk Key.");
        }

        string senderSecret = EnsureSenderSecret(deskKey);
        return (adminToken, deskKey!, senderSecret);
    }

    private string EnsureSenderSecret(string? avoidHex = null)
    {
        string? senderSecret = secrets.TryReadSecret(OmniPushSecretKeys.BuiltInSenderSecret)?.Trim().ToLowerInvariant();
        if (!IsHex64(senderSecret) || string.Equals(senderSecret, avoidHex, StringComparison.OrdinalIgnoreCase))
        {
            senderSecret = GenerateDistinctAuthSecret(avoidHex ?? "");
            if (!secrets.SaveSecret(OmniPushSecretKeys.BuiltInSenderSecret, senderSecret))
                throw new InvalidOperationException("Failed to initialize OmniPush sender key.");
        }
        return senderSecret!;
    }

    private static string GenerateDistinctAuthSecret(string deskKey)
    {
        string auth;
        do
        {
            auth = GenerateHexKey32();
        } while (string.Equals(auth, deskKey, StringComparison.OrdinalIgnoreCase));
        return auth;
    }

    private static string NormalizeMode(OmniPushConfig cfg)
    {
        if (string.Equals(cfg.Mode, "external", StringComparison.OrdinalIgnoreCase))
            return "external";
        if (string.Equals(cfg.Mode, "builtin", StringComparison.OrdinalIgnoreCase))
            return "builtin";
        return cfg.ServerUrls.Length > 0 ? "external" : "builtin";
    }

    private static bool IsBuiltIn(OmniPushConfig cfg) => NormalizeMode(cfg) == "builtin";

    private string[] BuildPlannedBuiltInOrigins(int port)
    {
        int p = port > 0 ? port : 23454;
        if (IPAddress.IsLoopback(builtInBindAddress))
            return [$"https://127.0.0.1:{p}"];
        var ips = LanNetworkDiscovery.GetReachableAddresses()
            .Where(h => IPAddress.TryParse(h, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Select(h => $"https://{h}:{p}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ips.Length > 0 ? ips : [$"https://127.0.0.1:{p}"];
    }

    private void SetStatus(string status)
    {
        lock (gate) lastStatus = status;
    }

    private string ComputeIdleStatus(OmniPushConfig cfg)
    {
        if (!cfg.Enabled)
            return "Disabled";
        if (IsBuiltIn(cfg))
        {
            int streams = builtInRelay?.ActiveStreamCount ?? 0;
            return streams > 0
                ? $"Built-in ready ({streams} connected)"
                : "Built-in ready (auto-pairs on QR)";
        }
        bool hasToken = !string.IsNullOrWhiteSpace(secrets.TryReadSecret(OmniPushSecretKeys.AdminToken));
        bool hasKey = IsHex64(secrets.TryReadSecret(OmniPushSecretKeys.DeskKey));
        if (cfg.ServerUrls.Length == 0 || !hasToken || !hasKey)
            return "Enabled (missing credentials or relay URL)";
        return $"Ready ({cfg.ServerUrls.Length} relay(s))";
    }

    private static OmniPushConfig LoadPersistedOrInitial(string path, OmniPushConfig initial, bool enableBuiltInByDefault)
    {
        try
        {
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path);
                var loaded = WireJson.Read<OmniPushConfig>(raw);
                if (loaded is not null)
                {
                    // Migrate legacy unconfigured disabled config (no explicit "mode" key) to zero-config built-in mode.
                    bool hasExplicitMode = raw.Contains("\"mode\"", StringComparison.OrdinalIgnoreCase);
                    if (enableBuiltInByDefault && !hasExplicitMode && !loaded.Enabled && loaded.ServerUrls.Length == 0)
                    {
                        var migrated = loaded with { Enabled = true, Mode = "builtin" };
                        PersistConfig(path, migrated);
                        return migrated;
                    }
                    return loaded;
                }
            }
        }
        catch { }

        if (enableBuiltInByDefault && !initial.Enabled && initial.ServerUrls.Length == 0)
        {
            var auto = initial with { Enabled = true, Mode = "builtin" };
            PersistConfig(path, auto);
            return auto;
        }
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
        BuiltInOmniPushRelay? relay;
        lock (gate)
        {
            relay = builtInRelay;
            builtInRelay = null;
        }
        if (relay is not null)
        {
            try { relay.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
        if (ownsHttp)
            http.Dispose();
    }
}
