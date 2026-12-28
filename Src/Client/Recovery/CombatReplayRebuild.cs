using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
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
        return TryRebuildAsync(netService, synthetic, reconcileAfterReplay: false);
    }

    public static async Task<bool> TryRebuildAsync(
        INetGameService netService,
        ClientRejoinResponseMessage response,
        bool reconcileAfterReplay = true)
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
            RoomLocationAlign.Capture();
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
            ReloadGuards.AllowNewRoomWaits();
            await RunManager.Instance.GenerateMap();

            RunManager.Instance.ActionQueueSet.FastForwardNextActionId(replay.nextActionId);
            RunManager.Instance.ActionQueueSynchronizer.FastForwardHookId(replay.nextHookId);
            RunManager.Instance.ChecksumTracker.LoadReplayChecksums(null!, replay.nextChecksumId);
            RunManager.Instance.PlayerChoiceSynchronizer.FastForwardChoiceIds(replay.choiceIds);
            RunManager.Instance.RewardsSetSynchronizer.FastForwardRewardIds(replay.rewardIds);

            Engine.TimeScale = Math.Max(previousTimeScale, 4.0);
            AbstractRoom? replayRoom = ReconnectRunner.RestoreSavedRoom(workingSave.PreFinishedRoom, runState);
            if (replayRoom is not CombatRoom)
            {
                replayRoom = ReconnectRunner.CreateRoomFromCurrentHistory(runState, includeCombat: true);
            }

            if (replayRoom is not CombatRoom)
            {
                replayRoom = null;
            }

            RelayLog.Info($"战斗回放恢复房间: {replayRoom?.RoomType.ToString() ?? "无"} {replayRoom?.ModelId?.Entry ?? string.Empty}.");
            await ReconnectRunner.LoadIntoSavedRoomAsync(replayRoom);
            RoomLocationAlign.Restore();
            if (replayRoom is CombatRoom && RunManager.Instance.State?.CurrentRoom is not CombatRoom)
            {
                RelayLog.Warn("战斗回放后仍未进入战斗房间, 再次直接进入.");
                await RunManager.Instance.EnterRoom(replayRoom);
                RoomLocationAlign.Restore();
            }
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
            VanillaCombatReconciler.EnsureLocalPlayPhase();
            RoomLocationAlign.Restore();
            if (response.combatState != null &&
                (!LocalCombatPlayable() ||
                 (reconcileAfterReplay && !VanillaCombatReconciler.MatchesCurrentState(response.combatState))))
            {
                VanillaCombatReconciler.ApplySnapshot(response.combatState);
                await WaitForReplayCombatSettleAsync(sceneTree);
                VanillaCombatReconciler.EnsureLocalPlayPhase();
            }

            if (CombatManager.Instance.IsInProgress && !LocalCombatPlayable())
            {
                RelayLog.Warn("战斗回放结束后本地仍未进入可出牌阶段.");
                return CombatManager.Instance.IsInProgress;
            }

            RelayMessageHub.Ensure(netService);
            ReconnectRunner.RestoreVisualSyncAfterReload(netService);
            RelayMessageHub.ApplyCachedCursorSync();
            ReloadGuards.ReleaseBufferHold(netService);
            RelayMessageHub.SendRejoinReady(netService);
            await WaitUntilPlayableAsync(sceneTree);
            VanillaCombatReconciler.EnsureLocalPlayPhase();
            if (CombatManager.Instance.IsInProgress && !LocalCombatPlayable())
            {
                RelayLog.Warn("战斗回放接回后仍未进入可出牌阶段.");
                ReconnectOverlay.Hide();
                return CombatManager.Instance.IsInProgress;
            }

            if (!CombatManager.Instance.IsInProgress || RunManager.Instance.State?.CurrentRoom is not CombatRoom)
            {
                RelayLog.Info("战斗回放期间战斗已结束, 按战后房间接回.");
                ReconnectOverlay.Hide();
                return true;
            }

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
            try
            {
                RoomLocationAlign.Restore();
            }
            catch (Exception error)
            {
                RelayLog.Warn($"战斗回放后对齐房间位置失败: {error.Message}");
            }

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
            CombatReplay? replay = AccessToolsReplay(writer);
            if (replay?.serializableRun == null ||
                !CombatManager.Instance.IsInProgress ||
                RunManager.Instance.State?.CurrentRoom is not CombatRoom)
            {
                return null;
            }

            SerializableRun save = RelaySlCheckpoint.CloneSave(replay.serializableRun);
            AlignReplayCombatHistory(save);
            return new CombatReplay
            {
                version = replay.version,
                gitCommit = replay.gitCommit,
                modelIdHash = replay.modelIdHash,
                choiceIds = replay.choiceIds.ToList(),
                rewardIds = replay.rewardIds.ToList(),
                nextActionId = replay.nextActionId,
                nextChecksumId = replay.nextChecksumId,
                nextHookId = replay.nextHookId,
                serializableRun = save,
                checksumData = replay.checksumData.ToList(),
                events = replay.events.ToList()
            };
        }
        catch
        {
            return null;
        }
    }

    internal static void AlignReplayCombatHistory(SerializableRun save)
    {
        try
        {
            if (!CombatManager.Instance.IsInProgress ||
                RunManager.Instance.State?.CurrentRoom is not CombatRoom combat ||
                combat.Encounter?.Id == null)
            {
                return;
            }

            int actIndex = Math.Clamp(save.CurrentActIndex, 0, Math.Max(0, save.MapPointHistory.Count - 1));
            while (save.MapPointHistory.Count <= actIndex)
            {
                save.MapPointHistory.Add([]);
            }

            List<MapPointHistoryEntry> actHistory = save.MapPointHistory[actIndex];
            MapPointRoomHistoryEntry? latest = actHistory.LastOrDefault()?.Rooms.LastOrDefault();
            ModelId encounterId = combat.Encounter.Id;
            if (latest != null &&
                latest.RoomType == combat.RoomType &&
                Equals(latest.ModelId, encounterId))
            {
                EnsureHistoryPlayerStats(actHistory[^1], save);
                return;
            }

            MapPointType pointType = combat.RoomType switch
            {
                RoomType.Elite => MapPointType.Elite,
                RoomType.Boss => MapPointType.Boss,
                _ => MapPointType.Monster
            };
            MapPointHistoryEntry entry = new()
            {
                MapPointType = pointType
            };
            entry.Rooms.Add(new MapPointRoomHistoryEntry
            {
                RoomType = combat.RoomType,
                ModelId = encounterId
            });
            EnsureHistoryPlayerStats(entry, save);
            actHistory.Add(entry);
            RelayLog.Info($"已补全战斗回放房间历史: {combat.RoomType} {encounterId.Entry}.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"补全战斗回放房间历史失败: {error.Message}");
        }
    }

    private static void EnsureHistoryPlayerStats(MapPointHistoryEntry entry, SerializableRun save)
    {
        foreach (SerializablePlayer player in save.Players)
        {
            if (entry.PlayerStats.Any(stat => stat.PlayerId == player.NetId))
            {
                continue;
            }

            entry.PlayerStats.Add(new PlayerMapPointHistoryEntry
            {
                PlayerId = player.NetId
            });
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

    private static Player? LocalPlayer()
    {
        try
        {
            if (LocalContext.NetId is ulong netId)
            {
                Player? byId = RunManager.Instance.State?.GetPlayer(netId);
                if (byId != null)
                {
                    return byId;
                }
            }

            return LocalContext.GetMe(RunManager.Instance.State);
        }
        catch
        {
            return null;
        }
    }

    private static bool LocalCombatPlayable()
    {
        try
        {
            if (!CombatManager.Instance.IsInProgress)
            {
                return true;
            }

            Player? me = LocalPlayer();
            PlayerCombatState? local = me?.PlayerCombatState;
            return local != null &&
                   local.Phase == PlayerTurnPhase.Play &&
                   local.Hand.Cards.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> WaitUntilPlayableAsync(SceneTree sceneTree, int frames = 600)
    {
        for (int i = 0; i < frames; i++)
        {
            if (!CombatManager.Instance.IsInProgress)
            {
                return true;
            }

            bool endingTurn = CombatManager.Instance.EndingPlayerTurnPhaseOne ||
                              CombatManager.Instance.EndingPlayerTurnPhaseTwo;
            bool enemyTurn = CombatManager.Instance.DebugOnlyGetState()?.CurrentSide == CombatSide.Enemy;
            bool playPhase = RunManager.Instance.ActionQueueSynchronizer.CombatState ==
                             ActionSynchronizerCombatState.PlayPhase;
            Player? me = LocalPlayer();
            PlayerCombatState? local = me?.PlayerCombatState;
            bool localPlayable = local != null &&
                                 local.Phase == PlayerTurnPhase.Play &&
                                 local.Hand.Cards.Count > 0;
            if (!endingTurn && !enemyTurn && playPhase && localPlayable &&
                !RunManager.Instance.ActionExecutor.IsRunning)
            {
                return true;
            }

            await sceneTree.ToSignal(sceneTree, SceneTree.SignalName.ProcessFrame);
        }

        return false;
    }

    private static async Task WaitForReplayCombatSettleAsync(SceneTree sceneTree)
    {
        if (!await WaitUntilPlayableAsync(sceneTree))
        {
            RelayLog.Warn("战斗回放结束后等待出牌阶段超时.");
        }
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
