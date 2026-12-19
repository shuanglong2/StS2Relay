using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class EndTurnRecovery
{
    private static int _watchId;

    public static void FillReadySignals()
    {
        if (!CombatSeatRetainer.InCombat())
        {
            return;
        }

        try
        {
            foreach (ulong netId in RunManager.Instance.RunLobby?.Players.Select(player => player.id) ?? Array.Empty<ulong>())
            {
                if (!CombatSeatRetainer.ShouldRetain(netId))
                {
                    continue;
                }

                Player? player = RunManager.Instance.State?.Players.FirstOrDefault(item => item.NetId == netId);
                if (player != null && CombatManager.Instance.EndingPlayerTurnPhaseOne)
                {
                    RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(new ReadyToBeginEnemyTurnAction(player));
                }
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"补齐回合就绪信号失败: {error.Message}");
        }
    }

    private static void Watch(Player player, int turnNumber)
    {
        if (!LocalContext.IsMe(player))
        {
            return;
        }

        int watchId = ++_watchId;
        _ = WatchAsync(watchId, player, turnNumber);
    }

    private static void Cancel(Player player)
    {
        if (LocalContext.IsMe(player))
        {
            _watchId++;
        }
    }

    private static async Task WatchAsync(int watchId, Player player, int turnNumber)
    {
        await Task.Delay(2000);
        try
        {
            Callable.From(() => TryRetry(watchId, player, turnNumber)).CallDeferred();
        }
        catch
        {
        }
    }

    private static void TryRetry(int watchId, Player player, int turnNumber)
    {
        if (watchId != _watchId)
        {
            return;
        }

        try
        {
            if (!CombatManager.Instance.IsInProgress ||
                CombatManager.Instance.EndingPlayerTurnPhaseOne ||
                RunManager.Instance.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
            {
                return;
            }

            int currentTurn = player.PlayerCombatState?.TurnNumber ?? -1;
            if (currentTurn != turnNumber)
            {
                return;
            }

            if (CombatManager.Instance.IsPlayerReadyToEndTurn(player))
            {
                return;
            }

            RelayLog.Info("结束回合动作超时未完成, 正在重试.");
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, turnNumber));
        }
        catch (Exception error)
        {
            RelayLog.Warn($"结束回合重试失败: {error.Message}");
        }
    }

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.Pause))]
    private static class PausePatch
    {
        private static void Postfix() => FillReadySignals();
    }

    [HarmonyPatch(typeof(EndPlayerTurnAction), MethodType.Constructor, typeof(Player), typeof(int))]
    private static class EndTurnPatch
    {
        private static void Postfix(Player player, int turnNumber) => Watch(player, turnNumber);
    }

    [HarmonyPatch(typeof(UndoEndPlayerTurnAction), MethodType.Constructor, typeof(Player), typeof(int))]
    private static class UndoEndTurnPatch
    {
        private static void Postfix(Player player) => Cancel(player);
    }
}
