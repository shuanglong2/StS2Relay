using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;

namespace StS2Relay.Client;

internal static class RelayPatches
{
    [HarmonyPatch(typeof(NGame), "InitializePlatform")]
    private static class SteamInitializationPatch
    {
        private static bool Prefix(NGame __instance, ref Task<bool> __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            bool initialized = false;
            try
            {
                initialized = SteamInitializer.Initialize(__instance);
            }
            catch (Exception error)
            {
                RelayLog.Warn($"Steam 初始化失败, 联机优化继续使用本地平台: {error.Message}");
            }

            if (!initialized)
            {
                RelayLog.Warn("Steam 不可用; 联机优化将使用“非正版玩家”默认昵称, 但仍可通过服务器联机.");
            }

            __result = Task.FromResult(true);
            return false;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.StartSteamHost))]
    private static class SteamHostRedirectPatch
    {
        private static bool Prefix(
            NetHostGameService __instance,
            int maxClients,
            ref Task<NetErrorInfo?> __result)
        {
            if (!ShouldReplaceHost())
            {
                return true;
            }

            __result = StartCustomHostAsync(__instance, maxClients);
            return false;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.StartENetHost))]
    private static class ENetHostRedirectPatch
    {
        private static bool Prefix(
            NetHostGameService __instance,
            ushort port,
            int maxClients,
            ref NetErrorInfo? __result)
        {
            if (!ShouldReplaceHost())
            {
                return true;
            }

            if (RelayConfig.Mode == LinkMode.Relay)
            {
                __result = Task.Run(() => HostLauncher.StartRelayAsync(__instance, maxClients))
                    .GetAwaiter()
                    .GetResult();
                return false;
            }

            ushort bindPort = (ushort)RelayConfig.DirectPort;
            __result = HostLauncher.StartDirect(__instance, bindPort == 0 ? port : bindPort, maxClients);
            if (!__result.HasValue && RelayConfig.Mode == LinkMode.Lan)
            {
                LanBeacon.StartHost(RelayConfig.DirectPort);
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.Disconnect))]
    private static class HostDisconnectPatch
    {
        private static void Prefix(NetHostGameService __instance)
        {
            if (!RelayMessageHub.IsProtected(__instance))
            {
                LanBeacon.Stop();
            }
        }
    }

    [HarmonyPatch(typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerNameRaw))]
    private static class RelayNamePatch
    {
        private static bool Prefix(
            PlatformType platformType,
            ulong playerId,
            ref string __result)
        {
            if (RelayRoomCatalog.TryGetDisplayName(playerId, out string roomName))
            {
                __result = roomName;
                return false;
            }

            if (RelayNameDirectory.TryGet(playerId, out string name) &&
                (RelayNameDirectory.HasActiveSession ||
                    RelayConfig.Mode is LinkMode.Lan or LinkMode.Direct))
            {
                __result = name;
                return false;
            }

            if (RelayConfig.Enabled &&
                RelayConfig.Mode != LinkMode.Steam &&
                platformType == PlatformType.None &&
                playerId == 1 &&
                MegaCrit.Sts2.Core.Runs.RunManager.Instance.NetService?.Type != MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Client)
            {
                __result = RelayConfig.EffectiveNickname;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch]
    private static class ENetTimeoutPatch
    {
        private static MethodBase? TargetMethod()
        {
            return typeof(ENetPacketPeer).GetMethod(
                "SetTimeout",
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: new[] { typeof(int), typeof(int), typeof(int) },
                modifiers: null);
        }

        private static bool Prefix(ref int timeout, ref int timeoutMin, ref int timeoutMax)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled || RelayConfig.Mode == LinkMode.Steam)
            {
                return true;
            }

            timeout = Math.Max(timeout, 32);
            timeoutMin = Math.Max(timeoutMin, 45000);
            timeoutMax = Math.Max(timeoutMax, 60000);
            return true;
        }
    }

    private static bool ShouldReplaceHost() =>
        ModGuard.AllowsGameplay &&
        RelayConfig.Enabled &&
        RelayConfig.Mode != LinkMode.Steam &&
        (RelayConfig.Mode != LinkMode.Relay || RelayConfig.IsUsable);

    private static async Task<NetErrorInfo?> StartCustomHostAsync(NetHostGameService service, int maxClients)
    {
        if (RelayConfig.Mode == LinkMode.Relay)
        {
            return await HostLauncher.StartRelayAsync(service, maxClients);
        }

        NetErrorInfo? error = HostLauncher.StartDirect(service, (ushort)RelayConfig.DirectPort, maxClients);
        if (!error.HasValue && RelayConfig.Mode == LinkMode.Lan)
        {
            LanBeacon.StartHost(RelayConfig.DirectPort);
        }

        return error;
    }
}
