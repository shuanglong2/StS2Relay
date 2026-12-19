using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace StS2Relay.Client;

internal static class HostLauncher
{
    public static NetErrorInfo? StartDirect(NetHostGameService service, ushort port, int maxClients)
    {
        DirectNetHost host = new(service);
        NetErrorInfo? error = host.StartHost(port, maxClients);
        if (error.HasValue)
        {
            return error;
        }

        Assign(service, host);
        return null;
    }

    public static async Task<NetErrorInfo?> StartRelayAsync(NetHostGameService service, int maxClients)
    {
        RelayNetHost host = new(service);
        NetErrorInfo? error = await host.StartHostAsync(maxClients).ConfigureAwait(false);
        if (error.HasValue)
        {
            return error;
        }

        Assign(service, host);
        return null;
    }

    public static void Assign(NetHostGameService service, NetHost host)
    {
        AccessTools.Field(typeof(NetHostGameService), "_netHost")?.SetValue(service, host);
    }
}
