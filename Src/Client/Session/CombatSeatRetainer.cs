using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal static class CombatSeatRetainer
{
    private static readonly HashSet<ulong> Retained = new();
    private static readonly Dictionary<ulong, string> Names = new();
    private static readonly Dictionary<ulong, DateTime> RejoinReleaseUtc = new();
    private static HoldLease? _lease;
    private static DateTime _waitStartedUtc;
    private static int _lastShownSecond = -1;
    private static bool _forceDisconnect;

    public static bool ShouldRetain(ulong netId) =>
        !_forceDisconnect &&
        (Retained.Contains(netId) || SessionCoordinator.Current == HoldKind.CombatReconnectHold);

    public static void Retain(ulong netId, string name)
    {
        Retained.Add(netId);
        RejoinReleaseUtc.Remove(netId);
        Names[netId] = name;
        _lease ??= SessionCoordinator.Acquire(HoldKind.CombatReconnectHold);
        _waitStartedUtc = _waitStartedUtc == default ? DateTime.UtcNow : _waitStartedUtc;
        ShowWait();
        RelayLog.Info($"已保留席位: {name} ({netId})");
        RelayMessageHub.BroadcastSeat(netId, true, name);
        EndTurnRecovery.FillReadySignals();
    }

    public static void MarkRejoining(ulong netId)
    {
        if (!Retained.Contains(netId))
        {
            return;
        }

        if (!InCombat())
        {
            Release(netId);
            return;
        }

        RejoinReleaseUtc[netId] = DateTime.UtcNow.AddSeconds(15);
    }

    public static void Tick()
    {
        VanillaCombatReconciler.TickHostHealTimeout();
        if (Retained.Count == 0)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        foreach ((ulong netId, DateTime releaseAt) in RejoinReleaseUtc.ToArray())
        {
            if (now >= releaseAt)
            {
                Release(netId);
            }
        }

        if (Retained.Count == 0)
        {
            return;
        }

        if ((now - _waitStartedUtc).TotalSeconds >= RelayConstants.FreezeWaitSeconds)
        {
            foreach (ulong netId in Retained.ToArray())
            {
                Abandon(netId);
            }

            return;
        }

        ShowWait();
    }

    public static void Release(ulong netId)
    {
        Retained.Remove(netId);
        RejoinReleaseUtc.Remove(netId);
        Names.Remove(netId);
        RelayMessageHub.BroadcastSeat(netId, false, string.Empty);
        if (Retained.Count == 0)
        {
            _lease?.Dispose();
            _lease = null;
            _waitStartedUtc = default;
            _lastShownSecond = -1;
            ReconnectOverlay.Hide();
        }
        else
        {
            ShowWait();
        }
    }

    public static void Abandon(ulong netId)
    {
        Retained.Remove(netId);
        Names.Remove(netId);
        _forceDisconnect = true;
        try
        {
            if (RunManager.Instance.NetService is NetHostGameService host)
            {
                host.DisconnectClient(netId, NetError.Timeout);
            }
        }
        catch
        {
        }
        finally
        {
            _forceDisconnect = false;
        }

        Release(netId);
    }

    private static void ShowWait()
    {
        if (Retained.Count == 0)
        {
            return;
        }

        string name = Names.TryGetValue(Retained.First(), out string? known) && known != null
            ? known
            : Retained.First().ToString();
        TimeSpan waited = DateTime.UtcNow - _waitStartedUtc;
        int second = (int)waited.TotalSeconds;
        if (second == _lastShownSecond)
        {
            return;
        }

        _lastShownSecond = second;
        TimeSpan remain = TimeSpan.FromSeconds(RelayConstants.FreezeWaitSeconds) - waited;
        if (remain < TimeSpan.Zero)
        {
            remain = TimeSpan.Zero;
        }

        ReconnectOverlay.Show($"正在等待 {name} 重连回局... 已等待 {waited:mm\\:ss}, 剩余 {remain:mm\\:ss}");
    }

    public static bool InCombat()
    {
        try
        {
            return CombatManager.Instance.IsInProgress;
        }
        catch
        {
            return false;
        }
    }

    [HarmonyPatch(typeof(RunLobby), "OnDisconnectedFromClientAsHost")]
    private static class HostClientDisconnectPatch
    {
        private static bool Prefix(ulong playerId)
        {
            if (_forceDisconnect || !ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (!RunManager.Instance.IsInProgress || !InCombat())
            {
                return true;
            }

            string name = RelayNameDirectory.TryGet(playerId, out string known) ? known : playerId.ToString();
            Retain(playerId, name);
            return false;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.DisconnectClient))]
    private static class DisconnectClientPatch
    {
        private static bool Prefix(ulong peerId, NetError reason)
        {
            if (_forceDisconnect || !ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (reason is NetError.Quit or NetError.QuitGameOver)
            {
                return true;
            }

            if (ShouldRetain(peerId) || (InCombat() && RunManager.Instance.IsInProgress))
            {
                Retain(peerId, RelayNameDirectory.TryGet(peerId, out string name) ? name : peerId.ToString());
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(RunLobby), "HandleClientRejoinRequestMessage")]
    private static class HostRejoinRequestPatch
    {
        private static void Prefix(RunLobby __instance, ulong senderId)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return;
            }

            try
            {
                if (RunManager.Instance.State?.GetPlayer(senderId) != null)
                {
                    __instance.Players.RemoveAll(player => player.id == senderId);
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"清理重连席位重复项失败: {error.Message}");
            }
        }

        private static void Postfix(ulong senderId)
        {
            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return;
            }

            RelayMessageHub.SendCursorSync(senderId);
            MarkRejoining(senderId);
        }
    }

    [HarmonyPatch(typeof(ChecksumTracker), "OnReceivedChecksumDataMessage")]
    private static class ChecksumReleasePatch
    {
        private static void Postfix(ulong senderId)
        {
            if (ShouldRetain(senderId))
            {
                Release(senderId);
            }
        }
    }
}
