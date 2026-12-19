using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StS2Relay.Common;

int port = 39117;
string serverExe = args.Length > 0
    ? args[0]
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Publish", "server", "windows-x64", "StS2Relay.Server.exe"));
if (!File.Exists(serverExe))
{
    Console.Error.WriteLine("找不到服务器: " + serverExe);
    return 1;
}

string config = Path.Combine(Path.GetTempPath(), "sts2relay-smoke-config.json");
File.WriteAllText(config, """{"ListenPort":39117,"BindAddress":"127.0.0.1","GraceSeconds":8,"DegradedAfterMilliseconds":1500,"MaxRooms":16}""");
Process server = Process.Start(new ProcessStartInfo
{
    FileName = serverExe,
    Arguments = $"--port {port} --config \"{config}\"",
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true
}) ?? throw new InvalidOperationException("无法启动服务器.");
_ = Task.Run(() => server.StandardOutput.ReadToEnd());
_ = Task.Run(() => server.StandardError.ReadToEnd());

try
{
    await WaitUntilListening(port);
    JsonObject created = await Request(port, new JsonObject
    {
        ["action"] = "create_room",
        ["protocol"] = RelayConstants.ProtocolVersion,
        ["roomName"] = "smoke",
        ["nickname"] = "Host",
        ["netId"] = "1",
        ["maxPlayers"] = 4,
        ["isPublic"] = true
    });
    string roomId = created["roomId"]!.ToString();
    string hostToken = created["hostToken"]!.ToString();
    string session = created["sessionToken"]!.ToString();
    Assert(created["ok"]!.GetValue<bool>(), "create_room");
    Assert(!string.IsNullOrWhiteSpace(created["roomCode"]?.ToString()), "roomCode");

    JsonObject listed = await Request(port, new JsonObject { ["action"] = "list_rooms", ["protocol"] = RelayConstants.ProtocolVersion });
    Assert(listed["rooms"] is JsonArray { Count: > 0 }, "list_rooms");

    using SmokePeer host = await SmokePeer.ConnectAsync(port, created, host: true);
    JsonObject joinedA = await Request(port, new JsonObject
    {
        ["action"] = "join_room",
        ["protocol"] = RelayConstants.ProtocolVersion,
        ["roomId"] = roomId,
        ["nickname"] = "A",
        ["netId"] = "22"
    });
    JsonObject joinedB = await Request(port, new JsonObject
    {
        ["action"] = "join_room",
        ["protocol"] = RelayConstants.ProtocolVersion,
        ["roomId"] = roomId,
        ["nickname"] = "B",
        ["netId"] = "33"
    });
    using SmokePeer clientA = await SmokePeer.ConnectAsync(port, joinedA, host: false, forceTcp: false);
    using SmokePeer clientB = await SmokePeer.ConnectAsync(port, joinedB, host: false, forceTcp: true);
    Assert(host.Mode == RelayDataMode.Udp || host.Mode == RelayDataMode.Tcp, "host mode");
    Assert(clientB.Mode == RelayDataMode.Tcp, "client B forced TCP");

    await host.SendFrameAsync(1, GameFrame.BroadcastPeerId, [1, 2, 3, 4], reliable: true);
    byte[] payloadA = await clientA.ReceivePayloadAsync();
    byte[] payloadB = await clientB.ReceivePayloadAsync();
    Assert(payloadA.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "multicast A");
    Assert(payloadB.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "multicast B");

    clientA.DropUdp();
    await Task.Delay(1800);
    await clientA.FallbackToTcpAsync();
    await host.SendFrameAsync(1, 22, [9, 9], reliable: true);
    byte[] afterFallback = await clientA.ReceivePayloadAsync();
    Assert(afterFallback.SequenceEqual(new byte[] { 9, 9 }), "udp fallback");

    await Request(port, new JsonObject
    {
        ["action"] = "set_started",
        ["hostToken"] = hostToken,
        ["started"] = true
    });
    JsonObject rejoined = await Request(port, new JsonObject
    {
        ["action"] = "join_room",
        ["protocol"] = RelayConstants.ProtocolVersion,
        ["roomId"] = roomId,
        ["nickname"] = "A",
        ["netId"] = "22"
    });
    Assert(rejoined["ok"]!.GetValue<bool>(), "started rejoin");

    await Request(port, new JsonObject
    {
        ["action"] = "close_room",
        ["hostToken"] = hostToken,
        ["roomId"] = roomId
    });
    Console.WriteLine("SMOKE OK");
    _ = session;
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine("SMOKE FAIL: " + error);
    return 2;
}
finally
{
    try
    {
        server.Kill(entireProcessTree: true);
    }
    catch
    {
    }
}

static void Assert(bool condition, string name)
{
    if (!condition)
    {
        throw new InvalidOperationException("断言失败: " + name);
    }

    Console.WriteLine("OK  " + name);
}

static async Task WaitUntilListening(int port)
{
    for (int i = 0; i < 40; i++)
    {
        try
        {
            using TcpClient probe = new();
            await probe.ConnectAsync(IPAddress.Loopback, port);
            return;
        }
        catch
        {
            await Task.Delay(150);
        }
    }

    throw new TimeoutException("服务器未在时限内监听.");
}

static async Task<JsonObject> Request(int port, JsonObject body)
{
    using TcpClient tcp = new();
    await tcp.ConnectAsync(IPAddress.Loopback, port);
    await using NetworkStream stream = tcp.GetStream();
    byte[] bytes = Encoding.UTF8.GetBytes(body.ToJsonString() + "\n");
    await stream.WriteAsync(bytes);
    using StreamReader reader = new(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
    using CancellationTokenSource timeout = new(4000);
    string? line = await reader.ReadLineAsync(timeout.Token);
    return JsonNode.Parse(line ?? "{}") as JsonObject ?? new JsonObject();
}

internal sealed class SmokePeer : IDisposable
{
    private readonly int _port;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private UdpClient? _udp;
    private readonly ReliableUdpEngine _reliable = new();
    private readonly byte[] _session;
    private readonly uint _generation;
    public RelayDataMode Mode { get; private set; }
    public ulong NetId { get; }

    private SmokePeer(int port, TcpClient tcp, byte[] session, uint generation, ulong netId)
    {
        _port = port;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _session = session;
        _generation = generation == 0 ? 1u : generation;
        NetId = netId;
        Mode = RelayDataMode.Tcp;
    }

    public static async Task<SmokePeer> ConnectAsync(int port, JsonObject handshake, bool host, bool forceTcp = false)
    {
        TcpClient tcp = new();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = tcp.GetStream();
        JsonObject request = host
            ? new JsonObject { ["action"] = "resume_host", ["hostToken"] = handshake["hostToken"]!.ToString() }
            : new JsonObject { ["action"] = "resume_client", ["clientToken"] = handshake["clientToken"]!.ToString() };
        byte[] bytes = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n");
        await stream.WriteAsync(bytes);
        using StreamReader reader = new(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
        JsonObject resumed = JsonNode.Parse(await reader.ReadLineAsync() ?? "{}") as JsonObject ?? new JsonObject();

        string tokenText = handshake["sessionToken"]?.ToString() ?? handshake["clientToken"]?.ToString() ?? handshake["hostToken"]!.ToString();
        if (!RelayWire.TryParseToken(tokenText, RelayWire.TokenBytes, out byte[] session) &&
            RelayWire.TryParseToken(handshake["hostToken"]?.ToString(), RelayWire.HostTokenBytes, out byte[] hostToken))
        {
            session = hostToken[..RelayWire.TokenBytes];
        }

        ulong netId = host ? 1UL : ulong.Parse(handshake["netId"]?.ToString() ?? handshake["clientId"]?.ToString() ?? "2");
        uint generation = resumed["udpGeneration"]?.GetValue<uint>() ??
            handshake["udpGeneration"]?.GetValue<uint>() ??
            1u;
        SmokePeer peer = new(port, tcp, session, generation, netId);
        if (!forceTcp)
        {
            peer._udp = new UdpClient();
            peer._udp.Connect(IPAddress.Loopback, port);
            byte[] nonce = RelayWire.NewToken(8);
            await peer._udp.SendAsync(RelayWire.Probe(RelayPacketType.ClientProbe, nonce));
            using CancellationTokenSource timeout = new(800);
            try
            {
                UdpReceiveResult probe = await peer._udp.ReceiveAsync(timeout.Token);
                if (RelayWire.TryParse(probe.Buffer, out RelayPacket packet) && packet.Type == RelayPacketType.ServerProbe)
                {
                    peer.Mode = RelayDataMode.Udp;
                    JsonObject switchMode = new() { ["action"] = "switch_transport", ["mode"] = "udp" };
                    byte[] switchBytes = Encoding.UTF8.GetBytes(switchMode.ToJsonString() + "\n");
                    await stream.WriteAsync(switchBytes);
                    _ = await reader.ReadLineAsync();
                    if (host &&
                        RelayWire.TryParseToken(handshake["roomId"]?.ToString(), RelayWire.TokenBytes, out byte[] roomToken) &&
                        RelayWire.TryParseToken(handshake["hostToken"]?.ToString(), RelayWire.HostTokenBytes, out byte[] parsedHost))
                    {
                        await peer._udp.SendAsync(RelayWire.HostRegister(roomToken, parsedHost));
                    }
                    else
                    {
                        await peer._udp.SendAsync(RelayWire.ClientHeartbeat(session));
                    }
                }
            }
            catch
            {
                peer.Mode = RelayDataMode.Tcp;
            }
        }

        return peer;
    }

    public async Task SendFrameAsync(ulong from, ulong to, byte[] payload, bool reliable)
    {
        GameFrame frame = new(_session, from, to, 0, (byte)(reliable ? 2 : 1), 1, payload);
        byte[] encoded = GameFrameWire.Encode(frame);
        if (Mode == RelayDataMode.Udp && _udp != null)
        {
            byte[] hop = reliable ? _reliable.WrapReliable(encoded) : _reliable.WrapUnreliable(encoded);
            await _udp.SendAsync(RelayWire.ReliableHop(_session, _generation, hop));
            return;
        }

        byte[] framed = GameFrameWire.LengthPrefix(encoded);
        await _stream.WriteAsync(framed);
    }

    public async Task<byte[]> ReceivePayloadAsync()
    {
        using CancellationTokenSource timeout = new(3000);
        if (Mode == RelayDataMode.Udp && _udp != null)
        {
            while (!timeout.IsCancellationRequested)
            {
                UdpReceiveResult result = await _udp.ReceiveAsync(timeout.Token);
                byte[] packet = result.Buffer;
                if (packet.Length >= RelayWire.HeaderBytes + 1 &&
                    RelayWire.HasMagic(packet) &&
                    packet[RelayWire.HeaderBytes] == (byte)RelayPacketType.ReliableHop)
                {
                    if (!RelayWire.TryReadReliableHop(
                            packet.AsSpan(RelayWire.HeaderBytes + 1),
                            out _,
                            out _,
                            out byte[] hopBody))
                    {
                        continue;
                    }

                    foreach (byte[] payload in _reliable.Receive(hopBody))
                    {
                        if (GameFrameWire.TryDecode(payload, out GameFrame frame))
                        {
                            byte[]? ack = _reliable.BuildAck();
                            if (ack != null)
                            {
                                await _udp.SendAsync(RelayWire.ReliableHop(_session, _generation, ack));
                            }

                            return frame.Payload;
                        }
                    }
                }
                else if (GameFrameWire.TryDecode(packet, out GameFrame raw))
                {
                    return raw.Payload;
                }
            }
        }

        while (!timeout.IsCancellationRequested)
        {
            byte[] first = new byte[1];
            await ReadExact(_stream, first, timeout.Token);
            if (first[0] == (byte)'{')
            {
                _ = await ReadJsonLineAsync(_stream, timeout.Token);
                continue;
            }

            byte[] prefix = new byte[4];
            prefix[0] = first[0];
            await ReadExact(_stream, prefix.AsMemory(1, 3), timeout.Token);
            int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
            byte[] body = new byte[length];
            await ReadExact(_stream, body, timeout.Token);
            if (!GameFrameWire.TryDecode(body, out GameFrame decoded))
            {
                throw new InvalidOperationException("无法解析游戏帧.");
            }

            return decoded.Payload;
        }

        throw new TimeoutException("等待 TCP 游戏帧超时.");
    }

    public void DropUdp()
    {
        _udp?.Dispose();
        _udp = null;
    }

    public async Task FallbackToTcpAsync()
    {
        Mode = RelayDataMode.Tcp;
        JsonObject request = new() { ["action"] = "switch_transport", ["mode"] = "tcp" };
        byte[] bytes = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n");
        await _stream.WriteAsync(bytes);
        _ = await ReadJsonLineAsync(_stream, CancellationToken.None);
    }

    public void Dispose()
    {
        _udp?.Dispose();
        _tcp.Dispose();
    }

    private static async Task<string> ReadJsonLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] one = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(one, cancellationToken);
            if (read == 0)
            {
                break;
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

    private static async Task ReadExact(NetworkStream stream, byte[] buffer, CancellationToken cancellationToken) =>
        await ReadExact(stream, buffer.AsMemory(), cancellationToken);

    private static async Task ReadExact(NetworkStream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], cancellationToken);
            if (read == 0)
            {
                throw new IOException("连接已关闭.");
            }

            offset += read;
        }
    }
}
