using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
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
    private static readonly MethodInfo? RefreshConnectedStateMethod =
        AccessTools.Method(typeof(NMultiplayerPlayerState), "RefreshConnectedState", Type.EmptyTypes);
    private static MessageHandlerDelegate<PeerInputMessage>? _peerInputHandler;
    private static PeerInputSynchronizer? _boundPeerInput;

    public static async Task<bool> LoadRejoinAsync(INetGameService netService, ClientRejoinResponseMessage response)
    {
        RelayMessageHub.Ensure(netService);
        if (response.combatState != null)
        {
            bool rebuilt = await CombatReplayRebuild.TryRebuildAsync(netService, response);
            if (rebuilt)
            {
                ReconnectTicketStore.Clear();
                SessionCoordinator.Release(HoldKind.CombatReconnectHold);
                RelayMessageHub.SendRejoinReady(netService);
            }

            return rebuilt;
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

                netService.SetBufferMessages(true);
                if (RunManager.Instance.State != null)
                {
                    using (RelayMessageHub.ProtectService(netService))
                    {
                        RunManager.Instance.CleanUp(graceful: false);
                    }
                }

                RunState runState = RunState.FromSerializable(response.serializableRun);
                LoadRunLobby lobby = CombatReplayRebuild.CreatePopulatedLoadLobby(netService, response.serializableRun);
                try
                {
                    await RunManager.Instance.SetUpSavedMultiplayer(runState, lobby);
                }
                finally
                {
                    lobby.CleanUp(disconnectSession: false);
                }

                ReloadGuards.AlignNumReloads(response.serializableRun.NumReloads);
                RunManager.Instance.CombatStateSynchronizer.IsDisabled = true;

                await PreloadManager.LoadRunAssets(runState.Players.Select(player => player.Character));
                await PreloadManager.LoadActAssets(runState.Act);
                RunManager.Instance.Launch();
                netService.SetBufferMessages(true);
                game.RootSceneContainer.SetCurrentScene(NRun.Create(runState));
                await RunManager.Instance.GenerateMap();

                AbstractRoom? targetRoom = AbstractRoom.FromSerializable(response.serializableRun.PreFinishedRoom, runState)
                    ?? CreateNonCombatRoomFromHistory(runState);
                await RunManager.Instance.LoadIntoLatestMapCoord(targetRoom);
                if (RunManager.Instance.MapDrawingsToLoad != null && NRun.Instance != null)
                {
                    NRun.Instance.GlobalUi.MapScreen.Drawings.LoadDrawings(RunManager.Instance.MapDrawingsToLoad);
                    RunManager.Instance.MapDrawingsToLoad = null;
                }

                if (RunManager.Instance.RunLobby != null)
                {
                    game.RemoteCursorContainer.Initialize(
                        RunManager.Instance.InputSynchronizer,
                        RunManager.Instance.RunLobby.PlayerIds);
                    EnsureRemoteCursors(game.RemoteCursorContainer, RunManager.Instance.RunLobby.PlayerIds);
                    game.ReactionContainer.InitializeNetworking(netService);
                }

                RelayMessageHub.ApplyCachedCursorSync();
                netService.SetBufferMessages(false);
                ReconnectTicketStore.Clear();
                ReconnectOverlay.Hide();
                SessionCoordinator.Release(HoldKind.CombatReconnectHold);
                RelayMessageHub.SendRejoinReady(netService);
                return true;
            }
            catch (Exception error)
            {
                RelayLog.Error($"重连接回失败: {error}");
                ReconnectOverlay.Hide();
                return false;
            }
        }
    }

    private static AbstractRoom? CreateNonCombatRoomFromHistory(RunState state)
    {
        try
        {
            MapPointRoomHistoryEntry? latest = state.CurrentMapPointHistoryEntry?.Rooms.LastOrDefault();
            if (latest == null)
            {
                return null;
            }

            return latest.RoomType switch
            {
                RoomType.Shop => new MerchantRoom(),
                RoomType.RestSite => new RestSiteRoom(),
                RoomType.Treasure => new TreasureRoom(state.CurrentActIndex),
                RoomType.Map => new MapRoom(),
                RoomType.Event when latest.ModelId != null => new EventRoom(ModelDb.GetById<EventModel>(latest.ModelId)),
                _ => null
            };
        }
        catch (Exception error)
        {
            RelayLog.Warn($"按历史恢复非战斗房间失败: {error.Message}");
            return null;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.GetRejoinMessage))]
    private static class RejoinMessagePatch
    {
        private static void Postfix(ref ClientRejoinResponseMessage __result)
        {
            try
            {
                if (CombatManager.Instance.IsInProgress)
                {
                    __result.serializableRun.PreFinishedRoom = null;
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
            if (cursorSync == null)
            {
                RebindPeerInputHandler(live, sync);
                game.RemoteCursorContainer.Initialize(sync, lobby.PlayerIds);
            }

            EnsureRemoteCursors(game.RemoteCursorContainer, lobby.PlayerIds);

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
    }

    private static void RebindPeerInputHandler(INetGameService live, PeerInputSynchronizer sync)
    {
        if (HandlePeerInputMethod == null)
        {
            return;
        }

        if (_peerInputHandler != null)
        {
            live.UnregisterMessageHandler(_peerInputHandler);
        }

        _boundPeerInput = sync;
        _peerInputHandler = (MessageHandlerDelegate<PeerInputMessage>)Delegate.CreateDelegate(
            typeof(MessageHandlerDelegate<PeerInputMessage>),
            sync,
            HandlePeerInputMethod);
        live.RegisterMessageHandler(_peerInputHandler);
    }

    private static void EnsureRemoteCursors(NRemoteMouseCursorContainer container, IEnumerable<ulong> playerIds)
    {
        if (AddCursorMethod == null)
        {
            return;
        }

        foreach (ulong playerId in playerIds)
        {
            AddCursorMethod.Invoke(container, new object[] { playerId });
        }
    }

    [HarmonyPatch(typeof(NRemoteMouseCursorContainer), "NetServiceDisconnected")]
    private static class CursorDisconnectHoldPatch
    {
        private static bool Prefix(NetErrorInfo __0) => !ShouldHoldVisualSync(__0);
    }

    [HarmonyPatch(typeof(NReactionContainer), "NetServiceDisconnected")]
    private static class ReactionDisconnectHoldPatch
    {
        private static bool Prefix(NetErrorInfo __0) => !ShouldHoldVisualSync(__0);
    }

    [HarmonyPatch(typeof(NRemoteMouseCursorContainer), "OnInputStateChanged")]
    private static class CursorStateChangedPatch
    {
        private static void Prefix(NRemoteMouseCursorContainer __instance, ulong playerId)
        {
            try
            {
                if (CursorSynchronizerField?.GetValue(__instance) is not PeerInputSynchronizer sync ||
                    playerId == sync.NetService.NetId ||
                    GetCursorMethod == null ||
                    AddCursorMethod == null)
                {
                    return;
                }

                if (GetCursorMethod.Invoke(__instance, new object[] { playerId }) == null)
                {
                    AddCursorMethod.Invoke(__instance, new object[] { playerId });
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"补齐远端光标失败: {error.Message}");
            }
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
                            AttachRejoinService(joinFlow.NetService, rejoin.serializableRun))
                        {
                            INetGameService live = RunManager.Instance.NetService!;
                            RestoreLiveVisualSync(live);
                            RelayMessageHub.ApplyCachedCursorSync();
                            if (!VanillaCombatReconciler.MatchesCurrentState(rejoin.combatState) &&
                                !VanillaCombatReconciler.ApplySnapshot(rejoin.combatState))
                            {
                                lease.Dispose();
                                lease = null;
                                await CombatReplayRebuild.TryRebuildAsync(live, rejoin);
                            }

                            ReconnectTicketStore.Clear();
                            ReconnectOverlay.Hide();
                            RelayMessageHub.SendRejoinReady(live);
                            RelayLog.Info("战中重连已热替换客机连接.");
                            return;
                        }

                        lease.Dispose();
                        lease = null;
                        await NetUpdatePump.PumpUntilAsync(
                            joinFlow.NetService,
                            () => LoadRejoinAsync(joinFlow.NetService, rejoin));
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
            StartTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
    }

    private static IClientConnectionInitializer CreateInitializer(ReconnectTicket ticket)
    {
        if (RelayConfig.Mode == LinkMode.Relay)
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
            return new RelayClientInitializer(room, ticket.NetId, ticket.Nickname);
        }

        if (RelayConfig.Mode == LinkMode.Steam)
        {
            if (ulong.TryParse(ticket.RoomId, out ulong lobbyId) && lobbyId != 0)
            {
                return SteamClientConnectionInitializer.FromLobby(lobbyId);
            }

            throw new InvalidOperationException("Steam 重连票据缺少大厅 ID.");
        }

        return new DirectClientInitializer(ticket.Host, ticket.Port, ticket.NetId);
    }
}
