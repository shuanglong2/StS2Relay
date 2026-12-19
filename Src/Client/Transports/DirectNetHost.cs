using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

namespace StS2Relay.Client;

internal sealed class DirectNetHost : NetHost
{
    private readonly record struct ClientConnection(ulong NetId, ENetPacketPeer Peer);

    private readonly List<ClientConnection> _connectedPeers = new();
    private readonly List<(ulong ReceivedMsec, ClientConnection Conn)> _receivedHandshakes = new();
    private readonly Dictionary<ENetPacketPeer, ulong> _peerSeen = new();
    private ENetConnection? _connection;
    private bool _isConnected;

    public DirectNetHost(INetHostHandler handler)
        : base(handler)
    {
    }

    public override bool IsConnected => _isConnected;
    public override IEnumerable<ulong> ConnectedPeerIds => _connectedPeers.Select(peer => peer.NetId);
    public override ulong NetId => 1;

    public NetErrorInfo? StartHost(ushort port, int maxClients)
    {
        _connection = new ENetConnection();
        Error error = Error.Failed;
        try
        {
            error = _connection.CreateHostBound("::", port, maxClients);
        }
        catch
        {
        }

        if (error != Error.Ok)
        {
            error = _connection.CreateHostBound("0.0.0.0", port, maxClients);
        }

        if (error != Error.Ok)
        {
            try
            {
                _connection.Destroy();
            }
            catch
            {
            }

            _connection = null;
            RelayLog.Error($"直连主机启动失败: {error}");
            return new NetErrorInfo(error);
        }

        _isConnected = true;
        return null;
    }

    public override void Update()
    {
        if (_connection == null)
        {
            return;
        }

        RecycleZombies();
        while (_connection != null && _connection.TryService(out ENetServiceData? output) && output != null)
        {
            switch (output.Value.type)
            {
                case ENetConnection.EventType.Connect:
                    TaskHelper.RunSafely(HandshakeAsync(output.Value.peer));
                    break;
                case ENetConnection.EventType.Receive:
                    HandlePacket(output.Value);
                    break;
                case ENetConnection.EventType.Disconnect:
                    HandleDisconnect(output.Value.peer);
                    break;
            }
        }
    }

    public override void SendMessageToClient(ulong peerId, byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        ClientConnection? peer = FindById(peerId);
        if (peer == null)
        {
            return;
        }

        byte[] copy = bytes.AsSpan(0, length).ToArray();
        ENetPacket packet = ENetPacket.FromAppMessage(copy, copy.Length);
        peer.Value.Peer.Send(channel, packet.AllBytes, ENetUtil.FlagsFromMode(mode == NetTransferMode.Unreliable ? NetTransferMode.Unreliable : NetTransferMode.Reliable));
    }

    public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        foreach (ClientConnection peer in _connectedPeers.ToList())
        {
            SendMessageToClient(peer.NetId, bytes, length, mode, channel);
        }
    }

    public override void DisconnectClient(ulong peerId, NetError reason, bool now = false, string? debugReason = null) =>
        DisconnectClientInternal(peerId, reason, now, selfInitiated: true);

    private void DisconnectClientInternal(ulong peerId, NetError reason, bool now, bool selfInitiated)
    {
        ClientConnection? peer = FindById(peerId);
        if (peer == null)
        {
            return;
        }

        try
        {
            if (now)
            {
                peer.Value.Peer.PeerDisconnectNow();
            }
            else
            {
                ENetPacket packet = ENetPacket.FromDisconnection(new ENetDisconnection { reason = reason });
                peer.Value.Peer.Send(0, packet.AllBytes, 1);
                peer.Value.Peer.PeerDisconnectLater();
            }
        }
        catch
        {
        }

        _connectedPeers.Remove(peer.Value);
        _peerSeen.Remove(peer.Value.Peer);
        _receivedHandshakes.RemoveAll(item => item.Conn.Peer == peer.Value.Peer);
        _handler.OnPeerDisconnected(peerId, new NetErrorInfo(reason, selfInitiated));
    }

    public override void SetHostIsClosed(bool isClosed)
    {
    }

    public override void StopHost(NetError reason, bool now = false)
    {
        bool wasConnected = _isConnected;
        _isConnected = false;
        foreach (ClientConnection peer in _connectedPeers.ToList())
        {
            DisconnectClientInternal(peer.NetId, reason, now, selfInitiated: true);
        }

        _connectedPeers.Clear();
        _peerSeen.Clear();
        _receivedHandshakes.Clear();
        try
        {
            _connection?.Flush();
            _connection?.Destroy();
        }
        catch
        {
        }

        _connection = null;
        LanBeacon.Stop();
        if (wasConnected)
        {
            _handler.OnDisconnected(new NetErrorInfo(reason, selfInitiated: true));
        }
    }

    public override string? GetRawLobbyIdentifier() => null;

    private async Task HandshakeAsync(ENetPacketPeer peer)
    {
        peer.SetTimeout(32, 45000, 60000);
        int waited = 0;
        (ulong ReceivedMsec, ClientConnection Conn)? handshake = null;
        while (handshake == null)
        {
            if (!_isConnected || (int)peer.GetState() is 0 or 9)
            {
                _receivedHandshakes.RemoveAll(item => item.Conn.Peer == peer);
                return;
            }

            handshake = _receivedHandshakes.FirstOrDefault(item => item.Conn.Peer == peer);
            if (handshake.Value.Conn.Peer == null)
            {
                handshake = null;
                await Task.Delay(100);
                waited += 100;
                if (waited >= 10000)
                {
                    _receivedHandshakes.RemoveAll(item => item.Conn.Peer == peer);
                    peer.Reset();
                    return;
                }
            }
        }

        _receivedHandshakes.RemoveAll(item => item.Conn.Peer == peer);
        if (!_isConnected || (int)peer.GetState() is 0 or 9)
        {
            return;
        }

        ClientConnection conn = handshake.Value.Conn;
        if (conn.NetId <= 1)
        {
            ENetPacket rejected = ENetPacket.FromHandshakeResponse(new ENetHandshakeResponse
            {
                netId = conn.NetId,
                status = ENetHandshakeStatus.IdCollision
            });
            conn.Peer.Send(0, rejected.AllBytes, 1);
            conn.Peer.PeerDisconnectLater();
            return;
        }

        ClientConnection? existing = FindById(conn.NetId);
        if (existing != null)
        {
            existing.Value.Peer.Reset();
            _connectedPeers.Remove(existing.Value);
            _peerSeen.Remove(existing.Value.Peer);
            _handler.OnPeerDisconnected(existing.Value.NetId, new NetErrorInfo(NetError.Timeout, selfInitiated: false));
        }

        ENetPacket success = ENetPacket.FromHandshakeResponse(new ENetHandshakeResponse
        {
            netId = conn.NetId,
            status = ENetHandshakeStatus.Success
        });
        conn.Peer.Send(0, success.AllBytes, 1);
        _connectedPeers.Add(conn);
        _peerSeen[conn.Peer] = Time.GetTicksMsec();
        _handler.OnPeerConnected(conn.NetId);
    }

    private void HandlePacket(ENetServiceData data)
    {
        ENetPacket packet = new(data.packetData);
        if (packet.PacketType == ENetPacketType.HandshakeRequest)
        {
            ENetHandshakeRequest request = packet.AsHandshakeRequest();
            _receivedHandshakes.Add((Time.GetTicksMsec(), new ClientConnection(request.netId, data.peer)));
            return;
        }

        ClientConnection? conn = FindByPeer(data.peer);
        if (conn == null)
        {
            return;
        }

        _peerSeen[data.peer] = Time.GetTicksMsec();
        if (packet.PacketType == ENetPacketType.Disconnection)
        {
            ENetDisconnection disconnection = packet.AsDisconnection();
            _connectedPeers.Remove(conn.Value);
            _peerSeen.Remove(conn.Value.Peer);
            _handler.OnPeerDisconnected(conn.Value.NetId, new NetErrorInfo(disconnection.reason, selfInitiated: false));
            return;
        }

        if (packet.PacketType == ENetPacketType.ApplicationMessage)
        {
            _handler.OnPacketReceived(conn.Value.NetId, packet.AsAppMessage(), data.mode, data.channel);
        }
    }

    private void HandleDisconnect(ENetPacketPeer peer)
    {
        _receivedHandshakes.RemoveAll(item => item.Conn.Peer == peer);
        _peerSeen.Remove(peer);
        ClientConnection? conn = FindByPeer(peer);
        if (conn == null)
        {
            return;
        }

        _connectedPeers.Remove(conn.Value);
        _handler.OnPeerDisconnected(conn.Value.NetId, new NetErrorInfo(NetError.Timeout, selfInitiated: false));
    }

    private void RecycleZombies()
    {
        ulong now = Time.GetTicksMsec();
        foreach (ClientConnection peer in _connectedPeers.ToList())
        {
            int state = (int)peer.Peer.GetState();
            bool stale = _peerSeen.TryGetValue(peer.Peer, out ulong seen) && now - seen > 90000;
            if (state is 0 or 9 || stale)
            {
                peer.Peer.Reset();
                _connectedPeers.Remove(peer);
                _peerSeen.Remove(peer.Peer);
                _handler.OnPeerDisconnected(peer.NetId, new NetErrorInfo(NetError.Timeout, selfInitiated: false));
            }
        }
    }

    private ClientConnection? FindById(ulong id)
    {
        foreach (ClientConnection peer in _connectedPeers)
        {
            if (peer.NetId == id)
            {
                return peer;
            }
        }

        return null;
    }

    private ClientConnection? FindByPeer(ENetPacketPeer peer)
    {
        foreach (ClientConnection conn in _connectedPeers)
        {
            if (conn.Peer == peer)
            {
                return conn;
            }
        }

        return null;
    }
}
