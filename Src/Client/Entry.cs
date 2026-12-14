using BaseLib.Extensions;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace StS2Relay.Client;

[ModInitializer(nameof(Init))]
public static class Entry
{
    public const string ModId = "sts2relay";

    public static Logger Logger { get; } = new(ModId, LogType.Generic);

    public static void Init()
    {
        RelayConfig.Load();
        ModGuard.Evaluate();
        try
        {
            RelayModConfig.Install();
        }
        catch (Exception error)
        {
            RelayLog.Warn("BaseLib 配置没有挂上, 继续使用已保存的联机配置: " + error.Message);
        }

        Harmony harmony = new(ModId);
        if (!ModGuard.AllowsGameplay)
        {
            PatchLoader.Apply(harmony, typeof(GuardNotice));
            RelayLog.Warn(ModGuard.Reason);
            return;
        }

        try
        {
            if (!harmony.TryPatchAll(typeof(Entry).Assembly))
            {
                RelayLog.Warn("部分联机补丁没有挂上, 已跳过失败项.");
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn("BaseLib 补丁入口不可用, 改用内置加载: " + error.Message);
            PatchLoader.ApplyAll(harmony);
        }

        SteamLobbyRetention.TryInstall(harmony);
        RelayLog.Info(
            RelayConfig.Enabled
                ? $"已加载 {RelayBuildInfo.ModVersion}, 通道 {RelayConfig.Mode}."
                : "已加载, 联机优化当前未开启.");
    }
}
