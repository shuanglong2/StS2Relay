using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.Blitz;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal static class ReconnectRunner
{
    public static async Task<bool> LoadRejoinAsync(INetGameService netService, ClientRejoinResponseMessage response)
    {
        using (ReloadGuards.Enter())
        {
            ReconnectOverlay.Show("正在接回原对局...");
            try
            {
                netService.SetBufferMessages(true);
                RunState runState = RunState.FromSerializable(response.serializableRun);
                LoadRunLobby lobby = new(netService, new SilentLoadListener(), response.serializableRun);
                await RunManager.Instance.SetUpSavedMultiplayer(runState, lobby);
                ReloadGuards.AlignNumReloads(response.serializableRun.NumReloads);
                RunManager.Instance.CombatStateSynchronizer.IsDisabled = true;
                await NGame.Instance!.LoadRun(runState, response.serializableRun.PreFinishedRoom);
                if (RunManager.Instance.RunLobby != null)
                {
                    NGame.Instance.RemoteCursorContainer.Initialize(
                        RunManager.Instance.InputSynchronizer,
                        RunManager.Instance.RunLobby.PlayerIds);
                    NGame.Instance.ReactionContainer.InitializeNetworking(netService);
                }

                if (response.combatState != null)
                {
                    ReconnectOverlay.Show("正在原位同步战斗...");
                    if (!VanillaCombatReconciler.ApplySnapshot(response.combatState))
                    {
                        ReconnectOverlay.Show("原位同步失败, 正在 4 倍速回放...");
                        await CombatReplayRebuild.TryRebuildAsync(netService, response);
                    }
                }

                netService.SetBufferMessages(false);
                ReconnectTicketStore.Clear();
                ReconnectOverlay.Hide();
                SessionCoordinator.Release(HoldKind.CombatReconnectHold);
                return true;
            }
            catch (Exception error)
            {
                RelayLog.Error($"重连接回失败: {error}");
                ReconnectOverlay.Show("接回失败, 将尝试战斗回放重建.");
                return await CombatReplayRebuild.TryRebuildAsync(netService, response);
            }
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.GetRejoinMessage))]
    private static class RejoinMessagePatch
    {
        private static void Postfix(ref ClientRejoinResponseMessage __result)
        {
            try
            {
                if (!CombatManager.Instance.IsInProgress)
                {
                    return;
                }

                AbstractRoom? room = RunManager.Instance.State?.CurrentRoom;
                if (room != null)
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

            if (info.GetReason() is NetError.Quit or NetError.QuitGameOver)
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
        screen._isJoining = true;
        try
        {
            Log.Info($"Attempting to join game with connection initializer {initializer}");
            JoinResult result = await joinFlow.Begin(screen.GetTree());
            if (result.sessionState == RunSessionState.Running && result.rejoinResponse.HasValue)
            {
                SaveTicket();
                await LoadRejoinAsync(joinFlow.NetService, result.rejoinResponse.Value);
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

    private static bool AttachRejoinService(INetGameService freshService)
    {
        INetGameService? live = RunManager.Instance.NetService;
        return live != null && NetServiceSwapper.TryAttachClient(live, freshService);
    }

    private static async Task TryReconnectFromRunAsync()
    {
        ReconnectOverlay.Show("连接中断, 正在重连...");
        HoldLease lease = SessionCoordinator.Acquire(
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
                try
                {
                    IClientConnectionInitializer initializer = CreateInitializer(ticket);
                    JoinFlow joinFlow = new(
                        new NetClientGameService(PeerVersionInfo.LocalDefault()),
                        initializer);
                    JoinResult result = await joinFlow.Begin(NGame.Instance?.GetTree());
                    if (result.sessionState == RunSessionState.Running && result.rejoinResponse.HasValue)
                    {
                        if (CombatSeatRetainer.InCombat() && RunManager.Instance.IsInProgress)
                        {
                            if (!AttachRejoinService(joinFlow.NetService))
                            {
                                await LoadRejoinAsync(joinFlow.NetService, result.rejoinResponse.Value);
                                return;
                            }

                            if (result.rejoinResponse.Value.combatState != null)
                            {
                                VanillaCombatReconciler.ApplySnapshot(result.rejoinResponse.Value.combatState);
                            }

                            ReconnectOverlay.Hide();
                            RelayLog.Info("战中重连已热替换客机连接.");
                            return;
                        }

                        await LoadRejoinAsync(joinFlow.NetService, result.rejoinResponse.Value);
                        return;
                    }
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"重连尝试 {attempt} 失败: {error.Message}");
                }

                int delayMs = Math.Min(5000, 1000 * Math.Min(attempt, 5));
                TimeSpan remain = deadline - DateTime.UtcNow;
                if (remain <= TimeSpan.Zero)
                {
                    break;
                }

                await Task.Delay(remain < TimeSpan.FromMilliseconds(delayMs) ? remain : TimeSpan.FromMilliseconds(delayMs));
            }

            ReconnectOverlay.Show("重连失败, 请回到加入页手动重连.");
        }
        finally
        {
            lease.Dispose();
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

    private sealed class SilentLoadListener : ILoadRunLobbyListener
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
