using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StS2Relay.Common;

namespace StS2Relay.Server;

internal sealed class ControlConnection : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _disposed;

    public ControlConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        _writer = new StreamWriter(_stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
    }

    public NetworkStream Stream => _stream;

    public async Task SendAsync(JsonNode node, CancellationToken cancellationToken)
    {
        string line = node.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await _writer.WriteLineAsync(line.AsMemory(), cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        byte[] framed = GameFrameWire.LengthPrefix(payload.Span);
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(framed, cancellationToken);
            await _stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public void CloseSocket()
    {
        try
        {
            _tcp.Dispose();
        }
        catch
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            _writer.Dispose();
        }
        catch
        {
        }

        CloseSocket();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class RelayServer
{
    private readonly ServerConfigData _config;
    private readonly object _gate = new();
    private readonly RoomRegistry _rooms = new();
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly UdpClient _udp;
    private readonly SemaphoreSlim _udpSendLock = new(1, 1);
    private readonly TcpListener _tcp;
    private readonly CancellationTokenSource _cts = new();
    private DateTime _lastUnknownHopLogUtc;

    public RelayServer(ServerConfigData config)
    {
        _config = config;
        IPAddress bindAddress = IPAddress.Any;
        if (!string.Equals(config.BindAddress, "0.0.0.0", StringComparison.Ordinal) &&
            IPAddress.TryParse(config.BindAddress, out IPAddress? parsed))
        {
            bindAddress = parsed;
        }

        _udp = new UdpClient(new IPEndPoint(bindAddress, config.ListenPort));
        _tcp = new TcpListener(bindAddress, config.ListenPort);
        _tcp.Server.NoDelay = true;
        if (bindAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            _tcp.Server.DualMode = true;
        }
    }

    public void RequestStop()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }

        try
        {
            _tcp.Stop();
        }
        catch
        {
        }

        try
        {
            _udp.Dispose();
        }
        catch
        {
        }
    }

    public async Task RunAsync(CancellationToken externalCancellation)
    {
        using CancellationTokenRegistration registration =
            externalCancellation.Register(() => _cts.Cancel());

        _tcp.Start();
        Console.WriteLine($"联机优化服务器已启动: TCP + UDP {_config.BindAddress}:{_config.ListenPort}");
        Console.WriteLine($"连接变差阈值: {_config.DegradedAfterMilliseconds} ms");
        Console.WriteLine($"断线宽限时间: {_config.GraceSeconds} 秒");
        Console.WriteLine("按 Ctrl+C 停止.");

        Task tcpTask = AcceptTcpLoopAsync(_cts.Token);
        Task udpTask = UdpLoopAsync(_cts.Token);
        Task stateTask = StateLoopAsync(_cts.Token);

        try
        {
            await Task.Delay(Timeout.Infinite, _cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            try
            {
                _tcp.Stop();
            }
            catch
            {
            }

            try
            {
                _udp.Dispose();
            }
            catch
            {
            }

            await BestEffortAsync(tcpTask);
            await BestEffortAsync(udpTask);
            await BestEffortAsync(stateTask);
            Console.WriteLine("服务器已停止.");
        }
    }

    private async Task AcceptTcpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                TcpClient tcp = await _tcp.AcceptTcpClientAsync(cancellationToken);
                Task task = RunControlConnectionAsync(tcp, cancellationToken);
                _connections.TryAdd(task, 0);
                _ = task.ContinueWith(
                    completed => _connections.TryRemove(completed, out _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception error)
            {
                Console.WriteLine($"接受控制连接失败: {error.Message}");
                await Task.Delay(250, cancellationToken);
            }
        }
    }

    private async Task RunControlConnectionAsync(TcpClient tcp, CancellationToken cancellationToken)
    {
        await using ControlConnection control = new(tcp);
        NetworkStream stream = control.Stream;
        byte[] prefix = new byte[1];
        PeerSession? boundPeer = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await stream.ReadAsync(prefix, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                TouchPeer(boundPeer);

                if (prefix[0] == (byte)'{')
                {
                    string? line = await ReadJsonLineAsync(stream, prefix[0], cancellationToken);
                    if (line == null)
                    {
                        break;
                    }

                    JsonObject? request;
                    try
                    {
                        request = JsonNode.Parse(line) as JsonObject;
                    }
                    catch (Exception error)
                    {
                        await control.SendAsync(Error("请求不是有效 JSON: " + error.Message), cancellationToken);
                        continue;
                    }

                    if (request == null)
                    {
                        await control.SendAsync(Error("请求必须是 JSON 对象."), cancellationToken);
                        continue;
                    }

                    boundPeer = await HandleControlAsync(control, request, boundPeer, cancellationToken) ?? boundPeer;
                    continue;
                }

                byte[] lengthBytes = new byte[4];
                lengthBytes[0] = prefix[0];
                if (!await ReadExactAsync(stream, lengthBytes.AsMemory(1, 3), cancellationToken))
                {
                    break;
                }

                int length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);
                if (length is <= 0 or > RelayWire.MaxDatagramBytes)
                {
                    break;
                }

                byte[] payload = new byte[length];
                if (!await ReadExactAsync(stream, payload, cancellationToken))
                {
                    break;
                }

                await HandleBinaryAsync(payload, boundPeer, control, null, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Console.WriteLine($"控制连接结束: {error.Message}");
        }
        finally
        {
            Room? droppedRoom = null;
            string droppedNetId = string.Empty;
            string droppedName = string.Empty;
            bool droppedClient = false;
            if (boundPeer != null)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(boundPeer.Control, control))
                    {
                        boundPeer.Control = null;
                        DateTime stale = DateTime.UtcNow.AddMilliseconds(-_config.DegradedAfterMilliseconds - 1);
                        boundPeer.LastSeen = stale;
                        if (boundPeer.IsHost && boundPeer.Room != null)
                        {
                            boundPeer.Room.HostLastSeen = stale;
                        }

                        droppedRoom = boundPeer.Room;
                        if (droppedRoom != null)
                        {
                            RecalculatePauseLocked(droppedRoom);
                            if (!boundPeer.IsHost)
                            {
                                droppedClient = true;
                                droppedNetId = boundPeer.NetId.ToString();
                                droppedName = boundPeer.Name;
                            }
                        }
                    }
                }
            }

            if (droppedClient && droppedRoom != null)
            {
                Console.WriteLine($"客机控制连接断开: {droppedName} ({droppedNetId})");
                try
                {
                    await BroadcastEventAsync(droppedRoom, new JsonObject
                    {
                        ["event"] = "client_dropped",
                        ["netId"] = droppedNetId,
                        ["name"] = droppedName
                    }, CancellationToken.None);
                }
                catch
                {
                }
            }
        }
    }

    private void TouchPeer(PeerSession? peer)
    {
        if (peer == null)
        {
            return;
        }

        lock (_gate)
        {
            peer.LastSeen = DateTime.UtcNow;
            if (peer.IsHost && peer.Room != null)
            {
                peer.Room.HostLastSeen = DateTime.UtcNow;
                RecalculatePauseLocked(peer.Room);
            }
            else if (peer.Room != null)
            {
                RecalculatePauseLocked(peer.Room);
            }
        }
    }

    private async Task<PeerSession?> HandleControlAsync(
        ControlConnection control,
        JsonObject request,
        PeerSession? boundPeer,
        CancellationToken cancellationToken)
    {
        string action = ReadString(request, "action");
        switch (action)
        {
            case "ping":
                TouchPeer(boundPeer);
                await control.SendAsync(new JsonObject { ["ok"] = true, ["action"] = "ping" }, cancellationToken);
                return boundPeer;
            case "list_rooms":
                await control.SendAsync(ListRooms(), cancellationToken);
                return boundPeer;
            case "create_room":
                return await CreateRoomAsync(control, request, cancellationToken);
            case "join_room":
                return await JoinRoomAsync(control, request, cancellationToken);
            case "resume_host":
                return await ResumeHostAsync(control, request, cancellationToken);
            case "resume_client":
                return await ResumeClientAsync(control, request, cancellationToken);
            case "set_started":
                await SetStartedAsync(control, request, cancellationToken);
                return boundPeer;
            case "leave_room":
                await LeaveRoomAsync(control, request, cancellationToken);
                return boundPeer;
            case "close_room":
                await CloseRoomAsync(control, request, cancellationToken);
                return boundPeer;
            case "switch_transport":
                await SwitchTransportAsync(control, request, boundPeer, cancellationToken);
                return boundPeer;
            case "client_ready":
                await ClientReadyAsync(control, boundPeer, cancellationToken);
                return boundPeer;
            default:
                await control.SendAsync(Error("未知操作."), cancellationToken);
                return boundPeer;
        }
    }

    private JsonObject ListRooms()
    {
        JsonArray rooms = new();
        lock (_gate)
        {
            foreach (Room room in _rooms.Rooms)
            {
                if (!room.IsPublic)
                {
                    continue;
                }

                rooms.Add(DescribeRoom(room));
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["action"] = "list_rooms",
            ["protocol"] = RelayConstants.ProtocolVersion,
            ["rooms"] = rooms
        };
    }

    private async Task<PeerSession?> CreateRoomAsync(
        ControlConnection control,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        Room room;
        ControlConnection? replacedHostControl = null;
        lock (_gate)
        {
            if (_rooms.Count >= _config.MaxRooms)
            {
                room = null!;
            }
            else
            {
                string reclaim = ReadString(request, "reclaimToken");
                if (!string.IsNullOrWhiteSpace(reclaim) && _rooms.TryGetByReclaim(reclaim, out Room? existing) && existing != null)
                {
                    if (!ReferenceEquals(existing.Host.Control, control))
                    {
                        replacedHostControl = existing.Host.Control;
                    }

                    _rooms.UnbindEndpoint(existing.Host);
                    existing.Host.Control = control;
                    existing.Host.DataMode = RelayDataMode.Tcp;
                    existing.HostLastSeen = DateTime.UtcNow;
                    existing.Host.LastSeen = DateTime.UtcNow;
                    RecalculatePauseLocked(existing);
                    room = existing;
                }
                else
                {
                    byte[] roomToken = RelayWire.NewToken(RelayWire.TokenBytes);
                    byte[] hostToken = RelayWire.NewToken(RelayWire.HostTokenBytes);
                    byte[] reclaimToken = RelayWire.NewToken(RelayWire.TokenBytes);
                    string roomId = RelayWire.TokenText(roomToken);
                    PeerSession host = new()
                    {
                        Token = hostToken[..RelayWire.TokenBytes],
                        NetId = 1,
                        Name = ReadString(request, "nickname", "房主"),
                        IsHost = true,
                        Control = control,
                        DataMode = RelayDataMode.Tcp
                    };
                    room = new Room
                    {
                        RoomId = roomId,
                        RoomCode = NewRoomCodeLocked(),
                        RoomToken = roomToken,
                        HostToken = hostToken,
                        ReclaimToken = reclaimToken,
                        RoomName = ReadString(request, "roomName", host.Name + "的房间"),
                        HostName = host.Name,
                        HostNetId = 1,
                        MaxPlayers = Math.Clamp(ReadInt(request, "maxPlayers", 4), 2, 8),
                        ModVersion = ReadString(request, "modVersion"),
                        SavedSlots = ReadSlots(request),
                        CreatedAt = DateTime.UtcNow,
                        IsPublic = ReadBool(request, "isPublic", true),
                        Password = ReadString(request, "password"),
                        Host = host
                    };
                    host.Room = room;
                    _rooms.Add(room);
                }
            }
        }

        if (room == null)
        {
            await control.SendAsync(Error("服务器房间已满."), cancellationToken);
            return null;
        }

        replacedHostControl?.CloseSocket();

        await control.SendAsync(new JsonObject
        {
            ["ok"] = true,
            ["action"] = "create_room",
            ["protocol"] = RelayConstants.ProtocolVersion,
            ["roomId"] = room.RoomId,
            ["roomCode"] = room.RoomCode,
            ["roomToken"] = RelayWire.TokenText(room.RoomToken),
            ["hostToken"] = RelayWire.TokenText(room.HostToken),
            ["sessionToken"] = RelayWire.TokenText(room.Host.Token),
            ["reclaimToken"] = RelayWire.TokenText(room.ReclaimToken),
            ["capabilities"] = new JsonArray("udp", "tcp", "multicast")
        }, cancellationToken);
        Console.WriteLine($"房间已创建: {room.RoomName} ({room.RoomCode})");
        return room.Host;
    }

    private async Task<PeerSession?> JoinRoomAsync(
        ControlConnection control,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        Room? room;
        PeerSession? client = null;
        ControlConnection? replacedControl = null;
        string error = string.Empty;
        lock (_gate)
        {
            room = FindRoomLocked(request);
            if (room == null)
            {
                error = "房间不存在.";
            }
            else if (!string.IsNullOrEmpty(room.Password) &&
                     !string.Equals(room.Password, ReadString(request, "password"), StringComparison.Ordinal))
            {
                error = "房间密码不正确.";
            }
            else
            {
                ulong netId = ReadUlong(request, "netId");
                bool existingSlot = room.Clients.ContainsKey(netId);
                bool known = existingSlot ||
                    room.SavedSlots.Any(slot => slot.NetId == netId) ||
                    !room.Started;
                if (room.Started && !known)
                {
                    error = "对局已经开始, 只能由原槽位重连.";
                }
                else if (!room.Started && !existingSlot && room.Clients.Count + 1 >= room.MaxPlayers)
                {
                    error = "房间已满.";
                }
                else
                {
                    if (room.Clients.TryGetValue(netId, out PeerSession? existing))
                    {
                        if (!ReferenceEquals(existing.Control, control))
                        {
                            replacedControl = existing.Control;
                        }

                        _rooms.UnbindEndpoint(existing);
                        existing.Control = control;
                        existing.LastSeen = DateTime.UtcNow;
                        existing.ExpiredNotified = false;
                        existing.Name = ReadString(request, "nickname", existing.Name);
                        existing.Reliable.Reset();
                        existing.DataMode = RelayDataMode.Tcp;
                        client = existing;
                    }
                    else
                    {
                        client = new PeerSession
                        {
                            Token = RelayWire.NewToken(RelayWire.TokenBytes),
                            NetId = netId == 0 ? NextClientNetIdLocked(room) : netId,
                            Name = ReadString(request, "nickname", "玩家"),
                            IsHost = false,
                            Control = control,
                            Room = room,
                            DataMode = RelayDataMode.Tcp
                        };
                        room.Clients[client.NetId] = client;
                        _rooms.AddPeer(client);
                    }
                }
            }
        }

        if (client == null || room == null)
        {
            await control.SendAsync(Error(error), cancellationToken);
            return null;
        }

        replacedControl?.CloseSocket();

        await control.SendAsync(new JsonObject
        {
            ["ok"] = true,
            ["action"] = "join_room",
            ["protocol"] = RelayConstants.ProtocolVersion,
            ["roomId"] = room.RoomId,
            ["roomCode"] = room.RoomCode,
            ["clientToken"] = RelayWire.TokenText(client.Token),
            ["sessionToken"] = RelayWire.TokenText(client.Token),
            ["clientId"] = client.NetId,
            ["netId"] = client.NetId.ToString(),
            ["capabilities"] = new JsonArray("udp", "tcp", "multicast")
        }, cancellationToken);
        lock (_gate)
        {
            RecalculatePauseLocked(room);
        }

        await BroadcastRosterAsync(room, cancellationToken);
        return client;
    }

    private async Task<PeerSession?> ResumeHostAsync(
        ControlConnection control,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        Room? room;
        ControlConnection? replaced = null;
        lock (_gate)
        {
            _rooms.TryGetByHostToken(ParseToken(ReadString(request, "hostToken"), RelayWire.HostTokenBytes), out room);
            if (room != null)
            {
                if (!ReferenceEquals(room.Host.Control, control))
                {
                    replaced = room.Host.Control;
                }

                room.Host.Control = control;
                room.HostLastSeen = DateTime.UtcNow;
                room.Host.LastSeen = DateTime.UtcNow;
                RecalculatePauseLocked(room);
            }
        }

        if (room == null)
        {
            await control.SendAsync(Error("无法恢复房主会话."), cancellationToken);
            return null;
        }

        replaced?.CloseSocket();
        await control.SendAsync(new JsonObject
        {
            ["ok"] = true,
            ["action"] = "resume_host",
            ["roomId"] = room.RoomId,
            ["roomCode"] = room.RoomCode,
            ["sessionToken"] = RelayWire.TokenText(room.Host.Token)
        }, cancellationToken);
        return room.Host;
    }

    private async Task<PeerSession?> ResumeClientAsync(
        ControlConnection control,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        PeerSession? client;
        ControlConnection? replaced = null;
        lock (_gate)
        {
            _rooms.TryGetPeer(ParseToken(ReadString(request, "clientToken"), RelayWire.TokenBytes), out client);
            if (client != null)
            {
                if (!ReferenceEquals(client.Control, control))
                {
                    replaced = client.Control;
                }

                client.Control = control;
                client.LastSeen = DateTime.UtcNow;
                client.ExpiredNotified = false;
                if (client.Room != null)
                {
                    RecalculatePauseLocked(client.Room);
                }
            }
        }

        if (client == null)
        {
            await control.SendAsync(Error("无法恢复玩家会话."), cancellationToken);
            return null;
        }

        replaced?.CloseSocket();

        await control.SendAsync(new JsonObject
        {
            ["ok"] = true,
            ["action"] = "resume_client",
            ["sessionToken"] = RelayWire.TokenText(client.Token)
        }, cancellationToken);
        return client;
    }

    private async Task SetStartedAsync(ControlConnection control, JsonObject request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Room? room = FindRoomByHostLocked(request);
            if (room != null)
            {
                room.Started = ReadBool(request, "started", true);
            }
        }

        await control.SendAsync(new JsonObject { ["ok"] = true, ["action"] = "set_started" }, cancellationToken);
    }

    private async Task LeaveRoomAsync(ControlConnection control, JsonObject request, CancellationToken cancellationToken)
    {
        Room? room = null;
        lock (_gate)
        {
            if (_rooms.TryGetPeer(ParseToken(ReadString(request, "clientToken"), RelayWire.TokenBytes), out PeerSession? client) &&
                client?.Room != null)
            {
                room = client.Room;
                if (room.Started)
                {
                    client.Control = null;
                    client.LastSeen = DateTime.UtcNow.AddSeconds(-_config.GraceSeconds - 1);
                }
                else
                {
                    room.Clients.Remove(client.NetId);
                    _rooms.RemovePeer(client);
                }
            }
        }

        await control.SendAsync(new JsonObject { ["ok"] = true, ["action"] = "leave_room" }, cancellationToken);
        if (room != null)
        {
            await BroadcastRosterAsync(room, cancellationToken);
        }
    }

    private async Task CloseRoomAsync(ControlConnection control, JsonObject request, CancellationToken cancellationToken)
    {
        Room? room;
        List<ControlConnection> clientControls = new();
        lock (_gate)
        {
            room = FindRoomByHostLocked(request);
            if (room != null)
            {
                foreach (PeerSession client in room.Clients.Values)
                {
                    if (client.Control != null)
                    {
                        clientControls.Add(client.Control);
                    }
                }

                _rooms.Remove(room);
            }
        }

        await control.SendAsync(new JsonObject { ["ok"] = true, ["action"] = "close_room" }, cancellationToken);
        if (room != null)
        {
            JsonObject closedEvent = new() { ["event"] = "room_closed" };
            foreach (ControlConnection clientControl in clientControls)
            {
                try
                {
                    await clientControl.SendAsync(closedEvent, cancellationToken);
                }
                catch
                {
                }

                clientControl.CloseSocket();
            }

            Console.WriteLine($"房间已关闭: {room.RoomName}");
        }
    }

    private async Task ClientReadyAsync(
        ControlConnection control,
        PeerSession? boundPeer,
        CancellationToken cancellationToken)
    {
        Room? room = null;
        ulong netId = 0;
        string name = string.Empty;
        lock (_gate)
        {
            if (boundPeer != null && !boundPeer.IsHost && boundPeer.Room != null)
            {
                room = boundPeer.Room;
                netId = boundPeer.NetId;
                name = boundPeer.Name;
                boundPeer.LastSeen = DateTime.UtcNow;
            }
        }

        await control.SendAsync(new JsonObject { ["ok"] = true, ["action"] = "client_ready" }, cancellationToken);
        if (room?.Host.Control != null)
        {
            await room.Host.Control.SendAsync(new JsonObject
            {
                ["event"] = "client_joined",
                ["netId"] = netId.ToString(),
                ["name"] = name
            }, cancellationToken);
            Console.WriteLine($"客机已就绪, 通知房主开始握手: {name} ({netId})");
        }
    }

    private async Task SwitchTransportAsync(
        ControlConnection control,
        JsonObject request,
        PeerSession? boundPeer,
        CancellationToken cancellationToken)
    {
        string mode = ReadString(request, "mode", "tcp");
        lock (_gate)
        {
            if (boundPeer != null)
            {
                bool useUdp = string.Equals(mode, "udp", StringComparison.OrdinalIgnoreCase);
                boundPeer.DataMode = useUdp ? RelayDataMode.Udp : RelayDataMode.Tcp;
                if (!useUdp)
                {
                    _rooms.UnbindEndpoint(boundPeer);
                }
            }
        }

        await control.SendAsync(new JsonObject
        {
            ["ok"] = true,
            ["action"] = "switch_transport",
            ["mode"] = boundPeer?.DataMode == RelayDataMode.Udp ? "udp" : "tcp"
        }, cancellationToken);
    }

    private async Task UdpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await _udp.ReceiveAsync(cancellationToken);
                await HandleBinaryAsync(result.Buffer, null, null, result.RemoteEndPoint, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
            {
            }
            catch (Exception error)
            {
                Console.WriteLine($"UDP 接收失败: {error.Message}");
            }
        }
    }

    private async Task HandleBinaryAsync(
        byte[] packet,
        PeerSession? tcpPeer,
        ControlConnection? control,
        IPEndPoint? remote,
        CancellationToken cancellationToken)
    {
        if (packet.Length > 0 && packet[0] != (byte)'S' && ReliableLooksLikeHop(packet))
        {
            await HandleReliableHopAsync(packet, tcpPeer, control, remote, cancellationToken);
            return;
        }

        if (!RelayWire.TryParse(packet, out RelayPacket parsed))
        {
            if (ReliableLooksLikeHop(packet))
            {
                await HandleReliableHopAsync(packet, tcpPeer, control, remote, cancellationToken);
            }

            return;
        }

        switch (parsed.Type)
        {
            case RelayPacketType.ClientProbe:
            {
                byte[] reply = RelayWire.Probe(RelayPacketType.ServerProbe, parsed.Payload);
                if (remote != null)
                {
                    await SendUdpAsync(reply, remote, cancellationToken);
                }
                else if (control != null)
                {
                    await control.SendBinaryAsync(reply, cancellationToken);
                }

                break;
            }
            case RelayPacketType.HostRegister:
            case RelayPacketType.HostHeartbeat:
            {
                PeerSession? host = null;
                lock (_gate)
                {
                    if (_rooms.TryGetByRoomToken(parsed.RoomToken, out Room? room) &&
                        room != null &&
                        parsed.Payload.SequenceEqual(room.HostToken))
                    {
                        host = room.Host;
                        if (remote != null)
                        {
                            _rooms.BindEndpoint(host, remote);
                            host.DataMode = RelayDataMode.Udp;
                        }

                        host.LastSeen = DateTime.UtcNow;
                        room.HostLastSeen = DateTime.UtcNow;
                        RecalculatePauseLocked(room);
                    }
                }

                if (host != null && parsed.Type == RelayPacketType.HostHeartbeat && remote != null)
                {
                    await SendUdpAsync(RelayWire.HostHeartbeat(parsed.RoomToken, parsed.Payload), remote, cancellationToken);
                }

                break;
            }
            case RelayPacketType.ClientHeartbeat:
            {
                PeerSession? client = null;
                lock (_gate)
                {
                    if (_rooms.TryGetPeer(parsed.Token, out client) && client != null)
                    {
                        if (remote != null)
                        {
                            _rooms.BindEndpoint(client, remote);
                            client.DataMode = RelayDataMode.Udp;
                        }

                        client.LastSeen = DateTime.UtcNow;
                        if (client.Room != null)
                        {
                            RecalculatePauseLocked(client.Room);
                        }
                    }
                }

                if (client != null)
                {
                    byte[] heartbeat = RelayWire.ServerClientHeartbeat(client.Token);
                    await SendToPeerAsync(client, heartbeat, cancellationToken);
                }

                break;
            }
            case RelayPacketType.GameFrame:
            {
                if (GameFrameWire.TryDecode(parsed.Payload.Length == 0 ? packet : parsed.Payload, out GameFrame frame) ||
                    GameFrameWire.TryDecode(packet, out frame))
                {
                    await RouteFrameAsync(frame, remote, cancellationToken);
                }

                break;
            }
            case RelayPacketType.ReliableHop:
                await HandleReliableHopAsync(parsed.Payload, tcpPeer, control, remote, cancellationToken);
                break;
        }
    }

    private async Task HandleReliableHopAsync(
        byte[] hop,
        PeerSession? tcpPeer,
        ControlConnection? control,
        IPEndPoint? remote,
        CancellationToken cancellationToken)
    {
        PeerSession? peer = tcpPeer;
        bool logUnknown = false;
        lock (_gate)
        {
            if (peer == null && remote != null)
            {
                _rooms.TryGetPeer(remote, out peer);
                if (peer == null &&
                    hop.Length > 13 &&
                    GameFrameWire.TryDecode(hop.AsSpan(13), out GameFrame hopFrame) &&
                    _rooms.TryGetPeer(hopFrame.SessionToken, out peer) &&
                    peer != null &&
                    peer.DataMode == RelayDataMode.Udp)
                {
                    _rooms.BindEndpoint(peer, remote);
                }
            }

            if (peer == null)
            {
                DateTime now = DateTime.UtcNow;
                if ((now - _lastUnknownHopLogUtc).TotalSeconds >= 5)
                {
                    _lastUnknownHopLogUtc = now;
                    logUnknown = true;
                }
            }
        }

        if (peer == null)
        {
            if (logUnknown)
            {
                Console.WriteLine($"可靠跳无法匹配节点: remote={remote}");
            }

            return;
        }

        List<byte[]> delivered = peer.Reliable.Receive(hop);
        byte[]? ack = peer.Reliable.BuildAck();
        if (ack != null)
        {
            await SendToPeerAsync(peer, WrapHop(ack), cancellationToken);
        }

        foreach (byte[] payload in delivered)
        {
            if (GameFrameWire.TryDecode(payload, out GameFrame frame) ||
                RelayWire.TryParse(payload, out RelayPacket parsed) &&
                parsed.Type == RelayPacketType.GameFrame &&
                GameFrameWire.TryDecode(payload, out frame))
            {
                await RouteFrameAsync(frame, remote, cancellationToken);
            }
        }

        _ = control;
    }

    private async Task RouteFrameAsync(GameFrame frame, IPEndPoint? remote, CancellationToken cancellationToken)
    {
        Room? room = null;
        PeerSession? sender = null;
        List<PeerSession>? targets = null;
        lock (_gate)
        {
            if (_rooms.TryGetPeer(frame.SessionToken, out sender) && sender?.Room != null)
            {
                room = sender.Room;
                sender.LastSeen = DateTime.UtcNow;
                if (sender.IsHost)
                {
                    room.HostLastSeen = DateTime.UtcNow;
                }

                if (remote != null && sender.DataMode == RelayDataMode.Udp)
                {
                    _rooms.BindEndpoint(sender, remote);
                }

                RecalculatePauseLocked(room);
                targets = MulticastRouter.ResolveTargets(room, frame)
                    .Where(target => !ReferenceEquals(target, sender))
                    .ToList();
            }
        }

        if (room == null || sender == null || targets == null)
        {
            Console.WriteLine($"游戏帧无法匹配发送者: from={frame.FromPeerId} to={frame.ToPeerId}");
            return;
        }

        byte[] encoded = GameFrameWire.Encode(frame);
        foreach (PeerSession target in targets)
        {
            await SendToPeerAsync(target, encoded, cancellationToken);
        }
    }

    private async Task StateLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(250, cancellationToken);
                List<Room> snapshot;
                List<(System.Net.IPEndPoint Endpoint, byte[] Packet)> pendingRetransmits = new();
                List<ControlConnection> closedRoomControls = new();
                lock (_gate)
                {
                    snapshot = _rooms.Rooms.ToList();
                    DateTime now = DateTime.UtcNow;
                    foreach (Room room in snapshot)
                    {
                        RecalculatePauseLocked(room);
                        if ((now - room.HostLastSeen).TotalSeconds > _config.GraceSeconds)
                        {
                            foreach (PeerSession client in room.Clients.Values)
                            {
                                if (client.Control != null)
                                {
                                    closedRoomControls.Add(client.Control);
                                }
                            }

                            _rooms.Remove(room);
                            Console.WriteLine($"房主超时, 房间已移除: {room.RoomName}");
                            continue;
                        }

                        foreach (PeerSession peer in room.Clients.Values.Append(room.Host))
                        {
                            if (peer.DataMode != RelayDataMode.Udp || peer.UdpEndpoint == null)
                            {
                                continue;
                            }

                            foreach (byte[] datagram in peer.Reliable.CollectRetransmits(now))
                            {
                                pendingRetransmits.Add((peer.UdpEndpoint, WrapHop(datagram)));
                            }
                        }
                    }
                }

                foreach (ControlConnection clientControl in closedRoomControls)
                {
                    try
                    {
                        await clientControl.SendAsync(new JsonObject { ["event"] = "room_closed" }, cancellationToken);
                    }
                    catch
                    {
                    }

                    clientControl.CloseSocket();
                }

                foreach ((System.Net.IPEndPoint endpoint, byte[] packet) in pendingRetransmits)
                {
                    await SendUdpAsync(packet, endpoint, cancellationToken);
                }

                foreach (Room room in snapshot)
                {
                    bool sendPause = false;
                    bool sendResume = false;
                    int remaining = 0;
                    List<(string NetId, string Name)> expired = new();
                    lock (_gate)
                    {
                        if (!_rooms.TryGetById(room.RoomId, out _))
                        {
                            continue;
                        }

                        DateTime now = DateTime.UtcNow;
                        if (room.Paused && (now - room.LastPauseBroadcast).TotalMilliseconds >= 400)
                        {
                            room.LastPauseBroadcast = now;
                            room.PauseBroadcasted = true;
                            sendPause = true;
                            remaining = RemainingGraceLocked(room);
                        }
                        else if (!room.Paused && room.PauseBroadcasted)
                        {
                            room.PauseBroadcasted = false;
                            sendResume = true;
                        }

                        foreach (PeerSession client in room.Clients.Values.ToList())
                        {
                            if ((now - client.LastSeen).TotalSeconds > _config.GraceSeconds)
                            {
                                if (!client.ExpiredNotified)
                                {
                                    expired.Add((client.NetId.ToString(), client.Name));
                                    client.ExpiredNotified = true;
                                }

                                if (!room.Started)
                                {
                                    room.Clients.Remove(client.NetId);
                                    _rooms.RemovePeer(client);
                                }
                            }
                            else
                            {
                                client.ExpiredNotified = false;
                            }
                        }
                    }

                    if (sendPause)
                    {
                        await BroadcastEventAsync(room, new JsonObject
                        {
                            ["event"] = "pause",
                            ["remainingSeconds"] = remaining,
                            ["reason"] = "有玩家连接中断, 正在等待恢复."
                        }, cancellationToken);
                    }
                    else if (sendResume)
                    {
                        await BroadcastEventAsync(room, new JsonObject
                        {
                            ["event"] = "resume"
                        }, cancellationToken);
                    }

                    foreach ((string netId, string name) in expired)
                    {
                        await BroadcastEventAsync(room, new JsonObject
                        {
                            ["event"] = "client_expired",
                            ["netId"] = netId,
                            ["name"] = name
                        }, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                Console.WriteLine($"状态循环失败: {error.Message}");
            }
        }
    }

    private void RecalculatePauseLocked(Room room)
    {
        DateTime now = DateTime.UtcNow;
        bool degraded = (now - room.HostLastSeen).TotalMilliseconds > _config.DegradedAfterMilliseconds ||
            room.Clients.Values.Any(client =>
                (now - client.LastSeen).TotalMilliseconds > _config.DegradedAfterMilliseconds);
        if (degraded && !room.Paused)
        {
            room.Paused = true;
            room.PauseStartedAt = now;
        }
        else if (!degraded && room.Paused)
        {
            room.Paused = false;
            room.PauseStartedAt = null;
        }
    }

    private int RemainingGraceLocked(Room room)
    {
        if (room.PauseStartedAt == null)
        {
            return _config.GraceSeconds;
        }

        int elapsed = (int)(DateTime.UtcNow - room.PauseStartedAt.Value).TotalSeconds;
        return Math.Max(0, _config.GraceSeconds - elapsed);
    }

    private async Task BroadcastRosterAsync(Room room, CancellationToken cancellationToken)
    {
        JsonArray players;
        lock (_gate)
        {
            players = BuildRosterLocked(room);
        }

        await BroadcastEventAsync(room, new JsonObject
        {
            ["event"] = "roster",
            ["players"] = players
        }, cancellationToken);
    }

    private async Task BroadcastEventAsync(Room room, JsonObject payload, CancellationToken cancellationToken)
    {
        List<ControlConnection> targets = new();
        lock (_gate)
        {
            if (room.Host.Control != null)
            {
                targets.Add(room.Host.Control);
            }

            foreach (PeerSession client in room.Clients.Values)
            {
                if (client.Control != null)
                {
                    targets.Add(client.Control);
                }
            }
        }

        foreach (ControlConnection control in targets)
        {
            try
            {
                await control.SendAsync(payload, cancellationToken);
            }
            catch
            {
            }
        }
    }

    private async Task SendToPeerAsync(PeerSession peer, byte[] packet, CancellationToken cancellationToken)
    {
        if (peer.DataMode == RelayDataMode.Udp && peer.UdpEndpoint != null)
        {
            if (GameFrameWire.TryDecode(packet, out GameFrame frame))
            {
                bool reliable = frame.Mode != 1;
                byte[] hop = reliable ? peer.Reliable.WrapReliable(packet) : peer.Reliable.WrapUnreliable(packet);
                await SendUdpAsync(WrapHop(hop), peer.UdpEndpoint, cancellationToken);
                return;
            }

            await SendUdpAsync(packet, peer.UdpEndpoint, cancellationToken);
            return;
        }

        if (peer.Control != null)
        {
            await peer.Control.SendBinaryAsync(packet, cancellationToken);
        }
    }

    private async Task SendUdpAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        await _udpSendLock.WaitAsync(cancellationToken);
        try
        {
            await _udp.SendAsync(packet, remote, cancellationToken);
        }
        finally
        {
            _udpSendLock.Release();
        }
    }

    private JsonObject DescribeRoom(Room room)
    {
        bool hostAlive = room.Host.Control != null;
        bool reconnectable = room.Started && hostAlive;
        bool joinable = hostAlive &&
            (reconnectable || room.Clients.Count + 1 < room.MaxPlayers);
        return new JsonObject
        {
            ["roomId"] = room.RoomId,
            ["roomCode"] = room.RoomCode,
            ["roomName"] = room.RoomName,
            ["hostName"] = room.HostName,
            ["playerCount"] = room.Clients.Count + 1,
            ["maxPlayers"] = room.MaxPlayers,
            ["joinable"] = joinable,
            ["started"] = room.Started,
            ["reconnectable"] = reconnectable,
            ["paused"] = room.Paused,
            ["players"] = BuildRosterLocked(room),
            ["savedSlots"] = new JsonArray(room.SavedSlots.Select(slot => (JsonNode)new JsonObject
            {
                ["netId"] = slot.NetId.ToString(),
                ["name"] = slot.Name,
                ["character"] = slot.Character,
                ["isHost"] = slot.IsHost,
                ["steamId"] = slot.SteamId.ToString(),
                ["deviceId"] = slot.DeviceId.ToString()
            }).ToArray())
        };
    }

    private static JsonArray BuildRosterLocked(Room room)
    {
        JsonArray players = new()
        {
            new JsonObject
            {
                ["netId"] = room.HostNetId.ToString(),
                ["name"] = room.HostName
            }
        };
        foreach (PeerSession client in room.Clients.Values)
        {
            players.Add(new JsonObject
            {
                ["netId"] = client.NetId.ToString(),
                ["name"] = client.Name
            });
        }

        return players;
    }

    private Room? FindRoomLocked(JsonObject request)
    {
        string roomId = ReadString(request, "roomId");
        if (!string.IsNullOrWhiteSpace(roomId) && _rooms.TryGetById(roomId, out Room? byId))
        {
            return byId;
        }

        string code = ReadString(request, "roomCode");
        if (string.IsNullOrWhiteSpace(code))
        {
            code = roomId;
        }

        if (!string.IsNullOrWhiteSpace(code) && _rooms.TryGetByCode(code, out Room? byCode))
        {
            return byCode;
        }

        return null;
    }

    private Room? FindRoomByHostLocked(JsonObject request)
    {
        byte[] hostToken = ParseToken(ReadString(request, "hostToken"), RelayWire.HostTokenBytes);
        if (hostToken.Length == RelayWire.HostTokenBytes && _rooms.TryGetByHostToken(hostToken, out Room? room))
        {
            return room;
        }

        return FindRoomLocked(request);
    }

    private string NewRoomCodeLocked()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[RelayConstants.RoomCodeLength];
        do
        {
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = alphabet[Random.Shared.Next(alphabet.Length)];
            }
        }
        while (_rooms.TryGetByCode(new string(chars), out _));
        return new string(chars);
    }

    private static ulong NextClientNetIdLocked(Room room)
    {
        ulong candidate = 2;
        while (room.Clients.ContainsKey(candidate) || candidate == 1)
        {
            candidate++;
        }

        return candidate;
    }

    private static List<SavedSlot> ReadSlots(JsonObject request)
    {
        List<SavedSlot> slots = new();
        if (request["savedSlots"] is not JsonArray array)
        {
            return slots;
        }

        foreach (JsonNode? node in array)
        {
            if (node is not JsonObject item)
            {
                continue;
            }

            slots.Add(new SavedSlot
            {
                NetId = ReadUlong(item, "netId"),
                Name = ReadString(item, "name"),
                Character = ReadString(item, "character"),
                IsHost = ReadBool(item, "isHost"),
                SteamId = ReadUlong(item, "steamId"),
                DeviceId = ReadUlong(item, "deviceId")
            });
        }

        return slots;
    }

    private static byte[] ParseToken(string text, int length)
    {
        return RelayWire.TryParseToken(text, length, out byte[] token) ? token : Array.Empty<byte>();
    }

    private static bool ReliableLooksLikeHop(ReadOnlySpan<byte> packet) =>
        packet.Length >= 13 && packet[0] is 1 or 2 or 3;

    private static byte[] WrapHop(byte[] hop)
    {
        byte[] packet = new byte[RelayWire.HeaderBytes + 1 + hop.Length];
        RelayWire.WriteMagic(packet);
        packet[RelayWire.HeaderBytes] = (byte)RelayPacketType.ReliableHop;
        hop.CopyTo(packet, RelayWire.HeaderBytes + 1);
        return packet;
    }

    private static async Task<string?> ReadJsonLineAsync(NetworkStream stream, byte first, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        buffer.WriteByte(first);
        byte[] one = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(one, cancellationToken);
            if (read == 0)
            {
                return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            }

            if (one[0] == (byte)'\n')
            {
                break;
            }

            if (one[0] != (byte)'\r')
            {
                buffer.WriteByte(one[0]);
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], cancellationToken);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private static JsonObject Error(string message) => new()
    {
        ["ok"] = false,
        ["error"] = message
    };

    private static string ReadString(JsonObject node, string name, string fallback = "") =>
        node[name]?.ToString() ?? fallback;

    private static int ReadInt(JsonObject node, string name, int fallback = 0) =>
        int.TryParse(node[name]?.ToString(), out int value) ? value : fallback;

    private static ulong ReadUlong(JsonObject node, string name) =>
        ulong.TryParse(node[name]?.ToString(), out ulong value) ? value : 0;

    private static bool ReadBool(JsonObject node, string name, bool fallback = false) =>
        bool.TryParse(node[name]?.ToString(), out bool value) ? value : fallback;

    private static async Task BestEffortAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
        }
    }
}
