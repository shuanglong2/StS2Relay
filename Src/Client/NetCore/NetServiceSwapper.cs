using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace StS2Relay.Client;

internal static class NetServiceSwapper
{
    public static bool TryAttachClient(INetGameService liveService, INetGameService freshService)
    {
        try
        {
            if (liveService is not NetClientGameService live ||
                freshService is not NetClientGameService fresh ||
                fresh.NetClient == null ||
                !fresh.NetClient.IsConnected)
            {
                return false;
            }

            NetClient incoming = fresh.NetClient;
            AccessTools.PropertySetter(typeof(NetClientGameService), nameof(NetClientGameService.NetClient))
                ?.Invoke(fresh, new object?[] { null });
            AccessTools.PropertySetter(typeof(NetClientGameService), nameof(NetClientGameService.IsConnected))
                ?.Invoke(fresh, new object?[] { false });
            incoming._handler = live;
            live.Initialize(incoming, fresh.Platform);
            live.IsConnected = true;

            if (live._handshakeManager.IsHandshaking(incoming.HostNetId))
            {
                live._handshakeManager.AbortHandshake(incoming.HostNetId);
            }

            NetQualityTracker tracker = new(live);
            AccessTools.Field(typeof(NetClientGameService), "_qualityTracker")?.SetValue(live, tracker);
            tracker.OnPeerConnected(incoming.HostNetId);
            live.SetBufferMessages(false);
            RelayMessageHub.Ensure(live);
            live.Update();
            return live.IsConnected && live.NetClient?.IsConnected == true;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"热替换客机连接失败: {error.Message}");
            return false;
        }
    }
}
