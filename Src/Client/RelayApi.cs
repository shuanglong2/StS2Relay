using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal sealed record RelayPlayerInfo(ulong NetId, string Name);

internal sealed record RelaySavedSlot(
    ulong NetId,
    string Name,
    string Character,
    bool IsHost,
    ulong SteamId = 0,
    ulong DeviceId = 0);

internal sealed record RelayRoomInfo(
    string RoomId,
    string RoomName,
    string HostName,
    int PlayerCount,
    int MaxPlayers,
    bool Joinable,
    IReadOnlyList<RelayPlayerInfo> Players,
    IReadOnlyList<RelaySavedSlot> SavedSlots,
    string RoomCode = "",
    bool Started = false,
    bool Reconnectable = false,
    bool Paused = false);

internal sealed record RelayConnectionTestResult(
    bool TcpReachable,
    bool UdpReachable,
    int RoomCount,
    string Message);

internal static class RelayRoomCatalog
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, RelayRoomInfo> RoomsById = new(StringComparer.Ordinal);
    private static readonly Dictionary<ulong, RelayRoomInfo> RoomsByDisplayId = new();
    private static readonly Dictionary<ulong, string> DisplayNames = new();

    public static IReadOnlyList<RelayRoomInfo> Replace(IEnumerable<RelayRoomInfo> rooms)
    {
        List<RelayRoomInfo> result = new();
        lock (Sync)
        {
            RoomsById.Clear();
            RoomsByDisplayId.Clear();
            foreach (RelayRoomInfo room in rooms)
            {
                if (!IsListable(room))
                {
                    continue;
                }

                result.Add(room);
                RoomsById[room.RoomId] = room;
                ulong displayId = MakeDisplayId(room.RoomId);
                RoomsByDisplayId[displayId] = room;
                string prefix = room.Started || room.Reconnectable
                    ? "对局中 · 可重连 · "
                    : room.SavedSlots.Count > 0 ? "存档 · " : string.Empty;
                DisplayNames[displayId] =
                    $"{prefix}{room.HostName} · {room.RoomName} · {room.PlayerCount}/{room.MaxPlayers}";
                ApplyRosterUnsafe(room.Players);
            }
        }
        return result;
    }

    public static bool IsListable(RelayRoomInfo room)
    {
        if (room.Started || room.Reconnectable)
        {
            return room.Joinable || room.Reconnectable;
        }

        ulong localNetId = RelayConfig.GetOrCreateClientNetId();
        bool hasOwnSeat = localNetId != 0 && room.Players.Any(player => player.NetId == localNetId);
        return room.Joinable && (room.Players.Count < room.MaxPlayers || hasOwnSeat);
    }

    public static bool TryGetRoom(ulong displayId, out RelayRoomInfo room)
    {
        lock (Sync)
        {
            return RoomsByDisplayId.TryGetValue(displayId, out room!);
        }
    }

    public static bool TryGetDisplayId(string roomId, out ulong displayId)
    {
        lock (Sync)
        {
            foreach ((ulong candidate, RelayRoomInfo room) in RoomsByDisplayId)
            {
                if (string.Equals(room.RoomId, roomId, StringComparison.Ordinal))
                {
                    displayId = candidate;
                    return true;
                }
            }
        }
        displayId = 0;
        return false;
    }

    public static bool TryGetDisplayName(ulong playerId, out string name)
    {
        lock (Sync)
        {
            return DisplayNames.TryGetValue(playerId, out name!);
        }
    }

    public static void ApplyRoster(IEnumerable<RelayPlayerInfo> players)
    {
        lock (Sync)
        {
            ApplyRosterUnsafe(players);
        }
    }

    public static void Clear()
    {
        lock (Sync)
        {
            RoomsById.Clear();
            RoomsByDisplayId.Clear();
            DisplayNames.Clear();
        }
    }

    private static void ApplyRosterUnsafe(IEnumerable<RelayPlayerInfo> players)
    {
        foreach (RelayPlayerInfo player in players)
        {
            RelayNameDirectory.Register(player.NetId, player.Name);
        }
    }

    private static ulong MakeDisplayId(string roomId)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char character in roomId)
        {
            hash ^= character;
            hash *= 1099511628211UL;
        }
        hash |= 0x8000_0000_0000_0000UL;
        if (hash <= 1)
        {
            hash = 0x8000_0000_0000_0002UL;
        }
        return hash;
    }
}

internal static class RelayApi
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<IReadOnlyList<RelayRoomInfo>> ListRoomsAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        using TcpClient tcp = await ConnectTcpAsync(host, port, timeout.Token);
        using StreamReader reader = NewReader(tcp);
        await SendRequestAsync(
            tcp,
            new JsonObject
            {
                ["action"] = "list_rooms",
                ["protocol"] = RelayConstants.ProtocolVersion
            },
            timeout.Token);
        string? line = await reader.ReadLineAsync(timeout.Token);
        if (line == null)
        {
            throw new IOException("服务器没有返回房间列表。");
        }
        using JsonDocument document = JsonDocument.Parse(line);
        EnsureOk(document.RootElement);
        if (!document.RootElement.TryGetProperty("rooms", out JsonElement roomsElement) ||
            roomsElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<RelayRoomInfo>();
        }

        List<RelayRoomInfo> rooms = new();
        foreach (JsonElement item in roomsElement.EnumerateArray())
        {
            rooms.Add(ParseRoom(item));
        }
        return rooms;
    }

    public static async Task<RelayConnectionTestResult> TestServerAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        bool udpReachable = false;
        int roomCount = 0;
        try
        {
            IReadOnlyList<RelayRoomInfo> rooms = await ListRoomsAsync(
                host,
                port,
                cancellationToken);
            roomCount = rooms.Count(RelayRoomCatalog.IsListable);
        }
        catch (Exception error)
        {
            return new RelayConnectionTestResult(
                false,
                false,
                0,
                $"TCP 房间目录连接失败：{DescribeConnectionError(error, host, port)}");
        }

        try
        {
            using CancellationTokenSource timeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            using UdpClient udp = ConnectUdp(host, port);
            byte[] nonce = new byte[8];
            System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);
            byte[] probe = RelayWire.Probe(RelayPacketType.ClientProbe, nonce);
            await udp.SendAsync(probe.AsMemory(), timeout.Token);
            UdpReceiveResult result = await udp.ReceiveAsync(timeout.Token);
            udpReachable = RelayWire.TryParse(result.Buffer, out RelayPacket packet) &&
                packet.Type == RelayPacketType.ServerProbe &&
                packet.Payload.SequenceEqual(nonce);
        }
        catch (Exception error)
        {
            return new RelayConnectionTestResult(
                true,
                false,
                roomCount,
                $"TCP 正常，但 UDP 转发端口不可达：{DescribeConnectionError(error, host, port)}");
        }

        return udpReachable
            ? new RelayConnectionTestResult(
                true,
                true,
                roomCount,
                $"连接成功：TCP/UDP 均可达，当前有 {roomCount} 个可加入房间。")
            : new RelayConnectionTestResult(
                true,
                false,
                roomCount,
                "TCP 正常，但 UDP 探针返回无效；请确认 TCP 与 UDP 使用同一端口且未被代理拦截。");
    }

    public static RelayRoomInfo ParseRoom(JsonElement item)
    {
        List<RelayPlayerInfo> players = new();
        if (item.TryGetProperty("players", out JsonElement playersElement) &&
            playersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement player in playersElement.EnumerateArray())
            {
                string netIdText = ReadString(player, "netId");
                if (ulong.TryParse(netIdText, out ulong netId))
                {
                    players.Add(new RelayPlayerInfo(netId, ReadString(player, "name")));
                }
            }
        }

        List<RelaySavedSlot> savedSlots = new();
        if (item.TryGetProperty("savedSlots", out JsonElement slotsElement) &&
            slotsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement slot in slotsElement.EnumerateArray())
            {
                if (ulong.TryParse(ReadString(slot, "netId"), out ulong netId))
                {
                    ulong.TryParse(ReadString(slot, "steamId"), out ulong steamId);
                    ulong.TryParse(ReadString(slot, "deviceId"), out ulong deviceId);
                    savedSlots.Add(new RelaySavedSlot(
                        netId,
                        ReadString(slot, "name"),
                        ReadString(slot, "character"),
                        ReadBool(slot, "isHost"),
                        steamId,
                        deviceId));
                }
            }
        }

        return new RelayRoomInfo(
            ReadString(item, "roomId"),
            ReadString(item, "roomName"),
            ReadString(item, "hostName"),
            ReadInt(item, "playerCount", 1),
            ReadInt(item, "maxPlayers", 4),
            ReadBool(item, "joinable"),
            players,
            savedSlots,
            ReadString(item, "roomCode"),
            ReadBool(item, "started"),
            ReadBool(item, "reconnectable"),
            ReadBool(item, "paused"));
    }

    public static string DescribeConnectionError(Exception error, string host, int port)
    {
        Exception current = error;
        while (current is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
        {
            current = aggregate.InnerExceptions[0];
        }
        if (current is OperationCanceledException or TimeoutException)
        {
            return $"{host}:{port} 连接超时。检查公网 IP、端口和安全组。";
        }
        if (current is SocketException socket)
        {
            return socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused =>
                    $"{host}:{port} 拒绝连接。服务器程序未运行、监听端口不同，或 TCP 端口被防火墙拦截。",
                SocketError.HostNotFound or SocketError.NoData =>
                    $"无法解析服务器地址 {host}。请核对 IP/域名。",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                    $"{host}:{port} 网络不可达。请检查服务器公网路由和云安全组。",
                SocketError.TimedOut =>
                    $"{host}:{port} 连接超时。检查 UDP/TCP 端口和安全组。",
                _ => $"{host}:{port} 连接失败：{socket.SocketErrorCode}（{socket.Message}）"
            };
        }
        if (current is IOException)
        {
            return current.Message;
        }
        return $"{current.GetType().Name}: {current.Message}";
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public static UdpClient ConnectUdp(string host, int port, EndPoint? tcpRemote = null)
    {
        IPAddress address = ResolveUdpAddress(host, tcpRemote);
        UdpClient udp = new(address.AddressFamily);
        try
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                udp.Client.DualMode = true;
            }

            udp.Connect(new IPEndPoint(address, port));
            return udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }

    public static IPAddress ResolveUdpAddress(string host, EndPoint? tcpRemote = null)
    {
        if (tcpRemote is IPEndPoint remote)
        {
            return NormalizeAddress(remote.Address);
        }

        if (IPAddress.TryParse(host, out IPAddress? parsed))
        {
            return NormalizeAddress(parsed);
        }

        IPAddress[] addresses = Dns.GetHostAddresses(host);
        IPAddress? ipv4 = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork);
        if (ipv4 != null)
        {
            return ipv4;
        }

        IPAddress? ipv6 = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetworkV6);
        if (ipv6 != null)
        {
            return NormalizeAddress(ipv6);
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }

    public static async Task<TcpClient> ConnectTcpAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        TcpClient tcp = new()
        {
            NoDelay = true
        };
        try
        {
            await tcp.ConnectAsync(host, port, cancellationToken);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static StreamReader NewReader(TcpClient tcp) =>
        new(
            tcp.GetStream(),
            new UTF8Encoding(false),
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);

    public static StreamWriter NewWriter(TcpClient tcp) =>
        new(
            tcp.GetStream(),
            new UTF8Encoding(false),
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

    public static async Task SendRequestAsync(
        TcpClient tcp,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        StreamWriter writer = NewWriter(tcp);
        await writer.WriteLineAsync(
            request.ToJsonString(JsonOptions).AsMemory(),
            cancellationToken);
    }

    public static void EnsureOk(JsonElement root)
    {
        if (!root.TryGetProperty("ok", out JsonElement ok) ||
            ok.ValueKind != JsonValueKind.True)
        {
            string message = root.TryGetProperty("error", out JsonElement error) &&
                             error.ValueKind == JsonValueKind.String
                ? error.GetString() ?? "服务器拒绝请求"
                : "服务器拒绝请求";
            throw new IOException(message);
        }
    }

    public static string ReadString(JsonElement value, string property)
    {
        return value.TryGetProperty(property, out JsonElement item) &&
               item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? string.Empty
            : string.Empty;
    }

    public static int ReadInt(JsonElement value, string property, int fallback)
    {
        return value.TryGetProperty(property, out JsonElement item) &&
               item.ValueKind == JsonValueKind.Number &&
               item.TryGetInt32(out int number)
            ? number
            : fallback;
    }

    public static bool ReadBool(JsonElement value, string property)
    {
        return value.TryGetProperty(property, out JsonElement item) &&
               item.ValueKind == JsonValueKind.True;
    }
}

