using System.Text.Json;

namespace StS2Relay.LiveTests;

internal sealed class LiveStatus
{
    public string Role { get; init; } = string.Empty;
    public string Phase { get; init; } = string.Empty;
    public string RoomCode { get; init; } = string.Empty;
    public string RoomId { get; init; } = string.Empty;
    public bool ControlAlive { get; init; }
    public bool InCombat { get; init; }
    public bool InRun { get; init; }
    public string Hold { get; init; } = string.Empty;
    public bool Connected { get; init; }
    public int ServerPort { get; init; }
    public string Nickname { get; init; } = string.Empty;
    public ulong NetId { get; init; }
    public int Act { get; init; }
    public string RoomType { get; init; } = string.Empty;
    public string EventId { get; init; } = string.Empty;
    public bool MapOpen { get; init; }
    public int Overlay { get; init; }
    public string[] EventOptions { get; init; } = [];
    public int Gold { get; init; }
    public int Hp { get; init; }
    public int Block { get; init; }
    public int Energy { get; init; }
    public int Hand { get; init; }
    public int Playable { get; init; }
    public int Deck { get; init; }
    public int Turn { get; init; }
    public string PlayPhase { get; init; } = string.Empty;
    public bool EndedTurn { get; init; }
    public string[] Relics { get; init; } = [];
    public string[] Potions { get; init; } = [];
    public bool TeammateDisconnected { get; init; }
    public string LastCmdSeq { get; init; } = string.Empty;
    public bool LastCmdOk { get; init; }
    public string LastCmdError { get; init; } = string.Empty;
    public bool Ticket { get; init; }
    public LivePlayer[] Players { get; init; } = [];

    public static LiveStatus? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            return new LiveStatus
            {
                Role = ReadString(root, "role"),
                Phase = ReadString(root, "phase"),
                RoomCode = ReadString(root, "roomCode"),
                RoomId = ReadString(root, "roomId"),
                ControlAlive = ReadBool(root, "controlAlive"),
                InCombat = ReadBool(root, "inCombat"),
                InRun = ReadBool(root, "inRun"),
                Hold = ReadString(root, "hold"),
                Connected = ReadBool(root, "connected"),
                ServerPort = ReadInt(root, "serverPort"),
                Nickname = ReadString(root, "nickname"),
                NetId = ReadULong(root, "netId"),
                Act = ReadInt(root, "act"),
                RoomType = ReadString(root, "roomType"),
                EventId = ReadString(root, "eventId"),
                MapOpen = ReadBool(root, "mapOpen"),
                Overlay = ReadInt(root, "overlay"),
                EventOptions = ReadStringArray(root, "eventOptions"),
                Gold = ReadInt(root, "gold"),
                Hp = ReadInt(root, "hp"),
                Block = ReadInt(root, "block"),
                Energy = ReadInt(root, "energy"),
                Hand = ReadInt(root, "hand"),
                Playable = ReadInt(root, "playable"),
                Deck = ReadInt(root, "deck"),
                Turn = ReadInt(root, "turn"),
                PlayPhase = ReadString(root, "playPhase"),
                EndedTurn = ReadBool(root, "endedTurn"),
                Relics = ReadStringArray(root, "relics"),
                Potions = ReadStringArray(root, "potions"),
                TeammateDisconnected = ReadBool(root, "teammateDisconnected"),
                LastCmdSeq = ReadString(root, "lastCmdSeq"),
                LastCmdOk = ReadBool(root, "lastCmdOk"),
                LastCmdError = ReadString(root, "lastCmdError"),
                Ticket = ReadBool(root, "ticket"),
                Players = ReadPlayers(root)
            };
        }
        catch
        {
            return null;
        }
    }

    public LivePlayer? Player(ulong netId) => Players.FirstOrDefault(player => player.NetId == netId);

    public LivePlayer? Other(ulong netId) => Players.FirstOrDefault(player => player.NetId != netId);

    private static LivePlayer[] ReadPlayers(JsonElement root)
    {
        if (!root.TryGetProperty("players", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<LivePlayer> list = [];
        foreach (JsonElement item in array.EnumerateArray())
        {
            list.Add(new LivePlayer
            {
                NetId = ReadULong(item, "netId"),
                Character = ReadString(item, "character"),
                Hp = ReadInt(item, "hp"),
                MaxHp = ReadInt(item, "maxHp"),
                Block = ReadInt(item, "block"),
                Gold = ReadInt(item, "gold"),
                Energy = ReadInt(item, "energy"),
                Hand = ReadInt(item, "hand"),
                Deck = ReadInt(item, "deck"),
                Relics = ReadStringArray(item, "relics"),
                Potions = ReadStringArray(item, "potions"),
                EndedTurn = ReadBool(item, "endedTurn"),
                Turn = ReadInt(item, "turn"),
                Phase = ReadString(item, "phase"),
                MapVote = ReadString(item, "mapVote")
            });
        }

        return list.ToArray();
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool ReadBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean();

    private static int ReadInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int number) ? number : 0;

    private static ulong ReadULong(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
        {
            return 0;
        }

        if (value.TryGetUInt64(out ulong number))
        {
            return number;
        }

        return value.TryGetInt64(out long signed) && signed >= 0 ? (ulong)signed : 0;
    }

    private static string[] ReadStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .Where(item => item.Length > 0)
            .ToArray();
    }
}

internal sealed class LivePlayer
{
    public ulong NetId { get; init; }
    public string Character { get; init; } = string.Empty;
    public int Hp { get; init; }
    public int MaxHp { get; init; }
    public int Block { get; init; }
    public int Gold { get; init; }
    public int Energy { get; init; }
    public int Hand { get; init; }
    public int Deck { get; init; }
    public string[] Relics { get; init; } = [];
    public string[] Potions { get; init; } = [];
    public bool EndedTurn { get; init; }
    public int Turn { get; init; }
    public string Phase { get; init; } = string.Empty;
    public string MapVote { get; init; } = string.Empty;
}
