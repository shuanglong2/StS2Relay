using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace StS2Relay.Client;

internal static class ReloadGuards
{
    private static bool _cancelWaits;

    public static IDisposable Enter()
    {
        SessionCoordinator.Acquire(HoldKind.SceneReloading);
        try
        {
            _cancelWaits = RunManager.Instance.IsInProgress;
            RunManager.Instance.CombatStateSynchronizer.IsDisabled = true;
            NPlayerHand.Instance?.CancelAllCardPlay();
            RunManager.Instance.NetService?.SetBufferMessages(true);
        }
        catch
        {
            _cancelWaits = false;
        }

        return new GuardScope();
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
        public void Dispose()
        {
            try
            {
                RunManager.Instance.CombatStateSynchronizer.IsDisabled = false;
                RunManager.Instance.NetService?.SetBufferMessages(false);
            }
            catch
            {
            }

            _cancelWaits = false;
            SessionCoordinator.Release(HoldKind.SceneReloading);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.LoadIntoLatestMapCoord))]
    private static class QuestionRoomResolvePatch
    {
        private static void Prefix(ref AbstractRoom? preFinishedRoom)
        {
            if (SessionCoordinator.Current != HoldKind.SceneReloading || preFinishedRoom != null)
            {
                return;
            }

            try
            {
                RunState? state = RunManager.Instance.State;
                if (state?.CurrentMapPointHistoryEntry?.MapPointType != MapPointType.Unknown)
                {
                    return;
                }

                SerializableRoom? saved = RunManager.Instance.ToSave(null).PreFinishedRoom;
                if (saved != null)
                {
                    preFinishedRoom = AbstractRoom.FromSerializable(saved, state);
                    RelayLog.Info("重连时按存档还原未知房间结果.");
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"还原未知房间失败: {error.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(NPlayerHand), "OnHolderUnfocused")]
    private static class HandReloadPatch
    {
        private static bool Prefix()
        {
            return SessionCoordinator.Current != HoldKind.SceneReloading;
        }
    }

    [HarmonyPatch(typeof(Cmd), "WaitInternal")]
    private static class AsyncWaitCancelPatch
    {
        private static void Prefix(ref CancellationToken cancellationToken)
        {
            if (_cancelWaits &&
                !CombatReplayRebuild.IsReplaying &&
                SessionCoordinator.Current == HoldKind.SceneReloading)
            {
                cancellationToken = new CancellationToken(canceled: true);
            }
        }
    }

    [HarmonyPatch(typeof(LocalContext), nameof(LocalContext.NetId), MethodType.Getter)]
    private static class TreasureNetIdPatch
    {
        private static void Postfix(ref ulong? __result)
        {
            if (__result != null || SessionCoordinator.Current != HoldKind.SceneReloading)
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
