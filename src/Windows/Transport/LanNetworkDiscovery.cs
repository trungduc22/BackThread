using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace BackThread.Transport;

/// <summary>
/// Smart local NIC discovery (skipping host-only virtual adapters while preserving external Hyper-V switches with gateways,
/// prioritizing private LAN IPv4 addresses ahead of Tailscale 100.64.0.0/10) plus lightweight mDNS (_backthread._tcp.local.) advertiser.
/// </summary>
public static class LanNetworkDiscovery
{
    public const string MdnsServiceType = "_backthread._tcp.local";
    public static readonly IPAddress MdnsMulticastAddress = IPAddress.Parse("224.0.0.251");
    public const int MdnsPort = 5353;

    public static IReadOnlyList<string> GetReachableAddresses()
    {
        var lan = new List<string>();
        var tailscale = new List<string>();

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                string desc = ni.Description + " " + ni.Name;
                bool isTailscale = desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
                var props = ni.GetIPProperties();
                bool hasIpv4Gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
                if (!isTailscale && ShouldSkipAdapter(desc, hasIpv4Gateway))
                    continue;

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    if (IsTailscaleAddress(ua.Address))
                        tailscale.Add(ua.Address.ToString());
                    else if (IsPrivateLanIpv4(ua.Address))
                        lan.Add(ua.Address.ToString());
                }
            }
        }
        catch
        {
            // Return whatever was discovered cleanly.
        }

        return lan.Concat(tailscale).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Virtual adapters (Hyper-V, WSL, VMware, VirtualBox, Bluetooth PAN) are skipped unless they own an IPv4 default gateway
    /// (for example a Hyper-V External vSwitch bridging the physical NIC).
    /// </summary>
    public static bool ShouldSkipAdapter(string descriptionAndName, bool hasIpv4Gateway)
        => !hasIpv4Gateway && (
            descriptionAndName.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
            || descriptionAndName.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || descriptionAndName.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || descriptionAndName.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || descriptionAndName.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || descriptionAndName.Contains("VBox", StringComparison.OrdinalIgnoreCase)
            || descriptionAndName.Contains("Docker", StringComparison.OrdinalIgnoreCase)
            || descriptionAndName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));

    public static bool IsPrivateLanIpv4(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    public static bool IsTailscaleAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    public static TransportRouteKind ClassifyRemoteAddress(IPAddress? address)
    {
        if (address is null) return TransportRouteKind.WifiLan;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return TransportRouteKind.Localhost;
        if (IsTailscaleAddress(address)) return TransportRouteKind.Tailscale;
        return TransportRouteKind.WifiLan;
    }

    /// <summary>Builds a minimal RFC 6762/6763 mDNS announcement packet for _backthread._tcp.local.</summary>
    public static byte[] BuildMdnsAnnouncementPacket(string instanceName, string hostLabel, int port, string pcId, string fingerprintPrefix, IPAddress? ipv4)
    {
        string safeInstance = SanitizeDnsLabel(instanceName);
        string safeHost = SanitizeDnsLabel(hostLabel);
        string fullService = MdnsServiceType;
        string fullInstance = $"{safeInstance}.{fullService}";
        string fullHost = $"{safeHost}.local";

        using var ms = new MemoryStream(512);
        // Header: ID=0, Flags=0x8400 (Response + Authoritative), QDCOUNT=0, ANCOUNT=3 or 4, NSCOUNT=0, ARCOUNT=0
        ushort anCount = ipv4 is not null && ipv4.AddressFamily == AddressFamily.InterNetwork ? (ushort)4 : (ushort)3;
        WriteU16(ms, 0);
        WriteU16(ms, 0x8400);
        WriteU16(ms, 0);
        WriteU16(ms, anCount);
        WriteU16(ms, 0);
        WriteU16(ms, 0);

        // 1. PTR: _backthread._tcp.local -> <instance>._backthread._tcp.local
        WriteName(ms, fullService);
        WriteU16(ms, 12); // PTR
        WriteU16(ms, 1);  // IN
        WriteU32(ms, 120);
        byte[] ptrRdata = EncodeNameBytes(fullInstance);
        WriteU16(ms, (ushort)ptrRdata.Length);
        ms.Write(ptrRdata);

        // 2. SRV: <instance>._backthread._tcp.local -> port + <host>.local
        WriteName(ms, fullInstance);
        WriteU16(ms, 33); // SRV
        WriteU16(ms, 0x8001); // IN + cache-flush
        WriteU32(ms, 120);
        byte[] targetBytes = EncodeNameBytes(fullHost);
        WriteU16(ms, (ushort)(6 + targetBytes.Length));
        WriteU16(ms, 0); // priority
        WriteU16(ms, 0); // weight
        WriteU16(ms, (ushort)port);
        ms.Write(targetBytes);

        // 3. TXT: v=1, pcId=..., fp=...
        WriteName(ms, fullInstance);
        WriteU16(ms, 16); // TXT
        WriteU16(ms, 0x8001);
        WriteU32(ms, 120);
        byte[] txtRdata = EncodeTxtRecords([
            "v=1",
            $"pc={pcId}",
            $"fp={fingerprintPrefix}",
            $"port={port}"
        ]);
        WriteU16(ms, (ushort)txtRdata.Length);
        ms.Write(txtRdata);

        // 4. A record (if private IPv4 known)
        if (ipv4 is not null && ipv4.AddressFamily == AddressFamily.InterNetwork)
        {
            WriteName(ms, fullHost);
            WriteU16(ms, 1); // A
            WriteU16(ms, 0x8001);
            WriteU32(ms, 120);
            WriteU16(ms, 4);
            ms.Write(ipv4.GetAddressBytes());
        }

        return ms.ToArray();
    }

    private static string SanitizeDnsLabel(string raw)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, 48));
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
            else if (c == ' ') sb.Append('-');
            if (sb.Length >= 48) break;
        }
        return sb.Length > 0 ? sb.ToString() : "BackThread-PC";
    }

    private static byte[] EncodeNameBytes(string dottedName)
    {
        using var ms = new MemoryStream();
        WriteName(ms, dottedName);
        return ms.ToArray();
    }

    private static void WriteName(Stream s, string dottedName)
    {
        foreach (string part in dottedName.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(part);
            int len = Math.Min(bytes.Length, 63);
            s.WriteByte((byte)len);
            s.Write(bytes, 0, len);
        }
        s.WriteByte(0);
    }

    private static byte[] EncodeTxtRecords(string[] entries)
    {
        using var ms = new MemoryStream();
        foreach (string e in entries)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(e);
            int len = Math.Min(bytes.Length, 255);
            ms.WriteByte((byte)len);
            ms.Write(bytes, 0, len);
        }
        return ms.ToArray();
    }

    private static void WriteU16(Stream s, ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, value);
        s.Write(b);
    }

    private static void WriteU32(Stream s, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        s.Write(b);
    }

    public static byte[] BuildMdnsPtrQueryPacket()
    {
        using var ms = new MemoryStream(64);
        WriteU16(ms, 0);      // ID
        WriteU16(ms, 0);      // Standard query
        WriteU16(ms, 1);      // QDCOUNT = 1
        WriteU16(ms, 0);      // ANCOUNT
        WriteU16(ms, 0);      // NSCOUNT
        WriteU16(ms, 0);      // ARCOUNT
        WriteName(ms, MdnsServiceType);
        WriteU16(ms, 12);     // PTR
        WriteU16(ms, 1);      // IN
        return ms.ToArray();
    }

    /// <summary>Parses a BackThread _backthread._tcp.local. mDNS response packet into a discovered host entry.</summary>
    public static MdnsDiscoveredHost? ParseMdnsAnnouncementPacket(ReadOnlySpan<byte> packet, IPAddress? senderAddress = null)
    {
        if (packet.Length < 12) return null;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        if ((flags & 0x8000) == 0) return null; // Not a response

        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2));
        ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6, 2));
        ushort nsCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(8, 2));
        ushort arCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(10, 2));

        int offset = 12;
        for (int i = 0; i < qdCount; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out _)) return null;
            if (offset + 4 > packet.Length) return null;
            offset += 4;
        }

        string? instanceName = null;
        string? pcId = null;
        string? fpPrefix = null;
        string? srvTarget = null;
        int port = 0;
        var aRecords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int totalRr = anCount + nsCount + arCount;
        for (int i = 0; i < totalRr && offset < packet.Length; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out string rrName)) break;
            if (offset + 10 > packet.Length) break;

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            offset += 2;
            offset += 2; // class
            offset += 4; // ttl
            ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            offset += 2;
            if (offset + rdLen > packet.Length) break;

            int rdataStart = offset;
            if (type == 12 && rrName.Equals(MdnsServiceType, StringComparison.OrdinalIgnoreCase))
            {
                int tmp = rdataStart;
                if (TryReadDnsName(packet, ref tmp, out string ptrName))
                {
                    int dot = ptrName.IndexOf("._backthread._tcp", StringComparison.OrdinalIgnoreCase);
                    instanceName = dot > 0 ? ptrName[..dot] : ptrName;
                }
            }
            else if (type == 33 && rrName.Contains("_backthread._tcp", StringComparison.OrdinalIgnoreCase) && rdLen >= 6)
            {
                port = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(rdataStart + 4, 2));
                int tmp = rdataStart + 6;
                if (TryReadDnsName(packet, ref tmp, out string target))
                    srvTarget = target;
                if (instanceName is null)
                {
                    int dot = rrName.IndexOf("._backthread._tcp", StringComparison.OrdinalIgnoreCase);
                    instanceName = dot > 0 ? rrName[..dot] : rrName;
                }
            }
            else if (type == 16 && rrName.Contains("_backthread._tcp", StringComparison.OrdinalIgnoreCase))
            {
                int pos = rdataStart;
                int end = rdataStart + rdLen;
                while (pos < end)
                {
                    int len = packet[pos++];
                    if (len <= 0 || pos + len > end) break;
                    string entry = Encoding.UTF8.GetString(packet.Slice(pos, len));
                    pos += len;
                    int eq = entry.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = entry[..eq];
                    string v = entry[(eq + 1)..];
                    if (k.Equals("pc", StringComparison.OrdinalIgnoreCase)) pcId = v;
                    else if (k.Equals("fp", StringComparison.OrdinalIgnoreCase)) fpPrefix = v;
                    else if (k.Equals("port", StringComparison.OrdinalIgnoreCase) && port == 0 && int.TryParse(v, out int tp)) port = tp;
                }
            }
            else if (type == 1 && rdLen == 4)
            {
                var ip = new IPAddress(packet.Slice(rdataStart, 4));
                aRecords[rrName] = ip.ToString();
            }

            offset = rdataStart + rdLen;
        }

        if (string.IsNullOrWhiteSpace(instanceName) || port is < 1 or > 65535)
            return null;

        string? ipText = null;
        if (srvTarget is not null && aRecords.TryGetValue(srvTarget, out string? matchedIp))
            ipText = matchedIp;
        else if (aRecords.Count > 0)
            ipText = aRecords.Values.First();
        else if (senderAddress is not null)
            ipText = (senderAddress.IsIPv4MappedToIPv6 ? senderAddress.MapToIPv4() : senderAddress).ToString();

        if (string.IsNullOrWhiteSpace(ipText))
            return null;

        return new MdnsDiscoveredHost(
            InstanceName: instanceName,
            HostAddress: ipText,
            Port: port,
            PcId: pcId ?? "",
            FingerprintPrefix: fpPrefix ?? "",
            LastSeenUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static bool TryReadDnsName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        var labels = new List<string>(8);
        int cur = offset;
        int endAfterFirstPointer = -1;
        int jumps = 0;

        while (cur < packet.Length)
        {
            byte len = packet[cur];
            if (len == 0)
            {
                cur++;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (cur + 1 >= packet.Length || ++jumps > 8)
                {
                    name = "";
                    return false;
                }
                int ptr = ((len & 0x3F) << 8) | packet[cur + 1];
                if (ptr >= packet.Length)
                {
                    name = "";
                    return false;
                }
                if (endAfterFirstPointer < 0)
                    endAfterFirstPointer = cur + 2;
                cur = ptr;
                continue;
            }
            if ((len & 0xC0) != 0 || cur + 1 + len > packet.Length)
            {
                name = "";
                return false;
            }
            labels.Add(Encoding.UTF8.GetString(packet.Slice(cur + 1, len)));
            cur += 1 + len;
        }

        offset = endAfterFirstPointer >= 0 ? endAfterFirstPointer : cur;
        name = string.Join('.', labels);
        return true;
    }
}

public sealed record MdnsDiscoveredHost(
    string InstanceName,
    string HostAddress,
    int Port,
    string PcId,
    string FingerprintPrefix,
    long LastSeenUnixMs);

/// <summary>
/// Passive + active mDNS browser for _backthread._tcp.local. so Windows Peer nodes
/// automatically discover nearby Windows or macOS BackThread Master hosts on the LAN.
/// </summary>
public sealed class MdnsBrowser : IAsyncDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, MdnsDiscoveredHost> discovered = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource stop = new();
    private Task? loop;

    public event Action<MdnsDiscoveredHost>? HostDiscovered;

    public MdnsDiscoveredHost[] Snapshot(long maxAgeMs = 180_000)
    {
        long cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - maxAgeMs;
        return discovered.Values
            .Where(h => h.LastSeenUnixMs >= cutoff)
            .OrderBy(h => h.InstanceName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void Start()
    {
        if (loop is not null) return;
        loop = Task.Run(() => RunAsync(stop.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, LanNetworkDiscovery.MdnsPort));
            udp.JoinMulticastGroup(LanNetworkDiscovery.MdnsMulticastAddress);

            var queryTarget = new IPEndPoint(LanNetworkDiscovery.MdnsMulticastAddress, LanNetworkDiscovery.MdnsPort);
            byte[] queryPacket = LanNetworkDiscovery.BuildMdnsPtrQueryPacket();
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try { await udp.SendAsync(queryPacket, queryTarget, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch { }
                    try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch { break; }
                }
            }, ct);

            while (!ct.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(ct);
                var host = LanNetworkDiscovery.ParseMdnsAnnouncementPacket(result.Buffer, result.RemoteEndPoint.Address);
                if (host is null) continue;
                string key = !string.IsNullOrWhiteSpace(host.PcId) ? host.PcId : $"{host.HostAddress}:{host.Port}";
                discovered[key] = host;
                HostDiscovered?.Invoke(host);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch
        {
            // Multicast unavailable or port restricted; manual pairing/IP still works.
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if (loop is not null)
        {
            try { await loop; } catch { }
        }
        stop.Dispose();
    }
}

/// <summary>
/// Single-socket low-overhead mDNS announcer for _backthread._tcp.local. so paired iPhones
/// automatically follow DHCP IP changes on the same LAN without re-pairing.
/// </summary>
public sealed class MdnsAdvertiser : IAsyncDisposable
{
    private readonly string instanceName;
    private readonly int port;
    private readonly string pcId;
    private readonly string fingerprintPrefix;
    private readonly CancellationTokenSource stop = new();
    private Task? loop;

    public MdnsAdvertiser(string instanceName, int port, string pcId, string fingerprint)
    {
        this.instanceName = instanceName;
        this.port = port;
        this.pcId = pcId;
        this.fingerprintPrefix = fingerprint.Length >= 16 ? fingerprint[..16] : fingerprint;
    }

    public void Start()
    {
        if (loop is not null) return;
        loop = Task.Run(() => RunAsync(stop.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
            udp.MulticastLoopback = false;
            var target = new IPEndPoint(LanNetworkDiscovery.MdnsMulticastAddress, LanNetworkDiscovery.MdnsPort);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var hosts = LanNetworkDiscovery.GetReachableAddresses();
                    IPAddress? primaryLan = hosts
                        .Select(h => IPAddress.TryParse(h, out var ip) ? ip : null)
                        .FirstOrDefault(ip => ip is not null && LanNetworkDiscovery.IsPrivateLanIpv4(ip));

                    byte[] packet = LanNetworkDiscovery.BuildMdnsAnnouncementPacket(
                        instanceName,
                        Environment.MachineName,
                        port,
                        pcId,
                        fingerprintPrefix,
                        primaryLan);
                    await udp.SendAsync(packet, target, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Network changes or firewall policies must never fail the host.
                }

                await Task.Delay(TimeSpan.FromSeconds(45), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch
        {
            // Multicast unavailable in this environment; direct IP/Tailscale still works.
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if (loop is not null)
        {
            try { await loop; } catch { }
        }
        stop.Dispose();
    }
}
