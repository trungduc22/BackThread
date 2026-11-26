using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using BackThread.Desktop;
using BackThread.Host;
using BackThread.Transport;
using LopitanCore.Abstractions;
using LopitanCore.Ipc;

namespace BackThread.Daemon;

public static class SmokeTest
{
    public static async Task<int> RunAsync(TextWriter output, bool requireNative = false)
    {
        string root = Path.Combine(Path.GetTempPath(), "backthread-daemon-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using Process process = Process.GetCurrentProcess();
            bool coreClr = process.Modules.Cast<ProcessModule>().Any(module =>
                module.ModuleName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase));
            if (requireNative && (coreClr || RuntimeFeature.IsDynamicCodeSupported))
                throw new InvalidOperationException("The smoke runner must be published as Native AOT.");

            var identity = DaemonContract.CreateIdentity(root);
            string keyPath = Path.Combine(root, "session.key");
            Authentication.CreateKey(keyPath);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            var config = new HostConfig
            {
                KeyFile = keyPath,
                Transport = "localhost",
                DevicePort = ((IPEndPoint)listener.LocalEndpoint).Port,
                EnableHttpApi = false,
                StreamAudio = false,
                Lan = new LanConfig
                {
                    Enabled = false, AdvertiseMdns = false, CertificatePath = Path.Combine(root, "lan-tls.pfx"),
                    DeviceRegistryPath = Path.Combine(root, "devices.json")
                }
            };

            using var runtime = new HostRuntime(config, dataDirectory: root);
            byte[] key = RandomNumberGenerator.GetBytes(32);
            string pipeName = "BackThread_Smoke_" + Guid.NewGuid().ToString("N");
            var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var codec = new PooledFrameCodec(128 * 1024);
            await using var pipe = new DaemonIpcHost(identity, new LopitanWireAuthenticator(key), runtime, new DaemonLog(),
                () => shutdown.TrySetResult(), pipeName);
            pipe.Start();

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = deadline.Token;
            Task agent = RunAgentAsync(listener, Authentication.LoadKey(keyPath), ct);
            Task host = runtime.RunAsync(ct);
            try
            {
                var trustedAuth = new LopitanWireAuthenticator(key);
                var client = Client(trustedAuth);
                var caps = await client.RefreshCapabilitiesAsync(ct: ct);
                Require(caps.SelectMany(c => c.SupportedTaskTypes).ToHashSet().SetEquals(DaemonOperations.All), "Operation allowlist mismatch.");
                var health = await client.CheckHealthAsync(ct);
                Require(health is { IsHealthy: true, ProtocolVersion: "2.0" }, "Protocol v2 health handshake failed.");

                foreach (string operation in new[]
                {
                    DaemonOperations.StatusGet, DaemonOperations.LanStatus, DaemonOperations.OffloadStatus,
                    DaemonOperations.RulesStatus, DaemonOperations.ChargeGuardStatus, DaemonOperations.DiagnosticsSnapshot,
                    DaemonOperations.LanDevicesList, DaemonOperations.MediaStatus, DaemonOperations.LogsTail,
                    DaemonOperations.AudioState, DaemonOperations.AudioSyncStatus, DaemonOperations.DeckState
                })
                {
                    var result = await SendAsync(client, operation);
                    Require(result.State == TaskExecutionState.Completed && result.Output?.ContainsKey("json") == true,
                        $"{operation} failed: {result.ErrorCode} {result.Message}");
                }

                PeerSnapshot? peer = null;
                while (peer is null)
                {
                    var listing = await SendAsync(client, DaemonOperations.PeersList);
                    Require(listing.State == TaskExecutionState.Completed, "Peer listing failed.");
                    peer = WireJson.Read<PeerSnapshot[]>(listing.Output!["json"])?.SingleOrDefault();
                    if (peer is null)
                        await Task.Delay(30, ct);
                }
                var target = new PeerTarget(peer.PeerId, peer.Generation);
                foreach (var operation in new[] { DaemonOperations.PeersSelect, DaemonOperations.PeersLeaseStatus })
                    Require((await SendAsync(client, operation, WireJson.String(target))).State == TaskExecutionState.Completed,
                        operation + " failed for a current peer.");
                var gain = new PeerGainRequest(peer.PeerId, peer.Generation, 0.8f);
                var mute = new PeerMuteRequest(peer.PeerId, peer.Generation, true);
                Require((await SendAsync(client, DaemonOperations.PeersAudioGainSet, WireJson.String(gain))).State == TaskExecutionState.Completed,
                    "Peer gain update failed.");
                Require((await SendAsync(client, DaemonOperations.PeersAudioMuteSet, WireJson.String(mute))).State == TaskExecutionState.Completed,
                    "Peer mute update failed.");
                Require((await SendAsync(client, DaemonOperations.PeersAudioGainSet, WireJson.String(gain with
                    { Generation = peer.Generation + 1 }))).ErrorCode == "INVALID_REQUEST", "A stale session command was accepted.");
                var mixerResult = WireJson.Read<PeerSnapshot[]>((await SendAsync(client, DaemonOperations.PeersList)).Output!["json"]);
                Require(mixerResult?.Single() is { Gain: 0.8f, Muted: true }, "Peer mixer state did not persist.");

                Require((await SendAsync(client, DaemonOperations.PowerProfileSet, """{"profile":"Eco"}""")).State == TaskExecutionState.Completed &&
                    runtime.PowerProfile == BackThread.Worker.PowerProfile.Eco, "Profile update failed.");
                Require((await SendAsync(client, DaemonOperations.PowerProfileSet, """{"profile":"7"}""")).ErrorCode == "INVALID_REQUEST",
                    "Numeric enum payload was accepted.");
                Require((await SendAsync(client, DaemonOperations.MediaSubmit, """{"url":"file:///invalid"}""")).State == TaskExecutionState.Failed,
                    "A non-HTTP media URL was accepted.");
                Require((await SendAsync(client, "unknown.operation")).ErrorCode == EcosystemErrorCodes.CapabilityUnavailable,
                    "An unrecognized operation was accepted.");
                var wrongKey = Client(new LopitanWireAuthenticator(RandomNumberGenerator.GetBytes(32)));
                Require((await SendAsync(wrongKey, DaemonOperations.StatusGet)).ErrorCode == EcosystemErrorCodes.Unauthorized,
                    "A wrong-key client passed verification.");

                try
                {
                    await using var invalidHost = new NamedPipeTaskHost(pipeName + "_guard", new LopitanCore.Engine.LopitanCoordinator(),
                        currentUserOnly: false);
                    throw new InvalidOperationException("Cross-user host accepted construction without an explicit authenticator.");
                }
                catch (ArgumentException error) when (error.ParamName == "authenticator") { }

                var query = trustedAuth.Sign(new LopitanWireMessage(EcosystemMessageKinds.HealthQuery,
                    CorrelationId: Guid.NewGuid().ToString("N"), ProtocolVersion: "2.0"));
                Require((await RoundTripAsync(query)).Kind == EcosystemMessageKinds.HealthResult, "Signed health request was rejected.");
                Require((await RoundTripAsync(query)).ErrorCode == EcosystemErrorCodes.ReplayDetected, "Replay was accepted.");
                Require((await RoundTripAsync(query with { ProtocolVersion = "1.0" })).ErrorCode == EcosystemErrorCodes.UnsupportedProtocol,
                    "Protocol downgrade was accepted.");
                var staleAuth = new LopitanWireAuthenticator(key, clock: new SmokeClock());
                var stale = staleAuth.Sign(new LopitanWireMessage(EcosystemMessageKinds.HealthQuery,
                    CorrelationId: Guid.NewGuid().ToString("N"), ProtocolVersion: "2.0"));
                Require((await RoundTripAsync(stale)).ErrorCode == EcosystemErrorCodes.ClockSkewExceeded, "A stale signature was accepted.");
                var actualRequest = ControlPipe.Request(DaemonOperations.PeersSelect, WireJson.String(target));
                var signedBody = trustedAuth.Sign(new LopitanWireMessage(EcosystemMessageKinds.TaskExecute,
                    CorrelationId: actualRequest.CorrelationId, Request: actualRequest, ProtocolVersion: "2.0"));
                var altered = actualRequest with { Payload = new Dictionary<string, string>(StringComparer.Ordinal) { ["json"] = """{"different":true}""" } };
                Require((await RoundTripAsync(signedBody with { Request = altered })).ErrorCode == EcosystemErrorCodes.Unauthorized,
                    "A modified signed task payload passed verification.");
                Require((await RoundTripAsync(query with { CorrelationId = "modified" })).ErrorCode == EcosystemErrorCodes.Unauthorized,
                    "A modified signed envelope passed verification.");

                Require((await SendAsync(client, DaemonOperations.DaemonShutdown)).State == TaskExecutionState.Completed,
                    "Signed shutdown failed.");
                await shutdown.Task.WaitAsync(ct);
                await output.WriteLineAsync(WireJson.String(WireJson.Object(("nativeAot", !coreClr && !RuntimeFeature.IsDynamicCodeSupported),
                    ("protocol", "2.0"), ("operations", DaemonOperations.All.Count), ("peerOperationsVerified", 5), ("stalePeerCommandRejected", true), ("replayRejected", true),
                    ("wrongKeyRejected", true), ("clockSkewRejected", true), ("crossUserGuard", true), ("downgradeRejected", true), ("tamperRejected", true), ("shutdown", true))));
                return 0;

                NamedPipeTaskExecutor Client(LopitanWireAuthenticator auth) =>
                    new("smoke-client", "BackThread smoke", pipeName, DaemonOperations.All, codec: codec, authenticator: auth);

                Task<TaskStatusUpdate> SendAsync(NamedPipeTaskExecutor from, string operation, string json = "{}") =>
                    from.ExecuteAsync(ControlPipe.Request(operation, json), null, ct);

                async Task<LopitanWireMessage> RoundTripAsync(LopitanWireMessage queryFrame)
                {
                    await using var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                        PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                    await stream.ConnectAsync(ct);
                    await codec.WriteFrameAsync(stream, queryFrame, ct);
                    var response = await codec.ReadFrameAsync<LopitanWireMessage>(stream, ct);
                    if (response is null || !trustedAuth.Verify(response)) throw new InvalidDataException("Unsigned control response.");
                    return response;
                }
            }
            finally
            {
                await deadline.CancelAsync();
                try { await Task.WhenAll(host, agent); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
        }
        catch (Exception ex)
        {
            await output.WriteLineAsync("FAIL " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task RunAgentAsync(TcpListener listener, byte[] key, CancellationToken ct)
    {
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        var stream = tcp.GetStream();
        await Authentication.ServerAsync(stream, key, ct);
        await using var connection = new Connection(stream);
        await connection.RunAsync(async (frame, message, token) =>
        {
            if (message?.Id is not { } id)
                return;
            var response = message.Type == "hello"
                ? WireJson.Object(("deviceName", "Local smoke phone"), ("capabilities", new[] { "multi-pc-v1", "peer-mixer-v1" }))
                : WireJson.Object();
            await connection.SendAsync(frame.Channel, Message.Create("ok", response, replyTo: id), token);
        }, ct);
    }

    private sealed class SmokeClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(-5);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
