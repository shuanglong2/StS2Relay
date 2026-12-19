using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal sealed class RelayNetHost : NetHost
{
    private readonly ConcurrentQueue<Action> _mainThread = new();
    private readonly Queue<(ulong Sender, byte[] Payload, NetTransferMode Mode, int Channel)> _deferred = new();
    private int _delivering;
    private readonly HashSet<ulong> _peers = new();
    private RelayLink? _link;
    private bool _connected;
    private CancellationTokenSource? _cts;

    public RelayNetHost(INetHostHandler handler)
        : base(handler)
    {
    }

    public override bool IsConnected => _connected;
    public override IEnumerable<ulong> ConnectedPeerIds => _peers;
    public override ulong NetId => 1;
    public RelayLink? Link => _link;

    public async Task<NetErrorInfo?> StartHostAsync(int maxClients)
    {
        try
        {
            IReadOnlyList<RelaySavedSlot> savedSlots = RelaySaveSlots.ConsumePending();
            JsonObject create = new()
            {
                ["action"] = "create_room",
                ["protocol"] = RelayConstants.ProtocolVersion,
                ["roomName"] = $"{RelayConfig.EffectiveNickname}的房间",
                ["nickname"] = RelayConfig.EffectiveNickname,
                ["netId"] = "1",
                ["maxPlayers"] = Math.Clamp(maxClients, 2, 8),
                ["modVersion"] = RelayBuildInfo.ModVersion,
                ["isPublic"] = true,
                ["savedSlots"] = new JsonArray(savedSlots.Select(slot => (JsonNode)new JsonObject
                {
                    ["netId"] = slot.NetId.ToString(),
                    ["name"] = slot.Name,
                    ["character"] = slot.Character,
                    ["isHost"] = slot.IsHost,
                    ["deviceId"] = slot.DeviceId == 0 ? slot.NetId.ToString() : slot.DeviceId.ToString(),
                    ["steamId"] = slot.SteamId.ToString()
                }).ToArray())
            };

            _link = new RelayLink(RelayConfig.ServerHost, RelayConfig.ServerPort);
            await _link.ConnectAndRequestAsync(create, CancellationToken.None).ConfigureAwait(false);
            RelayLobbyIdentity.Remember(_link.RoomId, _link.RoomCode);
            _cts = new CancellationTokenSource();
            _connected = true;
            RelayNameDirectory.BeginSession(1, RelayConfig.EffectiveNickname);
            RelayLog.Info($"中继房间已发布: {_link.RoomCode}");
            RelayUi.ShowRoomCode(_link.RoomCode, _link.Mode == RelayDataMode.Udp ? "UDP" : "TCP");
            return null;
        }
        catch (Exception error)
        {
            RelayLog.Error($"发布中继房间失败: {error.Message}");
            await StopLinkAsync();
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
            HandleEvent(payload);
        }

        while (_link.TryDequeueFrame(out GameFrame frame))
        {
            NotifyPeerConnected(frame.FromPeerId);

            byte[] payload = frame.Payload;
            ulong sender = frame.FromPeerId;
            int channel = frame.Channel;
            NetTransferMode mode = frame.Mode == (byte)NetTransferMode.Unreliable
                ? NetTransferMode.Unreliable
                : NetTransferMode.Reliable;
            _mainThread.Enqueue(() => DeliverPacket(sender, payload, mode, channel));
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

    internal void DebugDropUdp() => _link?.DebugDropUdp();

    internal void DebugAbort()
    {
        _link?.DebugAbort();
        HandleUnexpectedDisconnect();
    }

    private void DeliverPacket(ulong sender, byte[] payload, NetTransferMode mode, int channel)
    {
        if (_delivering > 0)
        {
            _deferred.Enqueue((sender, payload, mode, channel));
            return;
        }

        _delivering++;
        try
        {
            if (!HandshakeGate.IsHandshakePacket(payload) && HandshakeGate.IsHandshaking(_handler, sender))
            {
                _deferred.Enqueue((sender, payload, mode, channel));
                return;
            }

            _handler.OnPacketReceived(sender, payload, mode, channel);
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
            (ulong sender, byte[] payload, NetTransferMode mode, int channel) = _deferred.Dequeue();
            if (!HandshakeGate.IsHandshakePacket(payload) && HandshakeGate.IsHandshaking(_handler, sender))
            {
                _deferred.Enqueue((sender, payload, mode, channel));
                continue;
            }

            _delivering++;
            try
            {
                _handler.OnPacketReceived(sender, payload, mode, channel);
            }
            finally
            {
                _delivering--;
            }
        }
    }

    private void NotifyPeerConnected(ulong peerId)
    {
        if (peerId == 0 || peerId == 1)
        {
            return;
        }

        if (_peers.Add(peerId))
        {
            _handler.OnPeerConnected(peerId);
        }
    }

    private void HandleUnexpectedDisconnect()
    {
        if (!_connected)
        {
            return;
        }

        _connected = false;
        _ = StopLinkAsync();
        RelayNameDirectory.EndSession();
        RelayLog.Warn("中继控制连接已断开.");
        _handler.OnDisconnected(new NetErrorInfo(NetError.Timeout, selfInitiated: false));
    }

    public override void SendMessageToClient(ulong peerId, byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        if (_link == null)
        {
            return;
        }

        _ = _link.SendFrameAsync(1, peerId, bytes, length, ToKind(mode), channel);
    }

    public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel = 0)
    {
        if (_link == null)
        {
            return;
        }

        _ = _link.SendFrameAsync(1, GameFrame.BroadcastPeerId, bytes, length, ToKind(mode), channel);
    }

    public override void DisconnectClient(ulong peerId, NetError reason, bool now = false, string? debugReason = null)
    {
        if (_peers.Remove(peerId))
        {
            _handler.OnPeerDisconnected(peerId, new NetErrorInfo(reason, selfInitiated: true));
        }
    }

    public override void SetHostIsClosed(bool isClosed)
    {
        if (_link == null)
        {
            return;
        }

        _ = _link.SendJsonAsync(new JsonObject
        {
            ["action"] = "set_started",
            ["hostToken"] = _link.HostToken,
            ["started"] = isClosed
        }, CancellationToken.None);
    }

    public override void StopHost(NetError reason, bool now = false)
    {
        _connected = false;
        if (_link != null)
        {
            _ = _link.SendJsonAsync(new JsonObject
            {
                ["action"] = "close_room",
                ["hostToken"] = _link.HostToken,
                ["roomId"] = _link.RoomId
            }, CancellationToken.None);
        }

        _ = StopLinkAsync();
        _handler.OnDisconnected(new NetErrorInfo(reason, selfInitiated: true));
        RelayNameDirectory.EndSession();
        LanBeacon.Stop();
    }

    public override string? GetRawLobbyIdentifier() => _link?.RoomCode;

    private void HandleEvent(System.Text.Json.JsonElement payload)
    {
        string eventName = RelayApi.ReadString(payload, "event");
        switch (eventName)
        {
            case "client_joined":
                if (ulong.TryParse(RelayApi.ReadString(payload, "netId"), out ulong joinedId))
                {
                    RelayLog.Info($"主机收到客机就绪: {joinedId}");
                    if (!HandshakeGate.IsHandshaking(_handler, joinedId))
                    {
                        _peers.Remove(joinedId);
                        NotifyPeerConnected(joinedId);
                    }
                }
                break;
            case "pause":
                RelayNetworkPause.Set(
                    true,
                    RelayApi.ReadString(payload, "reason"),
                    RelayApi.ReadInt(payload, "remainingSeconds", 0));
                break;
            case "roster":
            case "resume":
                RelayNetworkPause.Reset();
                break;
            case "client_dropped":
            case "client_expired":
                if (ulong.TryParse(RelayApi.ReadString(payload, "netId"), out ulong netId))
                {
                    if (eventName == "client_dropped" || !CombatSeatRetainer.ShouldRetain(netId))
                    {
                        DisconnectClient(netId, NetError.Timeout);
                    }
                }
                break;
            case "room_closed":
                RelayNetworkPause.Reset();
                break;
        }
    }

    private async Task StopLinkAsync()
    {
        _cts?.Cancel();
        if (_link != null)
        {
            await _link.DisposeAsync();
            _link = null;
        }
    }

    private static NetTransferModeKind ToKind(NetTransferMode mode) =>
        mode == NetTransferMode.Unreliable ? NetTransferModeKind.Unreliable : NetTransferModeKind.Reliable;
}
