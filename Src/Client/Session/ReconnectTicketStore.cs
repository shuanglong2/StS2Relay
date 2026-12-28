using System.Text.Json;
using Godot;

namespace StS2Relay.Client;

internal sealed class ReconnectTicket
{
    public string Mode { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string RoomId { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public ulong NetId { get; set; }
    public string Nickname { get; set; } = string.Empty;
    public long StartTime { get; set; }
    public bool IsHost { get; set; }
    public int? RoomIndex { get; set; }
    public int? NextRoomId { get; set; }
}

internal static class ReconnectTicketStore
{
    public static void Save(ReconnectTicket ticket)
    {
        try
        {
            string path = ResolvePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(ticket, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error)
        {
            RelayLog.Warn($"保存重连票据失败: {error.Message}");
        }
    }

    public static ReconnectTicket? Load()
    {
        try
        {
            string path = ResolvePath();
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<ReconnectTicket>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static void Clear()
    {
        try
        {
            string path = ResolvePath();
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string ResolvePath()
    {
        string root;
        try
        {
            root = OS.GetUserDataDir();
        }
        catch
        {
            root = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2");
        }

        return Path.Combine(root, "sts2_relay_optimizer", "reconnect-ticket.json");
    }
}
