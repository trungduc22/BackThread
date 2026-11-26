namespace BackThread.App.Services;

/// <summary>UI state for peers on the current dashboard connection. A reconnect invalidates old controls.</summary>
internal sealed partial class PeerMixerState
{
    internal const double MaxGain = 1.5;
    internal IReadOnlyList<DashboardPeer> Peers { get; private set; } = [];
    internal DashboardPeer? Selected => Peers.FirstOrDefault(peer => peer.Selected);

    internal bool Replace(DashboardPeer[] snapshot)
    {
        var incoming = snapshot.OrderBy(peer => peer.PcId, StringComparer.Ordinal)
            .ThenBy(peer => peer.PeerId, StringComparer.Ordinal).ToArray();
        if (Peers.SequenceEqual(incoming))
            return false;
        Peers = incoming;
        return true;
    }

    internal PeerTargetRequest Target(DashboardPeer peer) =>
        new(Current(peer, requireMixer: false).PeerId, peer.Generation);

    internal PeerGainUpdate SetGain(DashboardPeer peer, double gain)
    {
        if (!double.IsFinite(gain) || gain < 0 || gain > MaxGain)
            throw new ArgumentOutOfRangeException(nameof(gain), "Peer gain must be between 0 and 1.5.");
        return new(Current(peer, requireMixer: true).PeerId, peer.Generation, (float)gain);
    }

    internal PeerMuteUpdate SetMute(DashboardPeer peer) =>
        new(Current(peer, requireMixer: true).PeerId, peer.Generation, !peer.Muted);

    private DashboardPeer Current(DashboardPeer peer, bool requireMixer)
    {
        var current = Peers.FirstOrDefault(candidate =>
            candidate.PeerId == peer.PeerId && candidate.Generation == peer.Generation);
        if (current is null || (requireMixer && (!current.MixerSupported || current != peer)))
            throw new InvalidOperationException("The peer changed. Refresh and select the current connection.");
        return current;
    }
}
