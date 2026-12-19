using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using Steamworks;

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
        MethodInfo? cleanup = steamClient == null
            ? null
            : AccessTools.Method(steamClient, "CleanupLobby");
        if (leave == null && cleanup == null)
        {
            RelayLog.Warn("未找到 Steam 离厅方法, 战中留厅补丁未启用.");
            return;
        }

        try
        {
            if (leave != null)
            {
                harmony.Patch(leave, prefix: new HarmonyMethod(typeof(SteamLobbyRetention), nameof(BlockLeave)));
            }

            if (cleanup != null)
            {
                harmony.Patch(cleanup, prefix: new HarmonyMethod(typeof(SteamLobbyRetention), nameof(BlockLeave)));
            }

            RelayLog.Info("已挂载 Steam 留厅补丁.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"Steam 留厅补丁未启用: {error.GetBaseException().Message}");
        }

        SteamCapacityGuard.TryInstall(harmony);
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

internal static class SteamCapacityGuard
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void TryInstall(Harmony harmony)
    {
        try
        {
            MethodInfo? connect = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient), nameof(MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient.ConnectToLobby));
            if (connect != null)
            {
                harmony.Patch(connect, postfix: new HarmonyMethod(typeof(SteamCapacityGuard), nameof(AfterConnect)));
            }

            MethodInfo? inLobby = AccessTools.Method(typeof(SteamHost), "IsInLobby");
            if (inLobby != null)
            {
                harmony.Patch(inLobby, postfix: new HarmonyMethod(typeof(SteamCapacityGuard), nameof(RejectStrangers)));
            }

            RelayLog.Info("Steam 容量保护已就绪.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"Steam 容量保护未启用: {error.Message}");
        }

        _ = harmony;
    }

    private static void AfterConnect(ulong lobbyId, ref Task<MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo?> __result)
    {
        if (!ModGuard.AllowsGameplay || RelayConfig.Mode != LinkMode.Steam || !RelayConfig.Enabled)
        {
            return;
        }

        __result = RetryIfFull(__result, lobbyId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo?> RetryIfFull(
        Task<MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo?> original,
        ulong lobbyId)
    {
        MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo? result = await original;
        if (result == null)
        {
            return null;
        }

        try
        {
            CSteamID lobby = new(lobbyId);
            int members = SteamMatchmaking.GetNumLobbyMembers(lobby);
            int limit = SteamMatchmaking.GetLobbyMemberLimit(lobby);
            if (limit > 0 && members >= limit && SessionCoordinator.ShouldRetainLobby)
            {
                RelayLog.Info("Steam 大厅显示已满, 正在按原席位重试进入.");
                SteamAPICall_t call = SteamMatchmaking.JoinLobby(lobby);
                using SteamCallResult<LobbyEnter_t> callResult = new(call);
                LobbyEnter_t enter = await callResult.Task;
                if ((EChatRoomEnterResponse)enter.m_EChatRoomEnterResponse == EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                {
                    return null;
                }
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"Steam 满员重试失败: {error.Message}");
        }

        return result;
    }

    private static void RejectStrangers(SteamNetworkingIdentity id, ref bool __result)
    {
        if (!__result || !SessionCoordinator.ShouldRetainLobby)
        {
            return;
        }

        try
        {
            ulong steamId = id.GetSteamID64();
            if (RunLooksUnknown(steamId))
            {
                __result = false;
            }
        }
        catch
        {
        }
    }

    private static bool RunLooksUnknown(ulong steamId)
    {
        try
        {
            return MegaCrit.Sts2.Core.Runs.RunManager.Instance.State?.Players.All(player => player.NetId != steamId) == true;
        }
        catch
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void PrepareHostLobby(CSteamID lobbyId, int seats)
    {
        if (!ModGuard.AllowsGameplay || RelayConfig.Mode != LinkMode.Steam || !RelayConfig.Enabled)
        {
            return;
        }

        try
        {
            SteamMatchmaking.SetLobbyType(lobbyId, ELobbyType.k_ELobbyTypeFriendsOnly);
            SteamMatchmaking.SetLobbyMemberLimit(lobbyId, Math.Max(seats, 4) + 2);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调整 Steam 大厅容量失败: {error.Message}");
        }
    }
}
