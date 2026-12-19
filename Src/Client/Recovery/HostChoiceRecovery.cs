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
        Recent.Enqueue((playerId, choiceId, result));
        while (Recent.Count > Capacity)
        {
            Recent.Dequeue();
        }
    }

    public static bool TryGet(ulong playerId, uint choiceId, out NetPlayerChoiceResult result)
    {
        foreach ((ulong storedPlayer, uint storedChoice, NetPlayerChoiceResult storedResult) in Recent)
        {
            if (storedPlayer == playerId && storedChoice == choiceId)
            {
                result = storedResult;
                return true;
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
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                if (TryGet(player.NetId, choiceId, out NetPlayerChoiceResult cached))
                {
                    Apply(player, choiceId, cached);
                    return;
                }

                RelayMessageHub.RequestChoice(player.NetId, choiceId);
                RelayMessageHub.RequestChoice(player.NetId, choiceId + 1);
            });
        }
    }

    private static void Apply(Player player, uint choiceId, NetPlayerChoiceResult result)
    {
        try
        {
            RunManager.Instance.PlayerChoiceSynchronizer.ReceiveReplayChoice(player, choiceId, result);
        }
        catch
        {
        }
    }
}
