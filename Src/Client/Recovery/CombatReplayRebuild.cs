using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class CombatReplayRebuild
{
    public static async Task<bool> TryRebuildAsync(INetGameService netService, ClientRejoinResponseMessage response)
    {
        ReconnectOverlay.Show("正在向房主请求战斗回放...");
        CombatReplay? replay = await RelayMessageHub.RequestReplayAsync(TimeSpan.FromSeconds(8));
        if (replay == null)
        {
            if (response.combatState != null && VanillaCombatReconciler.ApplySnapshot(response.combatState))
            {
                ReconnectOverlay.Hide();
                return true;
            }

            ReconnectOverlay.Show("无法取得战斗回放, 请重新加入房间.");
            return false;
        }

        ReconnectOverlay.Show("正在以 4 倍速回放战斗...");
        using (ReloadGuards.Enter())
        {
            try
            {
                RunState? runState = RunManager.Instance.State;
                if (runState == null)
                {
                    return false;
                }

                RunManager.Instance.CombatStateSynchronizer.IsDisabled = true;
                RunManager.Instance.ActionQueueSet.FastForwardNextActionId(replay.nextActionId);
                RunManager.Instance.ActionQueueSynchronizer.FastForwardHookId(replay.nextHookId);
                RunManager.Instance.ChecksumTracker.LoadReplayChecksums(replay.checksumData, replay.nextChecksumId);
                RunManager.Instance.PlayerChoiceSynchronizer.FastForwardChoiceIds(replay.choiceIds);
                RunManager.Instance.RewardsSetSynchronizer.FastForwardRewardIds(replay.rewardIds);

                int index = 0;
                foreach (CombatReplayEvent replayEvent in replay.events)
                {
                    await PlayEventAsync(runState, replayEvent);
                    index++;
                    if (index % 8 == 0)
                    {
                        ReconnectOverlay.Show($"正在以 4 倍速回放战斗... {index}/{replay.events.Count}");
                    }
                }

                if (response.combatState != null)
                {
                    VanillaCombatReconciler.ApplySnapshot(response.combatState);
                }

                ReconnectOverlay.Hide();
                return true;
            }
            catch (Exception error)
            {
                RelayLog.Error($"战斗回放重建失败: {error}");
                ReconnectOverlay.Show("战斗回放重建失败.");
                return false;
            }
        }
    }

    public static CombatReplay? CaptureHostReplay()
    {
        try
        {
            object? writer = RunManager.Instance.CombatReplayWriter;
            return AccessToolsReplay(writer);
        }
        catch
        {
            return null;
        }
    }

    private static CombatReplay? AccessToolsReplay(object? writer)
    {
        if (writer == null)
        {
            return null;
        }

        return HarmonyLib.AccessTools.Field(writer.GetType(), "_replay")?.GetValue(writer) as CombatReplay;
    }

    private static async Task PlayEventAsync(RunState runState, CombatReplayEvent replayEvent)
    {
        switch (replayEvent.eventType)
        {
            case CombatReplayEventType.GameAction:
            {
                Player? player = runState.GetPlayer(replayEvent.playerId!.Value);
                if (player == null || replayEvent.action == null)
                {
                    break;
                }

                GameAction action = replayEvent.action.ToGameAction(player);
                RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                if (action is EndPlayerTurnAction or ReadyToBeginEnemyTurnAction)
                {
                    await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
                }

                break;
            }
            case CombatReplayEventType.HookAction:
                RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(
                    RunManager.Instance.ActionQueueSynchronizer.GetHookActionForId(
                        replayEvent.hookId!.Value,
                        replayEvent.playerId!.Value,
                        replayEvent.gameActionType!.Value));
                break;
            case CombatReplayEventType.ResumeAction:
                RunManager.Instance.ActionQueueSet.ResumeActionWithoutSynchronizing(replayEvent.actionId!.Value);
                break;
            case CombatReplayEventType.PlayerChoice:
            {
                Player? player = runState.GetPlayer(replayEvent.playerId!.Value);
                if (player == null || replayEvent.choiceId == null || replayEvent.playerChoiceResult == null)
                {
                    break;
                }

                RunManager.Instance.PlayerChoiceSynchronizer.ReceiveReplayChoice(
                    player,
                    replayEvent.choiceId.Value,
                    replayEvent.playerChoiceResult.Value);
                break;
            }
        }

        await Task.Delay(15);
    }
}
