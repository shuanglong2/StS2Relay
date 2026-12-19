using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;

namespace StS2Relay.Client;

internal sealed class DirectClientInitializer : IClientConnectionInitializer
{
    private readonly string _host;
    private readonly int _port;
    private readonly ulong _netId;

    public DirectClientInitializer(string host, int port, ulong netId)
    {
        _host = host;
        _port = port;
        _netId = netId;
    }

    public PlatformType Platform => PlatformType.None;

    public ulong? GetHostId() => 1;

    public async Task<NetErrorInfo?> Connect(
        INetClientGameService netService,
        CancellationToken cancelToken = default)
    {
        try
        {
            DirectNetClient client = new(netService);
            netService.Initialize(client, PlatformType.None);
            return await client.ConnectToHost(_netId, _host, (ushort)_port, cancelToken);
        }
        catch (OperationCanceledException)
        {
            return new NetErrorInfo(NetError.CancelledJoin, selfInitiated: true);
        }
        catch (Exception error)
        {
            RelayLog.Error($"直连 {_host}:{_port} 失败: {error.Message}");
            return new NetErrorInfo(NetError.NoInternet, selfInitiated: false);
        }
    }
}

internal sealed class RelayClientInitializer : IClientConnectionInitializer
{
    private readonly RelayRoomInfo _room;
    private readonly ulong _netId;
    private readonly string _nickname;
    private readonly string? _serverHost;
    private readonly int? _serverPort;

    public RelayClientInitializer(
        RelayRoomInfo room,
        ulong netId,
        string nickname,
        string? serverHost = null,
        int? serverPort = null)
    {
        _room = room;
        _netId = netId;
        _nickname = nickname;
        _serverHost = serverHost;
        _serverPort = serverPort;
    }

    public PlatformType Platform => PlatformType.None;

    public ulong? GetHostId() => 1;

    public async Task<NetErrorInfo?> Connect(
        INetClientGameService netService,
        CancellationToken cancelToken = default)
    {
        RelayNetClient client = new(netService, _room, _netId, _nickname, _serverHost, _serverPort);
        netService.Initialize(client, PlatformType.None);
        return await client.ConnectAsync(cancelToken);
    }
}
