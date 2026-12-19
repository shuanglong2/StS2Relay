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
    private static readonly object Sync = new();
    private static readonly HashSet<ulong> Retained = new();
    private static readonly Dictionary<ulong, string> Names = new();
    private static readonly Dictionary<ulong, DateTime> RejoinReleaseUtc = new();
    private static HoldLease? _lease;
    private static DateTime _waitStartedUtc;
    private static int _lastShownSecond = -1;
    private static bool _forceDisconnect;

    public static bool HasRetainedPlayers
    {
        get
        {
            lock (Sync)
            {
                return Retained.Count > 0;
            }
        }
    }

    public static bool IsRetained(ulong netId)
    {
        lock (Sync)
        {
            return !_forceDisconnect && Retained.Contains(netId);
        }
    }

    public static bool ShouldRetain(ulong netId) => IsRetained(netId);

    public static void ClearAll()
    {
        HoldLease? lease;
        lock (Sync)
        {
            Retained.Clear();
            Names.Clear();
            RejoinReleaseUtc.Clear();
            lease = _lease;
            _lease = null;
            _waitStartedUtc = default;
            _lastShownSecond = -1;
            _forceDisconnect = false;
        }

        lease?.Dispose();
        ReconnectOverlay.Hide();
    }

    public static void Retain(ulong netId, string name)
    {
        if (netId == 0)
        {
            return;
        }

        bool acquireLease = false;
        lock (Sync)
        {
            Retained.Add(netId);
            RejoinReleaseUtc.Remove(netId);
            Names[netId] = name;
            if (_lease == null)
            {
                acquireLease = true;
            }

            if (_waitStartedUtc == default)
            {
                _waitStartedUtc = DateTime.UtcNow;
            }
        }

        if (acquireLease)
        {
            HoldLease created = SessionCoordinator.Acquire(HoldKind.CombatReconnectHold);
            bool keep = false;
            lock (Sync)
            {
                if (Retained.Count > 0 && _lease == null)
                {
                    _lease = created;
                    keep = true;
                }
            }

            if (!keep)
            {
                created.Dispose();
            }
        }

        ShowWait();
        RelayLog.Info($"已保留席位: {name} ({netId})");
        RelaySlCoordinator.NotifyPeerDisconnected(netId);
        RelayMessageHub.BroadcastSeat(netId, true, name);
        EndTurnRecovery.FillReadySignals();
    }

    public static void MarkRejoining(ulong netId)
    {
        if (!InCombat())
        {
            return;
        }

        lock (Sync)
        {
            if (Retained.Contains(netId))
            {
                RejoinReleaseUtc[netId] = DateTime.UtcNow.AddSeconds(15);
            }
        }
    }

    public static void MarkRejoined(ulong netId)
    {
        HoldLease? leaseToDispose = null;
        bool hasMore;
        lock (Sync)
        {
            if (!Retained.Remove(netId))
            {
                return;
            }

            RejoinReleaseUtc.Remove(netId);
            Names.Remove(netId);
            hasMore = Retained.Count > 0;
            if (!hasMore)
            {
                leaseToDispose = _lease;
                _lease = null;
                _waitStartedUtc = default;
                _lastShownSecond = -1;
            }
        }

        RelayMessageHub.BroadcastSeat(netId, false, string.Empty);
        leaseToDispose?.Dispose();
        if (hasMore)
        {
            ShowWait();
        }
    }

    public static void Tick()
    {
        VanillaCombatReconciler.TickHostHealTimeout();
        if (!RunManager.Instance.IsInProgress && !RelaySlReloader.IsReloading && !ReloadGuards.IsReloading)
        {
            if (HasRetainedPlayers)
            {
                ClearAll();
            }

            return;
        }

        DateTime now = DateTime.UtcNow;
        ulong[] dueReleases;
        bool timedOut;
        ulong[] timedOutIds;
        lock (Sync)
        {
            if (Retained.Count == 0)
            {
                return;
            }

            dueReleases = RejoinReleaseUtc
                .Where(pair => now >= pair.Value)
                .Select(pair => pair.Key)
                .ToArray();
            timedOut = _waitStartedUtc != default &&
                (now - _waitStartedUtc).TotalSeconds >= RelayConstants.FreezeWaitSeconds;
            timedOutIds = timedOut ? Retained.ToArray() : Array.Empty<ulong>();
        }

        foreach (ulong netId in dueReleases)
        {
            Release(netId);
        }

        if (!HasRetainedPlayers)
        {
            return;
        }

        if (timedOut)
        {
            foreach (ulong netId in timedOutIds)
            {
                Abandon(netId);
            }

            RelaySlCoordinator.CancelAutoSlIfIdle();
            return;
        }

        ShowWait();
    }

    public static void Release(ulong netId)
    {
        HoldLease? leaseToDispose = null;
        bool removed;
        bool hasMore;
        lock (Sync)
        {
            removed = Retained.Remove(netId);
            RejoinReleaseUtc.Remove(netId);
            Names.Remove(netId);
            hasMore = Retained.Count > 0;
            if (!hasMore)
            {
                leaseToDispose = _lease;
                _lease = null;
                _waitStartedUtc = default;
                _lastShownSecond = -1;
            }
        }

        if (removed)
        {
            RelayMessageHub.BroadcastSeat(netId, false, string.Empty);
        }

        leaseToDispose?.Dispose();
        if (!hasMore)
        {
            ReconnectOverlay.Hide();
        }
        else
        {
            ShowWait();
        }
    }

    public static void Abandon(ulong netId)
    {
        RelaySlCoordinator.NotifyPeerDisconnected(netId);
        lock (Sync)
        {
            _forceDisconnect = true;
        }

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
            lock (Sync)
            {
                _forceDisconnect = false;
            }
        }

        Release(netId);
    }

    private static void ShowWait()
    {
        string name;
        TimeSpan waited;
        lock (Sync)
        {
            if (Retained.Count == 0)
            {
                return;
            }

            ulong first = Retained.First();
            name = Names.TryGetValue(first, out string? known) && !string.IsNullOrWhiteSpace(known)
                ? known
                : first.ToString();
            waited = DateTime.UtcNow - _waitStartedUtc;
            int second = (int)waited.TotalSeconds;
            if (second == _lastShownSecond)
            {
                return;
            }

            _lastShownSecond = second;
        }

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

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.HandshakeSucceeded))]
    private static class HandshakeDeduplicatePatch
    {
        private static void Prefix(NetHostGameService __instance, ulong senderId)
        {
            try
            {
                int removed = __instance._connectedPeers.RemoveAll(peer => peer.peerId == senderId);
                if (removed > 0)
                {
                    __instance._qualityTracker.OnPeerDisconnected(senderId);
                }
            }
            catch (Exception error)
            {
                RelayLog.Warn($"清理重连握手旧节点记录失败: {error.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(RunLobby), "OnDisconnectedFromClientAsHost")]
    private static class HostClientDisconnectPatch
    {
        private static bool Prefix(ulong playerId)
        {
            lock (Sync)
            {
                if (_forceDisconnect)
                {
                    return true;
                }
            }

            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled || !RunManager.Instance.IsInProgress)
            {
                return true;
            }

            string name = RelayNameDirectory.TryGet(playerId, out string known) ? known : playerId.ToString();
            Retain(playerId, name);
            if (!InCombat())
            {
                RelaySlCoordinator.OnNonCombatDisconnect(playerId);
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.DisconnectClient))]
    private static class DisconnectClientPatch
    {
        private static bool Prefix(ulong peerId, NetError reason)
        {
            lock (Sync)
            {
                if (_forceDisconnect)
                {
                    return true;
                }
            }

            if (!ModGuard.AllowsGameplay || !RelayConfig.Enabled)
            {
                return true;
            }

            if (reason is NetError.Quit or NetError.QuitGameOver)
            {
                return true;
            }

            if (IsRetained(peerId) || RunManager.Instance.IsInProgress)
            {
                Retain(peerId, RelayNameDirectory.TryGet(peerId, out string name) ? name : peerId.ToString());
                if (!InCombat())
                {
                    RelaySlCoordinator.OnNonCombatDisconnect(peerId);
                }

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
            if (IsRetained(senderId))
            {
                Release(senderId);
            }
        }
    }
}
