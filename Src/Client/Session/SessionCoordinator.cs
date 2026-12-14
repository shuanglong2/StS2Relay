namespace StS2Relay.Client;

internal enum HoldKind
{
    None,
    TransportPaused,
    DesyncHealingHold,
    CombatReconnectHold,
    SceneReloading
}

internal static class SessionCoordinator
{
    private static readonly object Sync = new();
    private static HoldKind _current = HoldKind.None;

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

    public static void SetTransportPaused(bool paused)
    {
        lock (Sync)
        {
            if (paused)
            {
                if (_current is HoldKind.None or HoldKind.TransportPaused)
                {
                    _current = HoldKind.TransportPaused;
                }
            }
            else if (_current == HoldKind.TransportPaused)
            {
                _current = HoldKind.None;
            }
        }
    }
}
