using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using BackThread.Transport;

namespace BackThread.Host;

internal sealed record OmniPushWireEnvelope(
    [property: JsonPropertyName("v")] int V,
    [property: JsonPropertyName("msg_id")] string MsgId,
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("ts_unix")] long TsUnix,
    [property: JsonPropertyName("sender_id")] string SenderId,
    [property: JsonPropertyName("target_group")] string TargetGroup,
    [property: JsonPropertyName("trust_zone")] string TrustZone,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("dedup_hash")] string DedupHash,
    [property: JsonPropertyName("ttl_sec")] int TtlSec,
    [property: JsonPropertyName("nonce_b64")] string NonceB64,
    [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
    [property: JsonPropertyName("tag_b64")] string TagB64,
    [property: JsonPropertyName("mac_b64")] string MacB64);

internal sealed record OmniPushWireHelloAck(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("server_time")] long ServerTime,
    [property: JsonPropertyName("latest_seq")] long LatestSeq,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("trust_zone")] string TrustZone);

internal sealed record OmniPushWireHealth(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("protocol")] string Protocol,
    [property: JsonPropertyName("server_time")] long ServerTime,
    [property: JsonPropertyName("devices")] int Devices,
    [property: JsonPropertyName("active_streams")] int ActiveStreams);

internal sealed record OmniPushAdminDeviceReply(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("revoked")] bool Revoked);

internal sealed record OmniPushAlertAction(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("signal_action")] string SignalAction);

internal sealed record OmniPushWireAlertPayload(
    [property: JsonPropertyName("app_id")] string AppId,
    [property: JsonPropertyName("app_name")] string AppName,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("redact_when_locked")] bool RedactWhenLocked,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("actions")] OmniPushAlertAction[] Actions);

internal sealed record BuiltInRelayDeviceState(
    string DeviceId,
    string Role,
    string TrustZone,
    string AuthSecretHex,
    bool Revoked);

internal sealed record BuiltInRelayPersistedState(
    long LatestSeq,
    BuiltInRelayDeviceState[] Devices);

internal sealed record BuiltInPushReceipt(
    bool Accepted,
    long Seq,
    string MsgId,
    int ActiveStreamsDelivered);

/// <summary>
/// Embedded zero-config TLS/WebSocket OmniPush wire-v1 relay hosted directly inside BackThread.
/// Allows iPhone devices with the OmniPush tweak to auto-connect on BackThread QR pairing with no external server.
/// </summary>
internal sealed class BuiltInOmniPushRelay : IAsyncDisposable
{
    private const int MaxStoredEnvelopes = 64;
    private const int ClockSkewSec = 120;
    private static readonly byte[] WebSocketGuidSuffix = Encoding.ASCII.GetBytes("258EAFA5-E914-47DA-95CA-C5AB0DC85B11");

    private sealed record StoredEnvelope(long Seq, long ExpiresUnix, string Json);

    private sealed class StreamClient(string deviceId)
    {
        public string DeviceId { get; } = deviceId;
        public Channel<string> Outbound { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        public CancellationTokenSource? SessionCts { get; set; }

        public void Close(string reason)
        {
            Outbound.Writer.TryComplete();
            try { SessionCts?.Cancel(); } catch { }
        }
    }

    private readonly Lock gate = new();
    private readonly string statePath;
    private readonly string caCertPath;
    private readonly IPAddress bindAddress;
    private readonly int requestedPort;
    private readonly Dictionary<string, BuiltInRelayDeviceState> devices = new(StringComparer.Ordinal);
    private readonly List<StoredEnvelope> backlog = [];
    private readonly HashSet<StreamClient> activeStreams = [];
    private readonly List<Task> connectionTasks = [];
    private readonly SemaphoreSlim connectionSlots = new(24, 24);
    private readonly CancellationTokenSource stopCts = new();

    private TcpListener? listener;
    private Task? acceptLoop;
    private X509Certificate2? caCert;
    private X509Certificate2? leafCert;
    private string? cachedSanSignature;
    private long latestSeq;
    private string adminToken;

    public event Action<string>? Log;

    public BuiltInOmniPushRelay(
        string dataDirectory,
        int port,
        string adminToken,
        IPAddress? bindAddress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(adminToken);

        Directory.CreateDirectory(dataDirectory);
        this.statePath = Path.Combine(dataDirectory, "omnipush-relay-state.json");
        this.caCertPath = Path.Combine(dataDirectory, "omnipush-ca.pfx");
        this.requestedPort = port is >= 0 and <= 65535 ? port : 23454;
        this.bindAddress = bindAddress ?? IPAddress.Any;
        this.adminToken = adminToken;

        caCert = LoadOrCreateCaCertificate(caCertPath, Environment.MachineName);
        LoadState();
    }

    public bool IsRunning => listener is not null && !stopCts.IsCancellationRequested;

    public int Port => listener is not null ? ((IPEndPoint)listener.LocalEndpoint).Port : requestedPort;

    public string CaDerBase64
    {
        get
        {
            lock (gate)
                return Convert.ToBase64String(caCert!.RawData);
        }
    }

    public int ActiveStreamCount
    {
        get { lock (gate) return activeStreams.Count; }
    }

    public int RegisteredDeviceCount
    {
        get { lock (gate) return devices.Values.Count(d => !d.Revoked); }
    }

    public string[] ConnectedDeviceIds
    {
        get { lock (gate) return activeStreams.Select(s => s.DeviceId).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray(); }
    }

    public void UpdateAdminToken(string token)
    {
        if (!string.IsNullOrWhiteSpace(token))
            lock (gate) adminToken = token.Trim();
    }

    public string[] GetServerOrigins()
    {
        int port = Port;
        if (IPAddress.IsLoopback(bindAddress))
            return [$"https://127.0.0.1:{port}"];

        var reachable = LanNetworkDiscovery.GetReachableAddresses()
            .Where(h => IPAddress.TryParse(h, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            .Select(h => $"https://{h}:{port}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (reachable.Count == 0)
            reachable.Add($"https://127.0.0.1:{port}");

        return reachable.ToArray();
    }

    public void Start()
    {
        if (acceptLoop is not null)
            return;

        TcpListener? bound = null;
        try
        {
            bound = new TcpListener(bindAddress, requestedPort);
            bound.Start(16);
        }
        catch (SocketException) when (requestedPort != 0)
        {
            bound?.Dispose();
            bound = new TcpListener(bindAddress, 0);
            bound.Start(16);
            Log?.Invoke($"Built-in OmniPush port {requestedPort} busy; bound fallback port {((IPEndPoint)bound.LocalEndpoint).Port}");
        }

        listener = bound;
        _ = GetOrRefreshServerLeafCertificate();
        acceptLoop = Task.Run(() => AcceptLoopAsync(stopCts.Token));
        Log?.Invoke($"Built-in OmniPush relay active on {string.Join(", ", GetServerOrigins())}");
    }

    public void RegisterDevice(string deviceId, string authSecretHex, string role = "receiver", string trustZone = "desk")
    {
        if (!IsValidDeviceId(deviceId))
            throw new InvalidDataException($"Invalid OmniPush device id: {deviceId}");
        if (!OmniPushProvisioningService.IsHex64(authSecretHex))
            throw new InvalidDataException("Invalid auth_secret hex.");

        lock (gate)
        {
            devices[deviceId] = new BuiltInRelayDeviceState(
                DeviceId: deviceId,
                Role: role,
                TrustZone: trustZone,
                AuthSecretHex: authSecretHex.ToLowerInvariant(),
                Revoked: false);

            foreach (var stream in activeStreams.Where(s => s.DeviceId == deviceId).ToArray())
                stream.Close("Device credentials rotated");

            SaveStateLocked();
        }
    }

    public bool RevokeDevice(string deviceId)
    {
        if (!IsValidDeviceId(deviceId))
            return false;

        lock (gate)
        {
            if (!devices.TryGetValue(deviceId, out var existing))
                return false;

            devices[deviceId] = existing with { Revoked = true };
            foreach (var stream in activeStreams.Where(s => s.DeviceId == deviceId).ToArray())
                stream.Close("Device revoked");

            SaveStateLocked();
            return true;
        }
    }

    public BuiltInPushReceipt PushAlert(
        string senderId,
        string senderAuthSecretHex,
        byte[] deskKey,
        string appId,
        string appName,
        string title,
        string body,
        string category = "windows.toast",
        int priority = 1,
        bool redactWhenLocked = true,
        int ttlSec = 180,
        string? subtitle = null,
        string? url = null)
    {
        long tsUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (envelope, _) = CreateEncryptedAlertEnvelope(
            seq: 0,
            tsUnix: tsUnix,
            senderId: senderId,
            senderAuthSecretHex: senderAuthSecretHex,
            deskKey: deskKey,
            appId: appId,
            appName: appName,
            title: title,
            body: body,
            category: category,
            priority: priority,
            redactWhenLocked: redactWhenLocked,
            ttlSec: ttlSec,
            subtitle: subtitle,
            url: url);

        long seq;
        string json;
        int delivered;
        lock (gate)
        {
            seq = ++latestSeq;
            var sequenced = envelope with { Seq = seq };
            json = JsonSerializer.Serialize(sequenced, HostJsonContext.Default.OmniPushWireEnvelope);
            long exp = tsUnix + Math.Clamp(ttlSec, 15, 86400);
            backlog.RemoveAll(b => b.ExpiresUnix <= tsUnix);
            backlog.Add(new StoredEnvelope(seq, exp, json));
            while (backlog.Count > MaxStoredEnvelopes)
                backlog.RemoveAt(0);

            SaveStateLocked();

            delivered = 0;
            foreach (var stream in activeStreams)
            {
                if (stream.Outbound.Writer.TryWrite(json))
                    delivered++;
            }
        }

        return new BuiltInPushReceipt(true, seq, envelope.MsgId, delivered);
    }

    internal static (OmniPushWireEnvelope Envelope, string Json) CreateEncryptedAlertEnvelope(
        long seq,
        long tsUnix,
        string senderId,
        string senderAuthSecretHex,
        byte[] deskKey,
        string appId,
        string appName,
        string title,
        string body,
        string category = "windows.toast",
        int priority = 1,
        bool redactWhenLocked = true,
        int ttlSec = 180,
        string? subtitle = null,
        string? url = null)
    {
        if (deskKey.Length != 32)
            throw new ArgumentException("Desk key must be 32 bytes.", nameof(deskKey));
        if (!OmniPushProvisioningService.IsHex64(senderAuthSecretHex))
            throw new ArgumentException("Sender secret must be 64 hex chars.", nameof(senderAuthSecretHex));

        string safeSender = SanitizeOpId(senderId, "backthread-pc");
        string safeAppId = SanitizeOpId(appId, "windows.notification");
        string safeAppName = ClampUtf8(string.IsNullOrWhiteSpace(appName) ? "BackThread" : appName.Trim(), 128);
        string safeTitle = ClampUtf8(title ?? "", 512);
        string safeSubtitle = ClampUtf8(subtitle ?? "", 512);
        string safeBody = ClampUtf8(body ?? "", 4096);
        string safeCategory = ClampUtf8(string.IsNullOrWhiteSpace(category) ? "windows.toast" : category.Trim(), 64);
        string safeUrl = !string.IsNullOrWhiteSpace(url) && url.StartsWith("https://", StringComparison.Ordinal) ? ClampUtf8(url.Trim(), 1024) : "";
        int clampedPriority = Math.Clamp(priority, 0, 3);
        int clampedTtl = Math.Clamp(ttlSec, 15, 86400);

        var alert = new OmniPushWireAlertPayload(
            AppId: safeAppId,
            AppName: safeAppName,
            Title: safeTitle,
            Subtitle: safeSubtitle,
            Body: safeBody,
            Url: safeUrl,
            Priority: clampedPriority,
            RedactWhenLocked: redactWhenLocked,
            Category: safeCategory,
            Actions: []);

        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(alert, HostJsonContext.Default.OmniPushWireAlertPayload);
        if (plainBytes.Length > 7600)
        {
            alert = alert with { Body = ClampUtf8(safeBody, 1024) };
            plainBytes = JsonSerializer.SerializeToUtf8Bytes(alert, HostJsonContext.Default.OmniPushWireAlertPayload);
        }

        string msgId = Guid.NewGuid().ToString("D");
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        string nonceB64 = Convert.ToBase64String(nonce);
        string targetGroup = "desk-all";
        string trustZone = "desk";
        string kind = "alert";
        string aad = $"1|{msgId}|{safeSender}|{targetGroup}|{trustZone}|{kind}|{tsUnix.ToString(CultureInfo.InvariantCulture)}";

        byte[] ciphertext = new byte[plainBytes.Length];
        byte[] tag = new byte[16];
        using (var aes = new AesGcm(deskKey, 16))
        {
            aes.Encrypt(nonce, plainBytes, ciphertext, tag, Encoding.UTF8.GetBytes(aad));
        }

        string ciphertextB64 = Convert.ToBase64String(ciphertext);
        string tagB64 = Convert.ToBase64String(tag);
        string dedupHash = Convert.ToHexStringLower(SHA256.HashData(plainBytes));
        string macInput = string.Create(CultureInfo.InvariantCulture,
            $"1|{msgId}|{tsUnix}|{safeSender}|{targetGroup}|{trustZone}|{kind}|{dedupHash}|{clampedTtl}|{nonceB64}|{ciphertextB64}|{tagB64}");
        string macB64 = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromHexString(senderAuthSecretHex), Encoding.UTF8.GetBytes(macInput)));

        var envelope = new OmniPushWireEnvelope(
            V: 1,
            MsgId: msgId,
            Seq: seq,
            TsUnix: tsUnix,
            SenderId: safeSender,
            TargetGroup: targetGroup,
            TrustZone: trustZone,
            Kind: kind,
            DedupHash: dedupHash,
            TtlSec: clampedTtl,
            NonceB64: nonceB64,
            CiphertextB64: ciphertextB64,
            TagB64: tagB64,
            MacB64: macB64);

        return (envelope, JsonSerializer.Serialize(envelope, HostJsonContext.Default.OmniPushWireEnvelope));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener is not null)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                tcp.NoDelay = true;
                if (!await connectionSlots.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    tcp.Dispose();
                    continue;
                }

                var acceptedTcp = tcp;
                tcp = null;
                lock (gate)
                {
                    connectionTasks.RemoveAll(t => t.IsCompleted);
                    connectionTasks.Add(HandleConnectionWrapperAsync(acceptedTcp, ct));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                tcp?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                tcp?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                tcp?.Dispose();
                Log?.Invoke("Built-in OmniPush accept error: " + ex.Message);
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task HandleConnectionWrapperAsync(TcpClient tcp, CancellationToken ct)
    {
        try
        {
            await HandleClientAsync(tcp, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log?.Invoke("Built-in OmniPush connection error: " + ex.Message);
        }
        finally
        {
            connectionSlots.Release();
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        using var _ = tcp;
        using var tlsTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tlsTimeout.CancelAfter(TimeSpan.FromSeconds(10));

        await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        var (serverLeaf, rootCa) = GetOrRefreshServerLeafCertificate();
        var certContext = SslStreamCertificateContext.Create(serverLeaf, new X509Certificate2Collection(rootCa), offline: true);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = certContext,
            ClientCertificateRequired = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, tlsTimeout.Token).ConfigureAwait(false);

        var request = await ReadHttpRequestAsync(ssl, tlsTimeout.Token).ConfigureAwait(false);
        if (request is null)
            return;

        if (request.Path == "/v1/health")
        {
            if (request.Method != "GET")
            {
                await WriteJsonResponseAsync(ssl, 405, """{"error":"METHOD_NOT_ALLOWED"}""", ct).ConfigureAwait(false);
                return;
            }
            OmniPushWireHealth health;
            lock (gate)
            {
                health = new OmniPushWireHealth(
                    Ok: true,
                    Protocol: "omnipush-wire-v1",
                    ServerTime: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Devices: devices.Count,
                    ActiveStreams: activeStreams.Count);
            }
            await WriteJsonResponseAsync(ssl, 200, JsonSerializer.Serialize(health, HostJsonContext.Default.OmniPushWireHealth), ct).ConfigureAwait(false);
            return;
        }

        if (request.Path == "/v1/admin/devices")
        {
            if (!VerifyAdminBearer(request))
            {
                await WriteJsonResponseAsync(ssl, 401, """{"error":"BAD_AUTH"}""", ct).ConfigureAwait(false);
                return;
            }
            if (request.Method != "POST")
            {
                await WriteJsonResponseAsync(ssl, 405, """{"error":"METHOD_NOT_ALLOWED"}""", ct).ConfigureAwait(false);
                return;
            }
            var reg = JsonSerializer.Deserialize(request.Body, HostJsonContext.Default.OmniPushRegisterRequest);
            if (reg is null || !IsValidDeviceId(reg.DeviceId) || !OmniPushProvisioningService.IsHex64(reg.AuthSecretHashOrHex))
            {
                await WriteJsonResponseAsync(ssl, 400, """{"error":"INVALID_DEVICE"}""", ct).ConfigureAwait(false);
                return;
            }
            RegisterDevice(reg.DeviceId, reg.AuthSecretHashOrHex, reg.Role, reg.TrustZone);
            string okJson = JsonSerializer.Serialize(new OmniPushAdminDeviceReply(reg.DeviceId, false), HostJsonContext.Default.OmniPushAdminDeviceReply);
            await WriteJsonResponseAsync(ssl, 200, okJson, ct).ConfigureAwait(false);
            return;
        }

        if (request.Path == "/v1/admin/revoke")
        {
            if (!VerifyAdminBearer(request))
            {
                await WriteJsonResponseAsync(ssl, 401, """{"error":"BAD_AUTH"}""", ct).ConfigureAwait(false);
                return;
            }
            if (request.Method != "POST")
            {
                await WriteJsonResponseAsync(ssl, 405, """{"error":"METHOD_NOT_ALLOWED"}""", ct).ConfigureAwait(false);
                return;
            }
            var rev = JsonSerializer.Deserialize(request.Body, HostJsonContext.Default.OmniPushRevokeRequest);
            if (rev is null || !IsValidDeviceId(rev.DeviceId))
            {
                await WriteJsonResponseAsync(ssl, 400, """{"error":"INVALID_DEVICE"}""", ct).ConfigureAwait(false);
                return;
            }
            if (!RevokeDevice(rev.DeviceId))
            {
                await WriteJsonResponseAsync(ssl, 404, """{"error":"UNKNOWN_DEVICE"}""", ct).ConfigureAwait(false);
                return;
            }
            string okJson = JsonSerializer.Serialize(new OmniPushAdminDeviceReply(rev.DeviceId, true), HostJsonContext.Default.OmniPushAdminDeviceReply);
            await WriteJsonResponseAsync(ssl, 200, okJson, ct).ConfigureAwait(false);
            return;
        }

        if (request.Path == "/v1/stream")
        {
            if (request.Method != "GET")
            {
                await WriteJsonResponseAsync(ssl, 405, """{"error":"METHOD_NOT_ALLOWED"}""", ct).ConfigureAwait(false);
                return;
            }
            await HandleWebSocketStreamAsync(ssl, request, ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonResponseAsync(ssl, 404, """{"error":"NOT_FOUND"}""", ct).ConfigureAwait(false);
    }

    private async Task HandleWebSocketStreamAsync(SslStream ssl, HttpRequestData req, CancellationToken ct)
    {
        if (!req.Headers.TryGetValue("sec-websocket-key", out string? wsKey) || string.IsNullOrWhiteSpace(wsKey) ||
            !req.Headers.TryGetValue("upgrade", out string? upgrade) || !string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonResponseAsync(ssl, 426, """{"error":"UPGRADE_REQUIRED"}""", ct).ConfigureAwait(false);
            return;
        }

        var query = ParseQueryString(req.Query);
        string deviceId = query["device_id"] ?? "";
        string afterText = query["after_seq"] ?? "";
        string tsText = query["ts"] ?? "";
        string macText = query["mac"] ?? "";

        if (!IsValidDeviceId(deviceId))
        {
            await WriteJsonResponseAsync(ssl, 400, """{"error":"INVALID_DEVICE"}""", ct).ConfigureAwait(false);
            return;
        }
        if (!long.TryParse(afterText, NumberStyles.None, CultureInfo.InvariantCulture, out long afterSeq) ||
            !long.TryParse(tsText, NumberStyles.None, CultureInfo.InvariantCulture, out long ts))
        {
            await WriteJsonResponseAsync(ssl, 400, """{"error":"INVALID_INTEGER"}""", ct).ConfigureAwait(false);
            return;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - ts) > ClockSkewSec)
        {
            await WriteJsonResponseAsync(ssl, 401, """{"error":"STALE"}""", ct).ConfigureAwait(false);
            return;
        }

        BuiltInRelayDeviceState? device;
        long currentLatestSeq;
        List<string> replayFrames;
        StreamClient? client = null;

        lock (gate)
        {
            devices.TryGetValue(deviceId, out device);
            if (device is null)
            {
                device = null;
                replayFrames = [];
                currentLatestSeq = 0;
            }
            else if (device.Revoked)
            {
                replayFrames = [];
                currentLatestSeq = 0;
            }
            else
            {
                currentLatestSeq = latestSeq;
                backlog.RemoveAll(b => b.ExpiresUnix <= now);
                replayFrames = backlog
                    .Where(b => b.Seq > afterSeq && b.ExpiresUnix > now)
                    .OrderBy(b => b.Seq)
                    .Select(b => b.Json)
                    .ToList();
            }
        }

        if (device is null)
        {
            await WriteJsonResponseAsync(ssl, 401, """{"error":"BAD_AUTH"}""", ct).ConfigureAwait(false);
            return;
        }
        if (device.Revoked)
        {
            await WriteJsonResponseAsync(ssl, 403, """{"error":"REVOKED"}""", ct).ConfigureAwait(false);
            return;
        }

        if (!VerifyStreamHmac(device.AuthSecretHex, $"STREAM\n{deviceId}\n{afterText}\n{tsText}", macText))
        {
            await WriteJsonResponseAsync(ssl, 401, """{"error":"BAD_AUTH"}""", ct).ConfigureAwait(false);
            return;
        }

        // Send minimal 101 Switching Protocols response matching OmniPush iOS client expectations:
        // No Sec-WebSocket-Extensions or Sec-WebSocket-Protocol headers.
        string accept = ComputeWebSocketAccept(wsKey.Trim());
        string upgradeResponse =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(upgradeResponse), ct).ConfigureAwait(false);
        await ssl.FlushAsync(ct).ConfigureAwait(false);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        client = new StreamClient(device.DeviceId) { SessionCts = sessionCts };

        var helloAck = new OmniPushWireHelloAck("hello_ack", now, currentLatestSeq, device.DeviceId, "desk");
        client.Outbound.Writer.TryWrite(JsonSerializer.Serialize(helloAck, HostJsonContext.Default.OmniPushWireHelloAck));
        foreach (string frame in replayFrames)
            client.Outbound.Writer.TryWrite(frame);

        lock (gate)
        {
            activeStreams.Add(client);
        }
        Log?.Invoke($"OmniPush stream connected: {device.DeviceId}");

        try
        {
            using var ws = WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = Timeout.InfiniteTimeSpan
            });

            var writerTask = WriteWebSocketLoopAsync(ws, client.Outbound.Reader, sessionCts.Token);
            var readerTask = ReadWebSocketLoopAsync(ws, client, sessionCts.Token);
            await Task.WhenAny(writerTask, readerTask).ConfigureAwait(false);
            sessionCts.Cancel();
            try { await Task.WhenAll(writerTask, readerTask).ConfigureAwait(false); } catch { }
        }
        finally
        {
            lock (gate)
            {
                activeStreams.Remove(client);
            }
            Log?.Invoke($"OmniPush stream disconnected: {device.DeviceId}");
        }
    }

    private static async Task WriteWebSocketLoopAsync(WebSocket ws, ChannelReader<string> reader, CancellationToken ct)
    {
        await foreach (string msg in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            byte[] payload = Encoding.UTF8.GetBytes(msg);
            await ws.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
    }

    private static async Task ReadWebSocketLoopAsync(WebSocket ws, StreamClient client, CancellationToken ct)
    {
        byte[] buffer = new byte[256];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                try
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
                break;
            }
            if (result.MessageType == WebSocketMessageType.Text && result.EndOfMessage &&
                buffer.AsSpan(0, result.Count).SequenceEqual("ping"u8))
            {
                client.Outbound.Writer.TryWrite("pong");
            }
        }
    }

    private bool VerifyAdminBearer(HttpRequestData req)
    {
        if (!req.Headers.TryGetValue("authorization", out string? header) || !header.StartsWith("Bearer ", StringComparison.Ordinal))
            return false;

        byte[] expectedHash;
        lock (gate)
            expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(adminToken));

        byte[] presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(header[7..]));
        return CryptographicOperations.FixedTimeEquals(expectedHash, presentedHash);
    }

    private static bool VerifyStreamHmac(string secretHex, string input, string presented)
    {
        if (string.IsNullOrWhiteSpace(presented))
            return false;

        try
        {
            byte[] keyBytes = Convert.FromHexString(secretHex);
            byte[] expected = HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes(input));
            byte[] actual = OmniPushProvisioningService.IsHex64(presented)
                ? Convert.FromHexString(presented)
                : Convert.FromBase64String(presented);
            return actual.Length == 32 && CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeWebSocketAccept(string key)
    {
        byte[] keyBytes = Encoding.ASCII.GetBytes(key);
        byte[] combined = new byte[keyBytes.Length + WebSocketGuidSuffix.Length];
        keyBytes.CopyTo(combined, 0);
        WebSocketGuidSuffix.CopyTo(combined, keyBytes.Length);
        return Convert.ToBase64String(SHA1.HashData(combined));
    }

    private (X509Certificate2 Leaf, X509Certificate2 Ca) GetOrRefreshServerLeafCertificate()
    {
        string[] ips = LanNetworkDiscovery.GetReachableAddresses()
            .Where(h => IPAddress.TryParse(h, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string signature = string.Join("|", ips);

        lock (gate)
        {
            if (leafCert is not null && string.Equals(cachedSanSignature, signature, StringComparison.Ordinal) &&
                leafCert.NotAfter > DateTime.UtcNow.AddDays(7))
            {
                return (leafCert, caCert!);
            }

            var nextLeaf = CreateLeafCertificate(caCert!, ips, Environment.MachineName);
            leafCert = nextLeaf;
            cachedSanSignature = signature;
            return (nextLeaf, caCert!);
        }
    }

    private static X509Certificate2 LoadOrCreateCaCertificate(string path, string machineName)
    {
        if (File.Exists(path))
        {
            LanCertificateStore.RestrictToOwner(path);
            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(
                    path,
                    password: null,
                    keyStorageFlags: X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            }
            catch { }
        }

        string cn = string.IsNullOrWhiteSpace(machineName) ? "BackThread" : machineName.Trim();
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=BackThread OmniPush Local CA ({cn})", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));
        using var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        byte[] pfx = created.Export(X509ContentType.Pfx);

        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, pfx);
        LanCertificateStore.RestrictToOwner(tmp);
        File.Move(tmp, path, overwrite: true);
        LanCertificateStore.RestrictToOwner(path);

        return X509CertificateLoader.LoadPkcs12FromFile(
            path,
            password: null,
            keyStorageFlags: X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 CreateLeafCertificate(X509Certificate2 rootCa, string[] ipStrings, string machineName)
    {
        string cn = string.IsNullOrWhiteSpace(machineName) ? "localhost" : machineName.Trim();
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={cn}", leafKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        san.AddDnsName("localhost");
        if (!string.IsNullOrWhiteSpace(cn) && !cn.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            san.AddDnsName(cn);
            san.AddDnsName($"{cn}.local");
        }
        foreach (string raw in ipStrings)
        {
            if (IPAddress.TryParse(raw, out var ip) && !IPAddress.IsLoopback(ip))
                san.AddIpAddress(ip);
        }
        req.CertificateExtensions.Add(san.Build());

        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        // Apple ATS enforces <= 398 days lifetime on leaf TLS certificates (iOS 13+).
        using var signed = req.Create(rootCa, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365), serial);
        using var withPrivateKey = signed.CopyWithPrivateKey(leafKey);
        byte[] pfx = withPrivateKey.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null, keyStorageFlags: X509KeyStorageFlags.Exportable);
    }

    private void LoadState()
    {
        try
        {
            if (!File.Exists(statePath))
                return;
            var loaded = JsonSerializer.Deserialize(File.ReadAllText(statePath), HostJsonContext.Default.BuiltInRelayPersistedState);
            if (loaded is null)
                return;
            latestSeq = Math.Max(0, loaded.LatestSeq);
            foreach (var d in loaded.Devices ?? [])
            {
                if (IsValidDeviceId(d.DeviceId) && OmniPushProvisioningService.IsHex64(d.AuthSecretHex))
                    devices[d.DeviceId] = d;
            }
        }
        catch { }
    }

    private void SaveStateLocked()
    {
        try
        {
            var snapshot = new BuiltInRelayPersistedState(latestSeq, devices.Values.ToArray());
            string tmp = statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, HostJsonContext.Default.BuiltInRelayPersistedState), new UTF8Encoding(false));
            File.Move(tmp, statePath, overwrite: true);
        }
        catch { }
    }

    private sealed record HttpRequestData(
        string Method,
        string Path,
        string Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private static async Task<HttpRequestData?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        // Read strictly byte-by-byte until \r\n\r\n so no WebSocket payload bytes are over-read on Upgrade.
        const int MaxHeaderBytes = 16384;
        var headerBuf = new MemoryStream(1024);
        byte[] one = new byte[1];
        int matchState = 0;

        while (headerBuf.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(one.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0)
                return null;
            byte b = one[0];
            headerBuf.WriteByte(b);
            matchState = matchState switch
            {
                0 => b == '\r' ? 1 : 0,
                1 => b == '\n' ? 2 : (b == '\r' ? 1 : 0),
                2 => b == '\r' ? 3 : 0,
                3 => b == '\n' ? 4 : (b == '\r' ? 1 : 0),
                _ => 0
            };
            if (matchState == 4)
                break;
        }

        if (matchState != 4)
            return null;

        string headerText = Encoding.ASCII.GetString(headerBuf.GetBuffer(), 0, (int)headerBuf.Length - 4);
        string[] lines = headerText.Split("\r\n");
        if (lines.Length == 0)
            return null;

        string[] requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
            return null;

        string method = requestLine[0].ToUpperInvariant();
        string target = requestLine[1];
        int qIdx = target.IndexOf('?');
        string path = qIdx >= 0 ? target[..qIdx] : target;
        string query = qIdx >= 0 ? target[(qIdx + 1)..] : "";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int sep = lines[i].IndexOf(':');
            if (sep <= 0)
                continue;
            string name = lines[i][..sep].Trim();
            string val = lines[i][(sep + 1)..].Trim();
            headers[name] = val;
        }

        byte[] body = [];
        if (headers.TryGetValue("content-length", out string? clText) && int.TryParse(clText, out int contentLength) && contentLength > 0)
        {
            if (contentLength > 32768)
                throw new InvalidDataException("HTTP request body too large.");
            body = new byte[contentLength];
            int offset = 0;
            while (offset < contentLength)
            {
                int read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Unexpected EOF while reading HTTP body.");
                offset += read;
            }
        }

        return new HttpRequestData(method, path, query, headers, body);
    }

    private static async Task WriteJsonResponseAsync(Stream stream, int statusCode, string jsonBody, CancellationToken ct)
    {
        string reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            426 => "Upgrade Required",
            _ => "Error"
        };
        byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
        string head =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static NameValueCollection ParseQueryString(string query)
    {
        var nvc = new NameValueCollection(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
            return nvc;

        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq < 0)
            {
                nvc[Uri.UnescapeDataString(part.Replace('+', ' '))] = "";
            }
            else
            {
                string k = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
                string v = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                nvc[k] = v;
            }
        }
        return nvc;
    }

    internal static bool IsValidDeviceId(string? id) =>
        id is { Length: >= 1 and <= 64 } &&
        (id[0] is (>= 'a' and <= 'z') or (>= '0' and <= '9')) &&
        id.All(c => (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c is '.' or '_' or '-') &&
        id is not ("desk-all" or "private-all");

    internal static string SanitizeOpId(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        var sb = new StringBuilder(64);
        foreach (char ch in raw.Trim().ToLowerInvariant())
        {
            if (sb.Length >= 64)
                break;
            bool ok = (ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') || (sb.Length > 0 && ch is '.' or '_' or '-');
            if (ok)
                sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }
        return IsValidDeviceId(sb.ToString()) ? sb.ToString() : fallback;
    }

    private static string ClampUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;
        var sb = new StringBuilder(value.Length);
        int used = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            int len = rune.Utf8SequenceLength;
            if (used + len > maxBytes)
                break;
            sb.Append(rune);
            used += len;
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        stopCts.Cancel();
        try { listener?.Stop(); } catch { }
        listener = null;

        if (acceptLoop is not null)
        {
            try { await acceptLoop.ConfigureAwait(false); } catch { }
        }

        StreamClient[] remaining;
        Task[] tasks;
        lock (gate)
        {
            remaining = activeStreams.ToArray();
            tasks = connectionTasks.ToArray();
        }
        foreach (var s in remaining)
            s.Close("Server shutting down");

        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        lock (gate)
        {
            leafCert?.Dispose();
            leafCert = null;
            caCert?.Dispose();
            caCert = null;
        }
        connectionSlots.Dispose();
        stopCts.Dispose();
    }
}
