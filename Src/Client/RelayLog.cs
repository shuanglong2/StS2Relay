namespace StS2Relay.Client;

internal static class RelayLog
{
    public static void Info(string message) => Entry.Logger.Info(message);

    public static void Warn(string message) => Entry.Logger.Warn(message);

    public static void Error(string message) => Entry.Logger.Error(message);
}
