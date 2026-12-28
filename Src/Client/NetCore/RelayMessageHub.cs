using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class RelayMessageHub
{
    private static readonly ConditionalWeakTable<INetGameService, object> Registered = new();
    private static readonly object ProtectLock = new();
    private static readonly Dictionary<INetGameService, int> ProtectedCounts =
        new(ReferenceEqualityComparer.Instance);
    private static readonly object ReplayLock = new();
    private static List<byte[]?>? _replayParts;
    private static bool[]? _replayReceived;
    private static uint _nextReplayRequestId;
    private static uint _activeReplayRequestId;
    private static TaskCompletionSource<CombatReplay?>? _replayWait;
    private static ZRelayCursorSyncMessage? _latestCursorSync;
    private static HoldLease? _clientHealLease;
    private static uint _activeHostHealChecksumId;

    public static bool IsProtected(INetGameService? service)
    {
        if (service == null)
        {
            return false;
        }

        lock (ProtectLock)
        {
            return ProtectedCounts.GetValueOrDefault(service) > 0;
        }
    }

    public static IDisposable ProtectService(INetGameService service)
    {
        lock (ProtectLock)
        {
            ProtectedCounts[service] = ProtectedCounts.GetValueOrDefault(service) + 1;
        }

        return new ProtectedServiceScope(service);
    }

    public static void ClearCachedCursorSync()
    {
        lock (ReplayLock)
        {
            _latestCursorSync = null;
        }
    }

    public static void ClearRunState()
    {
        HoldLease? healLease;
        TaskCompletionSource<CombatReplay?>? wait;
        lock (ReplayLock)
        {
            _latestCursorSync = null;
            _activeReplayRequestId = 0;
            _replayParts = null;
            _replayReceived = null;
            wait = _replayWait;
            _replayWait = null;
            healLease = _clientHealLease;
            _clientHealLease = null;
            _activeHostHealChecksumId = 0;
        }

        wait?.TrySetResult(null);
        healLease?.Dispose();
    }

    private sealed class ProtectedServiceScope : IDisposable
    {
        private readonly INetGameService _service;
        private int _disposed;

        public ProtectedServiceScope(INetGameService service) => _service = service;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (ProtectLock)
            {
                if (ProtectedCounts.TryGetValue(_service, out int count))
                {
                    if (count <= 1)
                    {
                        ProtectedCounts.Remove(_service);
                    }
                    else
                    {
                        ProtectedCounts[_service] = count - 1;
                    }
                }
            }
        }
    }

    public static void Ensure(INetGameService? service)
    {
        if (service == null || !ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return;
        }

        lock (Registered)
        {
            if (Registered.TryGetValue(service, out _))
            {
                return;
            }

            Registered.Add(service, new object());
        }

        service.RegisterMessageHandler<ZRelayHealSnapshotMessage>(OnHealSnapshot);
        service.RegisterMessageHandler<ZRelayHealAckMessage>(OnHealAck);
        service.RegisterMessageHandler<ZRelayReplayRequestMessage>(OnReplayRequest);
        service.RegisterMessageHandler<ZRelayReplayChunkMessage>(OnReplayChunk);
        service.RegisterMessageHandler<ZRelayChoiceRequestMessage>(OnChoiceRequest);
        service.RegisterMessageHandler<ZRelayChoiceReplyMessage>(OnChoiceReply);
        service.RegisterMessageHandler<ZRelaySeatMessage>(OnSeat);
        service.RegisterMessageHandler<ZRelayCursorSyncMessage>(OnCursorSync);
        service.RegisterMessageHandler<ZRelayRejoinReadyMessage>(OnRejoinReady);
        service.RegisterMessageHandler<ZRelayDebugHpMessage>(OnDebugHp);
        RelaySlCoordinator.RegisterHandlers(service);
    }

    public static void SendHealSnapshot(ulong peerId, uint checksumId, NetFullCombatState snapshot)
    {
        INetGameService? service = CurrentService();
        if (service == null)
        {
            return;
        }

        lock (ReplayLock)
        {
            _activeHostHealChecksumId = checksumId;
        }

        Ensure(service);
        service.SendMessage(new ZRelayHealSnapshotMessage
        {
            ChecksumId = checksumId,
            Snapshot = snapshot
        }, peerId);
    }

    public static void SendHealAck(uint checksumId, bool success)
    {
        INetGameService? service = CurrentService();
        if (service == null || service.Type != NetGameType.Client)
        {
            return;
        }

        Ensure(service);
        service.SendMessage(new ZRelayHealAckMessage
        {
            ChecksumId = checksumId,
            Success = success
        });
    }

    public static Task<CombatReplay?> RequestReplayAsync(TimeSpan timeout) =>
        RequestReplayAsync(null, timeout);

    public static async Task<CombatReplay?> RequestReplayAsync(INetGameService? explicitService, TimeSpan timeout)
    {
        INetGameService? service = explicitService ?? CurrentService();
        if (service == null || service.Type != NetGameType.Client)
        {
            return CombatReplayRebuild.CaptureHostReplay();
        }

        Ensure(service);
        TaskCompletionSource<CombatReplay?> wait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        uint requestId;
        lock (ReplayLock)
        {
            requestId = ++_nextReplayRequestId;
            if (requestId == 0)
            {
                requestId = ++_nextReplayRequestId;
            }

            _activeReplayRequestId = requestId;
            _replayParts = null;
            _replayReceived = null;
            _replayWait = wait;
        }

        service.SendMessage(new ZRelayReplayRequestMessage { RequestId = requestId });
        Task finished = await NetUpdatePump.PumpUntilAsync(
            service,
            () => Task.WhenAny(wait.Task, Task.Delay(timeout)));
        if (finished != wait.Task)
        {
            lock (ReplayLock)
            {
                if (ReferenceEquals(_replayWait, wait))
                {
                    _replayWait = null;
                    _replayParts = null;
                    _replayReceived = null;
                }
            }

            RelayLog.Warn("等待战斗回放超时.");
            return null;
        }

        return await wait.Task;
    }

    public static void SendCursorSync(ulong peerId)
    {
        INetGameService? service = CurrentService();
        if (service == null || service.Type != NetGameType.Host || !RunManager.Instance.IsInProgress)
        {
            return;
        }

        try
        {
            Ensure(service);
            int roomIndex = -1;
            int nextRoomId = -1;
            if (CombatManager.Instance.IsInProgress &&
                RunManager.Instance.State?.CurrentRoom is CombatRoom combatRoom)
            {
                roomIndex = combatRoom.Id ?? -1;
                nextRoomId = RunManager.Instance.State.NextRoomId;
            }

            service.SendMessage(new ZRelayCursorSyncMessage
            {
                NextActionId = RunManager.Instance.ActionQueueSet.NextActionId,
                NextHookId = RunManager.Instance.ActionQueueSynchronizer.NextHookId,
                NextChecksumId = RunManager.Instance.ChecksumTracker.NextId,
                ChoiceIds = RunManager.Instance.PlayerChoiceSynchronizer.ChoiceIds.ToList(),
                NextRewardIds = RunManager.Instance.RewardsSetSynchronizer.GetNextRewardIds().ToList(),
                RoomIndex = roomIndex,
                NextRoomId = nextRoomId
            }, peerId);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"发送同步游标失败: {error.Message}");
        }
    }

    public static void ApplyCachedCursorSync()
    {
        ZRelayCursorSyncMessage? sync;
        lock (ReplayLock)
        {
            sync = _latestCursorSync;
        }

        if (sync == null || !RunManager.Instance.IsInProgress)
        {
            return;
        }

        if (sync.Value.RoomIndex >= 0)
        {
            RoomLocationAlign.RememberHostLocation(sync.Value.RoomIndex, sync.Value.NextRoomId);
        }

        ApplyCursorSync(sync.Value);
    }

    public static void SendRejoinReady(INetGameService? explicitService = null)
    {
        INetGameService? service = explicitService ?? CurrentService();
        if (service == null || service.Type != NetGameType.Client)
        {
            return;
        }

        Ensure(service);
        service.SendMessage(default(ZRelayRejoinReadyMessage));
    }

    public static void BroadcastSeat(ulong playerId, bool retain, string name)
    {
        INetGameService? service = CurrentService();
        if (service == null || service.Type != NetGameType.Host)
        {
            return;
        }

        Ensure(service);
        service.SendMessage(new ZRelaySeatMessage
        {
            PlayerId = playerId,
            Retain = retain,
            Name = name
        });
    }

    public static void RequestChoice(ulong playerId, uint choiceId)
    {
        INetGameService? service = CurrentService();
        if (service == null)
        {
            return;
        }

        Ensure(service);
        service.SendMessage(new ZRelayChoiceRequestMessage
        {
            PlayerId = playerId,
            ChoiceId = choiceId
        });
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.Update))]
    private static class HostUpdatePatch
    {
        private static void Postfix(NetHostGameService __instance) => Ensure(__instance);
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.Update))]
    private static class ClientUpdatePatch
    {
        private static void Postfix(NetClientGameService __instance) => Ensure(__instance);
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.Disconnect))]
    private static class HostProtectDisconnectPatch
    {
        private static bool Prefix(NetHostGameService __instance) => !IsProtected(__instance);
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.Disconnect))]
    private static class ClientDisconnectPatch
    {
        private static bool Prefix(NetClientGameService __instance, NetError reason)
        {
            if (IsProtected(__instance))
            {
                return false;
            }

            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (reason is NetError.Quit or NetError.QuitGameOver)
            {
                return true;
            }

            return !SessionCoordinator.ShouldSuppressDisconnect();
        }
    }

    private static void OnHealSnapshot(ZRelayHealSnapshotMessage message, ulong senderId)
    {
        _ = senderId;
        uint checksumId = message.ChecksumId;
        NetFullCombatState snapshot = message.Snapshot;
        Callable.From(() =>
        {
            _ = HandleHealSnapshotOnMainThreadAsync(checksumId, snapshot);
        }).CallDeferred();
    }

    private static async Task HandleHealSnapshotOnMainThreadAsync(uint checksumId, NetFullCombatState snapshot)
    {
        try
        {
            SceneTree? sceneTree = NGame.Instance?.GetTree();
            if (CombatManager.Instance.IsInProgress && sceneTree != null)
            {
                bool idle = await WaitUntilExecutorIdleAsync(sceneTree);
                if (!idle)
                {
                    RelayLog.Warn("治疗快照等待动作执行结束超时, 改为战斗回放.");
                    INetGameService? rebuildService = CurrentService();
                    bool rebuilt = rebuildService != null &&
                                   await CombatReplayRebuild.TryRebuildFromLiveCombatAsync(rebuildService, snapshot);
                    SendHealAck(checksumId, rebuilt);
                    return;
                }
            }

            bool ok = VanillaCombatReconciler.ApplySnapshot(snapshot);
            if (!ok)
            {
                INetGameService? service = CurrentService();
                if (service != null)
                {
                    ok = await CombatReplayRebuild.TryRebuildFromLiveCombatAsync(service, snapshot);
                }
            }

            SendHealAck(checksumId, ok);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"治疗快照处理失败: {error.Message}");
            SendHealAck(checksumId, false);
        }
    }

    private static async Task<bool> WaitUntilExecutorIdleAsync(SceneTree sceneTree, int frames = 180)
    {
        for (int i = 0; i < frames; i++)
        {
            if (!CombatManager.Instance.IsInProgress || !RunManager.Instance.ActionExecutor.IsRunning)
            {
                return true;
            }

            await sceneTree.ToSignal(sceneTree, SceneTree.SignalName.ProcessFrame);
        }

        return !CombatManager.Instance.IsInProgress || !RunManager.Instance.ActionExecutor.IsRunning;
    }

    private static void OnHealAck(ZRelayHealAckMessage message, ulong senderId)
    {
        lock (ReplayLock)
        {
            if (_activeHostHealChecksumId != 0 && message.ChecksumId != _activeHostHealChecksumId)
            {
                return;
            }

            _activeHostHealChecksumId = 0;
        }

        VanillaCombatReconciler.ReleaseHostHealHold();
        ReconnectOverlay.Hide();
        if (message.Success)
        {
            RelayLog.Info($"客机 {senderId} 已完成校验和修复.");
        }
        else
        {
            RelayLog.Warn($"客机 {senderId} 校验和修复失败.");
        }
    }

    private static void OnReplayRequest(ZRelayReplayRequestMessage request, ulong senderId)
    {
        _ = SendReplayChunksAsync(request.RequestId, senderId);
    }

    private static async Task SendReplayChunksAsync(uint requestId, ulong senderId)
    {
        CombatReplay? replay = CombatReplayRebuild.CaptureHostReplay();
        INetGameService? service = CurrentService();
        if (replay?.serializableRun == null || service == null)
        {
            return;
        }

        CombatReplay slim = new()
        {
            version = replay.version,
            gitCommit = replay.gitCommit,
            modelIdHash = replay.modelIdHash,
            choiceIds = replay.choiceIds.ToList(),
            rewardIds = replay.rewardIds.ToList(),
            nextActionId = replay.nextActionId,
            nextChecksumId = replay.nextChecksumId,
            nextHookId = replay.nextHookId,
            serializableRun = RelaySlCheckpoint.CloneSave(replay.serializableRun),
            checksumData = new List<ReplayChecksumData>(),
            events = replay.events.ToList()
        };

        PacketWriter writer = new();
        writer.Write(slim);
        byte[] bytes = writer.Buffer.AsSpan(0, writer.BytePosition).ToArray();
        int chunkSize = StS2Relay.Common.RelayConstants.SnapshotChunkBytes;
        int total = Math.Max(1, (bytes.Length + chunkSize - 1) / chunkSize);
        for (int index = 0; index < total; index++)
        {
            int offset = index * chunkSize;
            int length = Math.Min(chunkSize, bytes.Length - offset);
            byte[] slice = new byte[length];
            Buffer.BlockCopy(bytes, offset, slice, 0, length);
            service.SendMessage(new ZRelayReplayChunkMessage
            {
                RequestId = requestId,
                Index = index,
                Total = total,
                Bytes = slice
            }, senderId);
            if ((index + 1) % 16 == 0)
            {
                await Task.Yield();
            }
        }
    }

    private static void OnReplayChunk(ZRelayReplayChunkMessage message, ulong _)
    {
        byte[]? assembled;
        TaskCompletionSource<CombatReplay?>? wait;
        lock (ReplayLock)
        {
            if (message.RequestId != _activeReplayRequestId ||
                message.Total <= 0 ||
                message.Total > 4096 ||
                message.Index < 0 ||
                message.Index >= message.Total)
            {
                return;
            }

            if (_replayParts == null || _replayReceived == null || _replayParts.Count != message.Total)
            {
                _replayParts = new List<byte[]?>(new byte[]?[message.Total]);
                _replayReceived = new bool[message.Total];
            }

            _replayParts[message.Index] = message.Bytes;
            _replayReceived[message.Index] = true;
            if (_replayReceived.Any(flag => !flag))
            {
                return;
            }

            long totalLength = 0;
            foreach (byte[]? part in _replayParts)
            {
                totalLength += part?.Length ?? 0;
                if (totalLength > StS2Relay.Common.RelayConstants.MaxFramePayloadBytes * 4L)
                {
                    _replayParts = null;
                    _replayReceived = null;
                    _replayWait?.TrySetResult(null);
                    _replayWait = null;
                    return;
                }
            }

            assembled = new byte[(int)totalLength];
            int offset = 0;
            foreach (byte[]? part in _replayParts)
            {
                if (part is { Length: > 0 })
                {
                    Buffer.BlockCopy(part, 0, assembled, offset, part.Length);
                    offset += part.Length;
                }
            }

            _replayParts = null;
            _replayReceived = null;
            wait = _replayWait;
            _replayWait = null;
        }

        try
        {
            PacketReader reader = new();
            reader.Reset(assembled);
            CombatReplay replay = reader.Read<CombatReplay>();
            wait?.TrySetResult(replay);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"解析战斗回放失败: {error.Message}");
            wait?.TrySetResult(null);
        }
    }

    private static void OnChoiceRequest(ZRelayChoiceRequestMessage message, ulong senderId)
    {
        if (!HostChoiceRecovery.TryGet(message.PlayerId, message.ChoiceId, out NetPlayerChoiceResult result))
        {
            return;
        }

        CurrentService()?.SendMessage(new ZRelayChoiceReplyMessage
        {
            PlayerId = message.PlayerId,
            ChoiceId = message.ChoiceId,
            Result = result
        }, senderId);
    }

    private static void OnChoiceReply(ZRelayChoiceReplyMessage message, ulong _)
    {
        try
        {
            Player? player = RunManager.Instance.State?.GetPlayer(message.PlayerId);
            if (player != null)
            {
                uint choiceId = message.ChoiceId;
                NetPlayerChoiceResult result = message.Result;
                Callable.From(() => HostChoiceRecovery.Apply(player, choiceId, result)).CallDeferred();
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"注入重拉选项失败: {error.Message}");
        }
    }

    private static void OnSeat(ZRelaySeatMessage message, ulong _)
    {
        if (message.Retain)
        {
            CombatSeatRetainer.Retain(message.PlayerId, message.Name);
        }
        else
        {
            CombatSeatRetainer.Release(message.PlayerId);
        }
    }

    private static void OnCursorSync(ZRelayCursorSyncMessage message, ulong _)
    {
        lock (ReplayLock)
        {
            _latestCursorSync = message;
        }

        if (message.RoomIndex >= 0)
        {
            RoomLocationAlign.RememberHostLocation(message.RoomIndex, message.NextRoomId);
        }

        if (RunManager.Instance.IsInProgress &&
            !CombatReplayRebuild.IsReplaying &&
            !RelaySlReloader.IsReloading &&
            !ReloadGuards.IsReloading)
        {
            ApplyCursorSync(message);
        }
    }

    private static void ApplyCursorSync(ZRelayCursorSyncMessage message)
    {
        try
        {
            RunManager.Instance.ActionQueueSet.FastForwardNextActionId(message.NextActionId);
            RunManager.Instance.ActionQueueSynchronizer.FastForwardHookId(message.NextHookId);
            RunManager.Instance.ChecksumTracker.LoadReplayChecksums(null!, message.NextChecksumId);
            if (message.ChoiceIds.Count > 0)
            {
                RunManager.Instance.PlayerChoiceSynchronizer.FastForwardChoiceIds(message.ChoiceIds);
            }

            if (message.NextRewardIds.Count > 0)
            {
                RunManager.Instance.RewardsSetSynchronizer.FastForwardRewardIds(message.NextRewardIds);
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"应用同步游标失败: {error.Message}");
        }
    }

    private static void OnRejoinReady(ZRelayRejoinReadyMessage message, ulong senderId)
    {
        _ = message;
        if (RelaySlCoordinator.AutoPending)
        {
            CombatSeatRetainer.MarkRejoined(senderId);
            if (!CombatSeatRetainer.HasRetainedPlayers)
            {
                RelaySlCoordinator.BeginAutoSlAfterRejoin(senderId);
            }

            return;
        }

        if (CombatSeatRetainer.IsRetained(senderId))
        {
            CombatSeatRetainer.Release(senderId);
        }

        if (CombatManager.Instance.IsInProgress)
        {
            _ = SendLiveCombatSnapshotWhenPlayableAsync(senderId);
        }
    }

    private static async Task SendLiveCombatSnapshotWhenPlayableAsync(ulong peerId)
    {
        try
        {
            SceneTree? sceneTree = NGame.Instance?.GetTree();
            if (sceneTree != null)
            {
                await CombatReplayRebuild.WaitUntilPlayableAsync(sceneTree);
            }

            if (!CombatManager.Instance.IsInProgress || RunManager.Instance.State == null)
            {
                return;
            }

            NetFullCombatState snapshot = NetFullCombatState.FromRun(RunManager.Instance.State, null);
            SendHealSnapshot(peerId, uint.MaxValue, snapshot);
            RelayLog.Info($"已向重连客机 {peerId} 发送当前战斗快照.");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"发送重连战斗快照失败: {error.Message}");
        }
    }

    public static void SendDebugHp(ulong playerId, int hp)
    {
        INetGameService? service = CurrentService();
        if (service == null)
        {
            return;
        }

        Ensure(service);
        service.SendMessage(new ZRelayDebugHpMessage
        {
            PlayerId = playerId,
            Hp = hp
        });
    }

    private static void OnDebugHp(ZRelayDebugHpMessage message, ulong senderId)
    {
        _ = senderId;
        try
        {
            Player? player = RunManager.Instance.State?.Players.FirstOrDefault(item => item.NetId == message.PlayerId);
            if (player?.Creature == null)
            {
                return;
            }

            player.Creature.SetCurrentHpInternal(Math.Max(0, message.Hp));
        }
        catch (Exception error)
        {
            RelayLog.Warn($"同步调试血量失败: {error.Message}");
        }
    }

    private static INetGameService? CurrentService()
    {
        try
        {
            return RunManager.Instance.NetService;
        }
        catch
        {
            return null;
        }
    }
}
