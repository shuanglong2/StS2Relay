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
            PlayerChoiceSynchronizer sync = RunManager.Instance.PlayerChoiceSynchronizer;
            List<(ulong senderId, uint choiceId)> stale = new();
            foreach (object item in sync._receivedChoices)
            {
                object? completion = AccessToolsField(item, "completionSource");
                bool done = completion is TaskCompletionSource<MegaCrit.Sts2.Core.Entities.Multiplayer.NetPlayerChoiceResult> source &&
                    source.Task.IsCompleted;
                if (!done)
                {
                    continue;
                }

                ulong sender = AccessToolsField(item, "senderId") is ulong id ? id : 0;
                uint choice = AccessToolsField(item, "choiceId") is uint value ? value : 0;
                stale.Add((sender, choice));
            }

            foreach ((ulong senderId, uint choiceId) in stale)
            {
                int index = sync._receivedChoices.FindIndex(choice =>
                    choice.senderId == senderId && choice.choiceId == choiceId);
                if (index >= 0)
                {
                    sync._receivedChoices.RemoveAt(index);
                }
            }

            RelayLog.Info($"房间切换时对齐选择游标, 当前选择 ID 数 {sync.ChoiceIds.Count}, 清理 {stale.Count} 条已完成选择.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"对齐房间选择游标失败: {error.Message}");
        }
    }

    private static object? AccessToolsField(object item, string name) =>
        HarmonyLib.AccessTools.Field(item.GetType(), name)?.GetValue(item);
}
