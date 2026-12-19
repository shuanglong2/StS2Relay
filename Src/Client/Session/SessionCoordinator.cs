using Godot;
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
    private int _disposed;

    internal HoldLease(HoldKind kind)
    {
        _kind = kind;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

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
    private static bool _suppressCombatUnpauseGuard;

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
            lock (Sync)
            {
                return Holds.ContainsKey(HoldKind.CombatReconnectHold) ||
                    Holds.ContainsKey(HoldKind.SceneReloading);
            }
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

        ScheduleApply();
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

        ScheduleApply();
    }

    public static void ResetAll()
    {
        lock (Sync)
        {
            Holds.Clear();
            _current = HoldKind.None;
        }

        ScheduleApply();
    }

    public static void SetTransportPaused(bool paused)
    {
        bool changed = false;
        lock (Sync)
        {
            if (paused)
            {
                if (Holds.GetValueOrDefault(HoldKind.TransportPaused) == 0)
                {
                    Holds[HoldKind.TransportPaused] = 1;
                    RecomputeLocked();
                    changed = true;
                }
            }
            else if (Holds.Remove(HoldKind.TransportPaused))
            {
                RecomputeLocked();
                changed = true;
            }
        }

        if (changed)
        {
            ScheduleApply();
        }
    }

    public static bool ShouldBlockUnpause()
    {
        lock (Sync)
        {
            if (_suppressCombatUnpauseGuard)
            {
                return false;
            }

            return Holds.ContainsKey(HoldKind.DesyncHealingHold) ||
                Holds.ContainsKey(HoldKind.CombatReconnectHold);
        }
    }

    public static bool ShouldSuppressDisconnect()
    {
        lock (Sync)
        {
            return Holds.ContainsKey(HoldKind.SceneReloading) ||
                Holds.ContainsKey(HoldKind.CombatReconnectHold);
        }
    }

    [HarmonyPatch(typeof(CombatManager), nameof(CombatManager.Unpause))]
    private static class UnpauseGuardPatch
    {
        private static bool Prefix()
        {
            if (ShouldBlockUnpause())
            {
                lock (Sync)
                {
                    _blockedGameUnpause = true;
                }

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

    private static void ScheduleApply()
    {
        try
        {
            if (NGame.IsMainThread())
            {
                ApplyOnMainThread();
            }
            else
            {
                Callable.From(ApplyOnMainThread).CallDeferred();
            }
        }
        catch
        {
        }
    }

    private static void ApplyOnMainThread()
    {
        bool wantCombatPause;
        bool wantTreePause;
        lock (Sync)
        {
            bool reloading = Holds.ContainsKey(HoldKind.SceneReloading);
            wantCombatPause = !reloading &&
                (Holds.ContainsKey(HoldKind.DesyncHealingHold) || Holds.ContainsKey(HoldKind.CombatReconnectHold));
            wantTreePause = !reloading &&
                (Holds.ContainsKey(HoldKind.TransportPaused) ||
                 Holds.ContainsKey(HoldKind.DesyncHealingHold) ||
                 Holds.ContainsKey(HoldKind.CombatReconnectHold));
        }

        try
        {
            if (wantCombatPause)
            {
                if (CombatManager.Instance.IsInProgress && !CombatManager.Instance.IsPaused)
                {
                    lock (Sync)
                    {
                        _combatWasPaused = false;
                        _ownsCombatPause = true;
                    }

                    CombatManager.Instance.Pause();
                }
                else if (!_ownsCombatPause)
                {
                    lock (Sync)
                    {
                        _combatWasPaused = CombatManager.Instance.IsPaused;
                    }
                }
            }
            else
            {
                bool shouldUnpause;
                lock (Sync)
                {
                    shouldUnpause = (_ownsCombatPause && !_combatWasPaused) || _blockedGameUnpause;
                    _blockedGameUnpause = false;
                    _ownsCombatPause = false;
                    _combatWasPaused = false;
                }

                if (shouldUnpause && CombatManager.Instance.IsPaused)
                {
                    lock (Sync)
                    {
                        _suppressCombatUnpauseGuard = true;
                    }

                    try
                    {
                        CombatManager.Instance.Unpause();
                    }
                    finally
                    {
                        lock (Sync)
                        {
                            _suppressCombatUnpauseGuard = false;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        try
        {
            NGame? game = NGame.Instance;
            if (wantTreePause && game?.GetTree() is { } tree)
            {
                lock (Sync)
                {
                    if (!_ownsTreePause)
                    {
                        _treeWasPaused = tree.Paused;
                        _ownsTreePause = true;
                    }
                }

                tree.Paused = true;
            }
            else if (_ownsTreePause && game?.GetTree() is { } runningTree)
            {
                bool restorePaused;
                lock (Sync)
                {
                    restorePaused = _treeWasPaused;
                    _ownsTreePause = false;
                    _treeWasPaused = false;
                }

                runningTree.Paused = restorePaused;
            }
        }
        catch
        {
        }
    }
}
