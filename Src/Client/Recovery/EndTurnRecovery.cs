using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class EndTurnRecovery
{
    private static int _watchId;
    private static bool _executed;
    private static bool _retried;
    private static ulong _playerId;
    private static int _turnNumber;

    public static void FillReadySignals()
    {
        if (!CombatSeatRetainer.InCombat())
        {
            return;
        }

        try
        {
            if (RunManager.Instance.NetService?.Type != NetGameType.Host)
            {
                return;
            }

            if (!CombatManager.Instance.EndingPlayerTurnPhaseOne)
            {
                return;
            }

            foreach (ulong netId in (RunManager.Instance.RunLobby?.Players.Select(player => player.id) ?? Array.Empty<ulong>()).Distinct())
            {
                if (!CombatSeatRetainer.IsRetained(netId))
                {
                    continue;
                }

                Player? player = RunManager.Instance.State?.Players.FirstOrDefault(item => item.NetId == netId);
                if (player != null)
                {
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new ReadyToBeginEnemyTurnAction(player));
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
        if (CombatReplayRebuild.IsReplaying || !LocalContext.IsMe(player))
        {
            return;
        }

        if (!_executed && _playerId == player.NetId && _turnNumber == turnNumber && _watchId != 0)
        {
            return;
        }

        _playerId = player.NetId;
        _turnNumber = turnNumber;
        _executed = false;
        _retried = false;
        int watchId = ++_watchId;
        _ = WatchAsync(watchId, player, turnNumber);
    }

    private static void MarkExecuted(Player player, int turnNumber)
    {
        if (LocalContext.IsMe(player) && player.NetId == _playerId && turnNumber == _turnNumber)
        {
            _executed = true;
            _watchId++;
        }
    }

    private static void Cancel(Player player)
    {
        if (LocalContext.IsMe(player))
        {
            _executed = true;
            _watchId++;
        }
    }

    private static async Task WatchAsync(int watchId, Player player, int turnNumber)
    {
        await Task.Delay(3500);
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
        if (watchId != _watchId || _executed || _retried)
        {
            return;
        }

        try
        {
            if (SessionCoordinator.IsHolding ||
                RelaySlReloader.IsReloading ||
                ReloadGuards.IsReloading ||
                !LocalContext.IsMe(player) ||
                player.NetId != _playerId ||
                !CombatManager.Instance.IsInProgress ||
                CombatManager.Instance.EndingPlayerTurnPhaseOne ||
                RunManager.Instance.ActionExecutor.IsRunning ||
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

            _retried = true;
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

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
    private static class RequestEnqueuePatch
    {
        private static void Postfix(GameAction action)
        {
            switch (action)
            {
                case EndPlayerTurnAction end:
                    Watch(end._player, end._turnNumber);
                    break;
                case UndoEndPlayerTurnAction undo:
                    Cancel(undo._player);
                    break;
            }
        }
    }

    [HarmonyPatch(typeof(EndPlayerTurnAction), "ExecuteAction")]
    private static class ExecutePatch
    {
        private static void Postfix(EndPlayerTurnAction __instance) =>
            MarkExecuted(__instance._player, __instance._turnNumber);
    }

    [HarmonyPatch(typeof(UndoEndPlayerTurnAction), MethodType.Constructor, typeof(Player), typeof(int))]
    private static class UndoEndTurnPatch
    {
        private static void Postfix(Player player) => Cancel(player);
    }
}
