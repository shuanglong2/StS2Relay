using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class ReloadActionHold
{
    private static readonly object Sync = new();
    private static readonly List<HeldAction> Held = [];
    private static int _flushing;

    public static bool ShouldDefer =>
        Volatile.Read(ref _flushing) == 0 &&
        ModGuard.AllowsGameplay &&
        RelayConfig.Enabled &&
        !CombatReplayRebuild.IsReplaying &&
        (ReloadGuards.IsReloading || RelaySlReloader.IsReloading);

    public static void HoldRequest(GameAction action)
    {
        lock (Sync)
        {
            Held.Add(new HeldAction(action, null, false));
        }

        RelayLog.Info($"重载期间暂存动作: {action}.");
    }

    public static void HoldHookRequest(GenericHookGameAction action)
    {
        lock (Sync)
        {
            Held.Add(new HeldAction(action, null, true));
        }

        RelayLog.Info($"重载期间暂存钩子动作: {action}.");
    }

    public static void HoldEnqueue(GameAction action, ulong ownerId)
    {
        lock (Sync)
        {
            Held.Add(new HeldAction(action, ownerId, false));
        }

        RelayLog.Info($"重载期间暂存已确认动作: {action}.");
    }

    public static void HoldHookEnqueue(GenericHookGameAction action)
    {
        lock (Sync)
        {
            Held.Add(new HeldAction(action, action.OwnerId, true));
        }

        RelayLog.Info($"重载期间暂存已确认钩子动作: {action}.");
    }

    public static void FinishReload()
    {
        if (ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
        {
            return;
        }

        List<HeldAction> pending;
        lock (Sync)
        {
            if (Held.Count == 0)
            {
                return;
            }

            pending = [.. Held];
            Held.Clear();
        }

        if (RunManager.Instance?.IsInProgress != true ||
            RunManager.Instance.ActionQueueSynchronizer == null)
        {
            RelayLog.Info($"重载结束时丢弃 {pending.Count} 条未完成动作.");
            return;
        }

        ActionQueueSynchronizer synchronizer = RunManager.Instance.ActionQueueSynchronizer;
        Volatile.Write(ref _flushing, 1);
        try
        {
            foreach (HeldAction item in pending)
            {
                try
                {
                    FlushOne(synchronizer, item);
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"重载后补发动作失败: {error.Message}");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _flushing, 0);
        }

        RelayLog.Info($"重载后补发 {pending.Count} 条动作.");
    }

    public static void DropHeld()
    {
        lock (Sync)
        {
            Held.Clear();
        }
    }

    private static void FlushOne(ActionQueueSynchronizer synchronizer, HeldAction item)
    {
        GameAction action = Rebuild(item.Action);
        if (item.Hook && action is GenericHookGameAction hook)
        {
            if (item.OwnerId is ulong)
            {
                AccessTools.Method(typeof(ActionQueueSynchronizer), "EnqueueHookAction")
                    ?.Invoke(synchronizer, [hook]);
            }
            else
            {
                synchronizer.RequestEnqueueHookAction(hook);
            }

            return;
        }

        if (item.OwnerId is ulong ownerId)
        {
            AccessTools.Method(typeof(ActionQueueSynchronizer), "EnqueueAction")
                ?.Invoke(synchronizer, [action, ownerId]);
            return;
        }

        synchronizer.RequestEnqueue(action);
    }

    private static GameAction Rebuild(GameAction action)
    {
        if (action is not ConsoleCmdGameAction console)
        {
            return action;
        }

        Player? player = null;
        try
        {
            player = RunManager.Instance?.State?.GetPlayer(console.OwnerId);
        }
        catch
        {
        }

        player ??= console.Player;
        bool inCombat = false;
        try
        {
            inCombat = CombatManager.Instance.IsInProgress;
        }
        catch
        {
        }

        return new ConsoleCmdGameAction(player, console.Cmd, inCombat);
    }

    private readonly record struct HeldAction(GameAction Action, ulong? OwnerId, bool Hook);

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
    private static class RequestEnqueueHoldPatch
    {
        private static bool Prefix(GameAction action)
        {
            if (!ShouldDefer)
            {
                return true;
            }

            HoldRequest(action);
            return false;
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueueHookAction))]
    private static class RequestHookHoldPatch
    {
        private static bool Prefix(GenericHookGameAction action)
        {
            if (!ShouldDefer)
            {
                return true;
            }

            HoldHookRequest(action);
            return false;
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), "EnqueueAction")]
    private static class EnqueueHoldPatch
    {
        private static bool Prefix(GameAction action, ulong actionOwnerId)
        {
            if (!ShouldDefer)
            {
                return true;
            }

            HoldEnqueue(action, actionOwnerId);
            return false;
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), "EnqueueHookAction")]
    private static class EnqueueHookHoldPatch
    {
        private static bool Prefix(GenericHookGameAction gameAction)
        {
            if (!ShouldDefer)
            {
                return true;
            }

            HoldHookEnqueue(gameAction);
            return false;
        }
    }
}
