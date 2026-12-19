using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class HostChoiceRecovery
{
    private static readonly Queue<(ulong PlayerId, uint ChoiceId, NetPlayerChoiceResult Result)> Recent = new();
    private const int Capacity = 128;

    public static void Remember(ulong playerId, uint choiceId, NetPlayerChoiceResult result)
    {
        lock (Recent)
        {
            Recent.Enqueue((playerId, choiceId, result));
            while (Recent.Count > Capacity)
            {
                Recent.Dequeue();
            }
        }
    }

    public static bool TryGet(ulong playerId, uint choiceId, out NetPlayerChoiceResult result)
    {
        lock (Recent)
        {
            foreach ((ulong storedPlayer, uint storedChoice, NetPlayerChoiceResult storedResult) in Recent)
            {
                if (storedPlayer == playerId && storedChoice == choiceId)
                {
                    result = storedResult;
                    return true;
                }
            }
        }

        result = default;
        return false;
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.SyncLocalChoice))]
    private static class SyncLocalChoicePatch
    {
        private static void Postfix(Player player, uint choiceId, PlayerChoiceResult result)
        {
            Remember(player.NetId, choiceId, result.ToNetData());
        }
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice))]
    private static class WaitForRemoteChoicePatch
    {
        private static void Prefix(Player player, uint choiceId)
        {
            ulong playerId = player.NetId;
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    await Task.Delay(2000);
                    bool waiting = false;
                    try
                    {
                        waiting = IsStillWaiting(playerId, choiceId);
                        if (waiting)
                        {
                            Callable.From(() => Recover(playerId, choiceId)).CallDeferred();
                        }
                    }
                    catch
                    {
                    }

                    if (!waiting)
                    {
                        break;
                    }
                }
            });
        }
    }

    private static void Recover(ulong playerId, uint choiceId)
    {
        try
        {
            if (!IsStillWaiting(playerId, choiceId))
            {
                return;
            }

            Player? player = RunManager.Instance.State?.GetPlayer(playerId);
            if (player == null)
            {
                return;
            }

            if (TryGet(playerId, choiceId, out NetPlayerChoiceResult cached))
            {
                Apply(player, choiceId, cached);
                return;
            }

            RelayMessageHub.RequestChoice(playerId, choiceId);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"重拉选项失败: {error.Message}");
        }
    }

    private static bool IsStillWaiting(ulong playerId, uint choiceId)
    {
        try
        {
            foreach (object item in RunManager.Instance.PlayerChoiceSynchronizer._receivedChoices)
            {
                ulong sender = AccessTools.Field(item.GetType(), "senderId")?.GetValue(item) is ulong id ? id : 0;
                uint choice = AccessTools.Field(item.GetType(), "choiceId")?.GetValue(item) is uint value ? value : 0;
                object? completion = AccessTools.Field(item.GetType(), "completionSource")?.GetValue(item);
                bool done = completion is TaskCompletionSource<NetPlayerChoiceResult> source && source.Task.IsCompleted;
                if (sender == playerId && choice == choiceId && !done)
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    public static void Apply(Player player, uint choiceId, NetPlayerChoiceResult result)
    {
        try
        {
            if (!IsStillWaiting(player.NetId, choiceId))
            {
                return;
            }

            RunManager.Instance.PlayerChoiceSynchronizer.ReceiveReplayChoice(player, choiceId, result);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"注入重拉选项失败: {error.Message}");
        }
    }
}
