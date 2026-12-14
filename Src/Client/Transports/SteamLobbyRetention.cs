using System.Reflection;
using HarmonyLib;

namespace StS2Relay.Client;

internal static class SteamLobbyRetention
{
    public static void TryInstall(Harmony harmony)
    {
        Type? steamClient = AccessTools.TypeByName(
            "MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient");
        MethodInfo? leave = steamClient == null
            ? null
            : AccessTools.Method(steamClient, "LeaveLobby");
        if (leave == null)
        {
            RelayLog.Warn("未找到 SteamClient.LeaveLobby, 战中留厅补丁未启用.");
            return;
        }

        try
        {
            harmony.Patch(leave, prefix: new HarmonyMethod(typeof(SteamLobbyRetention), nameof(BlockLeave)));
            RelayLog.Info("已挂载 Steam 留厅补丁.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"Steam 留厅补丁未启用: {error.GetBaseException().Message}");
        }
    }

    private static bool BlockLeave()
    {
        if (!ModGuard.AllowsGameplay || RelayConfig.Mode != LinkMode.Steam || !RelayConfig.Enabled)
        {
            return true;
        }

        if (!SessionCoordinator.ShouldRetainLobby)
        {
            return true;
        }

        RelayLog.Info("战中重连保留 Steam 大厅, 已拦截 LeaveLobby.");
        return false;
    }
}
