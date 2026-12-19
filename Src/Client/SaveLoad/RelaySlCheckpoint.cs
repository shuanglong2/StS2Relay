using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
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

            AbstractRoom? persisted = preFinishedRoom is { IsPreFinished: true } ? preFinishedRoom : null;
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

        SerializableRun? inMemory = Current;
        try
        {
            if (SaveManager.Instance.HasMultiplayerRunSave)
            {
                ulong netId = RunManager.Instance.NetService?.NetId ?? 1;
                ReadSaveResult<SerializableRun> readResult =
                    SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(netId);
                if (readResult.Success && readResult.SaveData != null)
                {
                    if (inMemory == null || readResult.SaveData.StartTime == inMemory.StartTime)
                    {
                        return CloneSave(readResult.SaveData);
                    }
                }
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"读取磁盘多人存档失败, 回退内存检查点: {error.Message}");
        }

        return inMemory;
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

        if (RunManager.Instance.NetService?.Type == NetGameType.Host &&
            RunManager.Instance.State is { VisitedMapCoords.Count: 0 })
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
