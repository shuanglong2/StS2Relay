using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class TreasureSessionAlign
{
    public static void ClearLeftover(string reason)
    {
        if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return;
        }

        try
        {
            TreasureRoomRelicSynchronizer? sync = RunManager.Instance?.TreasureRoomRelicSynchronizer;
            if (sync?.CurrentRelics == null)
            {
                return;
            }

            sync._currentRelics = null;
            sync._votes.Clear();
            sync._bufferedVotes.Clear();
            sync._predictedVote = null;
            sync._singleplayerSkipped = false;
            RelayLog.Info($"已清理残留宝箱遗物选择: {reason}.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"清理宝箱遗物选择失败: {error.Message}");
        }
    }

    [HarmonyPatch(typeof(TreasureRoom), nameof(TreasureRoom.Exit))]
    private static class TreasureExitPatch
    {
        private static void Postfix() => ClearLeftover("离开宝箱");
    }

    [HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.BeginRelicPicking))]
    private static class BeginRelicPickingPatch
    {
        private static void Prefix() => ClearLeftover("重新进入宝箱");
    }
}
