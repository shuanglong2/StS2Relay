using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;

namespace StS2Relay.Client;

internal static class ReloadGuards
{
    private static readonly object WaitSync = new();
    private static CancellationTokenSource _waitCts = new();
    private static int _depth;
    private static int _suppressUnbuffer;
    private static int _dropStaleBuffer;
    private static int _allowNewRoomWaits;
    private static int _reloadEpoch;
    private static int _travelEpoch;
    private static int _moveEpoch;
    private static NMapScreen? _travelScreen;

    public static bool IsReloading => Volatile.Read(ref _depth) > 0;
    public static bool IsSuppressingUnbuffer => Volatile.Read(ref _suppressUnbuffer) > 0;

    public static IDisposable Enter(bool dropStaleBuffer = false)
    {
        HoldLease lease = SessionCoordinator.Acquire(HoldKind.SceneReloading);
        Interlocked.Increment(ref _depth);
        Interlocked.Increment(ref _suppressUnbuffer);
        Volatile.Write(ref _allowNewRoomWaits, 0);
        CombatSyncAlign.BumpEpoch();
        Interlocked.Increment(ref _reloadEpoch);
        if (dropStaleBuffer)
        {
            Volatile.Write(ref _dropStaleBuffer, 1);
        }
        try
        {
            if (RunManager.Instance.CombatStateSynchronizer != null)
            {
                RunManager.Instance.CombatStateSynchronizer.IsDisabled = true;
            }

            NPlayerHand.Instance?.CancelAllCardPlay();
            RunManager.Instance.NetService?.SetBufferMessages(true);
        }
        catch
        {
        }

        return new GuardScope(lease);
    }

    public static void CancelPendingGameWaits()
    {
        CancellationTokenSource previous;
        lock (WaitSync)
        {
            previous = _waitCts;
            _waitCts = new CancellationTokenSource();
        }

        try
        {
            previous.Cancel();
        }
        catch
        {
        }
        finally
        {
            previous.Dispose();
        }
    }

    public static void AllowNewRoomWaits()
    {
        Volatile.Write(ref _allowNewRoomWaits, 1);
    }

    public static bool AllowRoomWaits => Volatile.Read(ref _allowNewRoomWaits) != 0;

    public static void ReleaseBufferHold(INetGameService? netService)
    {
        if (Interlocked.Decrement(ref _suppressUnbuffer) <= 0)
        {
            Volatile.Write(ref _suppressUnbuffer, 0);
            try
            {
                if (Volatile.Read(ref _dropStaleBuffer) != 0)
                {
                    DiscardBufferedMessages(netService);
                    Volatile.Write(ref _dropStaleBuffer, 0);
                }
                else
                {
                    AlignBufferedActionLocations(netService);
                }

                netService?.SetBufferMessages(false);
            }
            catch
            {
            }
        }
    }

    public static void DiscardBufferedMessages(INetGameService? netService)
    {
        NetMessageBus? bus = netService switch
        {
            NetHostGameService host => host._messageBus,
            NetClientGameService client => client._messageBus,
            _ => null
        };
        if (bus == null)
        {
            return;
        }

        int before = bus._bufferedMessages.Count;
        RunLocation? current = null;
        try
        {
            current = RunManager.Instance?.State?.RunLocation;
        }
        catch
        {
        }

        bus._bufferedMessages.RemoveAll(item =>
        {
            if (item.Item1 is RewardSelectedMessage or RewardSetSkippedMessage)
            {
                return true;
            }

            if (current is not RunLocation location ||
                item.Item1 is not IRunLocationTargetedMessage targeted)
            {
                return false;
            }

            if (IsReloadActionMessage(item.Item1))
            {
                return targeted.Location.mapLocation != location.mapLocation;
            }

            return targeted.Location != location;
        });
        AlignBufferedActionLocations(bus, current);
        int dropped = before - bus._bufferedMessages.Count;
        if (dropped > 0)
        {
            RelayLog.Info($"SL 重载丢弃 {dropped} 条过期缓冲消息.");
        }
    }

    public static void AlignBufferedActionLocations(INetGameService? netService)
    {
        NetMessageBus? bus = netService switch
        {
            NetHostGameService host => host._messageBus,
            NetClientGameService client => client._messageBus,
            _ => null
        };
        RunLocation? current = null;
        try
        {
            current = RunManager.Instance?.State?.RunLocation;
        }
        catch
        {
        }

        AlignBufferedActionLocations(bus, current);
    }

    private static void AlignBufferedActionLocations(NetMessageBus? bus, RunLocation? current)
    {
        if (bus == null || current is not RunLocation location)
        {
            return;
        }

        for (int i = 0; i < bus._bufferedMessages.Count; i++)
        {
            (INetMessage message, ulong senderId) = bus._bufferedMessages[i];
            if (message is ActionEnqueuedMessage action &&
                action.location.mapLocation == location.mapLocation &&
                action.location != location)
            {
                action.location = location;
                bus._bufferedMessages[i] = (action, senderId);
            }
            else if (message is RequestEnqueueActionMessage request &&
                request.location.mapLocation == location.mapLocation &&
                request.location != location)
            {
                request.location = location;
                bus._bufferedMessages[i] = (request, senderId);
            }
            else if (message is HookActionEnqueuedMessage hook &&
                hook.location.mapLocation == location.mapLocation &&
                hook.location != location)
            {
                hook.location = location;
                bus._bufferedMessages[i] = (hook, senderId);
            }
            else if (message is RequestEnqueueHookActionMessage hookRequest &&
                hookRequest.location.mapLocation == location.mapLocation &&
                hookRequest.location != location)
            {
                hookRequest.location = location;
                bus._bufferedMessages[i] = (hookRequest, senderId);
            }
        }
    }

    private static bool IsReloadActionMessage(INetMessage message) =>
        message is ActionEnqueuedMessage or
            RequestEnqueueActionMessage or
            HookActionEnqueuedMessage or
            RequestEnqueueHookActionMessage;

    public static void CleanUpCurrentRunPreservingNetService(NGame game, INetGameService netService)
    {
        CancelPendingGameWaits();
        CombatSyncAlign.BumpEpoch();
        CombatSyncAlign.ResetSynchronizer();
        CombatSyncAlign.ResetEventCombat();
        try
        {
            RunManager.Instance.ActionExecutor?.Cancel();
            RunManager.Instance.ActionQueueSet?.Reset();
        }
        catch
        {
        }

        try
        {
            if (RunManager.Instance.CombatReplayWriter != null)
            {
                RunManager.Instance.CombatReplayWriter.IsEnabled = false;
            }
        }
        catch
        {
        }

        // NMapScreen.Instance 依赖当前 NRun. 必须在摘掉旧场景前取消 MapChanged 订阅,
        // 否则 QueueFree 后 Instance 变空, RunManager.CleanUp 无法退订, 随后 GenerateMap
        // 会打到已释放的旧地图节点并抛 ObjectDisposedException.
        try
        {
            NMapScreen.Instance?.CleanUp();
        }
        catch
        {
        }

        try
        {
            if (game.CurrentRunNode is { } oldRun && GodotObject.IsInstanceValid(oldRun))
            {
                oldRun.GetParent()?.RemoveChild(oldRun);
                oldRun.QueueFreeSafely();
            }
        }
        catch
        {
        }

        try
        {
            game.RemoteCursorContainer?.Deinitialize();
        }
        catch
        {
        }

        try
        {
            game.ReactionContainer?.DeinitializeNetworking();
        }
        catch
        {
        }

        DisposeIfNeeded(RunManager.Instance.CombatStateSynchronizer);
        DisposeIfNeeded(RunManager.Instance.EventSynchronizer);
        DisposeIfNeeded(RunManager.Instance.OneOffSynchronizer);
        DisposeIfNeeded(RunManager.Instance.InputSynchronizer);
        IDisposable? merchantSync = RunManager.Instance.MerchantSynchronizer;

        if (RunManager.Instance.State != null)
        {
            using (RelayMessageHub.ProtectService(netService))
            {
                RunManager.Instance.CleanUp(graceful: true);
            }
        }

        DisposeIfNeeded(merchantSync);
    }

    public static async Task WaitForFreedRunAsync()
    {
        SceneTree? tree = NGame.Instance?.GetTree();
        if (tree == null)
        {
            return;
        }

        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
    }

    private static void DisposeIfNeeded(object? target)
    {
        if (target is not IDisposable disposable)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch
        {
        }
    }

    public static void AlignNumReloads(int expected)
    {
        try
        {
            AccessTools.Field(typeof(RunManager), "_numReloads")?.SetValue(RunManager.Instance, expected);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"对齐 NumReloads 失败: {error.Message}");
        }
    }

    private sealed class GuardScope : IDisposable
    {
        private readonly HoldLease _lease;
        private int _disposed;

        public GuardScope(HoldLease lease) => _lease = lease;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            bool outermost = Interlocked.Decrement(ref _depth) <= 0;
            if (outermost)
            {
                Volatile.Write(ref _depth, 0);
                Volatile.Write(ref _suppressUnbuffer, 0);
                Volatile.Write(ref _allowNewRoomWaits, 0);
                try
                {
                    if (RunManager.Instance.CombatStateSynchronizer != null)
                    {
                        RunManager.Instance.CombatStateSynchronizer.IsDisabled = false;
                    }

                    CombatSyncAlign.ResetSynchronizer();

                    if (Volatile.Read(ref _dropStaleBuffer) != 0)
                    {
                        DiscardBufferedMessages(RunManager.Instance.NetService);
                        Volatile.Write(ref _dropStaleBuffer, 0);
                    }
                    else
                    {
                        AlignBufferedActionLocations(RunManager.Instance.NetService);
                    }

                    RunManager.Instance.NetService?.SetBufferMessages(false);
                    ReloadActionHold.FinishReload();
                }
                catch
                {
                }
            }

            _lease.Dispose();
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.SetBufferMessages))]
    private static class HostSetBufferGuardPatch
    {
        private static bool Prefix(bool bufferMessages) => bufferMessages || !IsSuppressingUnbuffer;
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.SetBufferMessages))]
    private static class ClientSetBufferGuardPatch
    {
        private static bool Prefix(bool bufferMessages) => bufferMessages || !IsSuppressingUnbuffer;
    }

    [HarmonyPatch(typeof(NPlayerHand), "OnHolderUnfocused")]
    private static class HandReloadPatch
    {
        private static bool Prefix() => !IsReloading;
    }

    [HarmonyPatch(typeof(NMapScreen), "OnMapChanged")]
    private static class MapChangedDisposedGuardPatch
    {
        private static bool Prefix(NMapScreen __instance)
        {
            return GodotObject.IsInstanceValid(__instance) &&
                !__instance.IsQueuedForDeletion() &&
                __instance.IsInsideTree();
        }
    }

    [HarmonyPatch(typeof(Cmd), "WaitInternal")]
    private static class AsyncWaitCancelPatch
    {
        private static bool Prefix(SceneTreeTimer timer, CancellationToken cancellationToken, ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled || CombatReplayRebuild.IsReplaying)
            {
                return true;
            }

            if (IsReloading && !AllowRoomWaits)
            {
                CancellationToken reloadToken;
                lock (WaitSync)
                {
                    reloadToken = _waitCts.Token;
                }

                __result = Task.FromCanceled(reloadToken.IsCancellationRequested
                    ? reloadToken
                    : new CancellationToken(canceled: true));
                return false;
            }

            CancellationToken activeReloadToken;
            lock (WaitSync)
            {
                activeReloadToken = _waitCts.Token;
            }

            __result = WaitWithReloadCancellationAsync(timer, cancellationToken, activeReloadToken);
            return false;
        }
    }

    private static async Task WaitWithReloadCancellationAsync(
        SceneTreeTimer timer,
        CancellationToken callerToken,
        CancellationToken reloadToken)
    {
        callerToken.ThrowIfCancellationRequested();
        reloadToken.ThrowIfCancellationRequested();

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        timer.Connect(SceneTreeTimer.SignalName.Timeout, Callable.From(() => tcs.TrySetResult(true)));
        using CancellationTokenRegistration callerReg = callerToken.Register(() => tcs.TrySetCanceled(callerToken));
        using CancellationTokenRegistration reloadReg = reloadToken.Register(() => tcs.TrySetCanceled(reloadToken));
        await tcs.Task;
    }

    [HarmonyPatch(typeof(NRunMusicController), nameof(NRunMusicController.UpdateTrack), new Type[] { })]
    private static class MusicTrackNullRoomPatch
    {
        private static bool Prefix(NRunMusicController __instance)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            try
            {
                return RunManager.Instance?.State?.CurrentRoom != null;
            }
            catch
            {
                return false;
            }
        }
    }

    [HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen.TravelToMapCoord))]
    private static class TravelDuringReloadPatch
    {
        private static bool Prefix(NMapScreen __instance, ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
            {
                RelayLog.Warn("重载期间取消地图旅行.");
                __result = Task.CompletedTask;
                return false;
            }

            int moveEpoch = Volatile.Read(ref _moveEpoch);
            if (moveEpoch != 0 && moveEpoch != Volatile.Read(ref _reloadEpoch))
            {
                RelayLog.Warn("取消重载前残留的地图旅行.");
                __result = Task.CompletedTask;
                return false;
            }

            Volatile.Write(ref _travelEpoch, Volatile.Read(ref _reloadEpoch));
            _travelScreen = __instance;
            return true;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterMapCoord))]
    private static class EnterMapCoordDuringReloadPatch
    {
        private static bool Prefix(MapCoord coord, ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
            {
                RelayLog.Warn($"重载期间取消进入地图点 {coord}.");
                __result = Task.CompletedTask;
                return false;
            }

            NMapScreen? travelScreen = _travelScreen;
            if (travelScreen != null &&
                (_travelEpoch != Volatile.Read(ref _reloadEpoch) ||
                 !GodotObject.IsInstanceValid(travelScreen) ||
                 NMapScreen.Instance != travelScreen))
            {
                RelayLog.Warn($"取消重载前残留的进入地图点 {coord}.");
                _travelScreen = null;
                __result = Task.CompletedTask;
                return false;
            }

            return true;
        }

        private static void Postfix()
        {
            _travelScreen = null;
        }
    }

    [HarmonyPatch(typeof(MoveToMapCoordAction), "ExecuteAction")]
    private static class MoveToMapCoordDuringReloadPatch
    {
        private static bool Prefix(ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
            {
                RelayLog.Warn("重载期间取消地图移动动作.");
                __result = Task.CompletedTask;
                return false;
            }

            Volatile.Write(ref _moveEpoch, Volatile.Read(ref _reloadEpoch));
            return true;
        }
    }

    [HarmonyPatch(typeof(LocalContext), nameof(LocalContext.NetId), MethodType.Getter)]
    private static class TreasureNetIdPatch
    {
        private static void Postfix(ref ulong? __result)
        {
            if (__result != null || !IsReloading)
            {
                return;
            }

            try
            {
                __result = RunManager.Instance.NetService?.NetId;
            }
            catch
            {
            }
        }
    }
}
