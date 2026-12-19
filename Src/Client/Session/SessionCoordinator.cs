using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes;

namespace StS2Relay.Client;

internal enum HoldKind
{
    None = 0,
    TransportPaused = 1,
    DesyncHealingHold = 2,
    CombatReconnectHold = 3,
    SceneReloading = 4
}

internal sealed class HoldLease : IDisposable
{
    private readonly HoldKind _kind;
    private bool _disposed;

    internal HoldLease(HoldKind kind)
    {
        _kind = kind;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SessionCoordinator.Release(_kind);
    }
}

internal static class SessionCoordinator
{
    private static readonly object Sync = new();
    private static readonly Dictionary<HoldKind, int> Holds = new();
    private static HoldKind _current = HoldKind.None;
    private static bool _combatWasPaused;
    private static bool _treeWasPaused;
    private static bool _ownsCombatPause;
    private static bool _ownsTreePause;
    private static bool _blockedGameUnpause;

    public static HoldKind Current
    {
        get
        {
            lock (Sync)
            {
                return _current;
            }
        }
    }

    public static bool ShouldRetainLobby
    {
        get
        {
            HoldKind current = Current;
            return current is HoldKind.CombatReconnectHold or HoldKind.SceneReloading;
        }
    }

    public static bool IsHolding => Current != HoldKind.None;

    public static HoldLease Acquire(HoldKind kind)
    {
        lock (Sync)
        {
            Holds[kind] = Holds.GetValueOrDefault(kind) + 1;
            RecomputeLocked();
        }

        ApplyHold();
        return new HoldLease(kind);
    }

    public static void Release(HoldKind kind)
    {
        lock (Sync)
        {
            if (Holds.TryGetValue(kind, out int count))
            {
                if (count <= 1)
                {
                    Holds.Remove(kind);
                }
                else
                {
                    Holds[kind] = count - 1;
                }
            }

            RecomputeLocked();
        }

        if (Current == HoldKind.None)
        {
            ReleaseHold();
        }
        else
        {
            ApplyHold();
        }
    }

    public static void SetTransportPaused(bool paused)
    {
        if (paused)
        {
            if (Current < HoldKind.TransportPaused || Holds.GetValueOrDefault(HoldKind.TransportPaused) == 0)
            {
                Acquire(HoldKind.TransportPaused);
            }
        }
        else
        {
            while (Holds.GetValueOrDefault(HoldKind.TransportPaused) > 0)
            {
                Release(HoldKind.TransportPaused);
            }
        }
    }

    public static bool ShouldBlockUnpause() => Current > HoldKind.TransportPaused;

    public static bool ShouldSuppressDisconnect() =>
        Current is HoldKind.SceneReloading or HoldKind.CombatReconnectHold;

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.Unpause))]
    private static class UnpauseGuardPatch
    {
        private static bool Prefix()
        {
            if (ShouldBlockUnpause())
            {
                _blockedGameUnpause = true;
                return false;
            }

            return true;
        }
    }

    private static void RecomputeLocked()
    {
        _current = HoldKind.None;
        foreach (HoldKind kind in Holds.Keys)
        {
            if (kind > _current)
            {
                _current = kind;
            }
        }
    }

    private static void ApplyHold()
    {
        HoldKind current = Current;
        try
        {
            if (current is HoldKind.DesyncHealingHold or HoldKind.CombatReconnectHold)
            {
                if (CombatManager.Instance.IsInProgress && !CombatManager.Instance.IsPaused)
                {
                    _combatWasPaused = false;
                    _ownsCombatPause = true;
                    CombatManager.Instance.Pause();
                }
                else if (!_ownsCombatPause)
                {
                    _combatWasPaused = CombatManager.Instance.IsPaused;
                }
            }
            else if ((_ownsCombatPause && !_combatWasPaused) || _blockedGameUnpause)
            {
                _blockedGameUnpause = false;
                _ownsCombatPause = false;
                _combatWasPaused = false;
                if (CombatManager.Instance.IsPaused)
                {
                    CombatManager.Instance.Unpause();
                }
            }
        }
        catch
        {
        }

        try
        {
            NGame? game = NGame.Instance;
            if (game?.GetTree() is { } tree &&
                current is HoldKind.TransportPaused or HoldKind.DesyncHealingHold or HoldKind.CombatReconnectHold)
            {
                if (!_ownsTreePause)
                {
                    _treeWasPaused = tree.Paused;
                    _ownsTreePause = true;
                }

                tree.Paused = true;
            }
            else if (_ownsTreePause && game?.GetTree() is { } runningTree)
            {
                runningTree.Paused = _treeWasPaused;
                _ownsTreePause = false;
            }
        }
        catch
        {
        }
    }

    private static void ReleaseHold()
    {
        try
        {
            if (((_ownsCombatPause && !_combatWasPaused) || _blockedGameUnpause) && CombatManager.Instance.IsPaused)
            {
                _blockedGameUnpause = false;
                CombatManager.Instance.Unpause();
            }
        }
        catch
        {
        }

        try
        {
            NGame? game = NGame.Instance;
            if (_ownsTreePause && game?.GetTree() is { } tree)
            {
                tree.Paused = _treeWasPaused;
            }
        }
        catch
        {
        }

        _ownsCombatPause = false;
        _ownsTreePause = false;
        _combatWasPaused = false;
        _treeWasPaused = false;
        _blockedGameUnpause = false;
    }
}
