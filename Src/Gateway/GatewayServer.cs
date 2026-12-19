using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace StS2Relay.Gateway;

internal sealed class GatewayServer : IAsyncDisposable
{
    private readonly GatewayOptions _options;
    private readonly ImpairmentEngine _engine;
    private readonly ConcurrentDictionary<TcpSession, byte> _tcpSessions = new();
    private readonly ConcurrentDictionary<string, UdpSession> _udpSessions = new(StringComparer.Ordinal);
    private readonly TcpListener _tcp;
    private readonly UdpClient _udp;
    private readonly SemaphoreSlim _udpSendLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private DateTime _dropUdpUntilUtc = DateTime.MinValue;
    private DateTime _lastUdpSweepUtc = DateTime.MinValue;

    public GatewayServer(GatewayOptions options, ImpairmentEngine engine)
    {
        _options = options;
        _engine = engine;
        _tcp = new TcpListener(options.ListenAddress, options.ListenPort);
        _tcp.Server.NoDelay = true;
        if (options.ListenAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            _tcp.Server.DualMode = true;
        }

        _udp = new UdpClient(new IPEndPoint(options.ListenAddress, options.ListenPort));
    }

    public void RequestStop()
    {
        try
        {
            _cts?.Cancel();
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

    public int TcpSessionCount => _tcpSessions.Count;
    public int UdpSessionCount => _udpSessions.Count;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _tcp.Start();
        Task tcpTask = AcceptTcpLoopAsync(_cts.Token);
        Task udpTask = UdpLoopAsync(_cts.Token);
        try
        {
            await Task.Delay(Timeout.Infinite, _cts.Token).ConfigureAwait(false);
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

            await DropAllAsync().ConfigureAwait(false);
            await BestEffortAsync(tcpTask).ConfigureAwait(false);
            await BestEffortAsync(udpTask).ConfigureAwait(false);
        }
    }

    public async Task DropAllAsync()
    {
        _dropUdpUntilUtc = DateTime.UtcNow.AddMilliseconds(400);
        foreach (TcpSession session in _tcpSessions.Keys.ToList())
        {
            if (_tcpSessions.TryRemove(session, out _))
            {
                session.Dispose();
            }
        }

        foreach (string key in _udpSessions.Keys.ToList())
        {
            if (_udpSessions.TryRemove(key, out UdpSession? session))
            {
                session.Dispose();
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        RequestStop();
        await DropAllAsync().ConfigureAwait(false);
    }

    private async Task AcceptTcpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await _tcp.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                if (_engine.IsDisconnected)
                {
                    client.Dispose();
                    continue;
                }

                TcpSession session = new(client, _options, _engine);
                _tcpSessions.TryAdd(session, 0);
                _ = session.RunAsync(cancellationToken).ContinueWith(
                    _ =>
                    {
                        _tcpSessions.TryRemove(session, out byte unused);
                        session.Dispose();
                    },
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
                Console.WriteLine($"接受 TCP 失败: {error.Message}");
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task UdpLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult received = await _udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (_engine.IsDisconnected || DateTime.UtcNow < _dropUdpUntilUtc)
                {
                    continue;
                }

                IPEndPoint clientEndPoint = NormalizeEndPoint(received.RemoteEndPoint);
                SweepIdleUdpSessions();
                UdpSession session = _udpSessions.GetOrAdd(
                    clientEndPoint.ToString(),
                    _ => new UdpSession(clientEndPoint, _options, _engine, SendToClientAsync));
                session.Touch();
                _ = session.ForwardToServerAsync(received.Buffer, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
            catch (Exception error)
            {
                Console.WriteLine($"UDP 转发失败: {error.Message}");
            }
        }
    }

    private async Task SendToClientAsync(byte[] payload, IPEndPoint client, CancellationToken cancellationToken)
    {
        try
        {
            await _udpSendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _udp.SendAsync(payload, client, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _udpSendLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private void SweepIdleUdpSessions()
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _lastUdpSweepUtc).TotalSeconds < 5)
        {
            return;
        }

        _lastUdpSweepUtc = now;
        foreach (KeyValuePair<string, UdpSession> pair in _udpSessions)
        {
            if ((now - pair.Value.LastActivityUtc).TotalSeconds < 20)
            {
                continue;
            }

            if (_udpSessions.TryRemove(pair.Key, out UdpSession? stale))
            {
                stale.Dispose();
            }
        }
    }

    private static IPEndPoint NormalizeEndPoint(IPEndPoint endPoint) =>
        endPoint.Address.IsIPv4MappedToIPv6
            ? new IPEndPoint(endPoint.Address.MapToIPv4(), endPoint.Port)
            : endPoint;

    private static IPEndPoint ResolveUpstream(GatewayOptions options)
    {
        if (IPAddress.TryParse(options.UpstreamHost, out IPAddress? parsed))
        {
            IPAddress address = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
            return new IPEndPoint(address, options.UpstreamPort);
        }

        IPAddress[] addresses = Dns.GetHostAddresses(options.UpstreamHost);
        IPAddress? ipv4 = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork);
        if (ipv4 != null)
        {
            return new IPEndPoint(ipv4, options.UpstreamPort);
        }

        IPAddress? ipv6 = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetworkV6);
        if (ipv6 != null)
        {
            IPAddress address = ipv6.IsIPv4MappedToIPv6 ? ipv6.MapToIPv4() : ipv6;
            return new IPEndPoint(address, options.UpstreamPort);
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }

    private static async Task BestEffortAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private sealed class TcpSession : IDisposable
    {
        private readonly TcpClient _client;
        private readonly GatewayOptions _options;
        private readonly ImpairmentEngine _engine;
        private readonly object _sync = new();
        private TcpClient? _upstream;
        private volatile bool _disposed;

        public TcpSession(TcpClient client, GatewayOptions options, ImpairmentEngine engine)
        {
            _client = client;
            _client.NoDelay = true;
            _options = options;
            _engine = engine;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using TcpClient upstream = new() { NoDelay = true };
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _upstream = upstream;
            }

            await upstream.ConnectAsync(_options.UpstreamHost, _options.UpstreamPort, cancellationToken)
                .ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            NetworkStream clientStream = _client.GetStream();
            NetworkStream upstreamStream = upstream.GetStream();
            Task clientToServer = PumpAsync(clientStream, upstreamStream, cancellationToken);
            Task serverToClient = PumpAsync(upstreamStream, clientStream, cancellationToken);
            await Task.WhenAny(clientToServer, serverToClient).ConfigureAwait(false);
        }

        public void Dispose()
        {
            TcpClient? upstream;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                upstream = _upstream;
                _upstream = null;
            }

            try
            {
                _client.Dispose();
            }
            catch
            {
            }

            try
            {
                upstream?.Dispose();
            }
            catch
            {
            }
        }

        private async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[8192];
            while (!cancellationToken.IsCancellationRequested && !_disposed)
            {
                int read = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (_engine.IsDisconnected)
                {
                    break;
                }

                TimeSpan delay = _engine.NextTcpDelay();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                await _engine.WaitRateAsync(read, cancellationToken).ConfigureAwait(false);
                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class UdpSession : IDisposable
    {
        private readonly IPEndPoint _client;
        private readonly GatewayOptions _options;
        private readonly ImpairmentEngine _engine;
        private readonly Func<byte[], IPEndPoint, CancellationToken, Task> _sendToClient;
        private readonly UdpClient _upstream;
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;
        public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

        public void Touch() => LastActivityUtc = DateTime.UtcNow;

        public UdpSession(
            IPEndPoint client,
            GatewayOptions options,
            ImpairmentEngine engine,
            Func<byte[], IPEndPoint, CancellationToken, Task> sendToClient)
        {
            _client = client;
            _options = options;
            _engine = engine;
            _sendToClient = sendToClient;
            IPEndPoint upstream = ResolveUpstream(options);
            IPAddress bindAddress = upstream.AddressFamily == AddressFamily.InterNetworkV6
                ? IPAddress.IPv6Any
                : IPAddress.Any;
            _upstream = new UdpClient(new IPEndPoint(bindAddress, 0));
            if (bindAddress.AddressFamily == AddressFamily.InterNetworkV6)
            {
                _upstream.Client.DualMode = true;
            }

            _upstream.Connect(upstream);
            _ = ReceiveFromServerAsync(_cts.Token);
        }

        public async Task ForwardToServerAsync(byte[] payload, CancellationToken cancellationToken)
        {
            try
            {
                TimeSpan delay = _engine.NextDelay(allowReorder: true);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                if (_engine.ShouldDropUdp() || _disposed)
                {
                    return;
                }

                await _engine.WaitRateAsync(payload.Length, cancellationToken).ConfigureAwait(false);
                if (_disposed)
                {
                    return;
                }

                await _upstream.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _cts.Cancel();
            }
            catch
            {
            }

            try
            {
                _upstream.Dispose();
            }
            catch
            {
            }
        }

        private async Task ReceiveFromServerAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && !_disposed)
            {
                try
                {
                    UdpReceiveResult received = await _upstream.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                    if (_engine.IsDisconnected)
                    {
                        continue;
                    }

                    Touch();
                    byte[] payload = received.Buffer;
                    _ = DeliverToClientAsync(payload, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (cancellationToken.IsCancellationRequested || _disposed)
                    {
                        break;
                    }
                }
                catch (Exception error)
                {
                    if (cancellationToken.IsCancellationRequested || _disposed)
                    {
                        break;
                    }

                    Console.WriteLine($"UDP 上游接收失败: {error.Message}");
                }
            }
        }

        private async Task DeliverToClientAsync(byte[] payload, CancellationToken cancellationToken)
        {
            try
            {
                TimeSpan delay = _engine.NextDelay(allowReorder: true);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                if (_engine.ShouldDropUdp() || _disposed)
                {
                    return;
                }

                await _engine.WaitRateAsync(payload.Length, cancellationToken).ConfigureAwait(false);
                await _sendToClient(payload, _client, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
