namespace Rigatools.Core.Server;

/// <summary>Connected peers for presence and message routing.</summary>
public sealed class PeerRegistry
{
    private readonly Dictionary<Guid, ConnectedPeer> _peers = new();
    private readonly object _gate = new();

    public void Add(ConnectedPeer peer)
    {
        lock (_gate)
        {
            _peers[peer.PeerId] = peer;
        }
    }

    public void Remove(Guid peerId)
    {
        lock (_gate)
        {
            _peers.Remove(peerId);
        }
    }

    public ConnectedPeer? Get(Guid peerId)
    {
        lock (_gate)
        {
            return _peers.GetValueOrDefault(peerId);
        }
    }

    public IReadOnlyList<ConnectedPeer> Snapshot()
    {
        lock (_gate)
        {
            return _peers.Values.ToArray();
        }
    }
}
