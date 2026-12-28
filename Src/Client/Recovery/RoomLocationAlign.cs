using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.DevConsole.ConsoleCommands;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace StS2Relay.Client;

internal static class RoomLocationAlign
{
    // 原版 RunLocation 只用 4 bit 写房间号, 合法范围是 0-15.
    private const int MaxRoomId = 15;

    private static int? _roomId;
    private static int? _nextRoomId;
    private static bool _captured;
    private static int? _hostRoomId;
    private static int? _hostNextRoomId;

    public static void RememberHostLocation(int roomId, int nextRoomId)
    {
        _hostRoomId = roomId;
        _hostNextRoomId = nextRoomId >= 0 ? nextRoomId : roomId + 1;
    }

    public static void Capture()
    {
        if (_hostRoomId is int hostRoom)
        {
            _roomId = hostRoom;
            _nextRoomId = _hostNextRoomId ?? hostRoom + 1;
            _captured = true;
            _hostRoomId = null;
            _hostNextRoomId = null;
            RelayLog.Info($"重载前按主机记录房间位置, room {_roomId}, next {_nextRoomId}.");
            return;
        }

        try
        {
            RunState? state = RunManager.Instance?.State;
            if (state?.CurrentRoom?.Id is int roomId)
            {
                if (_captured && _roomId is int existing && existing > roomId)
                {
                    RelayLog.Info($"保留已记录的嵌套房间位置, room {existing}, 当前 {roomId}.");
                    return;
                }

                _roomId = roomId;
                _nextRoomId = state.NextRoomId;
                _captured = true;
                RelayLog.Info($"重载前记录房间位置, room {roomId}, next {state.NextRoomId}.");
                return;
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"记录房间位置失败: {error.Message}");
        }

        if (_captured)
        {
            return;
        }

        ReconnectTicket? ticket = ReconnectTicketStore.Load();
        if (ticket?.RoomIndex is int ticketRoom)
        {
            _roomId = ticketRoom;
            _nextRoomId = ticket.NextRoomId;
            _captured = true;
            RelayLog.Info($"重载前从票据记录房间位置, room {ticketRoom}, next {ticket.NextRoomId}.");
        }
    }

    public static void Restore()
    {
        int? roomId = _captured ? _roomId : null;
        int? nextRoomId = _captured ? _nextRoomId : null;
        if (_hostRoomId is int hostRoom && (roomId == null || hostRoom > roomId.Value))
        {
            roomId = hostRoom;
            nextRoomId = _hostNextRoomId ?? hostRoom + 1;
            _hostRoomId = null;
            _hostNextRoomId = null;
        }

        if (roomId == null)
        {
            ReconnectTicket? ticket = ReconnectTicketStore.Load();
            roomId = ticket?.RoomIndex;
            nextRoomId = ticket?.NextRoomId;
        }

        if (roomId == null)
        {
            return;
        }

        try
        {
            RunState? state = RunManager.Instance?.State;
            AbstractRoom? room = state?.CurrentRoom;
            if (state == null || room == null)
            {
                return;
            }

            _captured = false;

            int currentId = room.Id ?? -1;
            int restoredNext = Math.Max(nextRoomId ?? roomId.Value + 1, roomId.Value + 1);
            if (roomId.Value > MaxRoomId || restoredNext > MaxRoomId + 1)
            {
                RelayLog.Warn($"跳过房间位置对齐, 房间号超出同步范围: room {roomId.Value}, next {restoredNext}.");
                return;
            }

            if (currentId == roomId.Value && state.NextRoomId == restoredNext)
            {
                ReconnectRunner.SaveTicket();
                return;
            }

            room.Id = roomId.Value;
            state.NextRoomId = restoredNext;
            RunManager.Instance?.RunLocationTargetedBuffer?.OnLocationChanged(state.RunLocation);
            RelayLog.Info($"重载后对齐房间位置, {currentId} -> {roomId.Value}, next {restoredNext}.");
            ReconnectRunner.SaveTicket();
        }
        catch (Exception error)
        {
            RelayLog.Warn($"对齐房间位置失败: {error.Message}");
        }
    }

    [HarmonyPatch(typeof(RunLocationTargetedMessageBuffer), nameof(RunLocationTargetedMessageBuffer.OnLocationChanged))]
    private static class LocationTicketPatch
    {
        private static void Postfix()
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return;
            }

            if (ReloadGuards.IsReloading)
            {
                return;
            }

            if (RunManager.Instance?.IsInProgress == true)
            {
                ReconnectRunner.SaveTicket();
            }
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterRoomDebug))]
    private static class DebugRoomIdPatch
    {
        private static void Prefix() => PrepareDebugJump();

        private static void Postfix(ref Task<AbstractRoom> __result)
        {
            __result = ResetBufferAfterDebugRoomAsync(__result);
        }
    }

    [HarmonyPatch(typeof(EventConsoleCmd), nameof(EventConsoleCmd.Process))]
    private static class EventJumpRoomIdPatch
    {
        private static void Prefix() => PrepareDebugJump();

        private static void Postfix(ref CmdResult __result)
        {
            if (__result.task == null)
            {
                return;
            }

            __result = new CmdResult(ResetBufferAfterDebugJumpAsync(__result.task), __result.success, __result.msg);
        }
    }

    [HarmonyPatch(typeof(AncientConsoleCmd), nameof(AncientConsoleCmd.Process))]
    private static class AncientJumpRoomIdPatch
    {
        private static void Prefix() => PrepareDebugJump();

        private static void Postfix(ref CmdResult __result)
        {
            if (__result.task == null)
            {
                return;
            }

            __result = new CmdResult(ResetBufferAfterDebugJumpAsync(__result.task), __result.success, __result.msg);
        }
    }

    [HarmonyPatch(typeof(ActConsoleCmd), nameof(ActConsoleCmd.Process))]
    private static class ActJumpRoomIdPatch
    {
        private static void Prefix() => PrepareDebugJump();

        private static void Postfix(ref CmdResult __result)
        {
            if (__result.task == null)
            {
                return;
            }

            __result = new CmdResult(ResetBufferAfterDebugJumpAsync(__result.task), __result.success, __result.msg);
        }
    }

    private static void PrepareDebugJump()
    {
        ResetDebugRoomId();
        ClearDebugJumpScreens();
    }

    private static void ResetDebugRoomId()
    {
        if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return;
        }

        try
        {
            RunState? state = RunManager.Instance?.State;
            if (state != null)
            {
                state.NextRoomId = 0;
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试跳房重置房间号失败: {error.Message}");
        }
    }

    // 占卜等覆盖层会卡住 EventRoom.Exit 里的选项任务, 调试跳转前先结束小游戏并清屏.
    private static void ClearDebugJumpScreens()
    {
        if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return;
        }

        try
        {
            NOverlayStack? overlays = NOverlayStack.Instance;
            if (overlays != null)
            {
                foreach (Node child in overlays.GetChildren())
                {
                    if (child is NCrystalSphereScreen screen && GodotObject.IsInstanceValid(screen))
                    {
                        screen._entity.ForceMinigameEnd();
                    }
                }

                overlays.Clear();
            }

            NCapstoneContainer.Instance?.Close();
            NMapScreen.Instance?.Close(animateOut: false);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试跳转清屏失败: {error.Message}");
        }
    }

    private static async Task<AbstractRoom> ResetBufferAfterDebugRoomAsync(Task<AbstractRoom> original)
    {
        AbstractRoom room = await original;
        ResetVisitedLocations();
        return room;
    }

    private static async Task ResetBufferAfterDebugJumpAsync(Task original)
    {
        await original;
        ResetVisitedLocations();
        CombatSyncAlign.ResetSynchronizer();
        await RefreshEventUiAfterJumpAsync();
    }

    private static async Task RefreshEventUiAfterJumpAsync()
    {
        SceneTree? tree = NGame.Instance?.GetTree();
        for (int i = 0; i < 12; i++)
        {
            EventUiAlign.RefreshIfMissing();
            if (tree == null)
            {
                return;
            }

            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        EventUiAlign.RefreshIfMissing();
    }

    private static void ResetVisitedLocations()
    {
        if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
        {
            return;
        }

        try
        {
            RunLocationTargetedMessageBuffer? buffer = RunManager.Instance?.RunLocationTargetedBuffer;
            RunState? state = RunManager.Instance?.State;
            if (buffer == null || state == null)
            {
                return;
            }

            buffer._messagesWaitingOnLocationChange.Clear();
            buffer._visitedLocations.Clear();
            buffer.OnLocationChanged(state.RunLocation);
        }
        catch (Exception error)
        {
            RelayLog.Warn($"调试跳房重置位置缓冲失败: {error.Message}");
        }
    }
}
