using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace StS2Relay.Client;

internal static class CombatReplayRebuild
{
    private static readonly MethodInfo? ObtainChecksumMethod =
        AccessTools.Method(typeof(ChecksumTracker), "ObtainAndTrackChecksum");

    public static bool IsReplaying { get; private set; }

    public static Task<bool> TryRebuildFromLiveCombatAsync(INetGameService netService, NetFullCombatState snapshot)
    {
        if (RunManager.Instance.State == null)
        {
            return Task.FromResult(false);
        }

        ClientRejoinResponseMessage synthetic = new()
        {
            serializableRun = RunManager.Instance.ToSave(null),
            combatState = snapshot
        };
        return TryRebuildAsync(netService, synthetic);
    }

    public static async Task<bool> TryRebuildAsync(INetGameService netService, ClientRejoinResponseMessage response)
    {
        ReconnectOverlay.Show("正在向房主请求战斗回放...");
        CombatReplay? replay = await RelayMessageHub.RequestReplayAsync(netService, TimeSpan.FromSeconds(10));
        if (replay?.serializableRun == null)
        {
            if (response.combatState != null && VanillaCombatReconciler.ApplySnapshot(response.combatState))
            {
                RelayMessageHub.ApplyCachedCursorSync();
                ReconnectOverlay.Hide();
                return true;
            }

            ReconnectOverlay.Hide();
            return false;
        }

        NGame? game = NGame.Instance;
        SceneTree? sceneTree = game?.GetTree();
        if (game == null || sceneTree == null)
        {
            ReconnectOverlay.Hide();
            return false;
        }

        using IDisposable guard = ReloadGuards.Enter();
        double previousTimeScale = Engine.TimeScale;
        IsReplaying = true;
        try
        {
            ReconnectOverlay.Show("正在加载战斗初始状态...");
            ReconnectRunner.HoldVisualSyncForReload();
            netService.SetBufferMessages(true);
            ReloadGuards.CleanUpCurrentRunPreservingNetService(game, netService);
            await ReloadGuards.WaitForFreedRunAsync();

            SerializableRun workingSave = RelaySlCheckpoint.CloneSave(replay.serializableRun);
            RunState runState = RunState.FromSerializable(workingSave);
            LoadRunLobby lobby = CreatePopulatedLoadLobby(netService, workingSave);
            try
            {
                game.RemoteCursorContainer.Initialize(
                    lobby.InputSynchronizer,
                    lobby.Players.Select(player => player.id));
                game.ReactionContainer.InitializeNetworking(netService);
                await RunManager.Instance.SetUpSavedMultiplayer(runState, lobby);
            }
            finally
            {
                lobby.CleanUp(disconnectSession: false);
            }

            ReloadGuards.AlignNumReloads(workingSave.NumReloads);
            RunManager.Instance.CombatStateSynchronizer.IsDisabled = true;
            if (RunManager.Instance.CombatReplayWriter != null)
            {
                RunManager.Instance.CombatReplayWriter.IsEnabled = false;
            }

            await PreloadManager.LoadRunAssets(runState.Players.Select(player => player.Character));
            await PreloadManager.LoadActAssets(runState.Act);
            RunManager.Instance.Launch();
            NAudioManager.Instance?.StopMusic();
            NDebugAudioManager.Instance?.StopAll();
            game.RootSceneContainer.SetCurrentScene(NRun.Create(runState));
            await RunManager.Instance.GenerateMap();

            RunManager.Instance.ActionQueueSet.FastForwardNextActionId(replay.nextActionId);
            RunManager.Instance.ActionQueueSynchronizer.FastForwardHookId(replay.nextHookId);
            RunManager.Instance.ChecksumTracker.LoadReplayChecksums(null!, replay.nextChecksumId);
            RunManager.Instance.PlayerChoiceSynchronizer.FastForwardChoiceIds(replay.choiceIds);
            RunManager.Instance.RewardsSetSynchronizer.FastForwardRewardIds(replay.rewardIds);

            Engine.TimeScale = Math.Max(previousTimeScale, 4.0);
            await RunManager.Instance.LoadIntoLatestMapCoord(
                AbstractRoom.FromSerializable(workingSave.PreFinishedRoom, runState));
            int pauseGuard = 0;
            while (RunManager.Instance.ActionExecutor.IsPaused && pauseGuard++ < 300)
            {
                await sceneTree.ToSignal(sceneTree, SceneTree.SignalName.ProcessFrame);
            }

            ReconnectOverlay.Show($"正在以 4 倍速回放战斗... 0/{replay.events.Count}");
            int index = 0;
            foreach (CombatReplayEvent replayEvent in replay.events)
            {
                await PlayEventAsync(sceneTree, runState, replayEvent);
                index++;
                if (index % 6 == 0 || index == replay.events.Count)
                {
                    ReconnectOverlay.Show($"正在以 4 倍速回放战斗... {index}/{replay.events.Count}");
                }
            }

            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            await WaitForReplayCombatSettleAsync(sceneTree);
            if (response.combatState != null && !VanillaCombatReconciler.MatchesCurrentState(response.combatState))
            {
                VanillaCombatReconciler.ApplySnapshot(response.combatState);
            }

            RelayMessageHub.Ensure(netService);
            ReconnectRunner.RestoreVisualSyncAfterReload(netService);
            RelayMessageHub.ApplyCachedCursorSync();
            ReloadGuards.ReleaseBufferHold(netService);
            ReconnectOverlay.Hide();
            RelayLog.Info($"战斗回放重建完成, 共执行 {replay.events.Count} 个事件.");
            return true;
        }
        catch (Exception error)
        {
            RelayLog.Error($"战斗回放重建失败: {error}");
            ReconnectRunner.RestoreVisualSyncAfterReload(netService);
            ReconnectOverlay.Hide();
            return false;
        }
        finally
        {
            IsReplaying = false;
            Engine.TimeScale = previousTimeScale;
        }
    }

    internal static LoadRunLobby CreatePopulatedLoadLobby(INetGameService netService, SerializableRun save)
    {
        LoadRunLobby lobby = new(netService, new SilentReplayLoadListener(), save);
        foreach (SerializablePlayer player in save.Players)
        {
            if (lobby.Players.All(existing => existing.id != player.NetId))
            {
                lobby.Players.Add(new LoadRunLobbyPlayer
                {
                    id = player.NetId,
                    isModded = netService.LocalVersion.IsModded(),
                    isReady = true
                });
            }
        }

        return lobby;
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

        return AccessTools.Field(writer.GetType(), "_replay")?.GetValue(writer) as CombatReplay;
    }

    private static async Task WaitForReplayCombatSettleAsync(SceneTree sceneTree)
    {
        for (int i = 0; i < 600; i++)
        {
            if (!CombatManager.Instance.IsInProgress)
            {
                return;
            }

            bool endingTurn = CombatManager.Instance.EndingPlayerTurnPhaseOne ||
                              CombatManager.Instance.EndingPlayerTurnPhaseTwo;
            bool enemyTurn = CombatManager.Instance.DebugOnlyGetState()?.CurrentSide == CombatSide.Enemy;
            bool playPhase = RunManager.Instance.ActionQueueSynchronizer.CombatState ==
                             ActionSynchronizerCombatState.PlayPhase;
            if (!endingTurn && !enemyTurn && playPhase && !RunManager.Instance.ActionExecutor.IsRunning)
            {
                return;
            }

            await sceneTree.ToSignal(sceneTree, SceneTree.SignalName.ProcessFrame);
        }

        RelayLog.Warn("战斗回放结束后等待出牌阶段超时.");
    }

    private static async Task PlayEventAsync(SceneTree sceneTree, RunState runState, CombatReplayEvent replayEvent)
    {
        switch (replayEvent.eventType)
        {
            case CombatReplayEventType.GameAction:
                {
                    while (CombatManager.Instance.EndingPlayerTurnPhaseOne ||
                           CombatManager.Instance.EndingPlayerTurnPhaseTwo)
                    {
                        await sceneTree.ToSignal(sceneTree, SceneTree.SignalName.ProcessFrame);
                    }

                    Player? player = runState.GetPlayer(replayEvent.playerId!.Value);
                    if (player == null || replayEvent.action == null)
                    {
                        break;
                    }

                    GameAction action = replayEvent.action.ToGameAction(player);
                    if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
                    {
                        while (CombatManager.Instance.DebugOnlyGetState()?.CurrentSide == CombatSide.Enemy)
                        {
                            await sceneTree.ToSignal(sceneTree, SceneTree.SignalName.ProcessFrame);
                        }
                    }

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
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
    private static class ReplayRequestEnqueuePatch
    {
        private static bool Prefix() => !IsReplaying;
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueueHookAction))]
    private static class ReplayRequestHookPatch
    {
        private static bool Prefix() => !IsReplaying;
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestResumeActionAfterPlayerChoice))]
    private static class ReplayRequestResumePatch
    {
        private static bool Prefix() => !IsReplaying;
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), "HandleRequestEnqueueActionMessage")]
    private static class HostIgnorePlayPhaseReadyPatch
    {
        private static bool Prefix(RequestEnqueueActionMessage message, ulong senderId)
        {
            if (message.action is not NetReadyToBeginEnemyTurnAction ||
                !CombatManager.Instance.IsInProgress)
            {
                return true;
            }

            if (RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase)
            {
                RelayLog.Warn($"忽略出牌阶段收到的敌方回合就绪信号: {senderId}.");
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(CardSelectCmd), "ShouldSelectLocalCard")]
    private static class ReplayCardSelectPatch
    {
        private static void Postfix(ref bool __result)
        {
            if (IsReplaying)
            {
                __result = false;
            }
        }
    }

    [HarmonyPatch(typeof(RelicSelectCmd), "ShouldSelectLocalRelic")]
    private static class ReplayRelicSelectPatch
    {
        private static void Postfix(ref bool __result)
        {
            if (IsReplaying)
            {
                __result = false;
            }
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.WriteReplay))]
    private static class ReplayWriteSuppressPatch
    {
        private static bool Prefix() => !IsReplaying;
    }

    [HarmonyPatch(typeof(ChecksumTracker), nameof(ChecksumTracker.GenerateChecksum), typeof(string), typeof(GameAction))]
    private static class ReplayChecksumSuppressPatch
    {
        private static bool Prefix(
            ChecksumTracker __instance,
            string context,
            GameAction? action,
            ref NetChecksumData __result)
        {
            if (!IsReplaying || !__instance.IsEnabled)
            {
                return true;
            }

            if (ObtainChecksumMethod?.Invoke(__instance, new object?[] { context, action }) is NetChecksumData tracked)
            {
                __result = tracked;
                return false;
            }

            return true;
        }
    }

    private sealed class SilentReplayLoadListener : ILoadRunLobbyListener
    {
        public void PlayerConnected(LoadRunLobbyPlayer player)
        {
        }

        public void RemotePlayerDisconnected(ulong playerId)
        {
        }

        public Task<bool> ShouldAllowRunToBegin() => Task.FromResult(true);

        public void BeginRun()
        {
        }

        public void PlayerReadyChanged(ulong playerId)
        {
        }

        public void LocalPlayerDisconnected(NetErrorInfo info)
        {
        }
    }
}
