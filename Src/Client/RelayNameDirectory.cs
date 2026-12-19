using System.Collections.Concurrent;

namespace StS2Relay.Client;

internal static class RelayNameDirectory
{
    private static readonly ConcurrentDictionary<ulong, string> Names = new();
    private static int _activeSessions;

    public static bool HasActiveSession => Volatile.Read(ref _activeSessions) > 0;

    public static void BeginSession(ulong localNetId, string localName)
    {
        Register(localNetId, localName);
        Interlocked.Increment(ref _activeSessions);
    }

    public static void EndSession()
    {
        while (true)
        {
            int current = Volatile.Read(ref _activeSessions);
            if (current <= 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _activeSessions, current - 1, current) == current)
            {
                return;
            }
        }
    }

    public static void Register(ulong netId, string? name)
    {
        string sanitized = RelayConfig.SanitizeNickname(name);
        if (netId == 0 || string.IsNullOrWhiteSpace(sanitized))
        {
            return;
        }
        Names[netId] = sanitized;
    }

    public static bool TryGet(ulong netId, out string name) =>
        Names.TryGetValue(netId, out name!);
}

