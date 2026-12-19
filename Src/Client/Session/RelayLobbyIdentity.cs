namespace StS2Relay.Client;

internal static class RelayLobbyIdentity
{
    public static string RoomId { get; private set; } = string.Empty;
    public static string RoomCode { get; private set; } = string.Empty;

    public static void Remember(string? roomId, string? roomCode)
    {
        RoomId = roomId ?? string.Empty;
        RoomCode = roomCode ?? string.Empty;
    }
}
