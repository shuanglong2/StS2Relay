using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace StS2Relay.Client;

internal static class RelaySlReloader
{
    private static int _reloading;

    public static bool IsReloading => Volatile.Read(ref _reloading) != 0;

    public static async Task<bool> ReloadAsync(
        SerializableRun save,
        uint requestId = 0,
        IReadOnlyCollection<ulong>? barrierPeers = null)
    {
        if (Interlocked.CompareExchange(ref _reloading, 1, 0) != 0)
        {
            return false;
        }

        INetGameService? netService = RunManager.Instance.NetService;
        if (netService == null || NGame.Instance is not { } game)
        {
            Interlocked.Exchange(ref _reloading, 0);
            return false;
        }

        bool cleanedUp = false;
        using (ReloadGuards.Enter(dropStaleBuffer: true))
        {
            ReconnectOverlay.Show("正在重新载入存档...");
            try
            {
                SerializableRun workingSave = RelaySlCheckpoint.CloneSave(save);
                await RelaySlCheckpoint.MergeLocalPreFinishedRoomRewardsAsync(workingSave, netService);

                ReconnectRunner.HoldVisualSyncForReload();
                RelayMessageHub.ClearCachedCursorSync();
                HostChoiceRecovery.Clear();
                netService.SetBufferMessages(true);

                if (requestId != 0)
                {
                    await RelaySlCoordinator.WaitBarrierAsync(requestId, stage: 1, netService, barrierPeers);
                }

                RoomLocationAlign.Capture();
                ReloadGuards.CleanUpCurrentRunPreservingNetService(game, netService);
                cleanedUp = true;
                await ReloadGuards.WaitForFreedRunAsync();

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

                if (requestId != 0)
                {
                    await RelaySlCoordinator.WaitBarrierAsync(requestId, stage: 2, netService, barrierPeers);
                }

                await PreloadManager.LoadRunAssets(runState.Players.Select(player => player.Character));
                await PreloadManager.LoadActAssets(runState.Act);
                RunManager.Instance.Launch();
                game.RootSceneContainer.SetCurrentScene(NRun.Create(runState));
                ReloadGuards.AllowNewRoomWaits();
                await RunManager.Instance.GenerateMap();

                AbstractRoom? targetRoom = ReconnectRunner.RestoreSavedRoom(
                    workingSave.PreFinishedRoom,
                    runState,
                    includeCombat: false);
                RelayLog.Info($"SL 恢复房间: {targetRoom?.RoomType.ToString() ?? "重 roll"} {targetRoom?.ModelId?.Entry ?? string.Empty}.");
                await ReconnectRunner.LoadIntoSavedRoomAsync(targetRoom);
                RoomLocationAlign.Restore();
                if (RunManager.Instance.MapDrawingsToLoad != null && NRun.Instance != null)
                {
                    NRun.Instance.GlobalUi.MapScreen.Drawings.LoadDrawings(RunManager.Instance.MapDrawingsToLoad);
                    RunManager.Instance.MapDrawingsToLoad = null;
                }

                RelayMessageHub.Ensure(netService);
                ReconnectRunner.RestoreVisualSyncAfterReload(netService);
                ReloadGuards.ReleaseBufferHold(netService);
                ReconnectOverlay.Hide();
                RelayLog.Info("SL 重载完成.");
                return true;
            }
            catch (Exception error)
            {
                RelayLog.Error($"SL 重载失败: {error}");
                ReconnectRunner.RestoreVisualSyncAfterReload(netService);
                ReconnectOverlay.Hide();
                if (cleanedUp)
                {
                    try
                    {
                        netService.Disconnect(NetError.InternalError, now: true);
                        await game.ReturnToMainMenu();
                    }
                    catch
                    {
                    }

                    RelayUi.ShowMessage("SL 重载失败", "重新载入存档时发生异常, 已安全返回主菜单.");
                }

                return false;
            }
            finally
            {
                Interlocked.Exchange(ref _reloading, 0);
                ReloadActionHold.FinishReload();
            }
        }
    }
}
