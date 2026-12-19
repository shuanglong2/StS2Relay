using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

namespace StS2Relay.Client;

internal sealed class DirectNetClient : NetClient, IDisposable
{
    private ENetConnection? _connection;
    private ENetPacketPeer? _peer;
    private bool _isConnected;
    private ulong _netId;

    public DirectNetClient(INetClientHandler handler)
        : base(handler)
    {
    }

    public override bool IsConnected => _isConnected;
    public override ulong NetId => _netId;
    public override ulong HostNetId => 1;

    public async Task<NetErrorInfo?> ConnectToHost(ulong netId, string ip, ushort port, CancellationToken cancelToken = default)
    {
        _connection = new ENetConnection();
        _connection.CreateHost();
        _peer = _connection.ConnectToHost(ip, port);
        _peer.SetTimeout(32, 45000, 60000);
        try
        {
            int waited = 0;
            ENetServiceData? output;
            while (!_connection.TryService(out output) || output?.type != ENetConnection.EventType.Connect)
            {
                await Task.Delay(100, cancelToken);
                waited += 100;
                if (waited > 10000)
                {
                    DestroyConnection();
                    return new NetErrorInfo(NetError.Timeout, selfInitiated: false);
                }
            }

            ENetPacket handshake = ENetPacket.FromHandshakeRequest(new ENetHandshakeRequest { netId = netId });
            _peer.Send(0, handshake.AllBytes, 1);
            List<(byte[] Data, NetTransferMode Mode, int Channel)> buffered = new();
            waited = 0;
            while (true)
            {
                await Task.Delay(100, cancelToken);
                while (_connection != null && _connection.TryService(out output) && output != null)
                {
                    if (output.Value.type == ENetConnection.EventType.Disconnect)
                    {
                        DestroyConnection();
                        return new NetErrorInfo(NetError.Timeout, selfInitiated: false);
                    }

                    if (output.Value.type != ENetConnection.EventType.Receive)
                    {
                        continue;
                    }

                    ENetPacket packet = new(output.Value.packetData);
                    if (packet.PacketType == ENetPacketType.HandshakeResponse)
                    {
                        ENetHandshakeResponse response = packet.AsHandshakeResponse();
                        if (response.status != ENetHandshakeStatus.Success || response.netId != netId)
                        {
                            DestroyConnection();
                            return new NetErrorInfo(NetError.Kicked, selfInitiated: false);
                        }

                        _netId = netId;
                        _isConnected = true;
                        _handler.OnConnectedToHost();
                        foreach ((byte[] data, NetTransferMode mode, int channel) in buffered)
                        {
                            _handler.OnPacketReceived(1, data, mode, channel);
                        }

                        return null;
                    }

                    if (packet.PacketType == ENetPacketType.ApplicationMessage)
                    {
                        buffered.Add((packet.AsAppMessage(), output.Value.mode, output.Value.channel));
                    }
                }

                waited += 100;
                if (waited > 10000)
                {
                    DestroyConnection();
                    return new NetErrorInfo(NetError.Timeout, selfInitiated: false);
                }
            }
        }
        catch
        {
            DestroyConnection();
            throw;
        }
    }

    public override void Update()
    {
        if (_connection == null || _peer == null || !_peer.IsActive())
        {
            return;
        }

        while (_connection != null && _connection.TryService(out ENetServiceData? output) && output != null)
        {
            if (output.Value.type == ENetConnection.EventType.Receive && _isConnected)
            {
                ENetPacket packet = new(output.Value.packetData);
                if (packet.PacketType == ENetPacketType.ApplicationMessage)
                {
                    _handler.OnPacketReceived(1, packet.AsAppMessage(), output.Value.mode, output.Value.channel);
                }
                else if (packet.PacketType == ENetPacketType.Disconnection)
                {
                    _isConnected = false;
                    DestroyConnection();
                    _handler.OnDisconnectedFromHost(HostNetId, new NetErrorInfo(packet.AsDisconnection().reason, selfInitiated: false));
                    return;
                }
            }
            else if (output.Value.type == ENetConnection.EventType.Disconnect && _isConnected)
            {
                _isConnected = false;
                DestroyConnection();
                _handler.OnDisconnectedFromHost(HostNetId, new NetErrorInfo(NetError.Timeout, selfInitiated: false));
                return;
            }
        }
    }

    public override void SendMessageToHost(byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        if (!_isConnected || _peer == null)
        {
            return;
        }

        byte[] copy = bytes.AsSpan(0, length).ToArray();
        ENetPacket packet = ENetPacket.FromAppMessage(copy, copy.Length);
        _peer.Send(channel, packet.AllBytes, ENetUtil.FlagsFromMode(mode == NetTransferMode.Unreliable ? NetTransferMode.Unreliable : NetTransferMode.Reliable));
    }

    public override void DisconnectFromHost(NetError reason, bool now = false)
    {
        bool wasConnected = _isConnected;
        _isConnected = false;
        try
        {
            if (_peer != null)
            {
                if (now)
                {
                    _peer.PeerDisconnectNow();
                }
                else
                {
                    ENetPacket packet = ENetPacket.FromDisconnection(new ENetDisconnection { reason = reason });
                    _peer.Send(0, packet.AllBytes, 8);
                    _peer.PeerDisconnectLater();
                }
            }

            _connection?.Flush();
        }
        catch
        {
        }

        DestroyConnection();
        if (wasConnected)
        {
            _handler.OnDisconnectedFromHost(HostNetId, new NetErrorInfo(reason, selfInitiated: true));
        }
    }

    public void Dispose() => DestroyConnection();

    public override string? GetRawLobbyIdentifier() => null;

    private void DestroyConnection()
    {
        try
        {
            _peer?.Reset();
        }
        catch
        {
        }

        try
        {
            _connection?.Destroy();
        }
        catch
        {
        }

        _peer = null;
        _connection = null;
    }
}
