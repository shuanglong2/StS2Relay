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
            _tcp.Stop();
            _udp.Dispose();
            await DropAllAsync().ConfigureAwait(false);
            await BestEffortAsync(tcpTask).ConfigureAwait(false);
            await BestEffortAsync(udpTask).ConfigureAwait(false);
        }
    }

    public async Task DropAllAsync()
    {
        foreach (TcpSession session in _tcpSessions.Keys)
        {
            session.Dispose();
        }

        foreach (UdpSession session in _udpSessions.Values)
        {
            session.Dispose();
        }

        _tcpSessions.Clear();
        _udpSessions.Clear();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        await DropAllAsync().ConfigureAwait(false);
        _udpSendLock.Dispose();
        _cts?.Dispose();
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
                if (_engine.ShouldDropUdp())
                {
                    continue;
                }

                UdpSession session = _udpSessions.GetOrAdd(
                    received.RemoteEndPoint.ToString(),
                    _ => new UdpSession(received.RemoteEndPoint, _options, _engine, SendToClientAsync));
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
        private TcpClient? _upstream;
        private bool _disposed;

        public TcpSession(TcpClient client, GatewayOptions options, ImpairmentEngine engine)
        {
            _client = client;
            _client.NoDelay = true;
            _options = options;
            _engine = engine;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            _upstream = new TcpClient { NoDelay = true };
            await _upstream.ConnectAsync(_options.UpstreamHost, _options.UpstreamPort, cancellationToken)
                .ConfigureAwait(false);
            NetworkStream clientStream = _client.GetStream();
            NetworkStream upstreamStream = _upstream.GetStream();
            Task clientToServer = PumpAsync(clientStream, upstreamStream, cancellationToken);
            Task serverToClient = PumpAsync(upstreamStream, clientStream, cancellationToken);
            await Task.WhenAny(clientToServer, serverToClient).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _client.Dispose();
            _upstream?.Dispose();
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

                if (_engine.ShouldDropTcpSession())
                {
                    break;
                }

                TimeSpan delay = _engine.NextDelay(allowReorder: false);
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
            _upstream = new UdpClient(0);
            _ = ReceiveFromServerAsync(_cts.Token);
        }

        public async Task ForwardToServerAsync(byte[] payload, CancellationToken cancellationToken)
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
            await _upstream.SendAsync(payload, _options.UpstreamHost, _options.UpstreamPort, cancellationToken)
                .ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cts.Cancel();
            _upstream.Dispose();
            _cts.Dispose();
        }

        private async Task ReceiveFromServerAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && !_disposed)
            {
                try
                {
                    UdpReceiveResult received = await _upstream.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                    if (_engine.ShouldDropUdp())
                    {
                        continue;
                    }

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
