using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class CombatSyncAlign
{
    private static readonly AsyncLocal<int> EnterEpoch = new();
    private static int _epoch;

    public static int Epoch => Volatile.Read(ref _epoch);

    public static void BumpEpoch()
    {
        Interlocked.Increment(ref _epoch);
    }

    public static void ResetSynchronizer()
    {
        try
        {
            CombatStateSynchronizer? sync = RunManager.Instance?.CombatStateSynchronizer;
            if (sync == null)
            {
                return;
            }

            sync._syncCompletionSource = null;
            sync._syncData.Clear();
            sync._rngSet = null;
            sync._sharedRelicGrabBag = null;
            sync._hasSentRngSet = false;
        }
        catch (Exception error)
        {
            RelayLog.Warn($"重置战斗同步器失败: {error.Message}");
        }
    }

    public static void ResetEventCombat()
    {
        try
        {
            RunManager.Instance?.EventSynchronizer?._combatSynchronizer?.ResetState();
        }
        catch (Exception error)
        {
            RelayLog.Warn($"重置事件战斗同步失败: {error.Message}");
        }
    }

    private static bool IsStaleEnter(AbstractRoom? room)
    {
        if (room is not CombatRoom combatRoom)
        {
            return false;
        }

        try
        {
            RunState? state = RunManager.Instance?.State;
            CombatState? combat = combatRoom.CombatState;
            if (state == null || combat == null)
            {
                return ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying;
            }

            return !ReferenceEquals(combat.RunState, state);
        }
        catch
        {
            return true;
        }
    }

    [HarmonyPatch(typeof(CombatStateSynchronizer), nameof(CombatStateSynchronizer.StartSync))]
    private static class StartSyncPatch
    {
        private static bool Prefix(CombatStateSynchronizer __instance)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
            {
                RelayLog.Warn("重载期间忽略战斗 StartSync.");
                return false;
            }

            if (__instance._syncCompletionSource != null)
            {
                RelayLog.Warn("清理残留的战斗 StartSync 状态.");
                ResetSynchronizer();
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(CombatStateSynchronizer), nameof(CombatStateSynchronizer.WaitForSync))]
    private static class WaitForSyncPatch
    {
        private static bool Prefix(CombatStateSynchronizer __instance, ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
            {
                __result = Task.CompletedTask;
                return false;
            }

            if (__instance._syncCompletionSource == null && !__instance.IsDisabled)
            {
                RelayLog.Warn("WaitForSync 前补做 StartSync.");
                try
                {
                    __instance.StartSync();
                }
                catch (Exception error)
                {
                    RelayLog.Warn($"补做 StartSync 失败: {error.Message}");
                    __result = Task.CompletedTask;
                    return false;
                }
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterRoomWithoutExitingCurrentRoom))]
    private static class EnterRoomWithoutExitPatch
    {
        private static bool Prefix(ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
            {
                RelayLog.Warn("重载期间取消未完成的战斗切入.");
                __result = Task.CompletedTask;
                return false;
            }

            EnterEpoch.Value = Epoch;
            return true;
        }

        private static void Finalizer()
        {
            EnterEpoch.Value = 0;
        }
    }

    [HarmonyPatch(typeof(RunManager), "EnterRoomInternal")]
    private static class EnterRoomInternalPatch
    {
        private static bool Prefix(AbstractRoom room, ref Task __result)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (!IsStaleEnter(room))
            {
                return true;
            }

            RelayLog.Warn($"取消过期房间切入: {room.RoomType}.");
            __result = Task.CompletedTask;
            return false;
        }
    }

    [HarmonyPatch(typeof(EventCombatSynchronizer), "EnterCombat")]
    private static class EventEnterCombatPatch
    {
        private static bool Prefix()
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (ReloadGuards.IsReloading || RelaySlReloader.IsReloading || CombatReplayRebuild.IsReplaying)
            {
                RelayLog.Warn("重载期间忽略事件切入战斗.");
                return false;
            }

            EnterEpoch.Value = Epoch;
            return true;
        }
    }
}
