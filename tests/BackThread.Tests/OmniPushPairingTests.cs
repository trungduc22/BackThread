using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using BackThread.Host;
using BackThread.Transport;

namespace BackThread.Tests;

internal static class OmniPushPairingTests
{
    public static async Task RunAllAsync(
        Func<string, Func<Task>, Task> test,
        string root,
        byte[] key,
        CancellationToken ct)
    {
        await test("omnipush.sanitize-device-id", () =>
        {
            Check.Equal("bt-iphone-15-pro", OmniPushProvisioningService.SanitizeDeviceId("iPhone 15 Pro"));
            Check.Equal("bt-iphone", OmniPushProvisioningService.SanitizeDeviceId("   "));
            string longId = OmniPushProvisioningService.SanitizeDeviceId(new string('A', 80));
            Check.Equal(64, longId.Length);
            Check.True(longId.StartsWith("bt-aaa", StringComparison.Ordinal));
            return Task.CompletedTask;
        });

        await test("omnipush.service-register-and-revoke-mock", async () =>
        {
            string cfgPath = Path.Combine(root, "op-mock", "omnipush.json");
            var secrets = new InMemoryOmniPushSecretStore();
            var handler = new StubHttpHandler();
            string deskKey = OmniPushProvisioningService.GenerateHexKey32();
            using var svc = new OmniPushProvisioningService(
                new OmniPushConfig(),
                cfgPath,
                secrets,
                handler);

            var status = svc.UpdateSettings(new OmniPushSettingsUpdateRequest(
                Enabled: true,
                ServerUrls: ["https://relay1.example.com/", "https://relay2.example.com"],
                AdminToken: "adm-secret-token",
                DeskKey: deskKey,
                EnableSignals: true,
                BatteryIntervalSec: 120));

            Check.True(status.Enabled);
            Check.Equal(2, status.ServerUrls.Length);
            Check.True(status.HasAdminToken);
            Check.True(status.HasDeskKey);

            var prov = await svc.ProvisionReceiverAsync("iPhone6 Rootful", "iPhone 6", ct);
            Check.Equal("provisioned", prov.Status);
            Check.True(prov.Bundle is not null);
            var b = prov.Bundle!;
            Check.Equal("bt-iphone6-rootful", b.DeviceId);
            Check.Equal(2, b.ServerUrls.Length);
            Check.Equal(deskKey, b.KeyDesk);
            Check.True(OmniPushProvisioningService.IsHex64(b.AuthSecret));
            Check.True(!string.Equals(b.AuthSecret, b.KeyDesk, StringComparison.OrdinalIgnoreCase));
            Check.True(b.EnableSignals);
            Check.Equal(120, b.BatteryIntervalSec);

            // Verify exact HTTP payloads & H11 isolation
            Check.Equal(2, handler.Requests.Count);
            foreach (var r in handler.Requests)
            {
                Check.Equal("POST", r.Method);
                Check.True(r.Url.EndsWith("/v1/admin/devices", StringComparison.Ordinal));
                Check.Equal("Bearer adm-secret-token", r.Auth);
                using var doc = JsonDocument.Parse(r.Body);
                Check.Equal("bt-iphone6-rootful", doc.RootElement.GetProperty("device_id").GetString());
                Check.Equal("receiver", doc.RootElement.GetProperty("role").GetString());
                Check.Equal("desk", doc.RootElement.GetProperty("trust_zone").GetString());
                Check.Equal("desk", doc.RootElement.GetProperty("allowed_zones")[0].GetString());
                Check.Equal(1, doc.RootElement.GetProperty("allowed_zones").GetArrayLength());
                Check.Equal(b.AuthSecret, doc.RootElement.GetProperty("auth_secret_hash_or_hex").GetString());
                Check.True(!doc.RootElement.TryGetProperty("key_private", out _));
            }

            await svc.RevokeReceiverAsync("iPhone6 Rootful", ct);
            Check.Equal(4, handler.Requests.Count);
            for (int i = 2; i < 4; i++)
            {
                Check.True(handler.Requests[i].Url.EndsWith("/v1/admin/revoke", StringComparison.Ordinal));
                Check.Equal("Bearer adm-secret-token", handler.Requests[i].Auth);
                using var doc = JsonDocument.Parse(handler.Requests[i].Body);
                Check.Equal("bt-iphone6-rootful", doc.RootElement.GetProperty("device_id").GetString());
            }
        });

        await test("omnipush.qr-pair-claim-variants-over-pinned-tls", async () =>
        {
            string dir = Path.Combine(root, "op-tls");
            using var cert = LanCertificateStore.LoadOrCreate(Path.Combine(dir, "host.pfx"), "TestPC");
            string fp = LanCertificateStore.GetFingerprint(cert);

            // 1. Enabled & healthy -> pair.ok has omnipush bundle
            {
                var pairing = new QrPairingService();
                var devices = new DeviceRegistry(Path.Combine(dir, "devices1.json"));
                var secrets = new InMemoryOmniPushSecretStore();
                secrets.SaveSecret(OmniPushSecretKeys.AdminToken, "tok");
                secrets.SaveSecret(OmniPushSecretKeys.DeskKey, OmniPushProvisioningService.GenerateHexKey32());
                var cfg = new OmniPushConfig { Enabled = true, ServerUrls = ["https://relay.example.com"] };
                using var svc = new OmniPushProvisioningService(cfg, Path.Combine(dir, "op1.json"), secrets, new StubHttpHandler());
                await using var server = new LanTlsServer(cert, key, pairing, 0, IPAddress.Loopback, "TestPC", devices)
                {
                    OmniPushProvisioner = svc.ProvisionReceiverAsync
                };
                server.Start();
                var snap = pairing.CreateSession("TestPC", fp, server.Port, ["127.0.0.1"]);
                var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync("127.0.0.1", server.Port, fp, ct);
                using (tcp) using (ssl)
                {
                    await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                        Message.Create("pair.claim", new { code = snap.OneTimeCode, deviceId = "iphone6", deviceName = "iPhone 6" }, "p1").Encode()), ct);
                    var reply = Message.Decode((await Wire.ReadAsync(ssl, ct)).Payload);
                    Check.Equal("pair.ok", reply.Type);
                    Check.Equal("provisioned", reply.Body.GetProperty("omnipushStatus").GetString());
                    var op = reply.Body.GetProperty("omnipush");
                    Check.Equal("bt-iphone6", op.GetProperty("device_id").GetString());
                    Check.True(!op.TryGetProperty("key_private", out _));
                }
            }

            // 2. Enabled & unreachable -> pair.ok STILL succeeds for BackThread with omnipushStatus=unavailable
            {
                var pairing = new QrPairingService();
                var devices = new DeviceRegistry(Path.Combine(dir, "devices2.json"));
                var secrets = new InMemoryOmniPushSecretStore();
                secrets.SaveSecret(OmniPushSecretKeys.AdminToken, "tok");
                secrets.SaveSecret(OmniPushSecretKeys.DeskKey, OmniPushProvisioningService.GenerateHexKey32());
                var cfg = new OmniPushConfig { Enabled = true, ServerUrls = ["https://relay.example.com"] };
                var failHandler = new StubHttpHandler { StatusToReturn = HttpStatusCode.ServiceUnavailable };
                using var svc = new OmniPushProvisioningService(cfg, Path.Combine(dir, "op2.json"), secrets, failHandler);
                await using var server = new LanTlsServer(cert, key, pairing, 0, IPAddress.Loopback, "TestPC", devices)
                {
                    OmniPushProvisioner = svc.ProvisionReceiverAsync
                };
                server.Start();
                var snap = pairing.CreateSession("TestPC", fp, server.Port, ["127.0.0.1"]);
                var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync("127.0.0.1", server.Port, fp, ct);
                using (tcp) using (ssl)
                {
                    await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                        Message.Create("pair.claim", new { code = snap.OneTimeCode, deviceId = "iphone6", deviceName = "iPhone 6" }, "p2").Encode()), ct);
                    var reply = Message.Decode((await Wire.ReadAsync(ssl, ct)).Payload);
                    Check.Equal("pair.ok", reply.Type);
                    Check.Equal(Convert.ToHexString(key).ToLowerInvariant(), reply.Body.GetProperty("sessionKey").GetString());
                    Check.Equal("unavailable", reply.Body.GetProperty("omnipushStatus").GetString());
                    Check.True(!reply.Body.TryGetProperty("omnipush", out _));
                }
            }

            // 3. Disabled -> pair.ok succeeds with omnipushStatus=disabled
            {
                var pairing = new QrPairingService();
                var devices = new DeviceRegistry(Path.Combine(dir, "devices3.json"));
                using var svc = new OmniPushProvisioningService(new OmniPushConfig { Enabled = false }, Path.Combine(dir, "op3.json"), new InMemoryOmniPushSecretStore());
                await using var server = new LanTlsServer(cert, key, pairing, 0, IPAddress.Loopback, "TestPC", devices)
                {
                    OmniPushProvisioner = svc.ProvisionReceiverAsync
                };
                server.Start();
                var snap = pairing.CreateSession("TestPC", fp, server.Port, ["127.0.0.1"]);
                var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync("127.0.0.1", server.Port, fp, ct);
                using (tcp) using (ssl)
                {
                    await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                        Message.Create("pair.claim", new { code = snap.OneTimeCode, deviceId = "iphone6", deviceName = "iPhone 6" }, "p3").Encode()), ct);
                    var reply = Message.Decode((await Wire.ReadAsync(ssl, ct)).Payload);
                    Check.Equal("pair.ok", reply.Type);
                    Check.Equal("disabled", reply.Body.GetProperty("omnipushStatus").GetString());
                    Check.True(!reply.Body.TryGetProperty("omnipush", out _));
                }
            }
        });

        string? serverLocalExe = FindOmniPushServerLocalExe();
        if (serverLocalExe is not null)
        {
            await test("omnipush.live-e2e-pair-stream-and-revoke", async () =>
            {
                string dir = Directory.CreateDirectory(Path.Combine(root, "op-live")).FullName;
                int relayPort = GetFreeLoopbackPort();
                string relayOrigin = $"http://127.0.0.1:{relayPort}";
                string dbPath = Path.Combine(dir, "relay.sqlite");
                string adminToken = "e2e-admin-" + Guid.NewGuid().ToString("N");
                string deskKey = OmniPushProvisioningService.GenerateHexKey32();

                var psi = new ProcessStartInfo(serverLocalExe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("--urls");
                psi.ArgumentList.Add(relayOrigin);
                psi.ArgumentList.Add("--db");
                psi.ArgumentList.Add(dbPath);
                psi.Environment["OMNIPUSH_ADMIN_TOKEN"] = adminToken;

                using var relayProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start OmniPush.ServerLocal");
                try
                {
                    using var probeHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                    await Check.Eventually(async () =>
                    {
                        try
                        {
                            using var r = await probeHttp.GetAsync($"{relayOrigin}/v1/health", ct);
                            return r.IsSuccessStatusCode;
                        }
                        catch { return false; }
                    }, milliseconds: 8000);

                    using var cert = LanCertificateStore.LoadOrCreate(Path.Combine(dir, "host.pfx"), "LivePC");
                    string fp = LanCertificateStore.GetFingerprint(cert);
                    var pairing = new QrPairingService();
                    var devices = new DeviceRegistry(Path.Combine(dir, "devices.json"));
                    var secrets = new InMemoryOmniPushSecretStore();
                    secrets.SaveSecret(OmniPushSecretKeys.AdminToken, adminToken);
                    secrets.SaveSecret(OmniPushSecretKeys.DeskKey, deskKey);

                    using var svc = new OmniPushProvisioningService(
                        new OmniPushConfig(),
                        Path.Combine(dir, "omnipush.json"),
                        secrets,
                        httpHandler: null,
                        allowLoopbackHttpForTests: true);
                    svc.UpdateSettings(new OmniPushSettingsUpdateRequest(
                        Enabled: true,
                        ServerUrls: [relayOrigin],
                        AdminToken: adminToken,
                        DeskKey: deskKey));

                    await using var server = new LanTlsServer(cert, key, pairing, 0, IPAddress.Loopback, "LivePC", devices)
                    {
                        OmniPushProvisioner = svc.ProvisionReceiverAsync
                    };
                    server.Start();

                    string provisionedDeviceId;
                    string provisionedAuthSecret;
                    var snap = pairing.CreateSession("LivePC", fp, server.Port, ["127.0.0.1"]);
                    var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync("127.0.0.1", server.Port, fp, ct);
                    using (tcp) using (ssl)
                    {
                        await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                            Message.Create("pair.claim", new { code = snap.OneTimeCode, deviceId = "iphone6-live", deviceName = "iPhone 6" }, "live1").Encode()), ct);
                        var reply = Message.Decode((await Wire.ReadAsync(ssl, ct)).Payload);
                        Check.Equal("pair.ok", reply.Type);
                        Check.Equal("provisioned", reply.Body.GetProperty("omnipushStatus").GetString());
                        var op = reply.Body.GetProperty("omnipush");
                        provisionedDeviceId = op.GetProperty("device_id").GetString()!;
                        provisionedAuthSecret = op.GetProperty("auth_secret").GetString()!;
                    }

                    // Authenticate real WebSocket stream against OmniPush.ServerLocal using provisioned auth_secret
                    using (var ws = new ClientWebSocket())
                    {
                        Uri streamUri = BuildSignedStreamUri(relayOrigin, provisionedDeviceId, provisionedAuthSecret);
                        await ws.ConnectAsync(streamUri, ct);
                        byte[] buf = new byte[2048];
                        var recv = await ws.ReceiveAsync(buf, ct);
                        string helloJson = Encoding.UTF8.GetString(buf, 0, recv.Count);
                        using var helloDoc = JsonDocument.Parse(helloJson);
                        Check.Equal("hello_ack", helloDoc.RootElement.GetProperty("type").GetString());
                        Check.Equal(provisionedDeviceId, helloDoc.RootElement.GetProperty("device_id").GetString());
                        Check.Equal("desk", helloDoc.RootElement.GetProperty("trust_zone").GetString());
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
                    }

                    // Revoke via BackThread service and verify OmniPush.ServerLocal rejects with 403
                    await svc.RevokeReceiverAsync("iphone6-live", ct);
                    using (var wsRevoked = new ClientWebSocket())
                    {
                        Uri streamUri = BuildSignedStreamUri(relayOrigin, provisionedDeviceId, provisionedAuthSecret);
                        bool rejected = false;
                        try
                        {
                            await wsRevoked.ConnectAsync(streamUri, ct);
                        }
                        catch (WebSocketException ex)
                        {
                            rejected = ex.Message.Contains("403", StringComparison.Ordinal) || ex.WebSocketErrorCode == WebSocketError.NotAWebSocket;
                        }
                        Check.True(rejected, "Revoked receiver must be rejected by OmniPush.ServerLocal");
                    }
                }
                finally
                {
                    if (!relayProc.HasExited)
                    {
                        relayProc.Kill(entireProcessTree: true);
                        relayProc.WaitForExit(3000);
                    }
                }
            });
        }

        await test("omnipush.builtin-zero-config-qr-stream-and-alert", async () =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "op-builtin")).FullName;
            using var cert = LanCertificateStore.LoadOrCreate(Path.Combine(dir, "host.pfx"), "ZeroConfigPC");
            string fp = LanCertificateStore.GetFingerprint(cert);
            var pairing = new QrPairingService();
            var devices = new DeviceRegistry(Path.Combine(dir, "devices.json"));
            var secrets = new InMemoryOmniPushSecretStore();

            // Zero-config: enableBuiltInByDefault=true, no server URLs, no keys pre-created!
            using var svc = new OmniPushProvisioningService(
                new OmniPushConfig { BuiltInPort = 0 },
                Path.Combine(dir, "omnipush.json"),
                secrets,
                httpHandler: null,
                allowLoopbackHttpForTests: false,
                enableBuiltInByDefault: true,
                builtInBindAddress: IPAddress.Loopback);
            svc.EnsureStartedIfEnabled();

            var st = svc.GetStatus();
            Check.True(st.Enabled);
            Check.Equal("builtin", st.Mode);
            Check.True(st.BuiltInRunning);
            Check.True(st.HasAdminToken);
            Check.True(st.HasDeskKey);
            Check.True(st.BuiltInPort > 0);

            await using var server = new LanTlsServer(cert, key, pairing, 0, IPAddress.Loopback, "ZeroConfigPC", devices)
            {
                OmniPushProvisioner = svc.ProvisionReceiverAsync
            };
            server.Start();

            string deviceId, authSecret, keyDesk, serverUrl, caDerB64;
            var snap = pairing.CreateSession("ZeroConfigPC", fp, server.Port, ["127.0.0.1"]);
            var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync("127.0.0.1", server.Port, fp, ct);
            using (tcp) using (ssl)
            {
                await Wire.WriteAsync(ssl, new(LogicalChannel.Control, 0, 0,
                    Message.Create("pair.claim", new { code = snap.OneTimeCode, deviceId = "iphone6-zc", deviceName = "iPhone 6 Zero" }, "zc1").Encode()), ct);
                var reply = Message.Decode((await Wire.ReadAsync(ssl, ct)).Payload);
                Check.Equal("pair.ok", reply.Type);
                Check.Equal("provisioned", reply.Body.GetProperty("omnipushStatus").GetString());
                var op = reply.Body.GetProperty("omnipush");
                deviceId = op.GetProperty("device_id").GetString()!;
                authSecret = op.GetProperty("auth_secret").GetString()!;
                keyDesk = op.GetProperty("key_desk").GetString()!;
                serverUrl = op.GetProperty("server_urls")[0].GetString()!;
                caDerB64 = op.GetProperty("ca_der_b64").GetString()!;
                Check.True(serverUrl.StartsWith("https://127.0.0.1:", StringComparison.Ordinal));
                Check.True(!op.TryGetProperty("key_private", out _));
            }

            using var caCert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(caDerB64));
            Uri BuildBuiltInWssUri()
            {
                long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string mac = Convert.ToBase64String(HMACSHA256.HashData(
                    Convert.FromHexString(authSecret),
                    Encoding.UTF8.GetBytes($"STREAM\n{deviceId}\n0\n{ts}")));
                string wss = serverUrl.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);
                return new Uri($"{wss}/v1/stream?device_id={Uri.EscapeDataString(deviceId)}&after_seq=0&ts={ts}&mac={Uri.EscapeDataString(mac)}");
            }

            void ConfigurePinnedCa(ClientWebSocket ws)
            {
                ws.Options.RemoteCertificateValidationCallback = (_, leafCert, _, errors) =>
                {
                    if (leafCert is null) return false;
                    using var leaf = new X509Certificate2(leafCert);
                    // Verify Apple ATS max leaf cert lifetime (< 398 days)
                    if ((leaf.NotAfter - leaf.NotBefore).TotalDays > 398) return false;
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(caCert);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return chain.Build(leaf);
                };
            }

            using (var ws = new ClientWebSocket())
            {
                ConfigurePinnedCa(ws);
                await ws.ConnectAsync(BuildBuiltInWssUri(), ct);
                byte[] buf = new byte[16384];

                // 1. Receive hello_ack
                var r1 = await ws.ReceiveAsync(buf, ct);
                using var helloDoc = JsonDocument.Parse(buf.AsMemory(0, r1.Count));
                Check.Equal("hello_ack", helloDoc.RootElement.GetProperty("type").GetString());
                Check.Equal(deviceId, helloDoc.RootElement.GetProperty("device_id").GetString());
                Check.Equal("desk", helloDoc.RootElement.GetProperty("trust_zone").GetString());

                // 2. Verify ping -> pong
                await ws.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, ct);
                var r2 = await ws.ReceiveAsync(buf, ct);
                Check.Equal("pong", Encoding.UTF8.GetString(buf, 0, r2.Count));

                // 3. Push encrypted alert via OmniPushProvisioningService and decrypt with key_desk
                var dispatch = await svc.SendAlertAsync("backthread", "BackThread", "Xin chào", "Thử đồng bộ không cấu hình", "backthread.test", 2, false, ct);
                Check.True(dispatch.Sent);
                Check.Equal(1, dispatch.ActiveStreamsDelivered);

                var r3 = await ws.ReceiveAsync(buf, ct);
                using var envDoc = JsonDocument.Parse(buf.AsMemory(0, r3.Count));
                var env = envDoc.RootElement;
                Check.Equal(1, env.GetProperty("v").GetInt32());
                Check.Equal("alert", env.GetProperty("kind").GetString());
                Check.Equal("desk", env.GetProperty("trust_zone").GetString());
                string msgId = env.GetProperty("msg_id").GetString()!;
                long tsUnix = env.GetProperty("ts_unix").GetInt64();
                string senderId = env.GetProperty("sender_id").GetString()!;
                string targetGroup = env.GetProperty("target_group").GetString()!;
                byte[] nonce = Convert.FromBase64String(env.GetProperty("nonce_b64").GetString()!);
                byte[] cipher = Convert.FromBase64String(env.GetProperty("ciphertext_b64").GetString()!);
                byte[] tag = Convert.FromBase64String(env.GetProperty("tag_b64").GetString()!);
                string aad = $"1|{msgId}|{senderId}|{targetGroup}|desk|alert|{tsUnix}";
                byte[] plain = new byte[cipher.Length];
                using (var aes = new AesGcm(Convert.FromHexString(keyDesk), 16))
                    aes.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(aad));

                using var alertDoc = JsonDocument.Parse(plain);
                var alert = alertDoc.RootElement;
                Check.Equal("backthread", alert.GetProperty("app_id").GetString());
                Check.Equal("BackThread", alert.GetProperty("app_name").GetString());
                Check.Equal("Xin chào", alert.GetProperty("title").GetString());
                Check.Equal("Thử đồng bộ không cấu hình", alert.GetProperty("body").GetString());
                Check.Equal("backthread.test", alert.GetProperty("category").GetString());
                Check.Equal(2, alert.GetProperty("priority").GetInt32());
                Check.True(alert.GetProperty("actions").ValueKind == JsonValueKind.Array);

                var health = await svc.CheckHealthAsync(ct);
                Check.True(health.Healthy);
                Check.Equal(1, health.ActiveStreams);

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
            }

            // 4. Revoke device and verify reconnect fails
            await svc.RevokeReceiverAsync("iphone6-zc", ct);
            using (var wsRevoked = new ClientWebSocket())
            {
                ConfigurePinnedCa(wsRevoked);
                bool rejected = false;
                try
                {
                    await wsRevoked.ConnectAsync(BuildBuiltInWssUri(), ct);
                }
                catch (WebSocketException)
                {
                    rejected = true;
                }
                Check.True(rejected, "Revoked device must be rejected by BuiltInOmniPushRelay");
            }
        });
    }

    private static Uri BuildSignedStreamUri(string httpOrigin, string deviceId, string authSecretHex)
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string msg = $"STREAM\n{deviceId}\n0\n{ts}";
        byte[] keyBytes = Convert.FromHexString(authSecretHex);
        string mac = Convert.ToBase64String(HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes(msg)));
        var wsOrigin = httpOrigin.Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase);
        return new Uri($"{wsOrigin}/v1/stream?device_id={Uri.EscapeDataString(deviceId)}&after_seq=0&ts={ts}&mac={Uri.EscapeDataString(mac)}");
    }

    private static int GetFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static string? FindOmniPushServerLocalExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(
                dir.FullName,
                "OmniPush",
                "server-local",
                "src",
                "OmniPush.ServerLocal",
                "bin",
                "Release",
                "net10.0",
                "win-x64",
                "publish",
                "OmniPush.ServerLocal.exe");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusToReturn { get; set; } = HttpStatusCode.OK;
        public List<(string Method, string Url, string Auth, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            string auth = request.Headers.Authorization?.ToString() ?? "";
            Requests.Add((request.Method.Method, request.RequestUri?.ToString() ?? "", auth, body));
            return new HttpResponseMessage(StatusToReturn)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
