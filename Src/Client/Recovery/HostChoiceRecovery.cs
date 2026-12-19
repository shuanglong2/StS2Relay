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
    private static readonly object Sync = new();
    private static readonly Dictionary<(ulong PlayerId, uint ChoiceId), NetPlayerChoiceResult> Cache = new();
    private static readonly Queue<(ulong PlayerId, uint ChoiceId)> Order = new();
    private static int _generation;
    private const int Capacity = 256;

    public static void Clear()
    {
        lock (Sync)
        {
            _generation++;
            Cache.Clear();
            Order.Clear();
        }
    }

    public static void Remember(ulong playerId, uint choiceId, NetPlayerChoiceResult result)
    {
        lock (Sync)
        {
            (ulong, uint) key = (playerId, choiceId);
            if (!Cache.ContainsKey(key))
            {
                Order.Enqueue(key);
                while (Order.Count > Capacity)
                {
                    (ulong, uint) oldest = Order.Dequeue();
                    Cache.Remove(oldest);
                }
            }

            Cache[key] = result;
        }
    }

    public static bool TryGet(ulong playerId, uint choiceId, out NetPlayerChoiceResult result)
    {
        lock (Sync)
        {
            return Cache.TryGetValue((playerId, choiceId), out result);
        }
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
            int generation;
            lock (Sync)
            {
                generation = _generation;
            }

            _ = PollRecoveryAsync(generation, playerId, choiceId);
        }
    }

    private static async Task PollRecoveryAsync(int generation, ulong playerId, uint choiceId)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            await Task.Delay(5000);
            lock (Sync)
            {
                if (generation != _generation)
                {
                    return;
                }
            }

            TaskCompletionSource<bool> checkTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Callable.From(() =>
                {
                    bool stillWaiting = RecoverOnMainThread(generation, playerId, choiceId);
                    checkTcs.TrySetResult(stillWaiting);
                }).CallDeferred();
            }
            catch
            {
                return;
            }

            Task finished = await Task.WhenAny(checkTcs.Task, Task.Delay(2000));
            if (finished != checkTcs.Task || !checkTcs.Task.Result)
            {
                return;
            }
        }
    }

    private static bool RecoverOnMainThread(int generation, ulong playerId, uint choiceId)
    {
        lock (Sync)
        {
            if (generation != _generation)
            {
                return false;
            }
        }

        if (RelaySlReloader.IsReloading || ReloadGuards.IsReloading || !RunManager.Instance.IsInProgress)
        {
            return false;
        }

        try
        {
            if (!IsStillWaitingOnMainThread(playerId, choiceId))
            {
                return false;
            }

            Player? player = RunManager.Instance.State?.GetPlayer(playerId);
            if (player == null)
            {
                return false;
            }

            if (TryGet(playerId, choiceId, out NetPlayerChoiceResult cached))
            {
                Apply(player, choiceId, cached);
                return false;
            }

            RelayMessageHub.RequestChoice(playerId, choiceId);
            return true;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"重拉选项失败: {error.Message}");
            return false;
        }
    }

    private static bool IsStillWaitingOnMainThread(ulong playerId, uint choiceId)
    {
        try
        {
            PlayerChoiceSynchronizer? sync = RunManager.Instance.PlayerChoiceSynchronizer;
            if (sync == null)
            {
                return false;
            }

            foreach (object item in sync._receivedChoices)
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
            if (!IsStillWaitingOnMainThread(player.NetId, choiceId))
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
