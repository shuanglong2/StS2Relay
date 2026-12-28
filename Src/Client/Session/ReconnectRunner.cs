using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Reaction;
using MegaCrit.Sts2.Core.Nodes.Screens.Blitz;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal static class ReconnectRunner
{
    private static int _reconnecting;
    private static readonly MethodInfo? HandlePeerInputMethod =
        AccessTools.Method(typeof(PeerInputSynchronizer), "HandlePeerInputMessage");
    private static readonly MethodInfo? AddCursorMethod =
        AccessTools.Method(typeof(NRemoteMouseCursorContainer), "AddCursor");
    private static readonly MethodInfo? GetCursorMethod =
        AccessTools.Method(typeof(NRemoteMouseCursorContainer), "GetCursor");
    private static readonly FieldInfo? CursorSynchronizerField =
        AccessTools.Field(typeof(NRemoteMouseCursorContainer), "_synchronizer");
    private static readonly FieldInfo? ReactionSynchronizerField =
        AccessTools.Field(typeof(NReactionContainer), "_synchronizer");
    private static readonly FieldInfo? CursorListField =
        AccessTools.Field(typeof(NRemoteMouseCursorContainer), "_cursors");
    private static readonly FieldInfo? InputStatesField =
        AccessTools.Field(typeof(PeerInputSynchronizer), "_inputStates");
    private static readonly MethodInfo? RefreshConnectedStateMethod =
        AccessTools.Method(typeof(NMultiplayerPlayerState), "RefreshConnectedState", Type.EmptyTypes);
    private static readonly FieldInfo? IntentTargetingField =
        AccessTools.Field(typeof(NMultiplayerPlayerIntentHandler), "_targetingIndicator");
    private static int _holdVisualSync;
    private static int _menuRejoin;

    public static async Task<bool> LoadRejoinAsync(
        INetGameService netService,
        ClientRejoinResponseMessage response,
        bool allowCombatReplay = true)
    {
        RelayMessageHub.Ensure(netService);
        RoomLocationAlign.Capture();
        if (allowCombatReplay && response.combatState != null)
        {
            bool rebuilt = await CombatReplayRebuild.TryRebuildAsync(netService, response);
            if (rebuilt)
            {
                SaveTicket();
                RelayMessageHub.SendRejoinReady(netService);
                if (CombatManager.Instance.IsInProgress && NGame.Instance?.GetTree() is SceneTree replayTree)
                {
                    await CombatReplayRebuild.WaitUntilPlayableAsync(replayTree);
                    VanillaCombatReconciler.EnsureLocalPlayPhase();
                }

                return true;
            }
        }

        using (ReloadGuards.Enter())
        {
            ReconnectOverlay.Show("正在接回原对局...");
            try
            {
                NGame? game = NGame.Instance;
                if (game == null)
                {
                    return false;
                }

                HoldVisualSyncForReload();
                netService.SetBufferMessages(true);
                if (RunManager.Instance.State?.CurrentRoom != null)
                {
                    RoomLocationAlign.Capture();
                }

                ReloadGuards.CleanUpCurrentRunPreservingNetService(game, netService);
                await ReloadGuards.WaitForFreedRunAsync();

                SerializableRun workingSave = RelaySlCheckpoint.CloneSave(response.serializableRun);
                RunState runState = RunState.FromSerializable(workingSave);
                LoadRunLobby lobby = CombatReplayRebuild.CreatePopulatedLoadLobby(netService, workingSave);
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

                await PreloadManager.LoadRunAssets(runState.Players.Select(player => player.Character));
                await PreloadManager.LoadActAssets(runState.Act);
                RunManager.Instance.Launch();
                game.RootSceneContainer.SetCurrentScene(NRun.Create(runState));
                ReloadGuards.AllowNewRoomWaits();
                await RunManager.Instance.GenerateMap();

                AbstractRoom? targetRoom = RestoreSavedRoom(
                    workingSave.PreFinishedRoom,
                    runState,
                    includeCombat: response.combatState != null);
                if (response.combatState != null && targetRoom is not CombatRoom)
                {
                    targetRoom = null;
                }

                await LoadIntoSavedRoomAsync(targetRoom);
                RoomLocationAlign.Restore();
                if (CombatManager.Instance.IsInProgress && NGame.Instance?.GetTree() is SceneTree rejoinTree)
                {
                    await CombatReplayRebuild.WaitUntilPlayableAsync(rejoinTree);
                    VanillaCombatReconciler.EnsureLocalPlayPhase();
                    if (response.combatState != null)
                    {
                        VanillaCombatReconciler.ApplySnapshot(response.combatState);
                        await CombatReplayRebuild.WaitUntilPlayableAsync(rejoinTree);
                        VanillaCombatReconciler.EnsureLocalPlayPhase();
                    }
                }

                RoomLocationAlign.Restore();
                if (RunManager.Instance.MapDrawingsToLoad != null && NRun.Instance != null)
                {
                    NRun.Instance.GlobalUi.MapScreen.Drawings.LoadDrawings(RunManager.Instance.MapDrawingsToLoad);
                    RunManager.Instance.MapDrawingsToLoad = null;
                }

                RelayMessageHub.Ensure(netService);
                RestoreLiveVisualSync(netService);
                RelayMessageHub.ApplyCachedCursorSync();
                ReloadGuards.ReleaseBufferHold(netService);
                SaveTicket();
                ReconnectOverlay.Hide();
                RelayMessageHub.SendRejoinReady(netService);
                if (CombatManager.Instance.IsInProgress && NGame.Instance?.GetTree() is SceneTree readyTree)
                {
                    await CombatReplayRebuild.WaitUntilPlayableAsync(readyTree);
                    VanillaCombatReconciler.EnsureLocalPlayPhase();
                }

                return true;
            }
            catch (Exception error)
            {
                RelayLog.Error($"重连接回失败: {error}");
                RestoreLiveVisualSync(netService);
                ReconnectOverlay.Hide();
                return false;
            }
        }
    }

    internal static AbstractRoom? CreateNonCombatRoomFromHistory(RunState state) =>
        CreateRoomFromCurrentHistory(state, includeCombat: false);

    internal static async Task LoadIntoSavedRoomAsync(AbstractRoom? room)
    {
        await RunManager.Instance.LoadIntoLatestMapCoord(room);
        if (room == null)
        {
            return;
        }

        AbstractRoom? current = RunManager.Instance.State?.CurrentRoom;
        if (current != null && current.RoomType == room.RoomType)
        {
            return;
        }

        if (room is CombatRoom { IsPreFinished: true } && current is EventRoom)
        {
            return;
        }

        RelayLog.Warn($"存档房间未落地, 当前 {current?.RoomType.ToString() ?? "无"}, 目标 {room.RoomType}, 直接进入目标房间.");
        try
        {
            await RunManager.Instance.EnterRoom(room);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("already been generated", StringComparison.Ordinal))
        {
            RelayLog.Warn("目标战斗房间已经生成过敌人, 跳过重复进入.");
        }
    }

    internal static AbstractRoom? RestoreSavedRoom(
        SerializableRoom? saved,
        RunState state,
        bool includeCombat = true)
    {
        AbstractRoom? restored = TryCreateRoomFromSave(saved, state, includeCombat);
        if (restored != null)
        {
            if (!includeCombat && restored is CombatRoom combat)
            {
                if (combat.IsPreFinished)
                {
                    return combat;
                }

                return CreateNonCombatRoomFromHistory(state);
            }

            return restored;
        }

        if (includeCombat)
        {
            AbstractRoom? history = CreateRoomFromCurrentHistory(state, includeCombat: true);
            return history is CombatRoom ? history : null;
        }

        return CreateNonCombatRoomFromHistory(state);
    }

    internal static AbstractRoom? CreateRoomFromCurrentHistory(RunState state, bool includeCombat = true)
    {
        try
        {
            int actHistoryCount = state.CurrentActIndex >= 0 && state.CurrentActIndex < state.MapPointHistory.Count
                ? state.MapPointHistory[state.CurrentActIndex].Count
                : 0;
            MapPointRoomHistoryEntry? latest = state.CurrentMapPointHistoryEntry?.Rooms.LastOrDefault();
            if (latest == null &&
                state.CurrentActIndex >= 0 &&
                state.CurrentActIndex < state.MapPointHistory.Count &&
                state.MapPointHistory[state.CurrentActIndex].Count > 0)
            {
                latest = state.MapPointHistory[state.CurrentActIndex][^1].Rooms.LastOrDefault();
            }

            if (latest == null)
            {
                RelayLog.Warn($"按历史恢复房间失败: visited {state.VisitedMapCoords.Count}, history {actHistoryCount}.");
                return null;
            }

            AbstractRoom? restored = CreateRoomByType(
                latest.RoomType,
                latest.ModelId,
                state,
                includeCombat);
            if (restored == null)
            {
                RelayLog.Warn($"按历史恢复房间失败: {latest.RoomType} {latest.ModelId?.Entry ?? "无模型"}.");
            }

            return restored;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"按历史恢复房间失败: {error.Message}");
            return null;
        }
    }

    private static AbstractRoom? TryCreateRoomFromSave(
        SerializableRoom? saved,
        RunState state,
        bool includeCombat)
    {
        if (saved == null)
        {
            return null;
        }

        try
        {
            AbstractRoom? vanilla = AbstractRoom.FromSerializable(saved, state);
            if (vanilla != null)
            {
                return vanilla;
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"原版无法还原房间 {saved.RoomType}: {error.Message}");
        }

        ModelId? modelId = saved.RoomType == RoomType.Event ? saved.EventId : saved.EncounterId;
        AbstractRoom? created = CreateRoomByType(
            saved.RoomType,
            modelId,
            state,
            includeCombat && !saved.IsPreFinished);
        if (created is CombatRoom combat && saved.IsPreFinished)
        {
            combat.MarkPreFinished();
        }

        return created;
    }

    private static AbstractRoom? CreateRoomByType(
        RoomType roomType,
        ModelId? modelId,
        RunState state,
        bool includeCombat)
    {
        int actIndex = Math.Clamp(state.CurrentActIndex, 0, 2);
        return roomType switch
        {
            RoomType.Shop => new MerchantRoom(),
            RoomType.RestSite => new RestSiteRoom(),
            RoomType.Treasure => new TreasureRoom(actIndex),
            RoomType.Map => new MapRoom(),
            RoomType.Event when modelId != null => new EventRoom(ModelDb.GetById<EventModel>(modelId)),
            RoomType.Monster or RoomType.Elite or RoomType.Boss when modelId != null =>
                CreateCombatRoom(modelId, state, includeCombat),
            _ => null
        };
    }

    private static CombatRoom CreateCombatRoom(ModelId modelId, RunState state, bool includeCombat)
    {
        CombatRoom room = new(ModelDb.GetById<EncounterModel>(modelId).ToMutable(), state);
        if (!includeCombat)
        {
            room.MarkPreFinished();
        }

        return room;
    }

    internal static void HoldVisualSyncForReload() => BeginHoldVisualSync();

    internal static void RestoreVisualSyncAfterReload(INetGameService live) => RestoreLiveVisualSync(live);

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.GetRejoinMessage))]
    private static class RejoinMessagePatch
    {
        private static void Postfix(ref ClientRejoinResponseMessage __result)
        {
            try
            {
                if (CombatManager.Instance.IsInProgress &&
                    RunManager.Instance.State?.CurrentRoom is CombatRoom)
                {
                    __result.serializableRun.PreFinishedRoom = null;
                    return;
                }

                if (RelaySlCoordinator.TryGetAutoSave(out SerializableRun? autoSave) && autoSave != null)
                {
                    __result.serializableRun = autoSave;
                    __result.combatState = null;
                    return;
                }

                __result.combatState = null;
                AbstractRoom? room = RunManager.Instance.State?.CurrentRoom;
                if (room is { IsPreFinished: true } && room is CombatRoom or EventRoom)
                {
                    __result.serializableRun.PreFinishedRoom = room.ToSerializable();
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"写入重连房间快照失败: {error.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(NJoinFriendScreen), nameof(NJoinFriendScreen.JoinGameAsync))]
    private static class JoinRejoinPatch
    {
        private static bool Prefix(NJoinFriendScreen __instance, IClientConnectionInitializer connInitializer, ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            __result = JoinAndMaybeRejoinAsync(__instance, connInitializer);
            return false;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.LocalPlayerDisconnected))]
    private static class LocalDisconnectPatch
    {
        private static bool Prefix(NetErrorInfo info)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (!ShouldHoldVisualSync(info))
            {
                return true;
            }

            RelayLog.Warn($"本地连接中断, 开始自动重连: {info.GetReason()}");
            BeginHoldVisualSync();
            SaveTicket();
            _ = TryReconnectFromRunAsync();
            return false;
        }
    }

    private static async Task JoinAndMaybeRejoinAsync(NJoinFriendScreen screen, IClientConnectionInitializer initializer)
    {
        if (screen._currentJoinFlow?.NetService.IsConnected ?? false)
        {
            Log.Warn($"Tried to join game with connection {initializer} while we were already joining a game! Ignoring this attempt");
            return;
        }

        screen._loadingOverlay.Visible = true;
        JoinFlow joinFlow = screen._currentJoinFlow = new JoinFlow(new NetClientGameService(PeerVersionInfo.LocalDefault()), initializer);
        RelayMessageHub.Ensure(joinFlow.NetService);
        screen._isJoining = true;
        try
        {
            Log.Info($"Attempting to join game with connection initializer {initializer}");
            JoinResult result = await joinFlow.Begin(screen.GetTree());
            if (result.sessionState == RunSessionState.Running && result.rejoinResponse.HasValue)
            {
                SaveTicket();
                if (!await NetUpdatePump.PumpUntilAsync(
                        joinFlow.NetService,
                        () => LoadRejoinAsync(joinFlow.NetService, result.rejoinResponse.Value)))
                {
                    joinFlow.NetService.Disconnect(NetError.InternalError);
                    RelayUi.ShowMessage("重连失败", "无法从房主恢复当前对局状态, 请重试.");
                }

                return;
            }

            EnterJoinedLobby(screen, joinFlow, result);
            SaveTicket();
        }
        catch (OperationCanceledException)
        {
            Log.Warn("Joining was canceled by user");
        }
        catch (Exception error)
        {
            NetErrorInfo info;
            if (error is ClientConnectionFailedException failed)
            {
                Log.Error($"Received connection failed exception while joining game: {failed}");
                info = failed.info;
            }
            else
            {
                Log.Error($"Received unexpected exception while joining game! Disconnecting with InternalError: {error}");
                info = new NetErrorInfo(NetError.InternalError, selfInitiated: false);
            }

            NErrorPopup? popup = NErrorPopup.Create(info);
            if (popup != null)
            {
                NModalContainer.Instance!.Add(popup);
            }
        }
        finally
        {
            if (screen._currentJoinFlow == joinFlow)
            {
                screen._isJoining = false;
                if (GodotObject.IsInstanceValid(screen))
                {
                    screen._loadingOverlay.Visible = false;
                }
            }
        }
    }

    private static void EnterJoinedLobby(NJoinFriendScreen screen, JoinFlow joinFlow, JoinResult result)
    {
        if (result.sessionState == RunSessionState.InLobby)
        {
            if (result.isCustom)
            {
                NCustomRunScreen custom = screen._stack!.GetSubmenuType<NCustomRunScreen>();
                custom.InitializeMultiplayerAsClient(joinFlow.NetService, result.joinResponse!.Value);
                screen._stack.Push(custom);
                return;
            }

            if (result.gameMode == GameMode.Standard)
            {
                NCharacterSelectScreen select = screen._stack!.GetSubmenuType<NCharacterSelectScreen>();
                select.InitializeMultiplayerAsClient(joinFlow.NetService, result.joinResponse!.Value);
                screen._stack.Push(select);
                return;
            }

            if (result.gameMode == GameMode.Daily)
            {
                NDailyRunScreen daily = screen._stack!.GetSubmenuType<NDailyRunScreen>();
                daily.InitializeMultiplayerAsClient(joinFlow.NetService, result.joinResponse!.Value);
                screen._stack.Push(daily);
                return;
            }

            if (result.gameMode == GameMode.Blitz)
            {
                NBlitzScreen blitz = screen._stack!.GetSubmenuType<NBlitzScreen>();
                blitz.InitializeMultiplayerAsClient(joinFlow.NetService, result.joinResponse!.Value);
                screen._stack.Push(blitz);
                return;
            }

            if (result.gameMode != GameMode.Dread)
            {
                throw new ArgumentOutOfRangeException(nameof(result.gameMode), result.gameMode, "Invalid game mode!");
            }

            NDreadScreen dread = screen._stack!.GetSubmenuType<NDreadScreen>();
            dread.InitializeMultiplayerAsClient(joinFlow.NetService, result.joinResponse!.Value);
            screen._stack.Push(dread);
            return;
        }

        if (result.sessionState == RunSessionState.InLoadedLobby)
        {
            if (result.isCustom)
            {
                NCustomRunLoadScreen customLoad = screen._stack!.GetSubmenuType<NCustomRunLoadScreen>();
                customLoad.InitializeAsClient(joinFlow.NetService, result.loadJoinResponse!.Value);
                screen._stack.Push(customLoad);
                return;
            }

            if (result.gameMode is GameMode.Standard or GameMode.Blitz or GameMode.Dread)
            {
                NMultiplayerLoadGameScreen load = screen._stack!.GetSubmenuType<NMultiplayerLoadGameScreen>();
                load.InitializeAsClient(joinFlow.NetService, result.loadJoinResponse!.Value);
                screen._stack.Push(load);
                return;
            }

            if (result.gameMode != GameMode.Daily)
            {
                throw new ArgumentOutOfRangeException(nameof(result.gameMode), result.gameMode, "Invalid game mode!");
            }

            NDailyRunLoadScreen dailyLoad = screen._stack!.GetSubmenuType<NDailyRunLoadScreen>();
            dailyLoad.InitializeAsClient(joinFlow.NetService, result.loadJoinResponse!.Value);
            screen._stack.Push(dailyLoad);
            return;
        }

        if (result.sessionState == RunSessionState.Running)
        {
            NErrorPopup? popup = NErrorPopup.Create(new NetErrorInfo(NetError.RunInProgress, selfInitiated: false));
            if (popup != null)
            {
                NModalContainer.Instance!.Add(popup);
            }

            joinFlow.NetService.Disconnect(NetError.RunInProgress);
        }
    }

    internal static bool CanHotSwapLiveCombat()
    {
        try
        {
            if (!CombatManager.Instance.IsInProgress)
            {
                return false;
            }

            Player? me = LocalContext.GetMe(RunManager.Instance.State);
            PlayerCombatState? combat = me?.PlayerCombatState;
            if (combat == null)
            {
                return false;
            }

            if (combat.Phase != PlayerTurnPhase.Play || combat.Hand.Cards.Count == 0)
            {
                return false;
            }

            if (RunManager.Instance.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
            {
                return false;
            }

            return TurnLoopAlive();
        }
        catch
        {
            return false;
        }
    }

    internal static bool TurnLoopAlive()
    {
        try
        {
            Task? loop = CombatManager.Instance.DebugOnlyCurrentTurnLoopTask;
            return loop != null && !loop.IsCompleted && !loop.IsFaulted && !loop.IsCanceled;
        }
        catch
        {
            return false;
        }
    }

    private static bool AttachRejoinService(INetGameService freshService, SerializableRun save)
    {
        INetGameService? live = RunManager.Instance.NetService;
        if (live == null || !NetServiceSwapper.TryAttachClient(live, freshService))
        {
            return false;
        }

        RestoreClientLobbyRoster(live, save);
        return true;
    }

    internal static bool ShouldHoldVisualSync(NetErrorInfo info)
    {
        if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return false;
        }

        NetError reason = info.GetReason();
        if (info.SelfInitiated ||
            reason is NetError.Quit
                or NetError.QuitGameOver
                or NetError.HostAbandoned
                or NetError.Kicked
                or NetError.VersionMismatch
                or NetError.ModMismatch
                or NetError.InvalidJoin
                or NetError.RunInProgress)
        {
            return false;
        }

        if (!RunManager.Instance.IsInProgress ||
            RunManager.Instance.IsAbandoned ||
            RunManager.Instance.State?.IsGameOver == true)
        {
            return false;
        }

        return true;
    }

    private static void RestoreLiveVisualSync(INetGameService live)
    {
        try
        {
            NGame? game = NGame.Instance;
            RunLobby? lobby = RunManager.Instance.RunLobby;
            PeerInputSynchronizer? sync = RunManager.Instance.InputSynchronizer;
            if (game == null || lobby == null || sync == null)
            {
                return;
            }

            object? cursorSync = CursorSynchronizerField?.GetValue(game.RemoteCursorContainer);
            if (!ReferenceEquals(cursorSync, sync))
            {
                game.RemoteCursorContainer.Initialize(sync, lobby.PlayerIds);
            }

            // Origin 的 Initialize 不会使用 connectedPlayerIds. 光标只在 StateAdded 时创建.
            // 已有输入状态不会再发 StateAdded, 所以这里只给现存远端状态补光标节点.
            RecreateCursorsForExistingStates(game.RemoteCursorContainer, sync);
            game.RemoteCursorContainer.ForceUpdateAllCursors();

            object? reactionSync = ReactionSynchronizerField?.GetValue(game.ReactionContainer);
            if (reactionSync == null)
            {
                game.ReactionContainer.InitializeNetworking(live);
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"恢复光标与表情同步失败: {error.Message}");
        }
        finally
        {
            EndHoldVisualSync();
        }
    }

    private static void RecreateCursorsForExistingStates(
        NRemoteMouseCursorContainer container,
        PeerInputSynchronizer sync)
    {
        if (AddCursorMethod == null || InputStatesField?.GetValue(sync) is not System.Collections.IEnumerable states)
        {
            return;
        }

        ulong localId = sync.NetService.NetId;
        foreach (object state in states)
        {
            object? rawId = AccessTools.Field(state.GetType(), "playerId")?.GetValue(state);
            if (rawId is not ulong playerId || playerId == localId)
            {
                continue;
            }

            if (FindCursor(container, playerId) == null)
            {
                AddCursorMethod.Invoke(container, new object[] { playerId });
            }
        }
    }

    private static object? FindCursor(NRemoteMouseCursorContainer container, ulong playerId)
    {
        if (GetCursorMethod != null)
        {
            return GetCursorMethod.Invoke(container, new object[] { playerId });
        }

        if (CursorListField?.GetValue(container) is not System.Collections.IEnumerable cursors)
        {
            return null;
        }

        foreach (object cursor in cursors)
        {
            object? rawId = AccessTools.Property(cursor.GetType(), "PlayerId")?.GetValue(cursor);
            if (rawId is ulong id && id == playerId)
            {
                return cursor;
            }
        }

        return null;
    }

    private static void BeginHoldVisualSync() => Interlocked.Exchange(ref _holdVisualSync, 1);

    private static void EndHoldVisualSync() => Interlocked.Exchange(ref _holdVisualSync, 0);

    private static bool IsHoldingVisualSync() => Volatile.Read(ref _holdVisualSync) != 0;

    [HarmonyPatch(typeof(NRemoteMouseCursorContainer), "NetServiceDisconnected")]
    private static class CursorDisconnectHoldPatch
    {
        private static bool Prefix(NetErrorInfo __0)
        {
            if (!ShouldHoldVisualSync(__0) && !IsHoldingVisualSync())
            {
                return true;
            }

            BeginHoldVisualSync();
            return false;
        }
    }

    [HarmonyPatch(typeof(NReactionContainer), "NetServiceDisconnected")]
    private static class ReactionDisconnectHoldPatch
    {
        private static bool Prefix(NetErrorInfo __0)
        {
            if (!ShouldHoldVisualSync(__0) && !IsHoldingVisualSync())
            {
                return true;
            }

            BeginHoldVisualSync();
            return false;
        }
    }

    [HarmonyPatch(typeof(PeerInputSynchronizer), nameof(PeerInputSynchronizer.OnPlayerDisconnected))]
    private static class PeerInputDisconnectHoldPatch
    {
        private static bool Prefix() => !IsHoldingVisualSync();
    }

    [HarmonyPatch(typeof(NRemoteMouseCursorContainer), "AddCursor")]
    private static class CursorAddIdempotentPatch
    {
        private static bool Prefix(NRemoteMouseCursorContainer __instance, ulong playerId)
        {
            return FindCursor(__instance, playerId) == null;
        }
    }

    [HarmonyPatch(typeof(NRemoteMouseCursorContainer), "OnInputStateChanged")]
    private static class CursorStateChangedSafePatch
    {
        private static bool Prefix(NRemoteMouseCursorContainer __instance, ulong playerId)
        {
            if (!GodotObject.IsInstanceValid(__instance) ||
                CursorSynchronizerField?.GetValue(__instance) is not PeerInputSynchronizer sync)
            {
                return false;
            }

            if (playerId == sync.NetService.NetId)
            {
                return true;
            }

            if (FindCursor(__instance, playerId) == null)
            {
                try
                {
                    AddCursorMethod?.Invoke(__instance, new object[] { playerId });
                }
                catch
                {
                    return false;
                }
            }

            return FindCursor(__instance, playerId) != null;
        }
    }

    [HarmonyPatch(typeof(NMultiplayerPlayerIntentHandler), "OnPeerInputStateChanged")]
    private static class IntentStateChangedSafePatch
    {
        private static bool Prefix(NMultiplayerPlayerIntentHandler __instance)
        {
            if (!GodotObject.IsInstanceValid(__instance) || !__instance.IsInsideTree())
            {
                return false;
            }

            object? indicator = IntentTargetingField?.GetValue(__instance);
            return indicator is not GodotObject godotIndicator || GodotObject.IsInstanceValid(godotIndicator);
        }
    }

    [HarmonyPatch(typeof(NMultiplayerPlayerIntentHandler), "OnHoverChanged")]
    private static class IntentHoverChangedSafePatch
    {
        private static bool Prefix(NMultiplayerPlayerIntentHandler __instance)
        {
            return GodotObject.IsInstanceValid(__instance) && __instance.IsInsideTree();
        }
    }

    [HarmonyPatch(typeof(RunLobby), "OnDisconnected")]
    private static class ClientLobbyDisconnectPatch
    {
        private static void Postfix(NetErrorInfo __0)
        {
            INetGameService? live = RunManager.Instance.NetService;
            if (live == null || live.Type != NetGameType.Client || !ShouldHoldVisualSync(__0))
            {
                return;
            }

            RestoreClientLobbyRosterFromRun(live);
        }
    }

    private static void RestoreClientLobbyRoster(INetGameService liveService, SerializableRun save)
    {
        try
        {
            RunLobby? lobby = RunManager.Instance.RunLobby;
            if (lobby == null)
            {
                return;
            }

            bool isModded = liveService.LocalVersion.IsModded();
            foreach (SerializablePlayer saved in save.Players)
            {
                AddLobbyPlayer(lobby, saved.NetId, isModded);
            }

            RefreshLobbyConnectedUi();
        }
        catch (Exception error)
        {
            RelayLog.Warn($"恢复客机大厅成员列表失败: {error.Message}");
        }
    }

    private static void RestoreClientLobbyRosterFromRun(INetGameService liveService)
    {
        try
        {
            RunLobby? lobby = RunManager.Instance.RunLobby;
            RunState? state = RunManager.Instance.State;
            if (lobby == null || state == null)
            {
                return;
            }

            bool isModded = liveService.LocalVersion.IsModded();
            foreach (Player player in state.Players)
            {
                AddLobbyPlayer(lobby, player.NetId, isModded);
            }

            RefreshLobbyConnectedUi();
        }
        catch (Exception error)
        {
            RelayLog.Warn($"恢复客机大厅成员列表失败: {error.Message}");
        }
    }

    private static void AddLobbyPlayer(RunLobby lobby, ulong netId, bool isModded)
    {
        if (lobby.Players.Any(existing => existing.id == netId))
        {
            return;
        }

        lobby.Players.Add(new RunLobbyPlayer
        {
            id = netId,
            isModded = isModded
        });
    }

    private static void RefreshLobbyConnectedUi()
    {
        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container == null || RefreshConnectedStateMethod == null)
        {
            return;
        }

        foreach (Node child in container.GetChildren())
        {
            if (child is NMultiplayerPlayerState state)
            {
                RefreshConnectedStateMethod.Invoke(state, null);
            }
        }
    }

    private static async Task TryReconnectFromRunAsync()
    {
        if (Interlocked.CompareExchange(ref _reconnecting, 1, 0) != 0)
        {
            return;
        }

        ReconnectOverlay.Show("连接中断, 正在重连...");
        HoldLease? lease = SessionCoordinator.Acquire(
            CombatSeatRetainer.InCombat() ? HoldKind.CombatReconnectHold : HoldKind.SceneReloading);
        ReconnectTicket ticket = ReconnectTicketStore.Load() ?? BuildTicketFromConfig();
        ReconnectTicketStore.Save(ticket);
        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(RelayConstants.FreezeWaitSeconds);
            int attempt = 0;
            while (DateTime.UtcNow < deadline)
            {
                attempt++;
                ReconnectOverlay.Show($"连接中断, 正在重连... 第 {attempt} 次");
                JoinFlow? joinFlow = null;
                try
                {
                    IClientConnectionInitializer initializer = CreateInitializer(ticket);
                    joinFlow = new JoinFlow(
                        new NetClientGameService(PeerVersionInfo.LocalDefault()),
                        initializer);
                    RelayMessageHub.Ensure(joinFlow.NetService);
                    joinFlow.CancelToken.CancelAfter(TimeSpan.FromSeconds(12));
                    JoinResult result = await joinFlow.Begin(NGame.Instance?.GetTree());
                    if (result.sessionState == RunSessionState.Running && result.rejoinResponse.HasValue)
                    {
                        ClientRejoinResponseMessage rejoin = result.rejoinResponse.Value;
                        if (CombatSeatRetainer.InCombat() &&
                            RunManager.Instance.IsInProgress &&
                            rejoin.combatState != null &&
                            CanHotSwapLiveCombat() &&
                            AttachRejoinService(joinFlow.NetService, rejoin.serializableRun))
                        {
                            INetGameService live = RunManager.Instance.NetService!;
                            RestoreLiveVisualSync(live);
                            RelayMessageHub.ApplyCachedCursorSync();
                            bool synced = VanillaCombatReconciler.MatchesCurrentState(rejoin.combatState);
                            if (!synced)
                            {
                                RelayLog.Warn("热替换后战斗状态与主机不一致, 改为战斗回放.");
                            }

                            if (!synced)
                            {
                                lease?.Dispose();
                                lease = null;
                                synced = await CombatReplayRebuild.TryRebuildAsync(live, rejoin);
                            }

                            if (!synced)
                            {
                                RelayLog.Warn("战中重连未能同步战斗, 改为整局重载.");
                                bool loaded = await NetUpdatePump.PumpUntilAsync(
                                    live,
                                    () => LoadRejoinAsync(live, rejoin, allowCombatReplay: false));
                                if (!loaded)
                                {
                                    live.Disconnect(NetError.InternalError, now: true);
                                    if (NGame.Instance != null)
                                    {
                                        await NGame.Instance.ReturnToMainMenu();
                                    }

                                    RelayUi.ShowMessage("重连失败", "战中重连重载失败, 已返回主菜单.");
                                }

                                return;
                            }

                            SaveTicket();
                            ReconnectOverlay.Hide();
                            RelayMessageHub.SendRejoinReady(live);
                            if (CombatManager.Instance.IsInProgress && NGame.Instance?.GetTree() is SceneTree hotSwapTree)
                            {
                                await CombatReplayRebuild.WaitUntilPlayableAsync(hotSwapTree);
                                VanillaCombatReconciler.EnsureLocalPlayPhase();
                            }

                            if (CombatManager.Instance.IsInProgress &&
                                (!TurnLoopAlive() || !CanHotSwapLiveCombat()))
                            {
                                RelayLog.Warn("热替换后战斗回合循环已中断, 改为战斗回放.");
                                lease?.Dispose();
                                lease = null;
                                bool rebuilt = await CombatReplayRebuild.TryRebuildAsync(live, rejoin);
                                if (!rebuilt)
                                {
                                    RelayLog.Warn("战中重连未能同步战斗, 改为整局重载.");
                                    bool loaded = await NetUpdatePump.PumpUntilAsync(
                                        live,
                                        () => LoadRejoinAsync(live, rejoin, allowCombatReplay: false));
                                    if (!loaded)
                                    {
                                        live.Disconnect(NetError.InternalError, now: true);
                                        if (NGame.Instance != null)
                                        {
                                            await NGame.Instance.ReturnToMainMenu();
                                        }

                                        RelayUi.ShowMessage("重连失败", "战中重连重载失败, 已返回主菜单.");
                                    }
                                }

                                return;
                            }

                            RelayLog.Info("战中重连已热替换客机连接.");
                            return;
                        }

                        lease?.Dispose();
                        lease = null;
                        bool ok = await NetUpdatePump.PumpUntilAsync(
                            joinFlow.NetService,
                            () => LoadRejoinAsync(joinFlow.NetService, rejoin));
                        if (!ok)
                        {
                            joinFlow.NetService.Disconnect(NetError.InternalError, now: true);
                            if (NGame.Instance != null)
                            {
                                await NGame.Instance.ReturnToMainMenu();
                            }

                            RelayUi.ShowMessage("重连失败", "接回对局状态失败, 已返回主菜单.");
                        }

                        return;
                    }

                    joinFlow.NetService.Disconnect(NetError.CancelledJoin, now: true);
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"重连尝试 {attempt} 失败: {error.Message}");
                    try
                    {
                        joinFlow?.NetService.Disconnect(NetError.CancelledJoin, now: true);
                    }
                    catch
                    {
                    }
                }

                int delayMs = Math.Min(5000, 1000 * Math.Min(attempt, 5));
                TimeSpan remain = deadline - DateTime.UtcNow;
                if (remain <= TimeSpan.Zero)
                {
                    break;
                }

                await Task.Delay(remain < TimeSpan.FromMilliseconds(delayMs) ? remain : TimeSpan.FromMilliseconds(delayMs));
            }

            ReconnectOverlay.Hide();
            lease?.Dispose();
            lease = null;
            if (NGame.Instance != null)
            {
                await NGame.Instance.ReturnToMainMenu();
            }

            RelayUi.ShowMessage("重连超时", "自动重连已超时, 你仍可在加入房间界面重新加入对局.");
        }
        finally
        {
            lease?.Dispose();
            EndHoldVisualSync();
            Interlocked.Exchange(ref _reconnecting, 0);
        }
    }

    internal static void SaveTicket()
    {
        ReconnectTicketStore.Save(BuildTicketFromConfig());
    }

    private static ReconnectTicket BuildTicketFromConfig()
    {
        string roomId = string.Empty;
        string roomCode = string.Empty;
        try
        {
            roomId = RunManager.Instance.NetService?.GetRawLobbyIdentifier() ?? string.Empty;
        }
        catch
        {
        }

        if (RelayConfig.Mode == LinkMode.Relay)
        {
            if (!string.IsNullOrWhiteSpace(RelayLobbyIdentity.RoomId))
            {
                roomId = RelayLobbyIdentity.RoomId;
            }

            roomCode = RelayLobbyIdentity.RoomCode;
            if (string.IsNullOrWhiteSpace(roomCode) &&
                roomId.Length == RelayConstants.RoomCodeLength)
            {
                roomCode = roomId;
            }
        }

        return new ReconnectTicket
        {
            Mode = RelayConfig.Mode.ToString(),
            Host = RelayConfig.Mode == LinkMode.Relay ? RelayConfig.ServerHost : RelayConfig.DirectHost,
            Port = RelayConfig.Mode == LinkMode.Relay ? RelayConfig.ServerPort : RelayConfig.DirectPort,
            RoomId = roomId,
            RoomCode = roomCode,
            NetId = RelayConfig.GetOrCreateClientNetId(),
            Nickname = RelayConfig.EffectiveNickname,
            StartTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            IsHost = DetectIsHost(),
            RoomIndex = ReadRoomIndex(),
            NextRoomId = ReadNextRoomId()
        };
    }

    private static int? ReadRoomIndex()
    {
        try
        {
            return RunManager.Instance?.State?.CurrentRoom?.Id;
        }
        catch
        {
            return null;
        }
    }

    private static int? ReadNextRoomId()
    {
        try
        {
            return RunManager.Instance?.State?.NextRoomId;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryAutoRejoinFromMenu()
    {
        if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return false;
        }

        if (RunManager.Instance?.IsInProgress == true)
        {
            return false;
        }

        ReconnectTicket? ticket = ReconnectTicketStore.Load();
        if (ticket == null || ticket.IsHost || !IsFreshTicket(ticket))
        {
            if (ticket != null && !IsFreshTicket(ticket))
            {
                ReconnectTicketStore.Clear();
            }

            return false;
        }

        if (string.IsNullOrWhiteSpace(ticket.RoomId) && string.IsNullOrWhiteSpace(ticket.RoomCode))
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _menuRejoin, 1, 0) != 0)
        {
            return true;
        }

        _ = AutoRejoinFromMenuAsync(ticket);
        return true;
    }

    [HarmonyPatch(typeof(NMainMenu), "_Ready")]
    private static class MainMenuAutoRejoinPatch
    {
        private static void Postfix()
        {
            TryAutoRejoinFromMenu();
        }
    }

    [HarmonyPatch(typeof(NRun), "_Ready")]
    private static class RunReadySaveTicketPatch
    {
        private static void Postfix()
        {
            if (ModGuard.AllowsGameplay && RelayConfig.Enabled)
            {
                SaveTicket();
            }
        }
    }

    private static async Task AutoRejoinFromMenuAsync(ReconnectTicket ticket)
    {
        try
        {
            RelayLog.Info($"发现重连票据, 准备自动回到房间 {ticket.RoomCode}{ticket.RoomId}.");
            for (int attempt = 0; attempt < 40; attempt++)
            {
                NMainMenu? menu = NGame.Instance?.MainMenu;
                if (menu != null && GodotObject.IsInstanceValid(menu))
                {
                    NJoinFriendScreen screen = menu.OpenMultiplayerSubmenu().OnJoinFriendsPressed();
                    IClientConnectionInitializer initializer = CreateInitializer(ticket);
                    await screen.JoinGameAsync(initializer);
                    for (int wait = 0; wait < 40; wait++)
                    {
                        if (RunManager.Instance?.IsInProgress == true || FindSelectScreen() != null)
                        {
                            SaveTicket();
                            return;
                        }

                        await Task.Delay(250);
                    }
                }

                await Task.Delay(500);
            }

            RelayLog.Warn("主菜单自动重连超时.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"主菜单自动重连失败: {error.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _menuRejoin, 0);
        }
    }

    private static NCharacterSelectScreen? FindSelectScreen()
    {
        NMainMenu? menu = NGame.Instance?.MainMenu;
        return menu?.SubmenuStack.Peek() as NCharacterSelectScreen;
    }

    private static bool IsFreshTicket(ReconnectTicket ticket)
    {
        if (ticket.StartTime <= 0)
        {
            return false;
        }

        long age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ticket.StartTime;
        return age >= 0 && age <= 15 * 60;
    }

    private static bool DetectIsHost()
    {
        try
        {
            INetGameService? service = RunManager.Instance?.NetService;
            if (service is NetHostGameService)
            {
                return true;
            }

            NMainMenu? menu = NGame.Instance?.MainMenu;
            if (menu?.SubmenuStack.Peek() is NCharacterSelectScreen select &&
                select.Lobby?.NetService is NetHostGameService)
            {
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static IClientConnectionInitializer CreateInitializer(ReconnectTicket ticket)
    {
        LinkMode mode = Enum.TryParse(ticket.Mode, ignoreCase: true, out LinkMode parsedMode)
            ? parsedMode
            : RelayConfig.Mode;
        if (mode == LinkMode.Relay)
        {
            RelayRoomInfo room = new(
                ticket.RoomId,
                ticket.Nickname + "的房间",
                ticket.Nickname,
                1,
                4,
                true,
                Array.Empty<RelayPlayerInfo>(),
                Array.Empty<RelaySavedSlot>(),
                ticket.RoomCode,
                true,
                true);
            string serverHost = string.IsNullOrWhiteSpace(ticket.Host) ? RelayConfig.ServerHost : ticket.Host;
            int serverPort = ticket.Port > 0 ? ticket.Port : RelayConfig.ServerPort;
            return new RelayClientInitializer(room, ticket.NetId, ticket.Nickname, serverHost, serverPort);
        }

        if (mode == LinkMode.Steam)
        {
            if (ulong.TryParse(ticket.RoomId, out ulong lobbyId) && lobbyId != 0)
            {
                return SteamClientConnectionInitializer.FromLobby(lobbyId);
            }

            throw new InvalidOperationException("Steam 重连票据缺少大厅 ID.");
        }

        string host = string.IsNullOrWhiteSpace(ticket.Host) ? RelayConfig.DirectHost : ticket.Host;
        int port = ticket.Port > 0 ? ticket.Port : RelayConfig.DirectPort;
        return new DirectClientInitializer(host, port, ticket.NetId);
    }
}
