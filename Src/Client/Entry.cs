using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace StS2Relay.Client;

[ModInitializer(nameof(Init))]
public static class Entry
{
    public static void Init()
    {
        RelayConfig.Load();
        ModGuard.Evaluate();
        Harmony harmony = new("sts2relay");
        if (!ModGuard.AllowsGameplay)
        {
            PatchLoader.Apply(harmony, typeof(GuardNotice));
            RelayLog.Warn(ModGuard.Reason);
            return;
        }

        PatchLoader.ApplyAll(harmony);
        SteamLobbyRetention.TryInstall(harmony);
        RelayLog.Info(
            RelayConfig.Enabled
                ? $"已加载 {RelayBuildInfo.ModVersion}, 通道 {RelayConfig.Mode}."
                : "已加载, 联机优化当前未开启.");
    }
}

