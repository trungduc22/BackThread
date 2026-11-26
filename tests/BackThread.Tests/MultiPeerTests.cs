using System.Net;
using System.Net.Sockets;
using BackThread.Host;
using BackThread.Simulator;
using BackThread.Transport;
using LopitanCore.Abstractions;
using LopitanCore.Engine;

namespace BackThread.Tests;

internal static class MultiPeerTests
{
    internal static async Task RunAllAsync(Func<string, Func<Task>, Task> test, string root, byte[] key, CancellationToken ct)
    {
        await test("multi-peer.three-pcs-one-phone-with-usb-wifi-and-isolated-mixer", () => RouteAsync(root, key, ct));
        await test("multi-peer.lease-admission-expiry-and-3d-fence", async () =>
        {
            var clock = new ManualClock();
            await using var owner = new ResourceOwner("audio", 1, 1, TimeSpan.FromSeconds(20), clock);
            var firstScope = new CoordinationScope("audio", "phone-a", "pcm");
            var secondScope = new CoordinationScope("audio", "phone-b", "pcm");
            var first = owner.Admit(firstScope);
            var waiting = owner.Admit(secondScope);
            Check.Equal(AdmissionState.Granted, first.State);
            Check.Equal(AdmissionState.Queued, waiting.State);
            Check.Equal(AdmissionState.Rejected, owner.Admit(secondScope).State);
            var initialLease = await first.WhenGranted!;
            clock.Elapsed = 15000;
            Check.True(owner.Leases.Heartbeat(initialLease.Id, "phone-a"));
            Check.True(!owner.Leases.Heartbeat(initialLease.Id, "phone-b"));
            clock.Elapsed = 36000;
            Check.Equal(1, owner.ActiveLeaseCount);
            await Check.Eventually(() => Task.FromResult(initialLease.Revoked.IsCancellationRequested));
            Check.Equal(secondScope, (await waiting.WhenGranted!.WaitAsync(ct)).Scope);
            Check.True(!owner.Leases.Heartbeat(initialLease.Id, "phone-a"));

            var fence = new GenerationFence();
            var media = firstScope with { CapabilityScope = "handoff" };
            var offload = firstScope with { ResourceId = "offload" };
            long stale = fence.AdvanceScope(firstScope);
            long current = fence.AdvanceScope(firstScope);
            Check.True(!fence.TryAccept(firstScope, stale));
            Check.True(fence.TryAccept(firstScope, current));
            Check.True(fence.TryAccept(secondScope, stale));
            Check.True(fence.TryAccept(media, stale));
            Check.True(fence.TryAccept(offload, stale));
        });
    }

    private static async Task RouteAsync(string root, byte[] key, CancellationToken ct)
    {
        string dir = Path.Combine(root, "multi-peer");
        Directory.CreateDirectory(dir);
        string keyFile = Path.Combine(dir, "session.key");
        File.WriteAllText(keyFile, Convert.ToHexString(key));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var hostA = CreateHost("pc-a", 2);
        using var hostB = CreateHost("pc-b");
        using var hostC = CreateHost("pc-c");
        await using var phone = new MultiPeerPhone(key);
        phone.Start();
        var links = new List<Task>();
        try
        {
            links.Add(ConnectAsync(hostA, "pc-a", TransportRouteKind.WifiLan, stop.Token));
            await Check.Eventually(() => Task.FromResult(phone.Get("pc-a").AudioFrames >= 4 && phone.Get("pc-a").PacketBytes == 1920));
            links.Add(ConnectAsync(hostB, "pc-b", TransportRouteKind.WifiLan, stop.Token));
            links.Add(ConnectAsync(hostC, "pc-c", TransportRouteKind.WifiLan, stop.Token));
            await Check.Eventually(() => Task.FromResult(new[] { "pc-a", "pc-b", "pc-c" }.All(id =>
                phone.Get(id) is { PacketBytes: 3840, AudioFrames: >= 4, Heartbeats: >= 2 })), 9000);

            using var usb = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var wifi = hostA.ListPeers().Single();
            links.Add(ConnectAsync(hostA, "pc-a-usb", TransportRouteKind.Usb, usb.Token));
            await Check.Eventually(() => Task.FromResult(hostA.ListPeers().Length == 2 &&
                phone.Get("pc-a-usb") is { PacketBytes: 1920, AudioFrames: >= 4 }), 9000);
            Check.Equal(wifi.PeerId, hostA.ListPeers().Single(p => p.Selected).PeerId);
            var wired = hostA.ListPeers().Single(p => p.Route == TransportRouteKind.Usb);
            Check.Equal("iphone", wired.DeviceId);

            var wifiTarget = new PeerTarget(wifi.PeerId, wifi.Generation);
            var usbTarget = new PeerTarget(wired.PeerId, wired.Generation);
            Check.Equal(3, hostA.GetPeerLeaseStatus(wifiTarget).Capabilities.Length);
            await hostA.SetPeerMixerAsync(wifiTarget, .5f, true, ct);
            Check.True(phone.Get("pc-a") is { Gain: .5f, Muted: true });
            Check.True(phone.Get("pc-a-usb") is { Gain: 1f, Muted: false });
            Check.True(phone.Get("pc-b") is { Gain: 1f, Muted: false });
            Check.Equal(wired.PeerId, hostA.SelectPeer(usbTarget).PeerId);
            await Check.Throws<InvalidDataException>(() => hostA.SetPeerMixerAsync(wifiTarget with { Generation = wifi.Generation + 1 }, 1, false, ct));

            await usb.CancelAsync();
            await links[^1];
            await Check.Eventually(() => Task.FromResult(hostA.ListPeers().Length == 1 && hostA.ListPeers()[0].Selected));
            Check.Equal(wifi.Generation, hostA.ListPeers()[0].Generation);
            Check.Equal(3, hostA.GetPeerLeaseStatus(wifiTarget).Capabilities.Length);
            await Check.Throws<InvalidDataException>(() => hostA.SetPeerMixerAsync(usbTarget, null, false, ct));

            links.Add(ConnectAsync(hostA, "pc-a-usb", TransportRouteKind.Usb, stop.Token));
            await Check.Eventually(() => Task.FromResult(hostA.ListPeers().Any(p => p.Route == TransportRouteKind.Usb)));
            var replacement = hostA.ListPeers().Single(p => p.Route == TransportRouteKind.Usb);
            Check.True(replacement.Generation > wired.Generation);
            await Check.Throws<InvalidDataException>(() => hostA.SetPeerMixerAsync(usbTarget, null, false, ct));

            int prior = phone.Get("pc-a").AudioFrames;
            await Check.Eventually(() => Task.FromResult(phone.Get("pc-a").AudioFrames > prior));
            Check.Equal(3840, phone.Get("pc-a").PacketBytes);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(links);
        }

        HostRuntime CreateHost(string id, int capacity = 4) => new(new HostConfig
        {
            KeyFile = keyFile, Transport = "localhost", StreamAudio = true, FixtureAudio = true, EnableHttpApi = false,
            MaxPeerSessions = capacity, Lan = new LanConfig { Enabled = false, AdvertiseMdns = false }
        }, dataDirectory: Path.Combine(dir, id));

        async Task ConnectAsync(HostRuntime host, string pc, TransportRouteKind route, CancellationToken token)
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, phone.Port, token);
            await host.RunPeerAsync(client.GetStream(), route, "127.0.0.1", "iphone", "Simulated iPhone", false, token, pc);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Elapsed { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Elapsed;
    }
}
