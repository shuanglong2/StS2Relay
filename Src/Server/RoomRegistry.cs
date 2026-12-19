using System.Net;
using StS2Relay.Common;

namespace StS2Relay.Server;

internal sealed class SavedSlot
{
    public required ulong NetId { get; init; }
    public required string Name { get; init; }
    public required string Character { get; init; }
    public required bool IsHost { get; init; }
    public ulong SteamId { get; init; }
    public ulong DeviceId { get; init; }
}

internal sealed class PeerSession
{
    public required byte[] Token { get; init; }
    public required ulong NetId { get; set; }
    public required string Name { get; set; }
    public required bool IsHost { get; init; }
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    public DateTime LastUdpUtc { get; set; } = DateTime.MinValue;
    public DateTime LastHeartbeatUtc { get; set; } = DateTime.MinValue;
    public IPEndPoint? UdpEndpoint { get; set; }
    public IPEndPoint? LastHeartbeatEndpoint { get; set; }
    public IPEndPoint? LastUnboundEndpoint { get; set; }
    public ControlConnection? Control { get; set; }
    public RelayDataMode DataMode { get; set; } = RelayDataMode.Tcp;
    public uint UdpGeneration { get; set; } = 1;
    public ReliableUdpEngine Reliable { get; } = new();
    public Room? Room { get; set; }
    public bool ExpiredNotified { get; set; }
}

internal sealed class Room
{
    public required string RoomId { get; init; }
    public required string RoomCode { get; init; }
    public required byte[] RoomToken { get; init; }
    public required byte[] HostToken { get; init; }
    public required byte[] ReclaimToken { get; init; }
    public required string RoomName { get; init; }
    public required string HostName { get; init; }
    public required ulong HostNetId { get; init; }
    public required int MaxPlayers { get; init; }
    public required string ModVersion { get; init; }
    public required List<SavedSlot> SavedSlots { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required bool IsPublic { get; init; }
    public string Password { get; init; } = string.Empty;
    public PeerSession Host { get; set; } = null!;
    public DateTime HostLastSeen { get; set; } = DateTime.UtcNow;
    public bool Started { get; set; }
    public bool Paused { get; set; }
    public bool PauseBroadcasted { get; set; }
    public DateTime? PauseStartedAt { get; set; }
    public DateTime LastPauseBroadcast { get; set; }
    public Dictionary<ulong, PeerSession> Clients { get; } = new();
}

internal sealed class RoomRegistry
{
    private readonly Dictionary<string, Room> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Room> _byCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Room> _byRoomToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Room> _byHostToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Room> _byReclaim = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeerSession> _peersByToken = new(StringComparer.Ordinal);
    private readonly Dictionary<IPEndPoint, PeerSession> _peersByEndpoint = new();

    public int Count => _byId.Count;

    public IEnumerable<Room> Rooms => _byId.Values;

    public void Add(Room room)
    {
        _byId[room.RoomId] = room;
        _byCode[room.RoomCode] = room;
        _byRoomToken[RelayWire.TokenText(room.RoomToken)] = room;
        _byHostToken[RelayWire.TokenText(room.HostToken)] = room;
        _byReclaim[RelayWire.TokenText(room.ReclaimToken)] = room;
        AddPeer(room.Host);
    }

    public void AddPeer(PeerSession peer)
    {
        _peersByToken[RelayWire.TokenText(peer.Token)] = peer;
        if (peer.UdpEndpoint != null)
        {
            _peersByEndpoint[peer.UdpEndpoint] = peer;
        }
    }

    public static IPEndPoint NormalizeEndpoint(IPEndPoint endpoint) =>
        endpoint.Address.IsIPv4MappedToIPv6
            ? new IPEndPoint(endpoint.Address.MapToIPv4(), endpoint.Port)
            : endpoint;

    public void BindEndpoint(PeerSession peer, IPEndPoint endpoint)
    {
        endpoint = NormalizeEndpoint(endpoint);
        if (peer.UdpEndpoint != null &&
            _peersByEndpoint.TryGetValue(peer.UdpEndpoint, out PeerSession? selfOwner) &&
            ReferenceEquals(selfOwner, peer))
        {
            _peersByEndpoint.Remove(peer.UdpEndpoint);
        }

        if (_peersByEndpoint.TryGetValue(endpoint, out PeerSession? previous) &&
            !ReferenceEquals(previous, peer))
        {
            previous.LastUnboundEndpoint = previous.UdpEndpoint;
            previous.UdpEndpoint = null;
        }

        peer.UdpEndpoint = endpoint;
        peer.LastUdpUtc = DateTime.UtcNow;
        _peersByEndpoint[endpoint] = peer;
    }

    public void BindHeartbeatEndpoint(PeerSession peer, IPEndPoint endpoint)
    {
        BindEndpoint(peer, endpoint);
        peer.LastHeartbeatEndpoint = endpoint;
        peer.LastHeartbeatUtc = DateTime.UtcNow;
    }

    public void UnbindEndpoint(PeerSession peer)
    {
        if (peer.UdpEndpoint != null)
        {
            peer.LastUnboundEndpoint = peer.UdpEndpoint;
            if (_peersByEndpoint.TryGetValue(peer.UdpEndpoint, out PeerSession? owner) &&
                ReferenceEquals(owner, peer))
            {
                _peersByEndpoint.Remove(peer.UdpEndpoint);
            }

            peer.UdpEndpoint = null;
        }

        peer.LastUdpUtc = DateTime.MinValue;
        peer.LastHeartbeatUtc = DateTime.MinValue;
        peer.LastHeartbeatEndpoint = null;
    }

    public void ResetUdpSession(PeerSession peer)
    {
        UnbindEndpoint(peer);
        peer.Reliable.Reset();
        peer.UdpGeneration++;
        if (peer.UdpGeneration == 0)
        {
            peer.UdpGeneration = 1;
        }

        peer.DataMode = RelayDataMode.Tcp;
    }

    public bool CanAcceptHopEndpoint(PeerSession peer, IPEndPoint remote)
    {
        remote = NormalizeEndpoint(remote);
        if (peer.UdpEndpoint == null || peer.UdpEndpoint.Equals(remote))
        {
            return true;
        }

        if (peer.LastHeartbeatEndpoint != null &&
            peer.LastHeartbeatEndpoint.Equals(remote) &&
            peer.LastHeartbeatUtc >= peer.LastUdpUtc)
        {
            return true;
        }

        return (DateTime.UtcNow - peer.LastUdpUtc).TotalSeconds >= 2;
    }

    public bool TryGetById(string roomId, out Room? room) => _byId.TryGetValue(roomId, out room);

    public bool TryGetByCode(string code, out Room? room) => _byCode.TryGetValue(code, out room);

    public bool TryGetByRoomToken(byte[] token, out Room? room) =>
        _byRoomToken.TryGetValue(RelayWire.TokenText(token), out room);

    public bool TryGetByHostToken(byte[] token, out Room? room) =>
        _byHostToken.TryGetValue(RelayWire.TokenText(token), out room);

    public bool TryGetByReclaim(string reclaim, out Room? room) =>
        _byReclaim.TryGetValue(reclaim, out room);

    public bool TryGetPeer(byte[] token, out PeerSession? peer) =>
        _peersByToken.TryGetValue(RelayWire.TokenText(token), out peer);

    public bool TryGetPeer(IPEndPoint endpoint, out PeerSession? peer) =>
        _peersByEndpoint.TryGetValue(NormalizeEndpoint(endpoint), out peer);

    public void RemovePeer(PeerSession peer)
    {
        _peersByToken.Remove(RelayWire.TokenText(peer.Token));
        if (peer.UdpEndpoint != null &&
            _peersByEndpoint.TryGetValue(peer.UdpEndpoint, out PeerSession? owner) &&
            ReferenceEquals(owner, peer))
        {
            _peersByEndpoint.Remove(peer.UdpEndpoint);
        }
    }

    public void Remove(Room room)
    {
        _byId.Remove(room.RoomId);
        _byCode.Remove(room.RoomCode);
        _byRoomToken.Remove(RelayWire.TokenText(room.RoomToken));
        _byHostToken.Remove(RelayWire.TokenText(room.HostToken));
        _byReclaim.Remove(RelayWire.TokenText(room.ReclaimToken));
        RemovePeer(room.Host);
        foreach (PeerSession client in room.Clients.Values.ToList())
        {
            RemovePeer(client);
        }

        room.Clients.Clear();
    }
}
