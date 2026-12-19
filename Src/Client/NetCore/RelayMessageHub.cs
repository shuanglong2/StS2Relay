using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class RelayMessageHub
{
    private static readonly HashSet<INetGameService> Registered = new();
    private static readonly object ReplayLock = new();
    private static List<byte[]?>? _replayParts;
    private static bool[]? _replayReceived;
    private static uint _nextReplayRequestId;
    private static uint _activeReplayRequestId;
    private static TaskCompletionSource<CombatReplay?>? _replayWait;
    private static ZRelayCursorSyncMessage? _latestCursorSync;
    private static HoldLease? _clientHealLease;
    private static INetGameService? _protectedService;

    public static IDisposable ProtectService(INetGameService service)
    {
        _protectedService = service;
        return new ProtectedServiceScope(service);
    }

    private sealed class ProtectedServiceScope : IDisposable
    {
        private readonly INetGameService _service;

        public ProtectedServiceScope(INetGameService service) => _service = service;

        public void Dispose()
        {
            if (ReferenceEquals(_protectedService, _service))
            {
                _protectedService = null;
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
            if (!Registered.Add(service))
            {
                return;
            }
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
    }

    public static void SendHealSnapshot(ulong peerId, uint checksumId, NetFullCombatState snapshot)
    {
        INetGameService? service = CurrentService();
        if (service == null)
        {
            return;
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
            service.SendMessage(new ZRelayCursorSyncMessage
            {
                NextActionId = RunManager.Instance.ActionQueueSet.NextActionId,
                NextHookId = RunManager.Instance.ActionQueueSynchronizer.NextHookId,
                NextChecksumId = RunManager.Instance.ChecksumTracker.NextId,
                ChoiceIds = RunManager.Instance.PlayerChoiceSynchronizer.ChoiceIds.ToList(),
                NextRewardIds = RunManager.Instance.RewardsSetSynchronizer.GetNextRewardIds().ToList()
            }, peerId);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"发送同步游标失败: {error.Message}");
        }
    }

    public static void ApplyCachedCursorSync()
    {
        ZRelayCursorSyncMessage? sync = _latestCursorSync;
        if (sync == null || !RunManager.Instance.IsInProgress)
        {
            return;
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

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.Disconnect))]
    private static class ClientDisconnectPatch
    {
        private static bool Prefix(NetClientGameService __instance, NetError reason)
        {
            if (ReferenceEquals(__instance, _protectedService))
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
            _clientHealLease ??= SessionCoordinator.Acquire(HoldKind.DesyncHealingHold);
            try
            {
                bool ok = VanillaCombatReconciler.ApplySnapshot(snapshot);
                SendHealAck(checksumId, ok);
                if (!ok)
                {
                    INetGameService? service = CurrentService();
                    if (service != null)
                    {
                        _ = CombatReplayRebuild.TryRebuildFromLiveCombatAsync(service, snapshot);
                    }
                }
            }
            finally
            {
                _clientHealLease?.Dispose();
                _clientHealLease = null;
            }
        }).CallDeferred();
    }

    private static void OnHealAck(ZRelayHealAckMessage message, ulong senderId)
    {
        VanillaCombatReconciler.ReleaseHostHealHold();
        if (message.Success)
        {
            ReconnectOverlay.Hide();
            RelayLog.Info($"客机 {senderId} 已完成校验和原位修复.");
            return;
        }

        ReconnectOverlay.Hide();
        RelayLog.Warn($"客机 {senderId} 原位修复失败, 将尝试战斗回放重建.");
    }

    private static void OnReplayRequest(ZRelayReplayRequestMessage request, ulong senderId)
    {
        CombatReplay? replay = CombatReplayRebuild.CaptureHostReplay();
        INetGameService? service = CurrentService();
        if (replay == null || service == null)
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
            serializableRun = replay.serializableRun,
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
                RequestId = request.RequestId,
                Index = index,
                Total = total,
                Bytes = slice
            }, senderId);
        }
    }

    private static void OnReplayChunk(ZRelayReplayChunkMessage message, ulong _)
    {
        byte[]? assembled = null;
        TaskCompletionSource<CombatReplay?>? wait;
        lock (ReplayLock)
        {
            if (message.RequestId != _activeReplayRequestId || message.Total <= 0)
            {
                return;
            }

            if (_replayParts == null || _replayReceived == null || _replayParts.Count != message.Total)
            {
                _replayParts = new List<byte[]?>(new byte[]?[message.Total]);
                _replayReceived = new bool[message.Total];
            }

            if (message.Index >= 0 && message.Index < message.Total)
            {
                _replayParts[message.Index] = message.Bytes;
                _replayReceived[message.Index] = true;
            }

            if (_replayReceived.Any(flag => !flag))
            {
                return;
            }

            int totalLength = _replayParts.Sum(part => part?.Length ?? 0);
            assembled = new byte[totalLength];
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
        _latestCursorSync = message;
        if (RunManager.Instance.IsInProgress && !CombatReplayRebuild.IsReplaying)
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

    private static void OnRejoinReady(ZRelayRejoinReadyMessage _, ulong senderId)
    {
        if (CombatSeatRetainer.ShouldRetain(senderId))
        {
            CombatSeatRetainer.Release(senderId);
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
