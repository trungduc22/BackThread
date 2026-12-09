using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace BackThread.Transport;

public sealed record IncomingTlsSession(
    Stream Stream,
    TcpClient TcpClient,
    TransportRouteKind RouteKind,
    string RemoteAddress,
    string? DeviceId,
    string? DeviceName,
    string? DeviceKind = null) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        try { Stream.Dispose(); } catch { }
        try { TcpClient.Dispose(); } catch { }
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Opt-in TLS 1.2/1.3 listener for Wi-Fi / Tailscale iPhone connections.
/// After TLS handshake completes, inspects the initial BTH1 control frame:
/// - "pair.claim": exchanges a single-use QR pairing code for the 32-byte session key over pinned TLS and closes.
/// - "auth.challenge": completes the standard mutual BTH1 HMAC-SHA256 handshake and hands the session to HostRuntime.
/// </summary>
public sealed class LanTlsServer : IAsyncDisposable
{
    private readonly X509Certificate2 certificate;
    private readonly string fingerprint;
    private readonly string pcId;
    private readonly string pcName;
    private readonly byte[] sessionKey;
    private readonly QrPairingService pairing;
    private readonly DeviceRegistry? devices;
    private readonly IPAddress bindAddress;
    private readonly TcpListener listener;
    private readonly SemaphoreSlim handshakeSlots = new(16, 16);
    private readonly Channel<IncomingTlsSession> accepted = Channel.CreateBounded<IncomingTlsSession>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly CancellationTokenSource stop = new();
    private Task? acceptLoop;
    private readonly List<Task> handshakes = [];

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public string Fingerprint => fingerprint;
    public string PcId => pcId;
    public string HumanCheckCode => LanCertificateStore.GetHumanCheckCode(fingerprint);
    public ChannelReader<IncomingTlsSession> Sessions => accepted.Reader;
    public Func<string, string, CancellationToken, Task<OmniPushProvisionResult>>? OmniPushProvisioner { get; set; }
    public event Action<string>? Log;

    public LanTlsServer(
        X509Certificate2 certificate,
        byte[] sessionKey,
        QrPairingService pairing,
        int port = 23453,
        IPAddress? bindAddress = null,
        string? pcName = null,
        DeviceRegistry? devices = null)
    {
        this.certificate = certificate;
        this.fingerprint = LanCertificateStore.GetFingerprint(certificate);
        this.pcId = LanCertificateStore.GetPcId(this.fingerprint);
        this.pcName = string.IsNullOrWhiteSpace(pcName) ? Environment.MachineName : pcName.Trim();
        this.sessionKey = sessionKey;
        this.pairing = pairing;
        this.devices = devices;
        this.bindAddress = bindAddress ?? IPAddress.Any;
        listener = new TcpListener(this.bindAddress, port);
    }

    public void Start()
    {
        if (acceptLoop is not null) return;
        listener.Start(16);
        acceptLoop = Task.Run(() => AcceptLoopAsync(stop.Token));
        Log?.Invoke($"Wi-Fi TLS listener active on {bindAddress}:{Port} (check code {HumanCheckCode})");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct);
                tcp.NoDelay = true;
                if (!await handshakeSlots.WaitAsync(0, ct))
                {
                    tcp.Dispose();
                    continue;
                }

                var captured = tcp;
                tcp = null;
                handshakes.RemoveAll(task => task.IsCompletedSuccessfully);
                handshakes.Add(HandleAcceptedClientAsync(captured, ct));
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
                Log?.Invoke("Wi-Fi TLS accept error: " + ex.Message);
                try { await Task.Delay(250, ct); } catch { break; }
            }
        }
    }

    private async Task HandleAcceptedClientAsync(TcpClient tcp, CancellationToken ct)
    {
        try { await HandleClientAsync(tcp, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { handshakeSlots.Release(); }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        bool handedOff = false;
        SslStream? ssl = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));

            ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, timeout.Token);

            var firstFrame = await Wire.ReadAsync(ssl, timeout.Token);
            if (firstFrame.Channel != LogicalChannel.Control)
                throw new InvalidDataException("Expected control frame on TLS connect");

            var msg = Message.Decode(firstFrame.Payload);
            var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address;
            string remoteText = remoteIp?.ToString() ?? "unknown";
            var route = LanNetworkDiscovery.ClassifyRemoteAddress(remoteIp);

            if (msg.Type == "pair.claim")
            {
                await HandlePairingClaimAsync(ssl, msg, remoteText, route, timeout.Token);
                return;
            }

            if (msg.Type == "auth.challenge")
            {
                string? deviceId = msg.Body.TryGetProperty("deviceId", out var did) ? did.GetString() : null;
                string? deviceName = msg.Body.TryGetProperty("deviceName", out var dname) ? dname.GetString() : null;
                string? deviceKind = msg.Body.TryGetProperty("deviceKind", out var dkind) ? dkind.GetString() : null;
                if (deviceId is not null && devices?.IsRevoked(deviceId) == true)
                {
                    await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                        Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "Device pairing was revoked on PC")), replyTo: msg.Id).Encode()), timeout.Token);
                    Log?.Invoke($"Rejected revoked device {deviceId} from {remoteText}");
                    return;
                }

                await Authentication.ClientFromChallengeAsync(ssl, firstFrame, sessionKey, timeout.Token);
                var session = new IncomingTlsSession(ssl, tcp, route, remoteText, deviceId, deviceName, deviceKind);
                if (!accepted.Writer.TryWrite(session))
                {
                    await session.DisposeAsync();
                    return;
                }
                handedOff = true;
                Log?.Invoke($"Authenticated Wi-Fi TLS client ({route}) from {remoteText}");
                return;
            }

            await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "Unsupported initial TLS control message")), replyTo: msg.Id).Encode()), timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log?.Invoke("Wi-Fi TLS client rejected: " + ex.Message);
        }
        finally
        {
            if (!handedOff)
            {
                try { ssl?.Dispose(); } catch { }
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    private async Task HandlePairingClaimAsync(SslStream ssl, Message request, string remoteAddress, TransportRouteKind route, CancellationToken ct)
    {
        string? code = request.Body.TryGetProperty("code", out var cEl) ? cEl.GetString() : null;
        string deviceId = request.Body.TryGetProperty("deviceId", out var dEl) && !string.IsNullOrWhiteSpace(dEl.GetString())
            ? dEl.GetString()!.Trim()
            : Guid.NewGuid().ToString("N")[..16];
        string deviceName = request.Body.TryGetProperty("deviceName", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString())
            ? nEl.GetString()!.Trim()
            : "iPhone";

        if (!pairing.Claim(code))
        {
            await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                Message.Create("error", global::BackThread.Transport.WireJson.Object(("error", "Invalid, expired, or already-used pairing code")), replyTo: request.Id).Encode()), ct);
            Log?.Invoke($"Rejected invalid pairing claim from {remoteAddress}");
            return;
        }

        devices?.AuthorizePairing(deviceId, deviceName, route.ToString());
        string omniPushStatus = "disabled";
        OmniPushProvisionBundle? omniPushBundle = null;
        if (OmniPushProvisioner is { } provisioner)
        {
            try
            {
                using var provisionTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                provisionTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                var result = await provisioner(deviceId, deviceName, provisionTimeout.Token).ConfigureAwait(false);
                omniPushStatus = string.IsNullOrWhiteSpace(result.Status) ? "disabled" : result.Status;
                omniPushBundle = result.Bundle;
                if (result.Error is { Length: > 0 } err)
                    Log?.Invoke($"OmniPush provisioning for '{deviceName}' ({deviceId}) finished with status '{omniPushStatus}': {err}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                omniPushStatus = "unavailable";
                Log?.Invoke($"OmniPush provisioning unavailable for '{deviceName}' ({deviceId}): {ex.Message}");
            }
        }

        var body = global::BackThread.Transport.WireJson.Object(
            ("pcId", pcId),
            ("pcName", pcName),
            ("fingerprint", fingerprint),
            ("checkCode", HumanCheckCode),
            ("port", Port),
            ("sessionKey", Convert.ToHexString(sessionKey).ToLowerInvariant()),
            ("hosts", LanNetworkDiscovery.GetReachableAddresses()),
            ("omnipushStatus", omniPushStatus));
        if (omniPushBundle is not null)
        {
            body["omnipush"] = System.Text.Json.JsonSerializer.SerializeToElement(
                omniPushBundle, TransportJsonContext.Default.OmniPushProvisionBundle);
        }

        await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
            Message.Create("pair.ok", body, replyTo: request.Id).Encode()), ct);
        Log?.Invoke($"Paired device '{deviceName}' ({deviceId}) via QR over pinned TLS from {remoteAddress}");
    }

    /// <summary>
    /// Helper for TLS clients (tests, simulator) that connects with strict SHA-256 certificate pinning.
    /// </summary>
    public static async Task<(TcpClient Tcp, SslStream Ssl)> ConnectPinnedClientAsync(
        string host,
        int port,
        string expectedFingerprintHex,
        CancellationToken ct)
    {
        string expected = expectedFingerprintHex.Trim().ToLowerInvariant();
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(host, port, ct);
            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var cert2 = new X509Certificate2(cert);
                string actual = LanCertificateStore.GetFingerprint(cert2);
                return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, ct);
            return (tcp, ssl);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Authenticates an outbound desktop Peer Client against a BackThread Master (<see cref="LanTlsServer"/> or macOS
    /// <c>BTTlsHostServer</c>) using the mutual BTH1 HMAC-SHA256 challenge/response over pinned TLS.
    /// </summary>
    public static async Task AuthenticatePeerClientAsync(
        Stream stream,
        byte[] sessionKey,
        string deviceId,
        string deviceName,
        string deviceKind,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        string serverNonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        await Wire.WriteAsync(stream, new(LogicalChannel.Control, 0, 0, Message.Create("auth.challenge", WireJson.Object(
            ("serverNonce", serverNonce),
            ("deviceId", deviceId),
            ("deviceName", deviceName),
            ("deviceKind", deviceKind))).Encode()), timeout.Token);

        var respFrame = await Wire.ReadAsync(stream, timeout.Token);
        var resp = Message.Decode(respFrame.Payload);
        if (respFrame.Channel != LogicalChannel.Control || resp.Type != "auth.response")
            throw new UnauthorizedAccessException(resp.Type == "error" && resp.Body.TryGetProperty("error", out var errEl)
                ? errEl.GetString() ?? "Master rejected authentication"
                : "Expected auth.response from Master");

        string clientNonce = resp.Body.TryGetProperty("clientNonce", out var cnEl) ? cnEl.GetString() ?? "" : "";
        string proof = resp.Body.TryGetProperty("proof", out var prEl) ? prEl.GetString() ?? "" : "";
        if (clientNonce.Length != 64 || !clientNonce.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid Master clientNonce");

        string expected = Authentication.Proof(sessionKey, "host", serverNonce, clientNonce);
        byte[] proofBytes;
        try { proofBytes = Convert.FromHexString(proof); }
        catch (FormatException) { throw new UnauthorizedAccessException("Master HMAC proof verification failed"); }
        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                proofBytes, Convert.FromHexString(expected)))
            throw new UnauthorizedAccessException("Master HMAC proof verification failed");

        await Wire.WriteAsync(stream, new(LogicalChannel.Control, 0, 0, Message.Create("auth.ok", WireJson.Object(
            ("proof", Authentication.Proof(sessionKey, "agent", serverNonce, clientNonce)),
            ("protocol", 1))).Encode()), timeout.Token);
    }

    /// <summary>
    /// Claims a one-time pairing code from a Windows or macOS BackThread Master over pinned TLS.
    /// </summary>
    public static async Task<MeshMasterClaimResult> ClaimPairingAsync(
        string host,
        int port,
        string expectedFingerprintHex,
        string oneTimeCode,
        string deviceId,
        string deviceName,
        string deviceKind,
        CancellationToken ct)
    {
        var (tcp, ssl) = await ConnectPinnedClientAsync(host, port, expectedFingerprintHex, ct);
        await using var _ = ssl;
        using var __ = tcp;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        string reqId = Guid.NewGuid().ToString("N");
        await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0, Message.Create("pair.claim", WireJson.Object(
            ("code", oneTimeCode),
            ("deviceId", deviceId),
            ("deviceName", deviceName),
            ("deviceKind", deviceKind)), id: reqId).Encode()), timeout.Token);

        var replyFrame = await Wire.ReadAsync(ssl, timeout.Token);
        var reply = Message.Decode(replyFrame.Payload);
        if (reply.Type != "pair.ok")
        {
            string msg = reply.Body.TryGetProperty("error", out var err) ? err.GetString() ?? "Pairing rejected" : "Pairing rejected";
            throw new UnauthorizedAccessException(msg);
        }

        string pcId = reply.Body.GetProperty("pcId").GetString() ?? "";
        string pcName = reply.Body.GetProperty("pcName").GetString() ?? host;
        string fp = reply.Body.GetProperty("fingerprint").GetString() ?? expectedFingerprintHex;
        string sessionKeyHex = reply.Body.GetProperty("sessionKey").GetString() ?? "";
        int masterPort = reply.Body.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out int p) ? p : port;
        string[] hosts = reply.Body.TryGetProperty("hosts", out var hEl) && hEl.ValueKind == System.Text.Json.JsonValueKind.Array
            ? hEl.EnumerateArray().Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String).Select(x => x.GetString()!).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray()
            : [host];
        if (!hosts.Contains(host, StringComparer.OrdinalIgnoreCase))
            hosts = [host, .. hosts];

        return new MeshMasterClaimResult(pcId, pcName, fp.ToLowerInvariant(), sessionKeyHex.ToLowerInvariant(), masterPort, hosts);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { listener.Stop(); } catch { }
        accepted.Writer.TryComplete();
        if (acceptLoop is not null)
        {
            try { await acceptLoop; } catch { }
        }
        await Task.WhenAll(handshakes);
        while (accepted.Reader.TryRead(out var leftover))
            await leftover.DisposeAsync();
        handshakeSlots.Dispose();
        stop.Dispose();
    }
}
