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
    private static readonly Dictionary<int, List<byte[]>> ReplayChunks = new();
    private static TaskCompletionSource<CombatReplay?>? _replayWait;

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

    public static async Task<CombatReplay?> RequestReplayAsync(TimeSpan timeout)
    {
        INetGameService? service = CurrentService();
        if (service == null || service.Type != NetGameType.Client)
        {
            return CombatReplayRebuild.CaptureHostReplay();
        }

        Ensure(service);
        _replayWait = new TaskCompletionSource<CombatReplay?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReplayChunks.Clear();
        service.SendMessage(default(ZRelayReplayRequestMessage));
        Task finished = await Task.WhenAny(_replayWait.Task, Task.Delay(timeout));
        return finished == _replayWait.Task ? await _replayWait.Task : null;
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
        private static bool Prefix(NetError reason)
        {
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

    private static void OnHealSnapshot(ZRelayHealSnapshotMessage message, ulong _)
    {
        uint checksumId = message.ChecksumId;
        NetFullCombatState snapshot = message.Snapshot;
        Callable.From(() =>
        {
            bool ok = VanillaCombatReconciler.ApplySnapshot(snapshot);
            SendHealAck(checksumId, ok);
            if (ok)
            {
                SessionCoordinator.Release(HoldKind.DesyncHealingHold);
            }
        }).CallDeferred();
    }

    private static void OnHealAck(ZRelayHealAckMessage message, ulong senderId)
    {
        if (message.Success)
        {
            SessionCoordinator.Release(HoldKind.DesyncHealingHold);
            ReconnectOverlay.Hide();
            RelayLog.Info($"客机 {senderId} 已完成校验和原位修复.");
            return;
        }

        SessionCoordinator.Release(HoldKind.DesyncHealingHold);
        ReconnectOverlay.Hide();
        RelayLog.Warn($"客机 {senderId} 原位修复失败, 将尝试战斗回放重建.");
    }

    private static void OnReplayRequest(ZRelayReplayRequestMessage _, ulong senderId)
    {
        CombatReplay? replay = CombatReplayRebuild.CaptureHostReplay();
        INetGameService? service = CurrentService();
        if (replay == null || service == null)
        {
            return;
        }

        PacketWriter writer = new();
        writer.Write(replay);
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
                Index = index,
                Total = total,
                Bytes = slice
            }, senderId);
        }
    }

    private static void OnReplayChunk(ZRelayReplayChunkMessage message, ulong _)
    {
        if (!ReplayChunks.TryGetValue(message.Total, out List<byte[]>? parts))
        {
            parts = Enumerable.Repeat(Array.Empty<byte>(), message.Total).ToList();
            ReplayChunks[message.Total] = parts;
        }

        if (message.Index >= 0 && message.Index < parts.Count)
        {
            parts[message.Index] = message.Bytes;
        }

        if (parts.Any(part => part.Length == 0) && message.Total > 1)
        {
            return;
        }

        try
        {
            int length = parts.Sum(part => part.Length);
            byte[] bytes = new byte[length];
            int offset = 0;
            foreach (byte[] part in parts)
            {
                Buffer.BlockCopy(part, 0, bytes, offset, part.Length);
                offset += part.Length;
            }

            PacketReader reader = new();
            reader.Reset(bytes);
            CombatReplay replay = reader.Read<CombatReplay>();
            _replayWait?.TrySetResult(replay);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"解析战斗回放失败: {error.Message}");
            _replayWait?.TrySetResult(null);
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
