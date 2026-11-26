using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using BackThread.Transport;

namespace BackThread.Simulator;

/// <summary>One simulated phone with isolated PC streams, using the production frame reader and handshake.</summary>
public sealed class MultiPeerPhone(byte[] key) : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task> handlers = [];
    private readonly ConcurrentDictionary<string, Link> links = new(StringComparer.Ordinal);
    private Task? accept;

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int Count => links.Count;
    public readonly record struct Snapshot(long Generation, float Gain, bool Muted, int PacketBytes, int AudioFrames, int Heartbeats);
    public Snapshot Get(string pcId) => links.TryGetValue(pcId, out var link)
        ? new(link.Generation, link.Gain, link.Muted, link.PacketBytes, link.AudioFrames, link.Heartbeats) : default;

    public void Start()
    {
        listener.Start(8);
        accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(stop.Token);
            client.NoDelay = true;
            handlers.RemoveAll(task => task.IsCompletedSuccessfully);
            handlers.Add(HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            Link? link = null;
            try
            {
                var stream = client.GetStream();
                await Authentication.ServerAsync(stream, key, session.Token);
                await using var connection = new Connection(stream);
                var reader = connection.RunAsync(ReceiveAsync, session.Token);
                var heartbeat = SendHeartbeatsAsync(connection, session.Token);
                try { await await Task.WhenAny(reader, heartbeat); }
                finally
                {
                    await session.CancelAsync();
                    try { await Task.WhenAll(reader, heartbeat); } catch (OperationCanceledException) { }
                }

                async ValueTask ReceiveAsync(Frame frame, Message? message, CancellationToken ct)
                {
                    if (frame.Channel == LogicalChannel.Audio)
                    {
                        if (link is null || frame.Payload.Length != link.PacketBytes)
                            throw new InvalidDataException("PCM does not match the negotiated size.");
                        Interlocked.Increment(ref link.AudioFrames);
                        return;
                    }
                    if (message is null)
                        return;

                    object response = WireJson.Object();
                    var body = message.Body;
                    switch (message.Type)
                    {
                        case "hello":
                            var caps = body.GetProperty("capabilities").EnumerateArray().Select(value => value.GetString()).ToArray();
                            if (!caps.Contains("multi-pc-v1") || !caps.Contains("peer-mixer-v1"))
                                throw new InvalidDataException("Host did not advertise multi-peer audio.");
                            link = new(body.GetProperty("pcId").GetString()!, body.GetProperty("peerId").GetString()!,
                                body.GetProperty("generation").GetInt64());
                            if (!links.TryAdd(link.PcId, link))
                                throw new InvalidDataException("Duplicate PC identity.");
                            response = WireJson.Object(("deviceName", "Simulated iPhone"), ("peerCount", Count),
                                ("capabilities", new[] { "multi-pc-v1", "peer-mixer-v1" }));
                            break;
                        case "audio.start":
                            ValidatePeer(link, body);
                            link!.PacketBytes = body.GetProperty("packetMs").GetInt32() * 192;
                            link.Gain = body.GetProperty("gain").GetSingle();
                            link.Muted = body.GetProperty("muted").GetBoolean();
                            response = WireJson.Object(("ready", true));
                            break;
                        case "peer.audio.state":
                            ValidatePeer(link, body);
                            link!.Gain = body.GetProperty("gain").GetSingle();
                            link.Muted = body.GetProperty("muted").GetBoolean();
                            break;
                    }
                    if (message.Id is not null)
                        await connection.SendAsync(frame.Channel, Message.Create("ok", response, replyTo: message.Id), ct);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // Disconnect is part of the scenarios exercised by the simulator.
            }
            finally
            {
                if (link is not null)
                    links.TryRemove(new KeyValuePair<string, Link>(link.PcId, link));
            }

            async Task SendHeartbeatsAsync(Connection connection, CancellationToken ct)
            {
                while (true)
                {
                    await Task.Delay(250, ct);
                    var current = link;
                    if (current is null)
                        continue;
                    await connection.RequestAsync(LogicalChannel.Control, "ping", WireJson.Object(), ct);
                    Interlocked.Increment(ref current.Heartbeats);
                    await connection.SendAsync(LogicalChannel.Control, Message.Create("peers.status",
                        WireJson.Object(("generation", current.Generation), ("peerCount", Count))), ct);
                }
            }
        }
    }

    private static void ValidatePeer(Link? link, System.Text.Json.JsonElement body)
    {
        if (link is null || body.GetProperty("generation").GetInt64() != link.Generation ||
            body.GetProperty("peerId").GetString() != link.PeerId || body.GetProperty("pcId").GetString() != link.PcId)
            throw new InvalidDataException("Wrong peer identity or generation.");
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        if (accept is not null)
            try { await accept; } catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
        await Task.WhenAll(handlers);
        stop.Dispose();
    }

    private sealed class Link(string pcId, string peerId, long generation)
    {
        public string PcId { get; } = pcId;
        public string PeerId { get; } = peerId;
        public long Generation { get; } = generation;
        public volatile float Gain = 1;
        public volatile bool Muted;
        public volatile int PacketBytes;
        public int AudioFrames;
        public int Heartbeats;
    }
}
