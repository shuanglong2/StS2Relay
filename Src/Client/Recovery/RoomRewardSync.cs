using HarmonyLib;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class RoomRewardSync
{
    [HarmonyPatch(typeof(RunManager), nameof(RunManager.LoadIntoLatestMapCoord))]
    private static class RoomBoundaryPatch
    {
        private static void Prefix()
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return;
            }

            Align();
        }
    }

    public static void Align()
    {
        try
        {
            PlayerChoiceSynchronizer? sync = RunManager.Instance.PlayerChoiceSynchronizer;
            if (sync == null)
            {
                return;
            }

            RelayLog.Info($"房间切换时检查选择游标, 当前玩家槽位数 {sync.ChoiceIds.Count}, 待处理队列 {sync._receivedChoices.Count}.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"检查房间选择游标失败: {error.Message}");
        }
    }
}
