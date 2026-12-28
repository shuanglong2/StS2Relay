using HarmonyLib;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.DevConsole.ConsoleCommands;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace StS2Relay.Client;

internal static class RelaySlCheckpoint
{
    private static readonly object Sync = new();
    private static SerializableRun? _save;

    public static SerializableRun? Current
    {
        get
        {
            lock (Sync)
            {
                return _save != null ? CloneSave(_save) : null;
            }
        }
    }

    public static void Clear()
    {
        lock (Sync)
        {
            _save = null;
        }
    }

    public static SerializableRun CloneSave(SerializableRun save)
    {
        PacketWriter writer = new();
        writer.Write(save);
        byte[] bytes = writer.Buffer.AsSpan(0, writer.BytePosition).ToArray();
        PacketReader reader = new();
        reader.Reset(bytes);
        return reader.Read<SerializableRun>();
    }

    public static void CaptureFromSaveHook(AbstractRoom? preFinishedRoom, string reason)
    {
        try
        {
            if (RunManager.Instance.NetService?.Type != NetGameType.Host ||
                RunManager.Instance.State == null ||
                RelaySlReloader.IsReloading ||
                ReloadGuards.IsReloading)
            {
                return;
            }

            FillLatestHistoryModelId();
            AbstractRoom? persisted = ResolveCheckpointRoom(preFinishedRoom);
            SerializableRun snapshot = CloneSave(RunManager.Instance.ToSave(persisted));
            lock (Sync)
            {
                _save = snapshot;
            }

            RelaySaveSlots.RecordCurrentRun();
            RelayLog.Info($"已记录 SL 检查点: {reason}");
        }
        catch (Exception error)
        {
            RelayLog.Warn($"记录 SL 检查点失败: {error.Message}");
        }
    }

    public static async Task<SerializableRun?> LoadForSlAsync()
    {
        try
        {
            Task? currentSaveTask = SaveManager.Instance.CurrentRunSaveTask;
            if (currentSaveTask != null)
            {
                await currentSaveTask;
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"等待当前存档写入完成失败: {error.Message}");
        }

        CaptureLiveIfHost();
        SerializableRun? inMemory = Current;
        if (inMemory != null)
        {
            return inMemory;
        }

        try
        {
            if (SaveManager.Instance.HasMultiplayerRunSave)
            {
                ulong netId = RunManager.Instance.NetService?.NetId ?? 1;
                ReadSaveResult<SerializableRun> readResult =
                    SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(netId);
                if (readResult.Success && readResult.SaveData != null)
                {
                    return CloneSave(readResult.SaveData);
                }
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"读取磁盘多人存档失败: {error.Message}");
        }

        return null;
    }

    public static void CaptureLiveIfHost()
    {
        AbstractRoom? current = RunManager.Instance.State?.CurrentRoom;
        if (current == null)
        {
            return;
        }

        CaptureFromSaveHook(
            current is { IsPreFinished: true } ? current : null,
            "SL 前同步当前进度");
    }

    internal static AbstractRoom? ResolveCheckpointRoom(AbstractRoom? preFinishedRoom)
    {
        if (preFinishedRoom != null)
        {
            return preFinishedRoom;
        }

        return RunManager.Instance.State?.CurrentRoom;
    }

    internal static void FillLatestHistoryModelId(AbstractRoom? room = null)
    {
        try
        {
            RunState? state = RunManager.Instance?.State;
            AbstractRoom? current = room ?? state?.CurrentRoom;
            MapPointRoomHistoryEntry? latest = state?.CurrentMapPointHistoryEntry?.Rooms.LastOrDefault();
            if (current?.ModelId == null || latest == null)
            {
                return;
            }

            if (latest.RoomType == current.RoomType && latest.ModelId == null)
            {
                latest.ModelId = current.ModelId;
                RelayLog.Info($"已补全房间历史模型: {current.RoomType} {current.ModelId.Entry}.");
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"补全房间历史模型失败: {error.Message}");
        }
    }

    public static async Task MergeLocalPreFinishedRoomRewardsAsync(
        SerializableRun hostSave,
        INetGameService netService)
    {
        if (netService.Type != NetGameType.Client || hostSave.PreFinishedRoom == null)
        {
            return;
        }

        try
        {
            Task? currentSaveTask = SaveManager.Instance.CurrentRunSaveTask;
            if (currentSaveTask != null)
            {
                await currentSaveTask;
            }

            if (!SaveManager.Instance.HasMultiplayerRunSave)
            {
                return;
            }

            ReadSaveResult<SerializableRun> localResult =
                SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(netService.NetId);
            SerializableRoom? localRoom = localResult.Success ? localResult.SaveData?.PreFinishedRoom : null;
            SerializableRoom hostRoom = hostSave.PreFinishedRoom;
            if (localRoom == null || !IsSamePreFinishedRoom(hostRoom, localRoom))
            {
                return;
            }

            if (localRoom.ExtraRewards.TryGetValue(netService.NetId, out List<SerializableReward>? rewards) &&
                rewards.Count > 0)
            {
                hostRoom.ExtraRewards[netService.NetId] = rewards.ToList();
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"合并客机本地预完成房间奖励失败: {error.Message}");
        }
    }

    private static bool IsSamePreFinishedRoom(SerializableRoom left, SerializableRoom right) =>
        left.RoomType == right.RoomType &&
        left.IsPreFinished == right.IsPreFinished &&
        Equals(left.EncounterId, right.EncounterId) &&
        Equals(left.EventId, right.EventId) &&
        Equals(left.ParentEventId, right.ParentEventId);

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), new[] { typeof(AbstractRoom) })]
    private static class RunSaveCapturePatch
    {
        private static void Prefix(AbstractRoom? preFinishedRoom)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return;
            }

            CaptureFromSaveHook(
                preFinishedRoom,
                preFinishedRoom is { IsPreFinished: true } ? "完成房间结算点" : "进入房间起点");
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterRoomDebug))]
    private static class EnterRoomDebugCheckpointPatch
    {
        private static void Postfix(ref Task<AbstractRoom> __result)
        {
            __result = SaveAfterDebugRoomAsync(__result);
        }
    }

    private static async Task<AbstractRoom> SaveAfterDebugRoomAsync(Task<AbstractRoom> original)
    {
        AbstractRoom room = await original;
        if (!ModGuard.AllowsGameplay ||
            !RelayConfig.Enabled ||
            RelaySlReloader.IsReloading ||
            ReloadGuards.IsReloading)
        {
            return room;
        }

        FillLatestHistoryModelId(room);
        if (RunManager.Instance.NetService?.Type == NetGameType.Host)
        {
            await SaveManager.Instance.SaveRun(null, saveProgress: false);
        }

        return room;
    }

    [HarmonyPatch(typeof(EventConsoleCmd), nameof(EventConsoleCmd.Process))]
    private static class EventConsoleCheckpointPatch
    {
        private static void Postfix(ref CmdResult __result)
        {
            if (__result.task == null)
            {
                return;
            }

            __result = new CmdResult(SaveAfterEventJumpAsync(__result.task), __result.success, __result.msg);
        }
    }

    private static async Task SaveAfterEventJumpAsync(Task original)
    {
        await original;
        if (!ModGuard.AllowsGameplay ||
            !RelayConfig.Enabled ||
            RelaySlReloader.IsReloading ||
            ReloadGuards.IsReloading)
        {
            return;
        }

        FillLatestHistoryModelId();
        if (RunManager.Instance.NetService?.Type == NetGameType.Host)
        {
            await SaveManager.Instance.SaveRun(null, saveProgress: false);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterAct))]
    private static class EnterActCheckpointPatch
    {
        private static void Postfix(ref Task __result)
        {
            __result = SaveNewActStartAsync(__result);
        }
    }

    private static async Task SaveNewActStartAsync(Task original)
    {
        await original;
        if (!ModGuard.AllowsGameplay ||
            !RelayConfig.Enabled ||
            RelaySlReloader.IsReloading ||
            ReloadGuards.IsReloading)
        {
            return;
        }

        if (RunManager.Instance.NetService?.Type == NetGameType.Host)
        {
            await SaveManager.Instance.SaveRun(null, saveProgress: false);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpNewMultiplayer))]
    private static class NewMultiplayerResetPatch
    {
        private static void Prefix() => ResetRunScopedState();
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpNewSingleplayer))]
    private static class NewSingleplayerResetPatch
    {
        private static void Prefix() => ResetRunScopedState();
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class RunCleanUpResetPatch
    {
        private static void Prefix()
        {
            if (RelaySlReloader.IsReloading ||
                ReloadGuards.IsReloading ||
                SessionCoordinator.ShouldSuppressDisconnect())
            {
                return;
            }

            ResetRunScopedState();
        }
    }

    internal static void ResetRunScopedState()
    {
        Clear();
        RelaySlCoordinator.ResetState();
        HostChoiceRecovery.Clear();
        CombatSeatRetainer.ClearAll();
        RelayMessageHub.ClearRunState();
        SessionCoordinator.ResetAll();
    }
}
