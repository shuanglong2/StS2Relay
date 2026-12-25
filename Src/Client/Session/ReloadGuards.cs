using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class ReloadGuards
{
    private static readonly object WaitSync = new();
    private static CancellationTokenSource _waitCts = new();
    private static int _depth;
    private static int _suppressUnbuffer;

    public static bool IsReloading => Volatile.Read(ref _depth) > 0;
    public static bool IsSuppressingUnbuffer => Volatile.Read(ref _suppressUnbuffer) > 0;

    public static IDisposable Enter()
    {
        HoldLease lease = SessionCoordinator.Acquire(HoldKind.SceneReloading);
        Interlocked.Increment(ref _depth);
        Interlocked.Increment(ref _suppressUnbuffer);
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
    }

    public static void ReleaseBufferHold(INetGameService? netService)
    {
        if (Interlocked.Decrement(ref _suppressUnbuffer) <= 0)
        {
            Volatile.Write(ref _suppressUnbuffer, 0);
            try
            {
                netService?.SetBufferMessages(false);
            }
            catch
            {
            }
        }
    }

    public static void CleanUpCurrentRunPreservingNetService(NGame game, INetGameService netService)
    {
        CancelPendingGameWaits();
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
                try
                {
                    if (RunManager.Instance.CombatStateSynchronizer != null)
                    {
                        RunManager.Instance.CombatStateSynchronizer.IsDisabled = false;
                    }

                    RunManager.Instance.NetService?.SetBufferMessages(false);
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

            if (IsReloading)
            {
                __result = Task.CompletedTask;
                return false;
            }

            CancellationToken reloadToken;
            lock (WaitSync)
            {
                reloadToken = _waitCts.Token;
            }

            __result = WaitWithReloadCancellationAsync(timer, cancellationToken, reloadToken);
            return false;
        }
    }

    private static async Task WaitWithReloadCancellationAsync(
        SceneTreeTimer timer,
        CancellationToken callerToken,
        CancellationToken reloadToken)
    {
        callerToken.ThrowIfCancellationRequested();
        if (reloadToken.IsCancellationRequested)
        {
            return;
        }

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        timer.Connect(SceneTreeTimer.SignalName.Timeout, Callable.From(() => tcs.TrySetResult(true)));
        using CancellationTokenRegistration callerReg = callerToken.Register(() => tcs.TrySetCanceled(callerToken));
        using CancellationTokenRegistration reloadReg = reloadToken.Register(() => tcs.TrySetResult(false));
        await tcs.Task;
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
