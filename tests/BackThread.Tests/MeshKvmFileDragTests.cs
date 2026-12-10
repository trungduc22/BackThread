using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BackThread.Audio;
using BackThread.Host;
using BackThread.Host.Mesh;
using BackThread.Transport;

namespace BackThread.Tests;

internal static class MeshKvmFileDragTests
{
    internal static async Task RunAllAsync(Func<string, Func<Task>, Task> test, string root, byte[] key, CancellationToken ct)
    {
        await test("wire.input-channel-8-and-c11-24byte-interop", async () =>
        {
            var rel = new InputEvent(InputEventKind.MouseRel, 0, 0, InputModifiers.LeftShift, -42, 17, 0x0102030405060708UL);
            byte[] encoded = InputWire.Encode(in rel);
            Check.Equal(24, encoded.Length);
            Check.Equal((byte)1, encoded[0]);
            Check.Equal((byte)InputEventKind.MouseRel, encoded[1]);
            Check.Equal(-42, BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(8, 4)));
            Check.Equal(17, BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(12, 4)));
            Check.Equal(0x0102030405060708UL, BinaryPrimitives.ReadUInt64LittleEndian(encoded.AsSpan(16, 8)));

            // Round-trip over BTH1 LogicalChannel.Input (channel 8)
            using var mem = new MemoryStream();
            await Wire.WriteAsync(mem, new Frame(LogicalChannel.Input, 9, 555, encoded), ct);
            mem.Position = 0;
            var frame = await Wire.ReadAsync(mem, ct);
            Check.Equal(LogicalChannel.Input, frame.Channel);
            Check.Equal(9u, frame.Sequence);
            var (decoded, text) = InputWire.Decode(frame.Payload);
            Check.Equal(rel, decoded);
            Check.True(text is null);

            // Vietnamese UTF-8 UnicodeText round-trip
            const string vi = "Tiếng Việt ăâđêôơư 🚀";
            byte[] viBytes = InputWire.Encode(new InputEvent(InputEventKind.UnicodeText, EventTimeUs: 999), vi);
            Check.Equal(24 + Encoding.UTF8.GetByteCount(vi), viBytes.Length);
            var (viEv, viOut) = InputWire.Decode(viBytes);
            Check.Equal(InputEventKind.UnicodeText, viEv.Kind);
            Check.Equal(vi, viOut);

            // Boundary limits: 4096 allowed on channel 8, 4097 rejected, channel 9 rejected
            Check.Equal(4096, Wire.Limit(LogicalChannel.Input));
            await Check.Throws<InvalidDataException>(async () =>
                await Wire.WriteAsync(new MemoryStream(), new Frame(LogicalChannel.Input, 1, 0, new byte[4097]), ct));
            await Check.Throws<InvalidDataException>(async () =>
                await Wire.WriteAsync(new MemoryStream(), new Frame((LogicalChannel)9, 1, 0, new byte[16]), ct));

            // Reject malformed frames (trailing bytes, bad version, invalid UTF-8, invalid edge)
            byte[] withGarbage = [.. encoded, 0xFF];
            await Check.Throws<InvalidDataException>(() => { InputWire.Decode(withGarbage); return Task.CompletedTask; });
            byte[] badUtf8 = [.. viBytes];
            badUtf8[24] = 0xFF;
            await Check.Throws<InvalidDataException>(() => { InputWire.Decode(badUtf8); return Task.CompletedTask; });
            await Check.Throws<InvalidDataException>(() =>
            {
                InputWire.Encode(new InputEvent(InputEventKind.EdgeEnter, Flags: 9));
                return Task.CompletedTask;
            });
        });

        await test("mesh.max-8-peers-capabilities-and-pinned-tls-pairing", async () =>
        {
            string dir = Path.Combine(root, "mesh-pair");
            Directory.CreateDirectory(dir);
            string keyPath = Path.Combine(dir, "session.key");
            await File.WriteAllTextAsync(keyPath, Convert.ToHexString(key), ct);

            // MaxPeerSessions 1..8 valid, 0 and 9 invalid
            Check.Equal(8, new HostConfig().MaxPeerSessions);
            using (var valid8 = new HostRuntime(new HostConfig { KeyFile = keyPath, Transport = "localhost", MaxPeerSessions = 8, EnableHttpApi = false, StreamAudio = false, Lan = new() { Enabled = false, AdvertiseMdns = false } }, dataDirectory: Path.Combine(dir, "h8")))
            {
                Check.Equal(8, valid8.Mesh.GetStatusSnapshot().MaxPeerSessions);
            }
            await Check.Throws<InvalidDataException>(() =>
            {
                using var invalid9 = new HostRuntime(new HostConfig { KeyFile = keyPath, Transport = "localhost", MaxPeerSessions = 9, EnableHttpApi = false, StreamAudio = false }, dataDirectory: Path.Combine(dir, "h9"));
                return Task.CompletedTask;
            });

            // Real pinned-TLS Master <-> Peer pairing + auth + hello + channel 8 input frame
            using var cert = LanCertificateStore.CreateEphemeral("MasterPC");
            var pairing = new QrPairingService();
            var devices = new DeviceRegistry(Path.Combine(dir, "devices.json"));
            await using var server = new LanTlsServer(cert, key, pairing, port: 0, bindAddress: IPAddress.Loopback, pcName: "MasterPC", devices: devices);
            server.Start();

            var snap = pairing.CreateSession("MasterPC", server.Fingerprint, server.Port, ["127.0.0.1"]);
            Check.True(QrPairingService.TryParsePairingUri(snap.PairingUri, out var parsed) && parsed is not null);
            Check.Equal(server.Port, parsed!.Port);
            Check.Equal(server.Fingerprint, parsed.Fingerprint);

            // Wrong fingerprint MUST be rejected by pinned TLS
            await Check.Throws<Exception>(() => LanTlsServer.ClaimPairingAsync(
                "127.0.0.1", server.Port, new string('f', 64), parsed.OneTimeCode, "peer-mac", "Hackintosh", "macos", ct));

            // Correct fingerprint succeeds and returns 32-byte session key
            var claimed = await LanTlsServer.ClaimPairingAsync(
                "127.0.0.1", server.Port, server.Fingerprint, parsed.OneTimeCode, "peer-mac", "Hackintosh", "macos", ct);
            Check.Equal(server.PcId, claimed.PcId);
            Check.Equal(Convert.ToHexString(key).ToLowerInvariant(), claimed.SessionKeyHex);

            // Authenticate as desktop Peer Client over pinned TLS and exchange channel 8 binary input frame
            var (tcp, ssl) = await LanTlsServer.ConnectPinnedClientAsync("127.0.0.1", server.Port, server.Fingerprint, ct);
            await using var sslScope = ssl;
            using var tcpScope = tcp;
            await LanTlsServer.AuthenticatePeerClientAsync(ssl, key, "peer-mac", "Hackintosh", "macos", ct);

            await using var accepted = await server.Sessions.ReadAsync(ct);
            Check.Equal("peer-mac", accepted.DeviceId);
            Check.Equal("macos", accepted.DeviceKind);

            await using var serverConn = new Connection(accepted.Stream);
            await using var clientConn = new Connection(ssl);

            var receivedInput = new TaskCompletionSource<(InputEvent Ev, string? Text)>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task serverRead = serverConn.RunAsync((frame, msg, _) =>
            {
                if (frame.Channel == LogicalChannel.Input)
                    receivedInput.TrySetResult(InputWire.Decode(frame.Payload));
                return ValueTask.CompletedTask;
            }, sessionCts.Token);
            Task clientRead = clientConn.RunAsync(async (frame, msg, token) =>
            {
                if (msg?.Type == "hello")
                {
                    await clientConn.SendAsync(LogicalChannel.Control, Message.Create("ok", WireJson.Object(
                        ("agent", "BackThread.MacPeer"),
                        ("deviceKind", "macos"),
                        ("capabilities", new[] { "mesh-peer-v1", "kvm-v1", "file-drag-v1" }),
                        ("screenMetrics", new ScreenMetricsSnapshot(2560, 1440, 2.0))), replyTo: msg.Id), token);
                }
            }, sessionCts.Token);

            try
            {
                var helloReply = await serverConn.RequestAsync(LogicalChannel.Control, "hello", WireJson.Object(
                    ("host", "BackThread.Host"), ("deviceKind", "windows"),
                    ("capabilities", new[] { "mesh-peer-v1", "kvm-v1", "file-drag-v1" })), ct);
                Check.Equal("macos", helloReply.Body.GetProperty("deviceKind").GetString());

                byte[] viInput = InputWire.Encode(new InputEvent(InputEventKind.UnicodeText, EventTimeUs: 777), "Xin chào Mac");
                await clientConn.SendFrameAsync(LogicalChannel.Input, viInput, 777, ct);
                var got = await receivedInput.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Check.Equal(InputEventKind.UnicodeText, got.Ev.Kind);
                Check.Equal("Xin chào Mac", got.Text);
            }
            finally
            {
                await sessionCts.CancelAsync();
                try { await Task.WhenAll(serverRead, clientRead); } catch { }
            }
        });

        await test("kvm.layout-edge-crossing-dwell-deadzone-and-hid-swap", () =>
        {
            var layout = new MeshLayoutEngine();
            layout.UpsertNode(new MeshNodeLayout("win", "Windows PC", "windows", "Master", 1920, 1080, 1.0, 0, 0, true, true, true, true), preserveSavedPosition: false);
            layout.UpsertNode(new MeshNodeLayout("mac", "Hackintosh", "macos", "Peer", 2560, 1440, 2.0, 1920, 0, true, false, true, true), preserveSavedPosition: false);

            // Corner dead-zone blocks y=5 and y=1075
            Check.True(layout.ResolveEdgeCrossing("win", ScreenEdge.Right, 1919, 5, cornerDeadZonePx: 24) is null);
            Check.True(layout.ResolveEdgeCrossing("win", ScreenEdge.Right, 1919, 1075, cornerDeadZonePx: 24) is null);

            // Mid-edge crossing from Windows right edge -> macOS left edge maps proportionally
            var crossing = layout.ResolveEdgeCrossing("win", ScreenEdge.Right, 1919, 540, cornerDeadZonePx: 24);
            Check.True(crossing is not null);
            Check.Equal("mac", crossing!.TargetNodeId);
            Check.Equal(ScreenEdge.Left, crossing.EntryEdge);
            Check.Equal(4, crossing.TargetX);
            Check.True(crossing.TargetY is > 400 and < 900);

            // Anti-accidental dwell tracker
            var dwell = new EdgeDwellTracker();
            Check.True(!dwell.Update(ScreenEdge.Right, 1000, dwellMs: 120));
            Check.True(!dwell.Update(ScreenEdge.Right, 1119, dwellMs: 120));
            Check.True(dwell.Update(ScreenEdge.Right, 1120, dwellMs: 120));
            Check.True(!dwell.Update(null, 1130, dwellMs: 120));
            Check.True(!dwell.Update(ScreenEdge.Right, 1140, dwellMs: 120));

            // HID key mapping + Ctrl<->Cmd swap
            Check.Equal((ushort)0x06, HidKeyMap.WindowsVkToHid(0x43)); // 'C'
            Check.True(HidKeyMap.TryHidToWindowsVk(0x06, out ushort vkC, out bool extC) && vkC == 0x43 && !extC);
            var (swappedKey, swappedMods) = HidKeyMap.ApplySwapCtrlCmd(HidKeyMap.HidLeftCtrl, InputModifiers.LeftCtrl | InputModifiers.LeftShift, swap: true);
            Check.Equal(HidKeyMap.HidLeftGui, swappedKey);
            Check.True((swappedMods & InputModifiers.LeftMeta) != 0 && (swappedMods & InputModifiers.LeftCtrl) == 0 && (swappedMods & InputModifiers.LeftShift) != 0);
            return Task.CompletedTask;
        });

        await test("kvm.watchdog-500ms-auto-release-and-failsafe-hotkeys", () =>
        {
            var wd = new KvmInputWatchdog();
            wd.RecordKey(0x04, pressed: true, nowMs: 1000);
            wd.RecordKey(HidKeyMap.HidLeftCtrl, pressed: true, nowMs: 1010);
            wd.RecordMouseButton(MouseButtonId.Left, pressed: true, nowMs: 1020);
            Check.Equal(2, wd.HeldKeyCount);
            Check.Equal(1, wd.HeldMouseButtonCount);

            var early = wd.CheckTimeout(nowMs: 1519, timeoutMs: 500);
            Check.True(!early.TimedOut);
            var expired = wd.CheckTimeout(nowMs: 1520, timeoutMs: 500);
            Check.True(expired.TimedOut);
            Check.Equal(2, expired.KeysToRelease.Length);
            Check.Equal(1, expired.ButtonsToRelease.Length);
            Check.Equal(0, wd.HeldKeyCount);
            Check.Equal(0, wd.HeldMouseButtonCount);

            var fs = new FailsafeHotkeyDetector();
            Check.True(!fs.CheckKeyDown(HidKeyMap.HidHome, InputModifiers.LeftCtrl, 100));
            Check.True(fs.CheckKeyDown(HidKeyMap.HidHome, InputModifiers.LeftCtrl | InputModifiers.LeftAlt, 200));
            Check.True(!fs.CheckKeyDown(HidKeyMap.HidScrollLock, InputModifiers.None, 1000));
            Check.True(!fs.CheckKeyDown(HidKeyMap.HidScrollLock, InputModifiers.None, 1500)); // > 400ms -> treated as fresh 1st tap
            Check.True(fs.CheckKeyDown(HidKeyMap.HidScrollLock, InputModifiers.None, 1750));  // 250ms after 1500 -> double tap!
            return Task.CompletedTask;
        });

        await test("filedrag.smart-hybrid-threshold-copy-semantics-and-path-guard", async () =>
        {
            const long limit25Mb = 25L * 1024 * 1024;
            Check.Equal("speculative", BulkStreamProtocol.ClassifyTransferMode([new(0, "small.pdf", false, limit25Mb, 0)]));
            Check.Equal("promise", BulkStreamProtocol.ClassifyTransferMode([new(0, "big.iso", false, limit25Mb + 1, 0)]));
            Check.Equal("promise", BulkStreamProtocol.ClassifyTransferMode([new(0, "folder", true, 0, 0)]));
            Check.Equal("promise", BulkStreamProtocol.ClassifyTransferMode([
                new(0, "a.bin", false, 15L * 1024 * 1024, 0),
                new(1, "b.bin", false, 15L * 1024 * 1024, 0)
            ]));

            foreach (string bad in new[] { "../evil.txt", "a/../../b", "/etc/passwd", "\\windows\\sys", "C:\\a.txt", "CON", "nul.txt", "LPT1.bin", "bad.", "bad:stream", "a\0b" })
            {
                await Check.Throws<InvalidDataException>(() =>
                {
                    BulkPathGuard.ValidateRelativePath(bad);
                    return Task.CompletedTask;
                });
            }
            Check.Equal("sub/nested/hello.txt", BulkPathGuard.ValidateRelativePath("sub\\nested\\hello.txt"));
        });

        await test("filedrag.bulk-tls-file-directory-sha256-tamper-and-qos-isolation", async () =>
        {
            string dir = Path.Combine(root, "bulk-tls");
            string srcDir = Path.Combine(dir, "src");
            string dstDir = Path.Combine(dir, "dst");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(dstDir);

            // 1. Create source file & nested source directory
            string srcFile = Path.Combine(srcDir, "design-spec.bin");
            byte[] fileData = RandomNumberGenerator.GetBytes(256 * 1024 + 137);
            await File.WriteAllBytesAsync(srcFile, fileData, ct);
            string expectedFileSha = Convert.ToHexString(SHA256.HashData(fileData)).ToLowerInvariant();

            string srcFolder = Path.Combine(srcDir, "ProjectFolder");
            Directory.CreateDirectory(Path.Combine(srcFolder, "sub", "nested"));
            Directory.CreateDirectory(Path.Combine(srcFolder, "empty_sub"));
            byte[] nestedBytes = Encoding.UTF8.GetBytes("Nội dung Tiếng Việt trong thư mục lồng nhau!");
            await File.WriteAllBytesAsync(Path.Combine(srcFolder, "sub", "nested", "notes.txt"), nestedBytes, ct);
            await File.WriteAllBytesAsync(Path.Combine(srcFolder, "root.bin"), RandomNumberGenerator.GetBytes(4096), ct);

            using var cert = LanCertificateStore.CreateEphemeral("BulkSourcePC");
            string fp = LanCertificateStore.GetFingerprint(cert);
            await using var bulkServer = new BulkTlsServer(cert, key, preferredPort: 0, bindAddress: IPAddress.Loopback);
            bulkServer.Start();
            Check.True(bulkServer.Port > 0);

            // 2. Single file speculative offer + Bulk TLS pull + Copy semantics (source untouched!)
            var fileOffer = bulkServer.RegisterOffer("offer-file-1", "src-node", "dst-node", "127.0.0.1", fp, [srcFile]);
            Check.Equal("speculative", fileOffer.Mode);
            string pulledFile = Path.Combine(dstDir, "design-spec.bin");
            string actualSha = await BulkTlsClient.PullItemAsync(
                "127.0.0.1", bulkServer.Port, fp, key, "mac-peer", "Hackintosh",
                fileOffer.TransferId, 0, isDirectory: false, pulledFile, null, ct);
            Check.Equal(expectedFileSha, actualSha);
            Check.True((await File.ReadAllBytesAsync(pulledFile, ct)).SequenceEqual(fileData));
            Check.True(File.Exists(srcFile), "Copy semantics violated: source file was deleted!");

            // 3. Nested directory promise offer + on-the-fly streaming extraction (ZERO temp zip on disk!)
            var dirOffer = bulkServer.RegisterOffer("offer-dir-1", "src-node", "dst-node", "127.0.0.1", fp, [srcFolder]);
            Check.Equal("promise", dirOffer.Mode);
            string pulledFolder = Path.Combine(dstDir, "ProjectFolder");
            string dirSha = await BulkTlsClient.PullItemAsync(
                "127.0.0.1", bulkServer.Port, fp, key, "mac-peer", "Hackintosh",
                dirOffer.TransferId, 0, isDirectory: true, pulledFolder, null, ct);
            Check.Equal(64, dirSha.Length);
            Check.True(Directory.Exists(Path.Combine(pulledFolder, "empty_sub")));
            Check.True((await File.ReadAllBytesAsync(Path.Combine(pulledFolder, "sub", "nested", "notes.txt"), ct)).SequenceEqual(nestedBytes));
            Check.True(Directory.GetFiles(dir, "*.zip", SearchOption.AllDirectories).Length == 0, "Temp zip file must not be created.");

            // 4. SHA-256 tamper rejection leaves ZERO partial files behind
            using (var tampered = new MemoryStream())
            {
                await BulkStreamProtocol.WritePacketAsync(tampered, BulkStreamProtocol.KindData, Encoding.UTF8.GetBytes("hello"), ct);
                await BulkStreamProtocol.WritePacketAsync(tampered, BulkStreamProtocol.KindEnd, new byte[32], ct); // wrong SHA-256
                tampered.Position = 0;
                string badDst = Path.Combine(dstDir, "tampered.bin");
                await Check.Throws<InvalidDataException>(() => BulkStreamProtocol.ReadFileAsync(tampered, badDst, null, ct));
                Check.True(!File.Exists(badDst));
                Check.True(Directory.GetFiles(dstDir, "*.btpart-*").Length == 0);
            }

            // 5. QoS isolation: concurrent 4 MiB Bulk TLS transfer does NOT starve LogicalChannel.Input on control socket
            string bigFile = Path.Combine(srcDir, "big-4mb.bin");
            await File.WriteAllBytesAsync(bigFile, RandomNumberGenerator.GetBytes(4 * 1024 * 1024), ct);
            var bigOffer = bulkServer.RegisterOffer("offer-big", "src-node", "dst-node", "127.0.0.1", fp, [bigFile]);

            using var ctrlListener = new TcpListener(IPAddress.Loopback, 0);
            ctrlListener.Start();
            using var ctrlClientTcp = new TcpClient { NoDelay = true };
            var connectCtrl = ctrlClientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)ctrlListener.LocalEndpoint).Port, ct);
            using var ctrlServerTcp = await ctrlListener.AcceptTcpClientAsync(ct);
            await connectCtrl;
            await using var ctrlSender = new Connection(ctrlClientTcp.GetStream());
            await using var ctrlReceiver = new Connection(ctrlServerTcp.GetStream());

            int receivedInputs = 0;
            var all50 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task recvLoop = ctrlReceiver.RunAsync((f, _, _) =>
            {
                if (f.Channel == LogicalChannel.Input && Interlocked.Increment(ref receivedInputs) == 50)
                    all50.TrySetResult();
                return ValueTask.CompletedTask;
            }, recvCts.Token);

            try
            {
                Task<string> bulkTask = BulkTlsClient.PullItemAsync(
                    "127.0.0.1", bulkServer.Port, fp, key, "mac-peer", "Hackintosh",
                    bigOffer.TransferId, 0, isDirectory: false, Path.Combine(dstDir, "big-4mb.bin"), null, ct);

                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 50; i++)
                {
                    byte[] move = InputWire.Encode(new InputEvent(InputEventKind.MouseRel, Dx: i, Dy: -i, EventTimeUs: (ulong)i));
                    await ctrlSender.SendFrameAsync(LogicalChannel.Input, move, (ulong)i, ct);
                }
                await all50.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                sw.Stop();
                Check.Equal(50, receivedInputs);
                string bigSha = await bulkTask;
                Check.Equal(64, bigSha.Length);
            }
            finally
            {
                await recvCts.CancelAsync();
                try { await recvLoop; } catch { }
            }
        });

        await test("mdns.browser-parses-backthread-announcement", () =>
        {
            byte[] pkt = LanNetworkDiscovery.BuildMdnsAnnouncementPacket(
                "Hackintosh-Mac", "hackintosh", 23453, "0123456789abcdef", "0123456789abcdef", IPAddress.Parse("192.168.1.55"));
            var parsed = LanNetworkDiscovery.ParseMdnsAnnouncementPacket(pkt);
            Check.True(parsed is not null);
            Check.Equal("Hackintosh-Mac", parsed!.InstanceName);
            Check.Equal("192.168.1.55", parsed.HostAddress);
            Check.Equal(23453, parsed.Port);
            Check.Equal("0123456789abcdef", parsed.PcId);
            Check.Equal("0123456789abcdef", parsed.FingerprintPrefix);
            return Task.CompletedTask;
        });

        await test("filedrag.win32-com-abi-qi-istream-iasyncoperation-and-registerdragdrop", () =>
        {
            if (!OperatingSystem.IsWindows())
                return Task.CompletedTask;

            Check.Equal(40, WindowsKvmBackend.NativeInputStructSize);
            byte[] sample = Encoding.UTF8.GetBytes("Native Win32 COM IStream + IAsyncOperation + Vietnamese ăâđêôơư!");
            WindowsFileDragBackend.VerifyComInteropSelfCheck(sample);
            return Task.CompletedTask;
        });

        await test("filedrag.peer-to-master-distinct-session-key-and-missing-path-alignment", async () =>
        {
            string dir = Path.Combine(root, "bulk-peer-to-master");
            Directory.CreateDirectory(dir);
            string missingPath = Path.Combine(dir, "does-not-exist.bin");
            string realPath = Path.Combine(dir, "real-payload.bin");
            byte[] payload = RandomNumberGenerator.GetBytes(96 * 1024 + 19);
            await File.WriteAllBytesAsync(realPath, payload, ct);
            string expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            byte[] peerOwnKey = RandomNumberGenerator.GetBytes(32);
            byte[] masterKey = RandomNumberGenerator.GetBytes(32);
            using var peerCert = LanCertificateStore.CreateEphemeral("PeerPC");
            string peerFp = LanCertificateStore.GetFingerprint(peerCert);

            await using var peerBulk = new BulkTlsServer(peerCert, peerOwnKey, preferredPort: 0, bindAddress: IPAddress.Loopback)
            {
                SessionKeyResolver = remoteId => string.Equals(remoteId, "master-pc-01", StringComparison.OrdinalIgnoreCase) ? masterKey : null
            };
            peerBulk.Start();

            // RegisterOffer with a missing path BEFORE realPath MUST keep index 0 aligned with realPath!
            var offer = peerBulk.RegisterOffer("offer-peer-1", "peer-pc", "master-pc-01", "127.0.0.1", peerFp, [missingPath, realPath]);
            Check.Equal(1, offer.Items.Length);
            Check.Equal("real-payload.bin", offer.Items[0].Name);

            // Master pulls from Peer using Master's paired session key (NOT peerOwnKey) -> MUST SUCCEED
            string dstOk = Path.Combine(dir, "pulled-by-master.bin");
            string sha = await BulkTlsClient.PullItemAsync(
                "127.0.0.1", peerBulk.Port, peerFp, masterKey, "master-pc-01", "MasterMac",
                offer.TransferId, 0, isDirectory: false, dstOk, null, ct);
            Check.Equal(expectedSha, sha);
            Check.True((await File.ReadAllBytesAsync(dstOk, ct)).SequenceEqual(payload));

            // Wrong key for master-pc-01 MUST be rejected
            await Check.Throws<Exception>(() => BulkTlsClient.PullItemAsync(
                "127.0.0.1", peerBulk.Port, peerFp, peerOwnKey, "master-pc-01", "MasterMac",
                offer.TransferId, 0, isDirectory: false, Path.Combine(dir, "should-fail.bin"), null, ct));
        });

        await test("mesh.no-ghost-local-node-no-cancel-pingpong-and-peer-layout-safety", async () =>
        {
            string dir = Path.Combine(root, "mesh-regressions");
            Directory.CreateDirectory(dir);
            using var cert = LanCertificateStore.CreateEphemeral("WinNode");
            string expectedPcId = LanCertificateStore.GetPcId(LanCertificateStore.GetFingerprint(cert));

            await using var coord = new MeshCoordinator(dir, key, maxPeerSessions: 8, enableOsHooks: false);
            coord.Start(cert, controlPort: 0, avoidBulkPort: null, bindAddress: IPAddress.Loopback);

            // 1. Exactly ONE local node with PcId (zero duplicate ghost "win-<machine>" node!)
            var nodes = coord.Layout.Snapshot();
            Check.Equal(1, nodes.Count(n => n.IsLocal));
            Check.Equal(expectedPcId, nodes.Single(n => n.IsLocal).NodeId);
            Check.Equal(expectedPcId, coord.LocalNodeId);

            // 2. Peer connecting to Master MUST NOT broadcast its default layout over Master's layout,
            //    and incoming filedrag.cancel MUST NOT echo filedrag.cancel back (no infinite ping-pong loop!)
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var clientTcp = new TcpClient { NoDelay = true };
            var connectTask = clientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            using var serverTcp = await listener.AcceptTcpClientAsync(ct);
            await connectTask;

            await using var masterSide = new Connection(serverTcp.GetStream());
            await using var peerSide = new Connection(clientTcp.GetStream());
            var masterReceivedTypes = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task masterReader = masterSide.RunAsync((_, m, _) =>
            {
                if (m is not null) masterReceivedTypes.Enqueue(m.Type);
                return ValueTask.CompletedTask;
            }, loopCts.Token);

            try
            {
                var masterHello = Message.Create("hello", WireJson.Object(
                    ("deviceKind", "macos"),
                    ("role", "Master"),
                    ("capabilities", new[] { "mesh-peer-v1", "kvm-v1", "file-drag-v1" }),
                    ("screenMetrics", new ScreenMetricsSnapshot(2560, 1440, 2.0))));
                coord.RegisterPeerFromHello("master-mac", "Hackintosh", "127.0.0.1", peerSide, masterHello.Body, key, new string('a', 64), broadcastLayout: false);

                var cancelMsg = Message.Create("filedrag.cancel", WireJson.Object(("transferId", "tx-loop-guard")));
                bool handled = await coord.TryHandleMeshMessageAsync("master-mac", new Frame(LogicalChannel.Control, 1, 0, cancelMsg.Encode()), cancelMsg, peerSide, ct);
                Check.True(handled);

                await Task.Delay(250, ct);
                var types = masterReceivedTypes.ToArray();
                Check.True(!types.Contains("mesh.layout.sync"), "Peer must not overwrite Master layout on hello.");
                Check.True(!types.Contains("filedrag.cancel"), "Incoming filedrag.cancel must not echo back (infinite loop).");
            }
            finally
            {
                await loopCts.CancelAsync();
                try { await masterReader; } catch { }
            }
        });

        await test("ios.mesh-registration-screen-rotation-and-bulk-push-autosave", async () =>
        {
            string dir = Path.Combine(root, "ios-mesh-push");
            string dropDir = Path.Combine(dir, "BackThreadDrop");
            string srcFile = Path.Combine(dir, "photo-from-iphone.jpg");
            Directory.CreateDirectory(dir);
            byte[] payload = RandomNumberGenerator.GetBytes(32 * 1024 + 77);
            await File.WriteAllBytesAsync(srcFile, payload, ct);
            string expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            using var cert = LanCertificateStore.CreateEphemeral("WinHub");
            string fp = LanCertificateStore.GetFingerprint(cert);

            await using var coord = new MeshCoordinator(dir, key, maxPeerSessions: 8, enableOsHooks: false)
            {
                AutoSaveDropDirectoryOverride = dropDir
            };
            coord.Start(cert, controlPort: 0, avoidBulkPort: null, bindAddress: IPAddress.Loopback);
            Check.True(coord.BulkPort > 0);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var clientTcp = new TcpClient { NoDelay = true };
            var connectTask = clientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            using var serverTcp = await listener.AcceptTcpClientAsync(ct);
            await connectTask;

            await using var peerSide = new Connection(clientTcp.GetStream());
            var iosHello = Message.Create("hello", WireJson.Object(
                ("deviceKind", "ios"),
                ("role", "Peer"),
                ("capabilities", new[] { "mesh-peer-v1", "kvm-v1", "file-drag-v1" }),
                ("screenMetrics", new ScreenMetricsSnapshot(375, 667, 2.0))));
            coord.RegisterPeerFromHello("ios-iphone7", "iPhone 7", "127.0.0.1", peerSide, iosHello.Body, key, null, broadcastLayout: false);

            var node = coord.Layout.GetNode("ios-iphone7");
            Check.True(node is not null);
            Check.Equal("ios", node!.DeviceKind);
            Check.True(node.SupportsKvm);
            Check.True(node.SupportsFileDrag);
            Check.Equal(375, node.Width);
            Check.Equal(667, node.Height);

            // Simulate iPhone rotating to Landscape via mesh.screen.update
            var rotMsg = Message.Create("mesh.screen.update", WireJson.Object(
                ("screenMetrics", new ScreenMetricsSnapshot(667, 375, 2.0))));
            bool rotHandled = await coord.TryHandleMeshMessageAsync("ios-iphone7",
                new Frame(LogicalChannel.Control, 1, 0, rotMsg.Encode()), rotMsg, peerSide, ct);
            Check.True(rotHandled);
            var rotated = coord.Layout.GetNode("ios-iphone7");
            Check.Equal(667, rotated!.Width);
            Check.Equal(375, rotated.Height);

            // Simulate iPhone -> Windows pushMode offer + BulkTlsClient.PushItemAsync
            var pushOffer = Message.Create("filedrag.offer", WireJson.Object(
                ("transferId", "ios-tx-001"),
                ("sourceNodeId", "ios-iphone7"),
                ("targetNodeId", coord.LocalNodeId),
                ("bulkHost", ""),
                ("bulkPort", 0),
                ("fingerprint", ""),
                ("mode", "push"),
                ("pushMode", true),
                ("autoSave", true),
                ("totalBytes", payload.LongLength),
                ("items", new[] { new BulkDragItemManifest(0, "photo-from-iphone.jpg", false, payload.LongLength, 0) })));
            bool offerHandled = await coord.TryHandleMeshMessageAsync("ios-iphone7",
                new Frame(LogicalChannel.Control, 2, 0, pushOffer.Encode()), pushOffer, peerSide, ct);
            Check.True(offerHandled);

            string pushSha = await BulkTlsClient.PushItemAsync(
                "127.0.0.1", coord.BulkPort, fp, key,
                "ios-iphone7", "iPhone 7", "ios-tx-001", 0, isDirectory: false, srcFile, null, ct);
            Check.Equal(expectedSha, pushSha);

            string savedFile = Path.Combine(dropDir, "photo-from-iphone.jpg");
            for (int w = 0; w < 80 && !File.Exists(savedFile); w++)
                await Task.Delay(25, ct);
            Check.True(File.Exists(savedFile));
            Check.True((await File.ReadAllBytesAsync(savedFile, ct)).SequenceEqual(payload));

            // Pushing same filename again must collide safely with " (1)" instead of overwriting
            var pushOffer2 = Message.Create("filedrag.offer", WireJson.Object(
                ("transferId", "ios-tx-002"),
                ("sourceNodeId", "ios-iphone7"),
                ("targetNodeId", coord.LocalNodeId),
                ("bulkHost", ""),
                ("bulkPort", 0),
                ("fingerprint", ""),
                ("mode", "push"),
                ("pushMode", true),
                ("autoSave", true),
                ("totalBytes", payload.LongLength),
                ("items", new[] { new BulkDragItemManifest(0, "photo-from-iphone.jpg", false, payload.LongLength, 0) })));
            await coord.TryHandleMeshMessageAsync("ios-iphone7",
                new Frame(LogicalChannel.Control, 3, 0, pushOffer2.Encode()), pushOffer2, peerSide, ct);
            await BulkTlsClient.PushItemAsync(
                "127.0.0.1", coord.BulkPort, fp, key,
                "ios-iphone7", "iPhone 7", "ios-tx-002", 0, isDirectory: false, srcFile, null, ct);
            string collidedFile = Path.Combine(dropDir, "photo-from-iphone (1).jpg");
            for (int w = 0; w < 80 && !File.Exists(collidedFile); w++)
                await Task.Delay(25, ct);
            Check.True(File.Exists(collidedFile));
        });

        await test("kvm.stationary-dwell-snap-gap-and-live-capability-update", async () =>
        {
            // 1. Stationary edge dwell IsReady check (timer polling when WM_MOUSEMOVE stops arriving)
            var dwell = new EdgeDwellTracker();
            Check.True(!dwell.Update(ScreenEdge.Right, 1000, 40));
            Check.Equal(ScreenEdge.Right, dwell.ActiveEdge);
            Check.True(!dwell.IsReady(1039, 40));
            Check.True(dwell.IsReady(1040, 40));

            // 2. Realistic 1366x768 Windows + 375x667 iPhone with gap up to 120 px on Right edge
            var layout = new MeshLayoutEngine();
            layout.UpsertNode(new MeshNodeLayout("win-1366", "PC", "windows", "Master", 1366, 768, 1.0, 0, 0, true, true, true, true), preserveSavedPosition: false);
            layout.UpsertNode(new MeshNodeLayout("ios-6", "iPhone", "ios", "Peer", 375, 667, 2.0, 1480, 40, true, false, false, true), preserveSavedPosition: false);

            // Initially SupportsKvm == false -> must NOT cross
            Check.True(layout.ResolveEdgeCrossing("win-1366", ScreenEdge.Right, 1365, 300, 24) is null);

            // Flip via Coordinator + mesh.capabilities.update
            string tmpDir = Path.Combine(root, "kvm-cap-update");
            Directory.CreateDirectory(tmpDir);
            await using var coord = new MeshCoordinator(tmpDir, key, maxPeerSessions: 8, localNodeId: "win-1366", enableOsHooks: false);
            coord.Layout.UpsertNode(new MeshNodeLayout("win-1366", "PC", "windows", "Master", 1366, 768, 1.0, 0, 0, true, true, true, true), preserveSavedPosition: false);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var clientTcp = new TcpClient { NoDelay = true };
            var connectTask = clientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            using var serverTcp = await listener.AcceptTcpClientAsync(ct);
            await connectTask;

            await using var hostSide = new Connection(serverTcp.GetStream());
            await using var peerSide = new Connection(clientTcp.GetStream());
            var drain = peerSide.RunAsync((_, _, _) => ValueTask.CompletedTask, ct);

            var initHello = WireJson.Read<System.Text.Json.JsonElement>("""
                {
                  "deviceKind": "ios",
                  "role": "Peer",
                  "screenMetrics": { "width": 375, "height": 667, "scale": 2.0 },
                  "capabilities": ["mesh-peer-v1", "file-drag-v1"]
                }
                """);
            coord.RegisterPeerFromHello("ios-6", "iPhone", "192.168.1.6", hostSide, initHello, key, null, broadcastLayout: false);
            Check.True(!coord.Layout.GetNode("ios-6")!.SupportsKvm);
            Check.True(coord.Layout.ResolveEdgeCrossing("win-1366", ScreenEdge.Right, 1365, 300, 24) is null);

            var capUpdate = Message.Create("mesh.capabilities.update", WireJson.Object(
                ("capabilities", new[] { "mesh-peer-v1", "kvm-v1", "file-drag-v1" }),
                ("screenMetrics", new ScreenMetricsSnapshot(375, 667, 2.0))));
            bool handled = await coord.TryHandleMeshMessageAsync("ios-6",
                new Frame(LogicalChannel.Control, 4, 0, capUpdate.Encode()), capUpdate, peerSide, ct);
            Check.True(handled);
            Check.True(coord.Layout.GetNode("ios-6")!.SupportsKvm);
            Check.Equal(1, MeshLayoutEngine.DefaultSnapGapPx == 120 ? 1 : 0);

            var cross = coord.Layout.ResolveEdgeCrossing("win-1366", ScreenEdge.Right, 1365, 300, 24);
            Check.True(cross is not null);
            Check.Equal("ios-6", cross!.TargetNodeId);
            Check.Equal(ScreenEdge.Left, cross.EntryEdge);
        });

        await test("kvm.multimonitor-virtual-desktop-edges-and-overlap-eviction", () =>
        {
            // 1. Dual monitor {OriginX=0, OriginY=0, Width=2646, Height=768}: internal seam x=1365 MUST NOT trigger KVM!
            var dualRight = new ScreenMetricsSnapshot(2646, 768, 1.0, 0, 0);
            Check.True(MeshLayoutEngine.DetectVirtualOuterEdge(1365, 380, dualRight, 1) is null);
            Check.True(MeshLayoutEngine.DetectVirtualOuterEdge(1366, 380, dualRight, 1) is null);
            Check.Equal(ScreenEdge.Left, MeshLayoutEngine.DetectVirtualOuterEdge(0, 380, dualRight, 1));
            Check.Equal(ScreenEdge.Right, MeshLayoutEngine.DetectVirtualOuterEdge(2645, 380, dualRight, 1));
            Check.Equal(ScreenEdge.Top, MeshLayoutEngine.DetectVirtualOuterEdge(1400, 0, dualRight, 1));
            Check.Equal(ScreenEdge.Bottom, MeshLayoutEngine.DetectVirtualOuterEdge(1400, 767, dualRight, 1));

            // 2. External monitor positioned to the LEFT of primary (negative OriginX = -1280)
            var dualLeft = new ScreenMetricsSnapshot(2646, 768, 1.0, -1280, 0);
            Check.True(MeshLayoutEngine.DetectVirtualOuterEdge(0, 380, dualLeft, 1) is null);
            Check.True(MeshLayoutEngine.DetectVirtualOuterEdge(-1, 380, dualLeft, 1) is null);
            Check.Equal(ScreenEdge.Left, MeshLayoutEngine.DetectVirtualOuterEdge(-1280, 380, dualLeft, 1));
            Check.Equal(ScreenEdge.Right, MeshLayoutEngine.DetectVirtualOuterEdge(1365, 380, dualLeft, 1));

            // 3. Expanding local PC from 1366 -> 2646 automatically evicts overlapping iPhone (1380 -> 2646)
            var layout = new MeshLayoutEngine();
            layout.UpsertNode(new MeshNodeLayout("win", "Laptop", "windows", "Master", 1366, 768, 1.0, 0, 0, true, true, true, true), preserveSavedPosition: false);
            layout.UpsertNode(new MeshNodeLayout("ios", "iPhone 6", "ios", "Peer", 667, 375, 2.0, 1380, 40, true, false, true, true), preserveSavedPosition: false);
            layout.UpsertNode(new MeshNodeLayout("win", "Laptop", "windows", "Master", 2646, 768, 1.0, 0, 0, true, true, true, true), preserveSavedPosition: true);

            bool moved = layout.ResolveOverlapsWithNode("win", previousWidth: 1366, previousHeight: 768);
            Check.True(moved);
            var ios = layout.GetNode("ios")!;
            Check.Equal(2646, ios.LayoutX);
            Check.Equal(40, ios.LayoutY);

            // Crossing on outer right edge (local-relative x=2645) reaches iPhone cleanly
            var crossing = layout.ResolveEdgeCrossing("win", ScreenEdge.Right, 2645, 200, cornerDeadZonePx: 24);
            Check.True(crossing is not null);
            Check.Equal("ios", crossing!.TargetNodeId);

            // 4. Re-entry warp inset of 28px keeps cursor safely away from edge dwell zone
            var (rx, _) = MeshLayoutEngine.MapEntryPoint(ScreenEdge.Right, 32768, 2646, 768, inset: 28);
            Check.Equal(2646 - 1 - 28, rx);
            var (lx, _) = MeshLayoutEngine.MapEntryPoint(ScreenEdge.Left, 32768, 2646, 768, inset: 28);
            Check.Equal(28, lx);
            return Task.CompletedTask;
        });

        await test("audio.connection-priority-audio-over-input-and-media-portal", async () =>
        {
            await using var gateStream = new PriorityGateWriteStream();
            await using var conn = new Connection(gateStream);

            // Queue initial priming frame so WriteLoopAsync enters and blocks in WriteAsync
            await conn.SendFrameAsync(LogicalChannel.Control, [0x01], 1, ct);
            Check.True(gateStream.WaitForFirstWrite(TimeSpan.FromSeconds(3)));

            // Enqueue Media, Input, Audio while writer is blocked on the priming frame
            await conn.SendFrameAsync(LogicalChannel.Media, [0xAA], 10, ct);
            await conn.SendFrameAsync(LogicalChannel.Media, [0xAB], 11, ct);
            await conn.SendFrameAsync(LogicalChannel.Input, [0xBA], 20, ct);
            await conn.SendFrameAsync(LogicalChannel.Input, [0xBB], 21, ct);
            await conn.SendFrameAsync(LogicalChannel.Audio, [0xCA], 30, ct);
            await conn.SendFrameAsync(LogicalChannel.Audio, [0xCB], 31, ct);
            await conn.SendFrameAsync(LogicalChannel.Audio, [0xCC], 32, ct);

            gateStream.ReleaseGate();

            var decoded = new List<Frame>();
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(4))
            {
                decoded.Clear();
                using var ms = new MemoryStream(gateStream.Snapshot());
                try
                {
                    while (ms.Position < ms.Length)
                        decoded.Add(await Wire.ReadAsync(ms, ct));
                }
                catch
                {
                    // Partial frame write in progress; retry
                }
                if (decoded.Count >= 8) break;
                await Task.Delay(15, ct);
            }

            Check.Equal(8, decoded.Count);
            Check.Equal(0L, conn.DroppedAudio);
            Check.Equal(LogicalChannel.Control, decoded[0].Channel);
            Check.Equal(LogicalChannel.Audio, decoded[1].Channel);
            Check.Equal(LogicalChannel.Audio, decoded[2].Channel);
            Check.Equal(LogicalChannel.Audio, decoded[3].Channel);
            Check.Equal(LogicalChannel.Input, decoded[4].Channel);
            Check.Equal(LogicalChannel.Input, decoded[5].Channel);
            Check.Equal(LogicalChannel.Media, decoded[6].Channel);
            Check.Equal(LogicalChannel.Media, decoded[7].Channel);
        });

        await test("audio.surround-off-clean-classic-fallback", async () =>
        {
            string dir = Path.Combine(root, "classic-fallback");
            Directory.CreateDirectory(dir);
            string keyPath = Path.Combine(dir, "session.key");
            await File.WriteAllTextAsync(keyPath, Convert.ToHexString(key), ct);

            using var rt = new HostRuntime(new HostConfig
            {
                KeyFile = keyPath,
                Transport = "localhost",
                EnableHttpApi = false,
                StreamAudio = false,
                Lan = new() { Enabled = false, AdvertiseMdns = false }
            }, dataDirectory: dir);

            Check.True(!rt.Surround.IsEnabled);
            await rt.SetSurroundAsync(new SurroundSetRequest(Enabled: true), ct);
            Check.True(rt.Surround.IsEnabled);
            Check.True(rt.AudioSync.IsEnabled);

            await rt.SetSurroundAsync(new SurroundSetRequest(Enabled: false), ct);
            Check.True(!rt.Surround.IsEnabled);
            Check.True(!rt.AudioSync.IsEnabled);
        });

        await test("kvm.per-monitor-outer-edges-and-corner-toggle", () =>
        {
            var monitors = new[]
            {
                new MonitorDisplayRect(1, "Màn 1", 0, 0, 1366, 768, true),
                new MonitorDisplayRect(2, "Màn 2", 1366, 0, 1280, 720, false)
            };
            var metrics = new ScreenMetricsSnapshot(2646, 768, 1.0, 0, 0, monitors);

            // Internal shared seam x=1365 at y=380 must NOT trigger an outer crossing
            Check.True(MeshLayoutEngine.DetectOuterEdgeForMonitors(1365, 380, metrics) is null);
            // Outer L-notch edges MUST resolve cleanly per monitor
            Check.Equal(ScreenEdge.Bottom, MeshLayoutEngine.DetectOuterEdgeForMonitors(2000, 719, metrics));
            Check.Equal(ScreenEdge.Right, MeshLayoutEngine.DetectOuterEdgeForMonitors(2645, 380, metrics));
            Check.Equal(ScreenEdge.Right, MeshLayoutEngine.DetectOuterEdgeForMonitors(1365, 750, metrics));

            var layout = new MeshLayoutEngine();
            layout.UpsertNode(new MeshNodeLayout("win", "Windows PC", "windows", "Master", 2646, 768, 1.0, 0, 0, true, true, true, true, Monitors: monitors), preserveSavedPosition: false);
            layout.UpsertNode(new MeshNodeLayout("ios", "iPhone 6", "ios", "Peer", 750, 1334, 2.0, 2646, 0, true, false, true, true), preserveSavedPosition: false);

            // Corner guard (24px) blocks y=5 when AllowCornerCrossing=false, allows when cornerDeadZonePx=0
            Check.True(layout.ResolveEdgeCrossing("win", ScreenEdge.Right, 2645, 5, cornerDeadZonePx: 24) is null);
            var allowedCorner = layout.ResolveEdgeCrossing("win", ScreenEdge.Right, 2645, 5, cornerDeadZonePx: 0);
            Check.True(allowedCorner is not null && allowedCorner.TargetNodeId == "ios");
            return Task.CompletedTask;
        });
    }

    private sealed class PriorityGateWriteStream : Stream
    {
        private readonly MemoryStream _buffer = new();
        private readonly ManualResetEventSlim _firstWriteEntered = new(false);
        private readonly ManualResetEventSlim _gateReleased = new(false);
        private int _writeCount;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _buffer.Length;
        public override long Position { get => _buffer.Position; set => throw new NotSupportedException(); }

        public bool WaitForFirstWrite(TimeSpan timeout) => _firstWriteEntered.Wait(timeout);
        public void ReleaseGate() => _gateReleased.Set();
        public byte[] Snapshot() { lock (_buffer) return _buffer.ToArray(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Interlocked.Increment(ref _writeCount) == 1)
            {
                _firstWriteEntered.Set();
                _gateReleased.Wait(TimeSpan.FromSeconds(5));
            }
            lock (_buffer) _buffer.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _writeCount) == 1)
            {
                _firstWriteEntered.Set();
                _gateReleased.Wait(TimeSpan.FromSeconds(5));
            }
            lock (_buffer) _buffer.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
