using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal sealed class RelayLink : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly ConcurrentQueue<GameFrame> _incoming = new();
    private readonly ConcurrentQueue<JsonElement> _events = new();
    private readonly SemaphoreSlim _tcpSendLock = new(1, 1);
    private readonly ReliableUdpEngine _reliable = new();
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _tcpTask;
    private Task? _udpTask;
    private Task? _tickTask;
    private byte[] _sessionToken = Array.Empty<byte>();
    private uint _udpGeneration = 1;
    private RelayDataMode _mode = RelayDataMode.Tcp;
    private uint _sequence;
    private DateTime _lastUdpReceiveUtc = DateTime.UtcNow;
    private readonly TaskCompletionSource<bool> _udpBound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;
    private bool _controlAlive;

    public RelayLink(string host, int port)
    {
        _host = host;
        _port = port;
    }

    public RelayDataMode Mode => _mode;
    public byte[] SessionToken => _sessionToken;
    public string RoomId { get; private set; } = string.Empty;
    public string RoomCode { get; private set; } = string.Empty;
    public string HostToken { get; private set; } = string.Empty;
    public string ClientToken { get; private set; } = string.Empty;
    public string ReclaimToken { get; private set; } = string.Empty;
    public ulong LocalNetId { get; private set; }
    public bool IsControlAlive => _disposed == 0 && _controlAlive;

    public async Task<JsonElement> ConnectAndRequestAsync(JsonObject request, CancellationToken cancellationToken)
    {
        try
        {
            _tcp = await RelayApi.ConnectTcpAsync(_host, _port, cancellationToken).ConfigureAwait(false);
            _stream = _tcp.GetStream();
            await SendJsonAsync(request, cancellationToken).ConfigureAwait(false);
            string? line = await ReadJsonLineAsync(_stream, cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                throw new IOException("服务器没有返回握手结果.");
            }

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement.Clone();
            if (!root.TryGetProperty("ok", out JsonElement ok) || !ok.GetBoolean())
            {
                string error = root.TryGetProperty("error", out JsonElement errorElement)
                    ? errorElement.GetString() ?? "服务器拒绝了请求."
                    : "服务器拒绝了请求.";
                throw new IOException(error);
            }

            RoomId = RelayApi.ReadString(root, "roomId");
            RoomCode = RelayApi.ReadString(root, "roomCode");
            HostToken = RelayApi.ReadString(root, "hostToken");
            ClientToken = RelayApi.ReadString(root, "clientToken");
            ReclaimToken = RelayApi.ReadString(root, "reclaimToken");
            string session = RelayApi.ReadString(root, "sessionToken");
            if (string.IsNullOrWhiteSpace(session))
            {
                session = string.IsNullOrWhiteSpace(ClientToken) ? HostToken : ClientToken;
            }

            if (!RelayWire.TryParseToken(session, RelayWire.TokenBytes, out _sessionToken) &&
                RelayWire.TryParseToken(HostToken, RelayWire.HostTokenBytes, out byte[] hostToken))
            {
                _sessionToken = hostToken[..RelayWire.TokenBytes];
            }

            if (root.TryGetProperty("udpGeneration", out JsonElement generationElement) &&
                generationElement.TryGetUInt32(out uint generation) &&
                generation > 0)
            {
                _udpGeneration = generation;
            }

            if (ulong.TryParse(RelayApi.ReadString(root, "netId"), out ulong netId))
            {
                LocalNetId = netId;
            }
            else if (root.TryGetProperty("clientId", out JsonElement clientId) && clientId.TryGetUInt64(out ulong parsed))
            {
                LocalNetId = parsed;
            }
            else
            {
                LocalNetId = 1;
            }

            _cts = new CancellationTokenSource();
            try
            {
                _udp = RelayApi.ConnectUdp(_host, _port, _tcp.Client.RemoteEndPoint);
                _mode = await ProbeUdpAsync(cancellationToken).ConfigureAwait(false) ? RelayDataMode.Udp : RelayDataMode.Tcp;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"UDP 通道建立失败, 继续使用 TCP: {error.Message}");
                try
                {
                    _udp?.Dispose();
                }
                catch
                {
                }

                _udp = null;
                _mode = RelayDataMode.Tcp;
            }

            _controlAlive = true;
            _tcpTask = Task.Run(() => TcpLoopAsync(_cts.Token));
            _udpTask = Task.Run(() => UdpLoopAsync(_cts.Token));
            if (_mode == RelayDataMode.Udp)
            {
                await SendJsonAsync(new JsonObject
                {
                    ["action"] = "switch_transport",
                    ["mode"] = "udp"
                }, _cts.Token).ConfigureAwait(false);
                await RegisterUdpAsync(_cts.Token).ConfigureAwait(false);
                await WaitUdpBoundAsync(_cts.Token).ConfigureAwait(false);
            }

            _lastUdpReceiveUtc = DateTime.UtcNow;
            _tickTask = Task.Run(() => TickLoopAsync(_cts.Token));

            RelayLog.Info($"中继链路已建立, 数据通道 {(_mode == RelayDataMode.Udp ? "UDP" : "TCP")}.");
            return root;
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public bool TryDequeueFrame(out GameFrame frame) => _incoming.TryDequeue(out frame);

    public bool TryDequeueEvent(out JsonElement payload) => _events.TryDequeue(out payload);

    public async Task SendFrameAsync(ulong fromPeerId, ulong toPeerId, byte[] bytes, int length, NetTransferModeKind mode, int channel)
    {
        if (Volatile.Read(ref _disposed) != 0 || _sessionToken.Length != RelayWire.TokenBytes)
        {
            return;
        }

        byte[] payload = bytes.AsSpan(0, length).ToArray();
        uint seq = Interlocked.Increment(ref _sequence);
        GameFrame frame = new(
            _sessionToken,
            fromPeerId,
            toPeerId,
            (byte)channel,
            (byte)mode,
            seq,
            payload);
        byte[] encoded = GameFrameWire.Encode(frame);
        bool reliable = mode != NetTransferModeKind.Unreliable;
        UdpClient? udp = _udp;
        if (_mode == RelayDataMode.Udp && udp != null && encoded.Length <= RelayConstants.MaxUdpFrameBytes)
        {
            try
            {
                byte[] hop = reliable ? _reliable.WrapReliable(encoded) : _reliable.WrapUnreliable(encoded);
                await udp.SendAsync(WrapHop(hop)).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (reliable)
            {
            }
            catch
            {
                return;
            }
        }

        await SendBinaryAsync(encoded).ConfigureAwait(false);
    }

    public async Task SendJsonAsync(JsonObject request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        NetworkStream? stream = _stream;
        if (stream == null)
        {
            throw new IOException("控制连接尚未建立.");
        }

        byte[] bytes = Encoding.UTF8.GetBytes(request.ToJsonString(RelayApi.JsonOptions) + "\n");
        await _tcpSendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _tcpSendLock.Release();
        }
    }

    public async Task CloseGracefullyAsync(JsonObject? finalControl)
    {
        if (finalControl != null && Volatile.Read(ref _disposed) == 0 && _stream != null)
        {
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromMilliseconds(400));
                await SendJsonAsync(finalControl, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _controlAlive = false;
        try
        {
            _cts?.Cancel();
        }
        catch
        {
        }

        try
        {
            _udp?.Dispose();
        }
        catch
        {
        }

        try
        {
            _tcp?.Dispose();
        }
        catch
        {
        }

        await Task.CompletedTask;
    }

    private async Task<bool> ProbeUdpAsync(CancellationToken cancellationToken)
    {
        if (_udp == null)
        {
            return false;
        }

        for (int attempt = 0; attempt < RelayConstants.UdpProbeAttempts; attempt++)
        {
            try
            {
                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(RelayConstants.UdpProbeTimeoutMilliseconds / RelayConstants.UdpProbeAttempts);
                byte[] nonce = RelayWire.NewToken(8);
                await _udp.SendAsync(RelayWire.Probe(RelayPacketType.ClientProbe, nonce), timeout.Token);
                UdpReceiveResult result = await _udp.ReceiveAsync(timeout.Token);
                if (RelayWire.TryParse(result.Buffer, out RelayPacket packet) &&
                    packet.Type == RelayPacketType.ServerProbe &&
                    packet.Payload.SequenceEqual(nonce))
                {
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    private async Task RegisterUdpAsync(CancellationToken cancellationToken)
    {
        if (_udp == null)
        {
            return;
        }

        if (RelayWire.TryParseToken(RoomId, RelayWire.TokenBytes, out byte[] roomToken) &&
            RelayWire.TryParseToken(HostToken, RelayWire.HostTokenBytes, out byte[] hostToken))
        {
            await _udp.SendAsync(RelayWire.HostRegister(roomToken, hostToken), cancellationToken);
            await _udp.SendAsync(RelayWire.HostHeartbeat(roomToken, hostToken), cancellationToken);
            return;
        }

        if (_sessionToken.Length == RelayWire.TokenBytes)
        {
            await _udp.SendAsync(RelayWire.ClientHeartbeat(_sessionToken), cancellationToken);
        }
    }

    private async Task WaitUdpBoundAsync(CancellationToken cancellationToken)
    {
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RelayConstants.UdpProbeTimeoutMilliseconds);
            await _udpBound.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            RelayLog.Warn("UDP 注册确认超时, 继续使用当前通道.");
        }
    }

    private async Task TcpLoopAsync(CancellationToken cancellationToken)
    {
        if (_stream == null)
        {
            return;
        }

        byte[] prefix = new byte[1];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await _stream.ReadAsync(prefix, cancellationToken);
                if (read == 0)
                {
                    RelayLog.Warn("中继 TCP 接收结束: 对端关闭连接.");
                    break;
                }

                if (prefix[0] is (byte)'\r' or (byte)'\n' or (byte)' ' or (byte)'\t')
                {
                    continue;
                }

                if (prefix[0] == (byte)'{')
                {
                    string? line = await ReadJsonLineAsync(_stream, cancellationToken, prefix[0]).ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    using JsonDocument document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("event", out _))
                    {
                        _events.Enqueue(document.RootElement.Clone());
                    }

                    continue;
                }

                byte[] lengthBytes = new byte[4];
                lengthBytes[0] = prefix[0];
                if (!await ReadExactAsync(_stream, lengthBytes.AsMemory(1, 3), cancellationToken))
                {
                    break;
                }

                int length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);
                if (length is <= 0 or > RelayConstants.MaxTcpBinaryBytes)
                {
                    RelayLog.Warn($"中继 TCP 接收结束: 非法帧长度 {length}.");
                    break;
                }

                byte[] payload = new byte[length];
                if (!await ReadExactAsync(_stream, payload, cancellationToken))
                {
                    break;
                }

                HandleIncoming(payload);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            RelayLog.Warn($"中继 TCP 接收结束: {error.Message}");
        }
        finally
        {
            _controlAlive = false;
        }
    }

    public void DebugDropUdp()
    {
        try
        {
            _udp?.Dispose();
        }
        catch
        {
        }

        _udp = null;
        _lastUdpReceiveUtc = DateTime.UtcNow.AddMilliseconds(-RelayConstants.UdpFallbackSilenceMilliseconds - 1);
        RelayLog.Warn("调试: 已切断 UDP, 等待回落 TCP.");
    }

    public async Task EnsureTcpFallbackAsync()
    {
        if (_mode == RelayDataMode.Tcp)
        {
            return;
        }

        CancellationToken token = _cts?.Token ?? CancellationToken.None;
        await FallbackToTcpAsync(token).ConfigureAwait(false);
    }

    public void DebugAbort()
    {
        RelayLog.Warn("调试: 强制中断中继链路.");
        _controlAlive = false;
        try
        {
            _cts?.Cancel();
        }
        catch
        {
        }

        try
        {
            _udp?.Dispose();
        }
        catch
        {
        }

        try
        {
            _tcp?.Dispose();
        }
        catch
        {
        }
    }

    private async Task UdpLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _disposed == 0)
            {
                UdpClient? udp = _udp;
                if (udp == null)
                {
                    break;
                }

                try
                {
                    UdpReceiveResult result = await udp.ReceiveAsync(cancellationToken);
                    _lastUdpReceiveUtc = DateTime.UtcNow;
                    HandleIncoming(result.Buffer);
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested && _disposed == 0)
                {
                    await Task.Delay(50, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception error)
        {
            RelayLog.Warn($"中继 UDP 接收结束: {error.Message}");
        }
    }

    private async Task TickLoopAsync(CancellationToken cancellationToken)
    {
        int tick = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested && _disposed == 0)
            {
                await Task.Delay(RelayConstants.ReliableRetryMilliseconds, cancellationToken);
                tick++;
                try
                {
                    if (_mode == RelayDataMode.Udp)
                    {
                        UdpClient? udp = _udp;
                        if (udp != null)
                        {
                            try
                            {
                                foreach (byte[] datagram in _reliable.CollectRetransmits(DateTime.UtcNow))
                                {
                                    await udp.SendAsync(WrapHop(datagram));
                                }
                            }
                            catch
                            {
                            }
                        }

                        if (udp == null ||
                            (DateTime.UtcNow - _lastUdpReceiveUtc).TotalMilliseconds >
                            RelayConstants.UdpFallbackSilenceMilliseconds)
                        {
                            await FallbackToTcpAsync(cancellationToken);
                        }
                        else if (tick % 3 == 0 && _sessionToken.Length == RelayWire.TokenBytes)
                        {
                            try
                            {
                                if (!string.IsNullOrWhiteSpace(HostToken) &&
                                    RelayWire.TryParseToken(RoomId, RelayWire.TokenBytes, out byte[] roomToken) &&
                                    RelayWire.TryParseToken(HostToken, RelayWire.HostTokenBytes, out byte[] hostToken))
                                {
                                    await udp.SendAsync(RelayWire.HostHeartbeat(roomToken, hostToken), cancellationToken);
                                }
                                else
                                {
                                    await udp.SendAsync(RelayWire.ClientHeartbeat(_sessionToken), cancellationToken);
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                    else if (tick % 3 == 0 && _controlAlive)
                    {
                        await SendJsonAsync(new JsonObject { ["action"] = "ping" }, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            RelayLog.Warn($"中继心跳循环结束: {error.Message}");
        }
    }

    private async Task FallbackToTcpAsync(CancellationToken cancellationToken)
    {
        if (_mode == RelayDataMode.Tcp)
        {
            return;
        }

        RelayLog.Warn("UDP 中继中断, 正在回落到 TCP.");
        _mode = RelayDataMode.Tcp;
        try
        {
            await SendJsonAsync(new JsonObject
            {
                ["action"] = "switch_transport",
                ["mode"] = "tcp"
            }, cancellationToken);
            foreach (byte[] payload in _reliable.DrainUnackedPayloads())
            {
                await SendBinaryAsync(payload);
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"TCP 回落失败: {error.Message}");
        }
    }

    private void HandleIncoming(byte[] packet)
    {
        if (packet.Length >= RelayWire.HeaderBytes + 1 &&
            RelayWire.HasMagic(packet) &&
            packet[RelayWire.HeaderBytes] == (byte)RelayPacketType.ReliableHop)
        {
            if (!RelayWire.TryReadReliableHop(
                    packet.AsSpan(RelayWire.HeaderBytes + 1),
                    out byte[] hopToken,
                    out uint hopGeneration,
                    out byte[] hopBody))
            {
                return;
            }

            if (hopToken.Length == RelayWire.TokenBytes &&
                _sessionToken.Length == RelayWire.TokenBytes &&
                !hopToken.AsSpan().SequenceEqual(_sessionToken))
            {
                return;
            }

            if (hopGeneration != 0 && hopGeneration != _udpGeneration)
            {
                return;
            }

            foreach (byte[] payload in _reliable.Receive(hopBody))
            {
                HandleIncoming(payload);
            }

            byte[]? ack = _reliable.BuildAck();
            UdpClient? udp = _udp;
            if (ack != null && udp != null && _mode == RelayDataMode.Udp)
            {
                try
                {
                    _ = udp.SendAsync(WrapHop(ack));
                }
                catch
                {
                }
            }

            return;
        }

        if (packet.Length >= 13 && packet[0] is 1 or 2 or 3 && !RelayWire.HasMagic(packet))
        {
            foreach (byte[] payload in _reliable.Receive(packet))
            {
                HandleIncoming(payload);
            }

            return;
        }

        if (RelayWire.TryParse(packet, out RelayPacket parsed) &&
            parsed.Type is RelayPacketType.ServerClientHeartbeat or RelayPacketType.HostHeartbeat)
        {
            _udpBound.TrySetResult(true);
            return;
        }

        if (GameFrameWire.TryDecode(packet, out GameFrame frame))
        {
            _incoming.Enqueue(frame);
        }
    }

    private async Task SendBinaryAsync(byte[] payload)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        NetworkStream? stream = _stream;
        if (stream == null)
        {
            return;
        }

        byte[] framed = GameFrameWire.LengthPrefix(payload);
        try
        {
            await _tcpSendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                await stream.WriteAsync(framed).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _tcpSendLock.Release();
            }
        }
        catch
        {
        }
    }

    private byte[] WrapHop(byte[] hop) =>
        RelayWire.ReliableHop(_sessionToken, _udpGeneration, hop);

    private static async Task<string?> ReadJsonLineAsync(
        NetworkStream stream,
        CancellationToken cancellationToken,
        byte? first = null)
    {
        using MemoryStream buffer = new();
        if (first.HasValue)
        {
            buffer.WriteByte(first.Value);
        }

        byte[] one = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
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
                if (buffer.Length >= RelayConstants.MaxControlJsonBytes)
                {
                    return null;
                }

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
}

internal enum NetTransferModeKind : byte
{
    None = 0,
    Unreliable = 1,
    Reliable = 2
}
