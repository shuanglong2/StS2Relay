using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal sealed class RelayNetClient : NetClient
{
    private readonly ConcurrentQueue<Action> _mainThread = new();
    private readonly Queue<(byte[] Payload, NetTransferMode Mode, int Channel)> _deferred = new();
    private int _delivering;
    private readonly RelayRoomInfo _room;
    private readonly ulong _netId;
    private readonly string _nickname;
    private RelayLink? _link;
    private bool _connected;

    public RelayNetClient(INetClientHandler handler, RelayRoomInfo room, ulong netId, string nickname)
        : base(handler)
    {
        _room = room;
        _netId = netId;
        _nickname = nickname;
    }

    public override bool IsConnected => _connected;
    public override ulong NetId => _netId;
    public override ulong HostNetId => 1;
    public RelayLink? Link => _link;

    public async Task<NetErrorInfo?> ConnectAsync(CancellationToken cancelToken)
    {
        try
        {
            JsonObject join = new()
            {
                ["action"] = "join_room",
                ["protocol"] = RelayConstants.ProtocolVersion,
                ["roomId"] = _room.RoomId,
                ["roomCode"] = _room.RoomCode,
                ["nickname"] = _nickname,
                ["netId"] = _netId.ToString()
            };
            _link = new RelayLink(RelayConfig.ServerHost, RelayConfig.ServerPort);
            await _link.ConnectAndRequestAsync(join, cancelToken);
            RelayLobbyIdentity.Remember(_link.RoomId, _link.RoomCode);
            _connected = true;
            RelayNameDirectory.BeginSession(_netId, _nickname);
            _handler.OnConnectedToHost();
            await _link.SendJsonAsync(new JsonObject { ["action"] = "client_ready" }, CancellationToken.None);
            RelayLog.Info("客机已通知服务器开始握手.");
            return null;
        }
        catch (OperationCanceledException)
        {
            return new NetErrorInfo(NetError.CancelledJoin, selfInitiated: true);
        }
        catch (Exception error)
        {
            RelayLog.Error($"加入中继房间失败: {error.Message}");
            return new NetErrorInfo(NetError.NoInternet, selfInitiated: false);
        }
    }

    public override void Update()
    {
        if (_link == null)
        {
            return;
        }

        while (_link.TryDequeueEvent(out System.Text.Json.JsonElement payload))
        {
            string eventName = RelayApi.ReadString(payload, "event");
            if (eventName == "pause")
            {
                RelayNetworkPause.Set(
                    true,
                    RelayApi.ReadString(payload, "reason"),
                    RelayApi.ReadInt(payload, "remainingSeconds", 0));
            }
            else if (eventName is "resume" or "roster")
            {
                RelayNetworkPause.Reset();
            }
            else if (eventName == "room_closed")
            {
                RelayNetworkPause.Reset();
                HandleRoomClosed();
                return;
            }
        }

        while (_link.TryDequeueFrame(out GameFrame frame))
        {
            byte[] payload = frame.Payload;
            int channel = frame.Channel;
            NetTransferMode mode = frame.Mode == (byte)NetTransferMode.Unreliable
                ? NetTransferMode.Unreliable
                : NetTransferMode.Reliable;
            _mainThread.Enqueue(() => DeliverPacket(payload, mode, channel));
        }

        while (_mainThread.TryDequeue(out Action? action))
        {
            action();
        }

        if (_connected && (_link == null || !_link.IsControlAlive))
        {
            HandleUnexpectedDisconnect();
        }
    }

    private void DeliverPacket(byte[] payload, NetTransferMode mode, int channel)
    {
        if (_delivering > 0)
        {
            _deferred.Enqueue((payload, mode, channel));
            return;
        }

        _delivering++;
        try
        {
            if (!HandshakeGate.IsHandshakePacket(payload) && HandshakeGate.IsHandshaking(_handler, 1))
            {
                _deferred.Enqueue((payload, mode, channel));
                return;
            }

            _handler.OnPacketReceived(1, payload, mode, channel);
        }
        finally
        {
            _delivering--;
            if (_delivering == 0)
            {
                FlushDeferred();
            }
        }
    }

    private void FlushDeferred()
    {
        int remaining = _deferred.Count;
        while (remaining-- > 0 && _deferred.Count > 0)
        {
            (byte[] payload, NetTransferMode mode, int channel) = _deferred.Dequeue();
            if (!HandshakeGate.IsHandshakePacket(payload) && HandshakeGate.IsHandshaking(_handler, 1))
            {
                _deferred.Enqueue((payload, mode, channel));
                continue;
            }

            _delivering++;
            try
            {
                _handler.OnPacketReceived(1, payload, mode, channel);
            }
            finally
            {
                _delivering--;
            }
        }
    }

    internal void DebugDropUdp() => _link?.DebugDropUdp();

    internal void DebugAbort()
    {
        _link?.DebugAbort();
        HandleUnexpectedDisconnect();
    }

    private void HandleRoomClosed()
    {
        if (!_connected)
        {
            return;
        }

        _connected = false;
        RelayLink? link = _link;
        _link = null;
        if (link != null)
        {
            _ = link.DisposeAsync();
        }

        RelayNameDirectory.EndSession();
        RelayLog.Info("房主已关闭房间, 客机断开连接.");
        _handler.OnDisconnectedFromHost(HostNetId, new NetErrorInfo(NetError.HostAbandoned, selfInitiated: false));
    }

    private void HandleUnexpectedDisconnect()
    {
        if (!_connected)
        {
            return;
        }

        _connected = false;
        RelayLink? link = _link;
        _link = null;
        if (link != null)
        {
            _ = link.DisposeAsync();
        }

        RelayNameDirectory.EndSession();
        RelayLog.Warn("中继控制连接已断开.");
        _handler.OnDisconnectedFromHost(HostNetId, new NetErrorInfo(NetError.Timeout, selfInitiated: false));
    }

    public override void SendMessageToHost(byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        if (_link == null)
        {
            return;
        }

        _ = _link.SendFrameAsync(_netId, 1, bytes, length,
            mode == NetTransferMode.Unreliable ? NetTransferModeKind.Unreliable : NetTransferModeKind.Reliable,
            channel);
    }

    public override void DisconnectFromHost(NetError reason, bool now = false)
    {
        if (!_connected)
        {
            return;
        }

        _connected = false;
        if (_link != null)
        {
            _ = _link.SendJsonAsync(new JsonObject
            {
                ["action"] = "leave_room",
                ["clientToken"] = _link.ClientToken
            }, CancellationToken.None);
            _ = _link.DisposeAsync();
            _link = null;
        }

        RelayNameDirectory.EndSession();
        _handler.OnDisconnectedFromHost(HostNetId, new NetErrorInfo(reason, selfInitiated: true));
    }

    public override string? GetRawLobbyIdentifier() => _room.RoomId;
}
