namespace StS2Relay.Common;

public static class ConflictRules
{
    private static readonly string[] Markers =
    [
        "DirectConnectIP",
        "STS2HostCardAuthority",
        "AutoReconnectMinCore"
    ];

    public static bool IsConflictName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.Contains("StS2Relay", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("BaseLib", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("RitsuLib", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.StartsWith("AutoReconnect", StringComparison.OrdinalIgnoreCase) ||
            name.Contains(".AutoReconnect", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("+AutoReconnect", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string marker in Markers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
