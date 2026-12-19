using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace StS2Relay.Client;

[ModInitializer(nameof(Init))]
public static class Entry
{
    public const string ModId = "sts2relay";

    private static Logger? _logger;
    public static Logger Logger => _logger ??= new(ModId, LogType.Generic);

    public static void Init()
    {
        RelayConfig.Load();
        ModGuard.Evaluate();
        ReconnectTicketStore.Load();
        Harmony harmony = new(ModId);
        if (!ModGuard.AllowsGameplay)
        {
            PatchLoader.Apply(harmony, typeof(GuardNotice));
            BaseLibOptional.TryInstall();
            RelayLog.Warn(ModGuard.Reason);
            return;
        }

        PatchLoader.ApplyAll(harmony);
        SteamLobbyRetention.TryInstall(harmony);
        NetUpdatePump.Ensure();
        RelayDebugHarness.Ensure();
        BaseLibOptional.TryInstall();
        RelayLog.Info(
            RelayConfig.Enabled
                ? $"已加载 {RelayBuildInfo.ModVersion}, 通道 {RelayConfig.Mode}."
                : "已加载, 联机优化当前未开启.");
    }
}
